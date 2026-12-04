using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Companion.Core.Diagnostics;
using Companion.Core.StateMachine;
using Companion.Infrastructure.Storage;

namespace Companion.Infrastructure.BetterGi;

/// <summary>
/// 通用 BetterGI 目录探测、推荐热键一键绑定与脱敏战报/诊断包导出服务
/// </summary>
public static class BetterGiEnvironmentService
{
    public static string DiscoverBetterGiRoot(string? configuredRoot)
    {
        if (IsValidBgiRoot(configuredRoot)) return configuredRoot!;

        // 1. 从运行中进程反查
        try
        {
            foreach (var p in Process.GetProcessesByName("BetterGI"))
            {
                try
                {
                    string? dir = Path.GetDirectoryName(p.MainModule?.FileName);
                    if (IsValidBgiRoot(dir)) return dir!;
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        // 2. 检查当前程序自身目录及相邻目录（便携版或放在 BetterGI 同目录时免配置！）
        try
        {
            string baseDir = AppContext.BaseDirectory;
            if (IsValidBgiRoot(baseDir)) return baseDir;
            string? parent = Directory.GetParent(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName;
            if (IsValidBgiRoot(parent)) return parent!;
            if (!string.IsNullOrWhiteSpace(parent))
            {
                string sibling = Path.Combine(parent, "BetterGI");
                if (IsValidBgiRoot(sibling)) return sibling;
            }
        }
        catch { }

        // 3. 通用动态遍历本机所有已就绪本地磁盘 + 当前用户常见目录（适配任意电脑盘符，绝不写死某一个盘！）
        try
        {
            var subCandidates = new[]
            {
                "BetterGI",
                @"Program Files\BetterGI",
                @"Program Files (x86)\BetterGI",
                @"Games\BetterGI",
                @"Tools\BetterGI",
                @"Software\BetterGI",
                @"Genshin\BetterGI"
            };
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable))
            {
                foreach (string sub in subCandidates)
                {
                    string cand = Path.Combine(drive.RootDirectory.FullName, sub);
                    if (IsValidBgiRoot(cand)) return cand;
                }
            }

            foreach (var special in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
            })
            {
                if (string.IsNullOrWhiteSpace(special)) continue;
                string cand = Path.Combine(special, "BetterGI");
                if (IsValidBgiRoot(cand)) return cand;
            }
        }
        catch { }

        return string.IsNullOrWhiteSpace(configuredRoot) ? string.Empty : configuredRoot;
    }

    public static bool IsValidBgiRoot(string? path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(Path.Combine(path, "BetterGI.exe"));

    public static OperationResult BindRecommendedHotkeys(string bgiRoot, bool allowWhenBgiRunning = false)
    {
        // 与优化战斗判定/修改战斗策略一致：BetterGI 运行时修改 config.json 会在退出时被覆盖还原，必须拦截提示！
        if (!allowWhenBgiRunning)
        {
            var running = Process.GetProcessesByName("BetterGI");
            try
            {
                if (running.Length > 0)
                    return OperationResult.Fail("检测到 BetterGI 正在运行（直接修改 config.json 会在退出时被覆盖还原）。请先关闭一次 BetterGI 后再点击绑定热键！", "BGI_RUNNING");
            }
            finally { foreach (var p in running) p.Dispose(); }
        }

        string cfgPath = Path.Combine(bgiRoot, "User", "config.json");
        if (!File.Exists(cfgPath)) return OperationResult.Fail($"未找到配置文件：{cfgPath}");

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(cfgPath, Encoding.UTF8));
            var hk = root?["hotKeyConfig"]?.AsObject();
            if (root == null || hk == null) return OperationResult.Fail("config.json 中缺少 hotKeyConfig 节点");

            if (string.IsNullOrWhiteSpace(hk["suspendHotkey"]?.GetValue<string>()))
            {
                hk["suspendHotkey"] = "F9";
                hk["suspendHotkeyType"] = "GlobalRegister";
            }
            if (string.IsNullOrWhiteSpace(hk["cancelTaskHotkey"]?.GetValue<string>()))
            {
                hk["cancelTaskHotkey"] = "F10";
                hk["cancelTaskHotkeyType"] = "GlobalRegister";
            }

            AtomicFileStore.WriteAllTextAtomic(cfgPath, root.ToJsonString(AtomicFileStore.PrettyJson));
            return OperationResult.Success("已写入推荐全局热键（F9 暂停 / F10 停止），重启 BetterGI 后生效。");
        }
        catch (Exception ex)
        {
            return OperationResult.Fail($"写入热键失败：{ex.Message}");
        }
    }

    public static string BuildPlainTextReport(SessionSnapshot state)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== BetterGI Companion 挂机战报 ({DateTime.Now:yyyy-MM-dd HH:mm}) ===");
        sb.AppendLine($"账号：{state.CurrentAccount.DisplayLabel} ({state.CurrentAccount.MaskedUid})");
        sb.AppendLine($"状态：{state.PhaseDisplayName} | 配置组：{state.GroupName} ({state.CompletedTasks}/{state.TotalTasks})");
        if (!string.IsNullOrWhiteSpace(state.ActiveCombatStrategyName))
            sb.AppendLine($"生效战斗方案：{state.ActiveCombatStrategyName} ({state.DetectedPartyMembers})");
        sb.AppendLine($"本次收获：{state.SessionTotalLootCount} 件（约 {state.ItemsPerHour:F0} 件/小时） | 本号今日：{state.AccountTodayTotalLootCount} 件");
        sb.AppendLine("主要收获（前 15 项）：");
        foreach (var item in state.AccountTodayLoot.Take(15))
        {
            sb.AppendLine($"  - {item.Name} ×{item.Count}");
        }
        return sb.ToString();
    }

    public static OperationResult<string> ExportSanitizedDiagnosticsBundle(
        string exportDir,
        SessionSnapshot state,
        IReadOnlyList<AuditEvent> auditEvents,
        IReadOnlyList<HealthCheckItem> healthChecks)
    {
        try
        {
            Directory.CreateDirectory(exportDir);
            string filePath = Path.Combine(exportDir, $"BetterGI_Companion_Diag_{DateTime.Now:yyyyMMdd_HHmmss}.md");
            string ver = Companion.Core.Diagnostics.AppMetadata.DisplayVersion;
            var sb = new StringBuilder();
            sb.AppendLine($"# BetterGI Companion {ver} 脱敏诊断报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
            sb.AppendLine();
            sb.AppendLine("## 1. 运行状态快照");
            sb.AppendLine($"- 状态机阶段：`{state.Phase}` ({state.PhaseDisplayName})");
            sb.AppendLine($"- BetterGI 运行：{state.IsBgiProcessRunning} | 原神运行：{state.IsGenshinProcessRunning} | 分身会话：{state.IsChildSession} (SID={state.ChildSessionId})");
            sb.AppendLine($"- 当前账号：{PrivacySanitizer.SanitizeForDiagnostics(state.CurrentAccount.DisplayLabel)} ({state.CurrentAccount.MaskedUid})");
            sb.AppendLine($"- 当前任务：{PrivacySanitizer.SanitizeForDiagnostics(state.GroupName)} ({state.CompletedTasks}/{state.TotalTasks}) | 战斗方案：{PrivacySanitizer.SanitizeForDiagnostics(state.ActiveCombatStrategyName)}");
            sb.AppendLine();
            sb.AppendLine("## 2. 系统健康体检（已自动脱敏）");
            foreach (var hc in healthChecks)
            {
                string detail = PrivacySanitizer.SanitizeForDiagnostics(hc.Detail);
                string rec = string.IsNullOrWhiteSpace(hc.Recommendation) ? "" : " → " + PrivacySanitizer.SanitizeForDiagnostics(hc.Recommendation);
                sb.AppendLine($"- [{(hc.IsHealthy ? "OK" : hc.Severity)}] **{hc.Title}**：{detail}{rec}");
            }
            sb.AppendLine();
            sb.AppendLine("## 3. 最近结构化审计事件（已自动脱敏）");
            foreach (var ev in auditEvents.Take(80))
            {
                string safeMsg = PrivacySanitizer.SanitizeForDiagnostics(ev.Message);
                sb.AppendLine($"- `{ev.TimeText}` [{ev.LevelTag}] [{ev.Category}] {(string.IsNullOrEmpty(ev.TraceId) ? "" : $"({ev.TraceId}) ")}{safeMsg}");
            }
            AtomicFileStore.WriteAllTextAtomic(filePath, sb.ToString());
            return OperationResult<string>.Success(filePath, $"已导出脱敏诊断报告：{filePath}");
        }
        catch (Exception ex)
        {
            return OperationResult<string>.Fail($"导出诊断报告失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 导出脱敏日志前自动替换用户目录、非用户盘符路径、UID 与密钥标识，保护开源用户隐私不外泄
    /// </summary>
    public static string SanitizeUserPath(string? text) =>
        PrivacySanitizer.SanitizeForDiagnostics(text);
}
