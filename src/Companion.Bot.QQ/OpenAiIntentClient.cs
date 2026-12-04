using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.StateMachine;

namespace Companion.Bot.QQ;

/// <summary>
/// L3 多轮上下文感知大模型 Agent 客户端（兼容 DeepSeek / 硅基流动 / 通义千问 / 智谱 / Gemini / 本地 Ollama）：
/// 1. 注入近 6 轮对话历史 + 全量实时状态（账号/6 场景队伍/冷却/今日开放秘境/动态检索 Top-25 真实目标）；
/// 2. 支持多步规划（一次输出最多 5 条安全结构化指令）并严守脆弱树脂与防编造目标名护栏；
/// 3. 内置一键连通性检测（TestConnectionAsync），直观返回模型可用性与响应延迟。
/// </summary>
public sealed class OpenAiIntentClient : IAiIntentClient, IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(25) };

    public async Task<(IReadOnlyList<string> Commands, string? NaturalReply)> TryTranslateAsync(
        CompanionSettings settings,
        string userMessage,
        SessionSnapshot currentState,
        IReadOnlyList<string> sampleTargetNames,
        IReadOnlyList<string> accountLabels,
        CancellationToken ct = default,
        AiAgentContext? extraContext = null)
    {
        if (!settings.AiBrainEnabled) return (Array.Empty<string>(), null);
        string baseUrl = (settings.AiApiBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        string model = (settings.AiModelName ?? string.Empty).Trim();
        string apiKey = (settings.AiApiKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model)) return (Array.Empty<string>(), null);

        bool isLocal = baseUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                       baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(apiKey) && !isLocal) return (Array.Empty<string>(), null);

        try
        {
            string endpoint = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                ? baseUrl
                : baseUrl + "/chat/completions";

            string todayText = $"{DateTime.Now:yyyy-MM-dd dddd}";
            var safeLabels = accountLabels.Select(PrivacySanitizer.SanitizeForCloudLlm).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            string safeAccountLabel = PrivacySanitizer.SanitizeForCloudLlm(currentState.CurrentAccount.DisplayLabel);
            string safeUserMessage = PrivacySanitizer.SanitizeForCloudLlm(userMessage);

            var contextBuilder = new StringBuilder();
            contextBuilder.AppendLine($"当前时间：{todayText} | 运行阶段：{currentState.PhaseDisplayName}");
            contextBuilder.AppendLine($"当前账号：{safeAccountLabel} | 已存账号：{(safeLabels.Count > 0 ? string.Join("、", safeLabels) : "仅当前号")}");
            contextBuilder.AppendLine($"当前任务：{PrivacySanitizer.SanitizeForCloudLlm(currentState.GroupName)}（{currentState.CompletedTasks}/{currentState.TotalTasks}）| 本次收获：{currentState.SessionTotalLootCount} 件");
            if (!string.IsNullOrWhiteSpace(extraContext?.AccountPartiesSummary))
                contextBuilder.AppendLine($"当前账号配队：{PrivacySanitizer.SanitizeForCloudLlm(extraContext.AccountPartiesSummary)}");
            if (!string.IsNullOrWhiteSpace(extraContext?.TodayOpenDomainsSummary))
                contextBuilder.AppendLine($"今日秘境开放：{extraContext.TodayOpenDomainsSummary}");
            if (extraContext?.ActiveCooldownNames is { Count: > 0 })
                contextBuilder.AppendLine($"冷却中目标：{string.Join("、", extraContext.ActiveCooldownNames.Take(10))}");
            if (sampleTargetNames is { Count: > 0 })
                contextBuilder.AppendLine($"与本轮最相关的真实目标（秘境/地脉/首领/配置组/JS/素材）：{string.Join("、", sampleTargetNames.Take(25))}");

            string systemPrompt =
                "你是 BetterGI Companion 的智能规划助手。根据实时状态、对话历史和真实可用目标，把用户自然口语拆解为 1~5 条内部标准指令。\n" +
                "必须严格只输出单个 JSON 对象，不得包含多余 Markdown 说明：{\"commands\":[\"...\"],\"reply\":\"...\"}\n" +
                "安全权限边界（极其重要）：\n" +
                "1. 严禁编造不存在的秘境或材料名，优先从给定的「真实目标」列表中挑选准确名称；\n" +
                "2. 如果用户想刷的天赋本或武器材料本今天未开放，commands 留空并在 reply 中提醒今天未开放并告知今日开放内容；\n" +
                "3. 若用户在否定、制止或取消任务（如“不要刷/别换号/别关机”），commands 必须留空，绝不反推执行动作；\n" +
                "4. 绝不建议消耗脆弱树脂；纯问答或闲聊时 commands 留空并在 reply 用简洁专业中文回答；\n" +
                "5. 所有写操作（刷图、换号、停止、清冷却、巡航、电源预约）由客户端按安全白名单拦截，高风险动作需用户亲自二次确认。\n" +
                "支持的标准指令：\n" +
                "【当前版本完整指令能力目录（F02 同源）】\n" +
                CompanionCapabilities.BuildAiCapabilitySummary() + "\n" +
                "注意：所有写操作/高危控制命令均由本地安全门禁拦截并要求主人亲自发「确认」，严禁输出「确认 / 是的 / 继续」等元确认指令。";

            var messages = new List<object>
            {
                new { role = "system", content = systemPrompt }
            };

            int historyLimit = settings.AiSendHistoryEnabled ? Math.Clamp(settings.AiHistoryMaxMessages, 0, 10) : 0;
            if (historyLimit > 0 && extraContext?.RecentHistory is { Count: > 0 })
            {
                foreach (var (role, content) in extraContext.RecentHistory.TakeLast(historyLimit))
                {
                    if (string.IsNullOrWhiteSpace(content)) continue;
                    string safeRole = string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user";
                    string sanitized = PrivacySanitizer.SanitizeForCloudLlm(content);
                    string clipped = sanitized.Length > 260 ? sanitized[..260] + "..." : sanitized;
                    messages.Add(new { role = safeRole, content = clipped });
                }
            }

            messages.Add(new { role = "user", content = $"[实时上下文]\n{contextBuilder}\n[本轮用户消息]\n{safeUserMessage}" });

            var reqBody = new
            {
                model,
                temperature = 0.1,
                max_tokens = 800,
                messages
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(reqBody), Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (Array.Empty<string>(), null);

            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            string? raw = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
            if (string.IsNullOrWhiteSpace(raw)) return (Array.Empty<string>(), null);

            string cleaned = raw.Trim();
            int s = cleaned.IndexOf('{');
            int e = cleaned.LastIndexOf('}');
            if (s >= 0 && e > s) cleaned = cleaned[s..(e + 1)];

            using var parsed = JsonDocument.Parse(cleaned);
            var cmds = new List<string>();
            if (parsed.RootElement.TryGetProperty("commands", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    string v = (item.GetString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(v)) cmds.Add(v);
                }
            }
            string reply = parsed.RootElement.TryGetProperty("reply", out var rEl) ? (rEl.GetString() ?? string.Empty).Trim() : string.Empty;
            return (cmds.Take(5).ToList(), string.IsNullOrEmpty(reply) ? null : reply);
        }
        catch
        {
            return (Array.Empty<string>(), null);
        }
    }

    public async Task<(bool Ok, string Message)> TestConnectionAsync(CompanionSettings settings, CancellationToken ct = default)
    {
        string baseUrl = (settings.AiApiBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        string model = (settings.AiModelName ?? string.Empty).Trim();
        string apiKey = (settings.AiApiKey ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(baseUrl)) return (false, "请先填写 API Base URL。");
        if (string.IsNullOrWhiteSpace(model)) return (false, "请先填写模型名称。");

        bool isLocal = baseUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                       baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(apiKey) && !isLocal)
            return (false, "请先填写 API Key（本地 Ollama 除外）。");

        try
        {
            string endpoint = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                ? baseUrl
                : baseUrl + "/chat/completions";

            var reqBody = new
            {
                model,
                temperature = 0.0,
                max_tokens = 16,
                messages = new object[]
                {
                    new { role = "user", content = "回复 OK" }
                }
            };

            var sw = Stopwatch.StartNew();
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(reqBody), Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();
            if (!resp.IsSuccessStatusCode)
            {
                string errSnippet = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (errSnippet.Length > 120) errSnippet = errSnippet[..120];
                return (false, $"连接失败（HTTP {(int)resp.StatusCode}）：{errSnippet}");
            }

            return (true, $"连通成功：{model}（响应延迟 {sw.ElapsedMilliseconds} ms）");
        }
        catch (TaskCanceledException)
        {
            return (false, "连接超时，请检查网络或 API 地址是否正确。");
        }
        catch (Exception ex)
        {
            return (false, $"连接异常：{ex.Message}");
        }
    }

    public void Dispose() => _http.Dispose();
}
