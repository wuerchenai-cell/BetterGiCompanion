using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Companion.Core.Contracts;
using Companion.Core.StateMachine;

namespace Companion.Bot.QQ;

/// <summary>
/// OpenAI 兼容大模型意图翻译兜底客户端（支持 DeepSeek / SiliconFlow / 通义千问 / 智谱 / 本地 Ollama）
/// </summary>
public sealed class OpenAiIntentClient : IAiIntentClient, IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(18) };

    public async Task<(IReadOnlyList<string> Commands, string? NaturalReply)> TryTranslateAsync(
        CompanionSettings settings,
        string userMessage,
        SessionSnapshot currentState,
        IReadOnlyList<string> sampleTargetNames,
        IReadOnlyList<string> accountLabels,
        CancellationToken ct = default)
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

            string statusLine =
                $"阶段:{currentState.PhaseDisplayName} | 账号:{currentState.CurrentAccount.DisplayLabel} | 已存账号:{string.Join("、", accountLabels)} | 任务:{currentState.GroupName}({currentState.CompletedTasks}/{currentState.TotalTasks})";

            string systemPrompt =
                "你是 BetterGI 原神挂机管家的口语理解大脑。把用户自由口语翻译成一条或多条内部可执行标准指令，只返回 JSON：{\"commands\":[\"...\"],\"reply\":\"...\"}。\n" +
                "标准指令示例：状态、截屏、战斗方案、体检、暂停、继续、停止、跑完停、换队 队伍名、刷 慕风蘑菇、插队 植绒草 30分钟、排队 骗骗花、自动秘境、一条龙、换号、切号 朋友 刷 植绒草、空号待命、换回我的号、30分钟后停、完后关机、取消关机、养 芙宁娜、查背包 植绒草。\n" +
                "严禁编造材料名；纯闲聊时 commands 为空并在 reply 用简洁自然中文回复。";

            var reqBody = new
            {
                model,
                temperature = 0.1,
                max_tokens = 220,
                messages = new object[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = $"[{statusLine}]\n用户说：{userMessage}" }
                }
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
            return (cmds.Take(3).ToList(), string.IsNullOrEmpty(reply) ? null : reply);
        }
        catch
        {
            return (Array.Empty<string>(), null);
        }
    }

    public void Dispose() => _http.Dispose();
}
