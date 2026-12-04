using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;

namespace Companion.Infrastructure.BetterGi;

/// <summary>
/// BetterGI 0.67.0+ 可选只读外部能力探测与受控原生 Pulonia 计划启动客户端：
/// 1. 仅限本机回环地址（127.0.0.1 / localhost），绝不访问外网；
/// 2. 探测严格只读（GET /api/v1/health、GET /api/v1/version 与本地可执行文件版本号），绝不在正式账号上以试刷消耗资源；
/// 3. 未开启外部接口时返回明确 Disabled 状态，平滑回落现有兼容链路。
/// </summary>
public sealed class BetterGiExternalClient : IBetterGiExternalProbe
{
    private static readonly Regex SafePlanIdRegex = new(@"^[A-Za-z0-9_\-\.]{1,80}$", RegexOptions.Compiled);
    private readonly HttpClient _http;
    private readonly IAuditLogger? _logger;

    public BetterGiExternalClient(IAuditLogger? logger = null, HttpClient? httpClient = null)
    {
        _logger = logger;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(2.5) };
    }

    public static bool IsLoopbackBaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        return uri.IsLoopback;
    }

    public async Task<HostCapabilitySnapshot> ProbeCapabilitiesAsync(
        CompanionSettings settings,
        string bgiRoot,
        CancellationToken ct = default)
    {
        string localExeVer = ReadLocalBetterGiFileVersion(bgiRoot);
        bool looksLike067Plus = CompareVersionAtLeast(localExeVer, 0, 67, 0);
        bool looksLike065Plus = CompareVersionAtLeast(localExeVer, 0, 65, 0);

        string paramDomainCap = !string.IsNullOrWhiteSpace(localExeVer)
            ? (looksLike065Plus ? "Available" : "Disabled")
            : "Unverified";
        string puloniaCap = !string.IsNullOrWhiteSpace(localExeVer)
            ? (looksLike067Plus ? "Available" : "Disabled")
            : "Unverified";

        if (!settings.EnableBgiExternalAccessProbe)
        {
            return new HostCapabilitySnapshot(
                ExternalAccessEnabled: false,
                ExternalHealthReachable: false,
                HostVersion: localExeVer,
                HostProcessId: null,
                InstanceRole: string.Empty,
                ParamDomainCapability: paramDomainCap,
                LiveLogCapability: "Disabled",
                PuloniaCapability: puloniaCap,
                CheckedAtUtc: DateTime.UtcNow,
                SummaryNote: $"本机只读探测未开启（BetterGI 文件版本：{(string.IsNullOrEmpty(localExeVer) ? "未检出" : localExeVer)}；使用兼容日志与 V11 调度链路）");
        }

        string baseUrl = (settings.ExternalAccessBaseUrl ?? "http://127.0.0.1:5678").Trim().TrimEnd('/');
        if (!IsLoopbackBaseUrl(baseUrl))
        {
            return new HostCapabilitySnapshot(
                ExternalAccessEnabled: true,
                ExternalHealthReachable: false,
                HostVersion: localExeVer,
                HostProcessId: null,
                InstanceRole: string.Empty,
                ParamDomainCapability: paramDomainCap,
                LiveLogCapability: "Disabled",
                PuloniaCapability: puloniaCap,
                CheckedAtUtc: DateTime.UtcNow,
                SummaryNote: "安全拦截：BetterGI 外部接口地址仅允许本机回环（127.0.0.1 / localhost）。");
        }

        try
        {
            using var healthResp = await _http.GetAsync($"{baseUrl}/api/v1/health", ct).ConfigureAwait(false);
            if (!healthResp.IsSuccessStatusCode)
            {
                return new HostCapabilitySnapshot(
                    true, false, localExeVer, null, string.Empty, paramDomainCap, "Unverified", puloniaCap, DateTime.UtcNow,
                    $"本机健康接口返回 HTTP {(int)healthResp.StatusCode}，已自动沿用兼容链路。");
            }

            string healthJson = await healthResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            int? pid = null;
            string role = string.Empty;
            using (var doc = JsonDocument.Parse(healthJson))
            {
                if (doc.RootElement.TryGetProperty("processId", out var pEl) && pEl.TryGetInt32(out int pv)) pid = pv;
                else if (doc.RootElement.TryGetProperty("pid", out var pEl2) && pEl2.TryGetInt32(out int pv2)) pid = pv2;
                if (doc.RootElement.TryGetProperty("instanceRole", out var rEl)) role = rEl.GetString() ?? string.Empty;
                else if (doc.RootElement.TryGetProperty("role", out var rEl2)) role = rEl2.GetString() ?? string.Empty;
            }

            string apiVer = localExeVer;
            try
            {
                using var verResp = await _http.GetAsync($"{baseUrl}/api/v1/version", ct).ConfigureAwait(false);
                if (verResp.IsSuccessStatusCode)
                {
                    string verJson = await verResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var vdoc = JsonDocument.Parse(verJson);
                    if (vdoc.RootElement.TryGetProperty("version", out var vEl) && !string.IsNullOrWhiteSpace(vEl.GetString()))
                        apiVer = vEl.GetString()!;
                }
            }
            catch { }

            bool api067 = CompareVersionAtLeast(apiVer, 0, 67, 0);
            return new HostCapabilitySnapshot(
                ExternalAccessEnabled: true,
                ExternalHealthReachable: true,
                HostVersion: apiVer,
                HostProcessId: pid,
                InstanceRole: role,
                ParamDomainCapability: CompareVersionAtLeast(apiVer, 0, 65, 0) ? "Available" : "Unverified",
                LiveLogCapability: api067 ? "Available" : "Unverified",
                PuloniaCapability: api067 ? "Available" : "Disabled",
                CheckedAtUtc: DateTime.UtcNow,
                SummaryNote: $"已连接 BetterGI 本机只读接口（版本 {apiVer}，PID={pid?.ToString() ?? "--"}，角色={(string.IsNullOrEmpty(role) ? "root" : role)}）");
        }
        catch (Exception ex)
        {
            _logger?.Info("ExternalProbe", $"BetterGI 本机外部接口不可达（属正常关闭状态），沿用兼容链路：{ex.Message}");
            return new HostCapabilitySnapshot(
                true, false, localExeVer, null, string.Empty, paramDomainCap, "Disabled", puloniaCap, DateTime.UtcNow,
                "未检测到运行中的 BetterGI 0.67.0 外部接口，已平滑沿用兼容模式。");
        }
    }

    public Task<OperationResult<string>> TriggerPuloniaPlanAsync(string bgiRoot, string planId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(planId) || !SafePlanIdRegex.IsMatch(planId.Trim()))
            return Task.FromResult(OperationResult<string>.Fail("Pulonia 计划 ID 格式非法（仅允许字母/数字/连字符/下划线）。", "INVALID_PLAN_ID"));

        string exe = Path.Combine(bgiRoot, "BetterGI.exe");
        if (!File.Exists(exe))
            return Task.FromResult(OperationResult<string>.Fail($"未找到 BetterGI 主程序：{exe}", "BGI_NOT_FOUND"));

        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = bgiRoot,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("--pulonia-run");
            psi.ArgumentList.Add(planId.Trim());
            Process.Start(psi);
            _logger?.Info("ExternalProbe", $"已通过受控 CLI 触发 Pulonia 原生计划：{planId.Trim()}");
            return Task.FromResult(OperationResult<string>.Success(
                planId.Trim(),
                $"已向 BetterGI 提交 Pulonia 原生计划【{planId.Trim()}】（结果需等待运行记录核实）。"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(OperationResult<string>.Fail($"提交 Pulonia 原生计划失败：{ex.Message}", "PULONIA_TRIGGER_ERR"));
        }
    }

    public static string ReadLocalBetterGiFileVersion(string? bgiRoot)
    {
        if (string.IsNullOrWhiteSpace(bgiRoot)) return string.Empty;
        try
        {
            string exe = Path.Combine(bgiRoot, "BetterGI.exe");
            if (!File.Exists(exe)) return string.Empty;
            var vi = FileVersionInfo.GetVersionInfo(exe);
            return (vi.ProductVersion ?? vi.FileVersion ?? string.Empty).Split('+')[0].Trim();
        }
        catch { return string.Empty; }
    }

    public static bool CompareVersionAtLeast(string? rawVer, int major, int minor, int patch)
    {
        if (string.IsNullOrWhiteSpace(rawVer)) return false;
        var m = Regex.Match(rawVer, @"(\d+)\.(\d+)(?:\.(\d+))?");
        if (!m.Success) return false;
        int a = int.Parse(m.Groups[1].Value);
        int b = int.Parse(m.Groups[2].Value);
        int c = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
        if (a != major) return a > major;
        if (b != minor) return b > minor;
        return c >= patch;
    }
}
