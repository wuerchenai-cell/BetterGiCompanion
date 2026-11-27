using System;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Companion.Core.Contracts;

namespace Companion.Infrastructure.Updates;

/// <summary>
/// 开源版自动版本检查与下载引导服务：
/// 仅以只读方式请求公开 GitHub Releases API，绝不上传任何本机 UID、路径或用户配置；
/// 网络不通或仓库尚未发布正式版时静默优雅降级，绝不阻塞启动或弹报错打扰用户。
/// </summary>
public sealed class GitHubReleaseUpdateService : IAppUpdateService
{
    public const string DefaultRepo = "wuerchenai-cell/BetterGiCompanion";

    private readonly HttpClient _http;
    private readonly string _currentVersion;

    public string CurrentVersion => _currentVersion;

    public GitHubReleaseUpdateService(HttpClient? httpClient = null, string? currentVersionOverride = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        _currentVersion = NormalizeVersionString(currentVersionOverride ?? ReadAssemblyVersion());
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(string? repoOwnerAndName = null, CancellationToken ct = default)
    {
        string repo = string.IsNullOrWhiteSpace(repoOwnerAndName) ? DefaultRepo : repoOwnerAndName.Trim().Trim('/');
        string fallbackReleasePage = $"https://github.com/{repo}/releases";

        if (!repo.Contains('/', StringComparison.Ordinal) || repo.Contains(' ', StringComparison.Ordinal))
        {
            return new UpdateCheckResult(false, false, _currentVersion, _currentVersion, fallbackReleasePage, fallbackReleasePage, string.Empty, "仓库地址格式无效（应为 owner/repo）。");
        }

        string apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", $"BetterGI-Companion-Studio/{_currentVersion}");
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                string hint = (int)resp.StatusCode == 404
                    ? $"暂未在 {repo} 发现已发布的 Release 版本（当前已是 v{_currentVersion}）。"
                    : $"检查更新暂不可用（HTTP {(int)resp.StatusCode}），可稍后再试。";
                return new UpdateCheckResult(false, false, _currentVersion, _currentVersion, fallbackReleasePage, fallbackReleasePage, string.Empty, hint);
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseGitHubReleaseJson(json, _currentVersion, fallbackReleasePage);
        }
        catch (TaskCanceledException)
        {
            return new UpdateCheckResult(false, false, _currentVersion, _currentVersion, fallbackReleasePage, fallbackReleasePage, string.Empty, "连接 GitHub 检查更新超时，不影响正常使用。");
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, false, _currentVersion, _currentVersion, fallbackReleasePage, fallbackReleasePage, string.Empty, $"暂时无法连接更新服务器：{ex.Message}");
        }
    }

    /// <summary>
    /// 纯函数解析 GitHub Releases Latest JSON（方便离线单元测试覆盖）
    /// </summary>
    public static UpdateCheckResult ParseGitHubReleaseJson(string json, string currentVersion, string fallbackPage)
    {
        string cur = NormalizeVersionString(currentVersion);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? string.Empty) : string.Empty;
            string latest = NormalizeVersionString(tag);
            if (string.IsNullOrWhiteSpace(latest))
            {
                return new UpdateCheckResult(false, false, cur, cur, fallbackPage, fallbackPage, string.Empty, "远程版本信息缺少版本号字段。");
            }

            string htmlUrl = root.TryGetProperty("html_url", out var urlEl) && !string.IsNullOrWhiteSpace(urlEl.GetString())
                ? urlEl.GetString()!
                : fallbackPage;
            string body = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? string.Empty).Trim() : string.Empty;
            string downloadUrl = htmlUrl;

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                    string dl = a.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? string.Empty) : string.Empty;
                    if (!string.IsNullOrWhiteSpace(dl) &&
                        (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                    {
                        downloadUrl = dl;
                        break;
                    }
                }
            }

            bool hasUpdate = CompareSemVer(latest, cur) > 0;
            string summaryNotes = ExtractShortNotes(body);
            string msg = hasUpdate
                ? $"发现新版本 v{latest}（当前 v{cur}），建议点击下载升级！"
                : $"当前已是最新版本（v{cur}）。";

            return new UpdateCheckResult(true, hasUpdate, cur, latest, htmlUrl, downloadUrl, summaryNotes, msg);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, false, cur, cur, fallbackPage, fallbackPage, string.Empty, $"解析更新信息失败：{ex.Message}");
        }
    }

    public static int CompareSemVer(string? a, string? b)
    {
        var va = ParseNumericParts(a);
        var vb = ParseNumericParts(b);
        int len = Math.Max(va.Length, vb.Length);
        for (int i = 0; i < len; i++)
        {
            int pa = i < va.Length ? va[i] : 0;
            int pb = i < vb.Length ? vb[i] : 0;
            if (pa != pb) return pa.CompareTo(pb);
        }
        return 0;
    }

    public static string NormalizeVersionString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "2.1.0";
        string s = raw.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s[1..];
        int plusIdx = s.IndexOf('+');
        if (plusIdx > 0) s = s[..plusIdx];
        int dashIdx = s.IndexOf('-');
        if (dashIdx > 0) s = s[..dashIdx];
        return s.Trim();
    }

    private static int[] ParseNumericParts(string? raw)
    {
        string norm = NormalizeVersionString(raw);
        return norm.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => int.TryParse(p, out int n) ? n : 0)
            .ToArray();
    }

    private static string ReadAssemblyVersion()
    {
        try
        {
            var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
            string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info)) return NormalizeVersionString(info);
            var v = asm.GetName().Version;
            if (v != null) return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
        catch { }
        return "2.1.0";
    }

    private static string ExtractShortNotes(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        var lines = body.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Take(4);
        string joined = string.Join(" / ", lines);
        return joined.Length > 180 ? joined[..180] + "..." : joined;
    }
}
