using System;
using System.Collections.Generic;
using System.Linq;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.StateMachine;

namespace Companion.Application.Diagnostics;

/// <summary>
/// 9 项企业级一键系统健康体检服务（检测目录、热键、联动启动、自带引擎与官方路线库、免密保险箱、战斗判定、重复作者路线与桌面分身）
/// </summary>
public sealed class HealthDiagnosticsService
{
    private readonly ISchedulerEngineBridge _bridge;
    private readonly ITargetCatalogProvider _catalog;
    private readonly IAccountVaultStore _vault;
    private readonly IScriptRepoSyncService? _scriptSync;

    public HealthDiagnosticsService(
        ISchedulerEngineBridge bridge,
        ITargetCatalogProvider catalog,
        IAccountVaultStore vault,
        IScriptRepoSyncService? scriptSync = null)
    {
        _bridge = bridge;
        _catalog = catalog;
        _vault = vault;
        _scriptSync = scriptSync;
    }

    public IReadOnlyList<HealthCheckItem> RunFullCheck(SessionSnapshot state)
    {
        var list = new List<HealthCheckItem>();
        string bgiRoot = state.BgiRootPath;

        // 1. BetterGI 进程与目录
        bool dirOk = !string.IsNullOrWhiteSpace(bgiRoot) && System.IO.File.Exists(System.IO.Path.Combine(bgiRoot, "BetterGI.exe"));
        list.Add(new HealthCheckItem(
            "bgi_install", "BetterGI 安装与运行状态", dirOk, dirOk ? "OK" : "ERROR",
            dirOk ? $"目录有效 ({bgiRoot}) · 当前状态：{state.PhaseDisplayName}" : $"未检测到 BetterGI.exe ({bgiRoot})",
            dirOk ? "" : "请在「系统设置」重新定位 BetterGI 根目录"));

        // 2. 热键绑定
        bool hkOk = state.HasSuspendHotkey && state.HasCancelHotkey;
        list.Add(new HealthCheckItem(
            "hotkeys", "全局暂停/停止热键 (F9/F10)", hkOk, hkOk ? "OK" : "WARN",
            hkOk ? $"已绑定：暂停={state.SuspendHotkey} ({state.SuspendHotkeyType})，停止={state.CancelHotkey}" : "尚未绑定暂停或停止热键",
            hkOk ? "" : "点击「一键绑定推荐热键」自动写入 F9/F10",
            CanAutoFix: !hkOk));

        // 3. 联动启动与自动进入游戏（全自动换号必需）
        var (linked, autoEnter) = _bridge.ReadLinkedStartStatus(bgiRoot);
        bool linkOk = linked && autoEnter;
        list.Add(new HealthCheckItem(
            "linked_start", "联动启动原神与自动进入大世界", linkOk, linkOk ? "OK" : "WARN",
            $"联动启动={(linked ? "已开" : "未开")} · 自动进游戏={(autoEnter ? "已开" : "未开")}",
            linkOk ? "" : "建议在 BetterGI 启动设置中同时开启这两项，确保远程换号全自动进大世界"));

        // 4. 调度引擎与自带脚本检查
        var rt = _bridge.ReadRuntimeState(bgiRoot);
        string jsPath = System.IO.Path.Combine(bgiRoot, "User", "JsScript", "HudTimeScheduler", "main.js");
        bool jsExists = System.IO.File.Exists(jsPath);
        var libStatus = _scriptSync?.InspectLibraryStatus(bgiRoot);
        bool bundledCombatOk = libStatus?.HasBundledCombatScripts ?? System.IO.Directory.Exists(System.IO.Path.Combine(bgiRoot, "User", "AutoFight"));
        list.Add(new HealthCheckItem(
            "scheduler_js", "自带调度引擎与通用战斗脚本", jsExists && bundledCombatOk, (jsExists && bundledCombatOk) ? "OK" : "WARN",
            jsExists
                ? $"独立调度引擎 v{rt?.EngineVersion ?? 8} 已就绪 · 软件自带通用战斗脚本{(bundledCombatOk ? "已安装" : "待释放")}"
                : "尚未部署软件自带调度引擎与通用战斗脚本",
            (jsExists && bundledCombatOk) ? "" : "点击「一键检查并自动修复」自动释放内置引擎与 3 套通用战斗脚本",
            CanAutoFix: !(jsExists && bundledCombatOk)));

        // 4.5 官方地图采集路线库完整性（解决新用户不知道脚本去哪下载的痛点）
        int pathingCnt = libStatus?.AutoPathingCount ?? 0;
        int combatCnt = libStatus?.AutoFightCount ?? 0;
        int jsCnt = libStatus?.JsScriptCount ?? 0;
        bool repoOk = pathingCnt >= 20;
        list.Add(new HealthCheckItem(
            "script_repo", "地图采集路线与脚本库", repoOk, repoOk ? "OK" : "WARN",
            repoOk
                ? $"已就绪：{pathingCnt} 条地图路线 · {combatCnt} 套战斗脚本 · {jsCnt} 个 JS 脚本"
                : $"当前仅检测到 {pathingCnt} 条地图路线（新装 BetterGI 默认为空，无需手动到处找脚本！）",
            repoOk ? "" : "点上方「一键下载/更新官方脚本库」即可自动装齐全部地图路线与脚本",
            CanAutoFix: !repoOk));

        // 5. 多账号免密保险箱
        var profiles = _vault.GetProfiles();
        bool vaultOk = profiles.Count > 0 && profiles.All(p => p.HasValidCredential);
        list.Add(new HealthCheckItem(
            "account_vault", "多账号免密保险箱", vaultOk, vaultOk ? "OK" : "INFO",
            profiles.Count == 0
                ? "暂未归档账号凭证（登录一次原神进大世界将自动保存）"
                : $"已安全存档 {profiles.Count} 个免密账号：" + string.Join("、", profiles.Select(p => $"{(string.IsNullOrWhiteSpace(p.Alias) ? p.MaskedUid : p.Alias)}")),
            ""));

        // 6. 战斗结束判定健康度
        int totalDetect = state.TodayFightDetectSuccessCount + state.TodayFightDetectFailCount;
        bool fightOk = state.TodayFightTimeoutCount == 0 && (totalDetect < 10 || state.TodayFightDetectFailCount * 1.0 / Math.Max(1, totalDetect) < 0.5);
        list.Add(new HealthCheckItem(
            "fight_detect", "战斗结束判定健康度", fightOk, fightOk ? "OK" : "WARN",
            $"今日成功 {state.TodayFightDetectSuccessCount} 次 · 未识别 {state.TodayFightDetectFailCount} 次 · 超时 {state.TodayFightTimeoutCount} 次",
            fightOk ? "" : "建议关闭 BetterGI 后点击「一键优化战斗判定参数 (0.7s / 0.85s / 75s)」",
            CanAutoFix: !fightOk));

        // 7. 配置组重复多作者路线检查
        var strategies = _catalog.InspectScriptGroupStrategies(bgiRoot);
        var dupGroups = strategies.Where(s => s.HasDuplicateAuthorRoutes).ToList();
        list.Add(new HealthCheckItem(
            "dup_authors", "配置组重复多作者路线检测", dupGroups.Count == 0, dupGroups.Count == 0 ? "OK" : "WARN",
            dupGroups.Count == 0
                ? $"已扫描 {strategies.Count} 个配置组，未发现重复多作者空跑"
                : $"发现 {dupGroups.Count} 个配置组混入重复作者路线：" + string.Join("；", dupGroups.Take(3).Select(d => $"{d.GroupName}({d.DuplicateAuthorSummary})")),
            dupGroups.Count == 0 ? "" : "建议直接用全图鉴免建组直刷，自动智能去重！"));

        // 8. 桌面分身与焦点健康
        bool focusOk = state.ConsecutiveFocusMismatchCount < 2;
        list.Add(new HealthCheckItem(
            "focus_health", "游戏前台焦点与桌面分身状态", focusOk, focusOk ? "OK" : "WARN",
            focusOk
                ? (state.IsChildSession ? $"桌面分身运行正常 (Session {state.ChildSessionId}) · 焦点无异常" : "主桌面模式 · 焦点状态正常")
                : $"当前焦点被【{state.FocusBlockingWindowName}】连续占用 {state.ConsecutiveFocusMismatchCount} 秒",
            focusOk ? "" : "2 秒自动焦点自愈已启用，若持续异常请检查是否有系统弹窗遮挡"));

        return list;
    }
}
