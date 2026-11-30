using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Companion.Application.Orchestration;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.StateMachine;

namespace Companion.Application.Monitoring;

/// <summary>
/// 后台实时状态监控、自愈与预警引擎（彻底替代原先堆积在 MainWindow.xaml.cs 中的数百行混合逻辑！）：
/// 1. 定时读取最新 SessionSnapshot 并向极简胶囊 + 主控台广播；
/// 2. 失焦连续 >= 2 次自动触发焦点自愈，彻底根治 100 秒焦点等待墙；
/// 3. 严格遵守显式状态机 IsActivelyWorking，待命态（StandbyReady / GateStandby / NoAccountStandby）绝不误报“疑似卡住”；
/// 4. 自动为真完成的特产/矿石记 48h/72h 冷却、自动归档有效账号免密凭证；
/// 5. 统一管理预约跑完停、定时暂停、达标跳段/停、定时进度播报与完后 30 秒电源动作倒计时。
/// </summary>
public sealed class SessionMonitorService : IDisposable
{
    private readonly ISessionSnapshotSource _source;
    private readonly IBgiAutomationDriver _driver;
    private readonly CommandOrchestrator _orchestrator;
    private readonly ITargetCatalogProvider _catalog;
    private readonly IAccountVaultStore _vault;
    private readonly ICooldownStore _cooldowns;
    private readonly ISettingsStore _settings;
    private readonly IAuditLogger _logger;
    private readonly ISchedulerEngineBridge? _bridge;

    private readonly Func<string> _bgiRootResolver;
    private readonly Func<IntPtr> _hudHwndProvider;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private SessionSnapshot _latest = new();
    private SessionRunPhase _previousPhase = SessionRunPhase.Offline;

    // 预警去重时间戳与状态
    private DateTime _lastAutoFocusHealUtc = DateTime.MinValue;
    private DateTime _lastStallAlertUtc = DateTime.MinValue;
    private DateTime _lastStuckAlertUtc = DateTime.MinValue;
    private DateTime _lastAutoReportUtc = DateTime.UtcNow;
    private DateTime _lastVaultAutoSaveUtc = DateTime.MinValue;
    private string _lastVaultSavedUid = string.Empty;
    private string _lastObservedAccountKey = string.Empty;
    private int _lastDeathAlertCount;
    private bool _targetReachedNotified;
    private DateTime? _powerCountdownDeadline;
    private bool _hasSeenBgiRunning;
    private DateTime? _bgiGoneSinceUtc;
    private bool _autoExitRaised;
    private bool _disposed;

    public SessionSnapshot LatestSnapshot => _latest;
    public DateTime? PowerCountdownDeadline => _powerCountdownDeadline;

    public event Action<SessionSnapshot>? SnapshotUpdated;
    public event Action<string>? AlertMessageGenerated;
    /// <summary>异常自救带图预警事件：(诊断文案, 是否附带当前游戏现场截图)</summary>
    public event Action<string, bool>? AlertMessageWithPhotoRequested;
    public event Action<PostCompletionPowerAction, int>? PowerCountdownTicked;
    public event Action? AutoExitRequested;

    public SessionMonitorService(
        ISessionSnapshotSource source,
        IBgiAutomationDriver driver,
        CommandOrchestrator orchestrator,
        ITargetCatalogProvider catalog,
        IAccountVaultStore vault,
        ICooldownStore cooldowns,
        ISettingsStore settings,
        IAuditLogger logger,
        Func<string> bgiRootResolver,
        Func<IntPtr>? hudHwndProvider = null,
        ISchedulerEngineBridge? bridge = null)
    {
        _source = source;
        _driver = driver;
        _orchestrator = orchestrator;
        _catalog = catalog;
        _vault = vault;
        _cooldowns = cooldowns;
        _settings = settings;
        _logger = logger;
        _bgiRootResolver = bgiRootResolver;
        _hudHwndProvider = hudHwndProvider ?? (() => IntPtr.Zero);
        _bridge = bridge;

        // 反向绑定 Orchestrator 运行时钩子
        _orchestrator.BindRuntimeHooks(
            () => _latest,
            _hudHwndProvider,
            (uid, dur) => _source.LockExpectedAccountSwitch(uid, dur),
            uid => _source.ForceReportAccountUid(uid, _settings.Current.AccountAliases),
            () => _source.ResetSessionBaseline(_bgiRootResolver()));
    }

    public void Start(int intervalMs = 750)
    {
        if (_disposed || _cts != null) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        PollOnce();
        _loopTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(intervalMs, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested) break;
                    PollOnce();
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    _logger.Warn("Monitor", $"轮询 tick 异常（已忽略继续）: {ex.Message}");
                }
            }
        }, token);
    }

    public void Stop()
    {
        var cts = _cts;
        _cts = null;
        try { cts?.Cancel(); } catch { }
        try { _loopTask?.Wait(TimeSpan.FromMilliseconds(800)); } catch { }
        try { cts?.Dispose(); } catch { }
        _loopTask = null;
    }

    public void CancelPendingPowerCountdown()
    {
        _powerCountdownDeadline = null;
        _orchestrator.PendingPowerAction = PostCompletionPowerAction.None;
    }

    /// <summary>
    /// 执行单次状态聚合与全部自动化巡检规则（公开供测试直接确定性调用！）
    /// </summary>
    public SessionSnapshot PollOnce()
    {
        string bgiRoot = _bgiRootResolver();
        bool isBgi = _driver.IsBgiProcessRunning();
        bool isGenshin = _driver.IsGenshinProcessRunning();
        bool hasChild = _driver.TryGetActiveChildSessionId(_latest.IsChildSession, out uint childSid);

        var snap = _source.ReadSnapshot(
            bgiRoot,
            isBgi,
            isGenshin,
            hasChild,
            hasChild ? childSid : null,
            _orchestrator.IsSwitchingAccount,
            _orchestrator.IsInNoAccountStandby,
            _settings.Current.AccountAliases);

        _latest = snap;

        // 1. 转发日志中产生的结构化通知（插队、弹栈、背包盘点、穿透报错否决假完成、切队失败自动附带现场截屏！）
        foreach (string alert in _source.ConsumePendingAlerts())
        {
            bool attachPhoto = alert.Contains("自动切队", StringComparison.Ordinal) && alert.Contains("未成功", StringComparison.Ordinal);
            EmitAlert(alert, attachPhoto);
        }
        string? swNotice = _source.ConsumeAccountSwitchNotice();
        if (!string.IsNullOrWhiteSpace(swNotice))
        {
            EmitAlert(swNotice);
        }

        // 2. 记录真完成配置组的 48h/72h 冷却（严格按日志行号归属账号写入，杜绝跨号串记，且优先识别全图鉴真实特产/矿石分类！）
        var completed = _source.ConsumeCompletedGroups();
        if (completed.Count > 0)
        {
            var targets = _catalog.GetUnifiedTargets(bgiRoot);
            foreach (var (grp, at, ownerKey) in completed)
            {
                string effectiveKey = !string.IsNullOrWhiteSpace(ownerKey) ? ownerKey! : snap.CurrentAccount.AccountKey;
                if (string.IsNullOrWhiteSpace(effectiveKey) ||
                    string.Equals(effectiveKey, "default", StringComparison.OrdinalIgnoreCase) ||
                    (_orchestrator.IsSwitchingAccount && string.IsNullOrWhiteSpace(ownerKey)))
                {
                    continue;
                }
                string cat = targets.FirstOrDefault(t => t.IsCatalogEntry && string.Equals(t.GroupName, grp, StringComparison.OrdinalIgnoreCase))?.Category
                    ?? targets.FirstOrDefault(t => string.Equals(t.GroupName, grp, StringComparison.OrdinalIgnoreCase))?.Category
                    ?? string.Empty;
                _cooldowns.RecordCompleted(effectiveKey, grp, cat, at);
                _logger.Info("Cooldown", $"已记录完成冷却：{grp} ({cat}) -> {effectiveKey}");
            }
        }

        // 2b. 自动为当前账号学习「有草神」标志（仅当本号未手动设定 HasNahida 且非换号锁定期，绝不传染给其他账号！）
        if (!string.IsNullOrWhiteSpace(snap.CurrentAccount.AccountKey) &&
            !string.Equals(snap.CurrentAccount.AccountKey, "default", StringComparison.OrdinalIgnoreCase) &&
            !_orchestrator.IsSwitchingAccount &&
            !_source.IsAccountSwitchLocked &&
            Companion.Core.Scheduling.NahidaBagSyncAdvisor.HasNahidaInParty(snap.DetectedPartyMembers))
        {
            var pref = _settings.Current.GetOrCreateAccountPreference(snap.CurrentAccount.AccountKey);
            if (!pref.HasNahida.HasValue)
            {
                pref.HasNahida = true;
                _settings.Save();
                _logger.Info("AccountPref", $"已从队伍识别自动标记账号 {snap.CurrentAccount.DisplayLabel} 拥有草神（纳西妲）");
            }
        }

        // 3. 手动/自然切号时同步对调分号 progress.json + 通知运行中引擎 RELOAD_PROGRESS（受 Bug-03 90s 保护锁严格守卫！）
        string curAccKey = snap.CurrentAccount.AccountKey;
        if (!string.IsNullOrWhiteSpace(curAccKey) &&
            !string.Equals(curAccKey, "default", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(_lastObservedAccountKey) &&
                !string.Equals(_lastObservedAccountKey, curAccKey, StringComparison.OrdinalIgnoreCase) &&
                !_orchestrator.IsSwitchingAccount &&
                !_orchestrator.IsInNoAccountStandby &&
                !_source.IsAccountSwitchLocked)
            {
                _vault.SwapProgressFiles(bgiRoot, _lastObservedAccountKey, curAccKey);
                if (snap.CanHotDispatchScheduler)
                {
                    _bridge?.EnqueueCommand(bgiRoot, new Dictionary<string, object> { ["type"] = "RELOAD_PROGRESS" });
                }
                _logger.Info("Account", $"检测到自然换号 {_lastObservedAccountKey} -> {curAccKey}，已自动对调独立断点 progress.json");
            }
            _lastObservedAccountKey = curAccKey;
        }

        // 3b. 自动归档当前活跃账号的免密凭证（受防串号 __LastUid__ + Bug-03 90s 保护锁双重守卫！）
        if (isGenshin &&
            !_orchestrator.IsSwitchingAccount &&
            !_orchestrator.IsInNoAccountStandby &&
            !_source.IsAccountSwitchLocked &&
            !string.IsNullOrWhiteSpace(snap.CurrentAccount.Uid))
        {
            bool uidChanged = !string.Equals(_lastVaultSavedUid, snap.CurrentAccount.Uid, StringComparison.Ordinal);
            if (uidChanged || (DateTime.UtcNow - _lastVaultAutoSaveUtc).TotalMinutes >= 10)
            {
                var saveRes = _vault.SaveCurrentRegistryProfile(snap.CurrentAccount.AccountKey, snap.CurrentAccount.Uid, snap.CurrentAccount.Alias);
                if (saveRes.Ok)
                {
                    _lastVaultSavedUid = snap.CurrentAccount.Uid;
                    _lastVaultAutoSaveUtc = DateTime.UtcNow;
                }
            }
        }

        // 4. 焦点自动自愈（检测到连续 >= 2 次焦点错位且处于真正作业态，自动把前台切回原神！）
        if (snap.IsActivelyWorking &&
            snap.ConsecutiveFocusMismatchCount >= 2 &&
            (DateTime.UtcNow - _lastAutoFocusHealUtc).TotalSeconds >= 6)
        {
            _lastAutoFocusHealUtc = DateTime.UtcNow;
            _logger.Warn("SelfHeal", $"检测到焦点被「{snap.FocusBlockingWindowName}」抢占（连续 {snap.ConsecutiveFocusMismatchCount} 次），自动拉回原神焦点！");
            _ = _driver.EnsureGenshinFocusedAsync(bgiRoot, snap.IsChildSession);
        }

        // 5. 严格受状态机约束的主动异常预警（仅当 IsActivelyWorking == true！高危异常自动附带游戏现场截图推送到 QQ！）
        if (snap.IsActivelyWorking && _settings.Current.QqProactiveAlertEnabled)
        {
            if (snap.StallSeconds >= 180 && (DateTime.UtcNow - _lastStallAlertUtc).TotalMinutes >= 10)
            {
                _lastStallAlertUtc = DateTime.UtcNow;
                EmitAlert($"⚠️ 疑似卡住提醒：【{snap.GroupName}】已超过 {(int)(snap.StallSeconds / 60)} 分钟无日志推进（当前：{snap.CurrentTaskName}）。\n快捷处置：回复「下一段」跳过 / 「停止」中止 / 「截屏」刷新画面。", attachScreenshot: true);
            }
            if (snap.RecentStuckRecoveries >= 4 && (DateTime.UtcNow - _lastStuckAlertUtc).TotalMinutes >= 8)
            {
                _lastStuckAlertUtc = DateTime.UtcNow;
                EmitAlert($"⚠️ 频繁卡地形预警：近 3 分钟内触发 {snap.RecentStuckRecoveries} 次脱离卡死（路线：{snap.CurrentTaskName}）。\n快捷处置：回复「下一段」跳过当前路线 / 「暂停」人工接管。", attachScreenshot: true);
            }
            if (snap.SessionDeathCount > _lastDeathAlertCount)
            {
                _lastDeathAlertCount = snap.SessionDeathCount;
                EmitAlert($"💀 角色阵亡提醒：本次挂机累计触发复苏界面 {snap.SessionDeathCount} 次（当前：{snap.CurrentTaskName}）。\n建议检查治疗/护盾队伍或回复「换队 队伍名」切换稳妥阵容。", attachScreenshot: true);
            }
        }
        else
        {
            if (!snap.IsActivelyWorking)
            {
                _lastDeathAlertCount = snap.SessionDeathCount;
            }
        }

        // 6. 预约「当前路线跑完自动暂停」
        if (_orchestrator.ArmPauseAfterCurrent &&
            snap.IsActivelyWorking &&
            string.Equals(snap.GroupName, _orchestrator.ArmedGroupName, StringComparison.OrdinalIgnoreCase) &&
            snap.ThisRunCompletedCount > _orchestrator.ArmedBaselineCompleted)
        {
            _orchestrator.ArmPauseAfterCurrent = false;
            _logger.Info("Monitor", "预约跑完当前路线条件已触发，自动发送暂停！");
            _ = _orchestrator.TogglePauseResumeAsync();
            EmitAlert($"⏸ 已按预约在【{snap.GroupName}】路线交界处自动暂停！");
        }

        // 7. 定时自动暂停
        if (_orchestrator.TimerPauseDeadline.HasValue && DateTime.Now >= _orchestrator.TimerPauseDeadline.Value)
        {
            _orchestrator.TimerPauseDeadline = null;
            if (snap.IsActivelyWorking)
            {
                _logger.Info("Monitor", "到达设定定时暂停时间，自动执行暂停！");
                _ = _orchestrator.TogglePauseResumeAsync();
                EmitAlert("⏱ 定时时间已到，已自动暂停挂机！");
            }
        }

        // 8. 追踪目标件数达标自动暂停
        string tracked = _settings.Current.TrackedLootName;
        int trackedTarget = _settings.Current.TrackedLootTargetCount;
        if (!string.IsNullOrWhiteSpace(tracked) && trackedTarget > 0)
        {
            int curCount = snap.SessionLoot
                .Where(l => l.Name.Contains(tracked, StringComparison.OrdinalIgnoreCase))
                .Sum(l => l.Count);
            if (curCount >= trackedTarget && !_targetReachedNotified)
            {
                _targetReachedNotified = true;
                EmitAlert($"🎯 追踪目标已达标：【{tracked}】本次已拾取 {curCount}/{trackedTarget} 件！");
                if (_settings.Current.PauseWhenTargetReached && snap.IsActivelyWorking)
                {
                    _ = _orchestrator.TogglePauseResumeAsync();
                }
            }
            else if (curCount < trackedTarget)
            {
                _targetReachedNotified = false;
            }
        }

        // 9. 全部任务自然完成：主动推送清爽完工战报 + 按需启动 30 秒电源倒计时
        bool transitionedToDone =
            (_previousPhase is SessionRunPhase.RunningNormalGroup or SessionRunPhase.RunningScheduler) &&
            (snap.Phase is SessionRunPhase.Idle or SessionRunPhase.StandbyReady);

        if (transitionedToDone)
        {
            if (_orchestrator.PendingPowerAction != PostCompletionPowerAction.None && !_powerCountdownDeadline.HasValue)
            {
                _powerCountdownDeadline = DateTime.Now.AddSeconds(30);
                string actName = _orchestrator.PendingPowerAction == PostCompletionPowerAction.Shutdown ? "关机" : "休眠";
                EmitAlert(BuildCompletionReport(snap, $"将在 30 秒后自动{actName}，发送「取消关机」可立即中止。"));
            }
            else if (_settings.Current.QqProactiveAlertEnabled && !snap.LastRunWasIncomplete)
            {
                EmitAlert(BuildCompletionReport(snap, "当前已进入待命状态，发送新材料名即可继续排班。"));
            }
        }

        if (_powerCountdownDeadline.HasValue)
        {
            int remSec = (int)Math.Ceiling((_powerCountdownDeadline.Value - DateTime.Now).TotalSeconds);
            if (remSec <= 0)
            {
                var action = _orchestrator.PendingPowerAction;
                _powerCountdownDeadline = null;
                _orchestrator.PendingPowerAction = PostCompletionPowerAction.None;
                if (action != PostCompletionPowerAction.None)
                {
                    _logger.Warn("Power", $"30 秒倒计时归零，执行完后电源动作：{action}");
                    _driver.ExecutePowerAction(action);
                }
            }
            else
            {
                PowerCountdownTicked?.Invoke(_orchestrator.PendingPowerAction, remSec);
            }
        }

        // 10. 定时自动进度播报
        int reportMin = _settings.Current.QqAutoReportIntervalMinutes;
        if (reportMin > 0 && snap.IsActivelyWorking && (DateTime.UtcNow - _lastAutoReportUtc).TotalMinutes >= reportMin)
        {
            _lastAutoReportUtc = DateTime.UtcNow;
            EmitAlert($"⏰ 定时进度播报｜{snap.CurrentAccount.DisplayLabel}\n📍 {snap.GroupName}（{snap.CompletedTasks}/{snap.TotalTasks}）\n🎁 本次收获 {snap.SessionTotalLootCount} 件（约 {snap.ItemsPerHour:F0}/h）");
        }

        _previousPhase = snap.Phase;
        SnapshotUpdated?.Invoke(snap);

        // 11. 随 BetterGI 自动退出联动（与旧版一致：曾检测到 BGI 运行且退出满 4 秒时自动优雅关闭插件，零后台残留！）
        if (isBgi)
        {
            _hasSeenBgiRunning = true;
            _bgiGoneSinceUtc = null;
        }
        else if (_hasSeenBgiRunning && _settings.Current.AutoExitWithBgi && !_orchestrator.IsSwitchingAccount && !_autoExitRaised)
        {
            _bgiGoneSinceUtc ??= DateTime.UtcNow;
            if ((DateTime.UtcNow - _bgiGoneSinceUtc.Value).TotalSeconds >= 4.0)
            {
                _autoExitRaised = true;
                _logger.Info("Monitor", "检测到 BetterGI 已关闭满 4 秒，触发随 BGI 自动退出。");
                AutoExitRequested?.Invoke();
            }
        }

        return snap;
    }

    private static string BuildCompletionReport(SessionSnapshot snap, string nextStepHint)
    {
        string acc = string.IsNullOrWhiteSpace(snap.CurrentAccount.DisplayLabel) ? "默认账号" : snap.CurrentAccount.DisplayLabel;
        string elapsed = string.Empty;
        if (snap.SessionStartTime.HasValue && snap.EffectiveElapsedSeconds >= 60)
        {
            var ts = TimeSpan.FromSeconds(snap.EffectiveElapsedSeconds);
            elapsed = ts.TotalHours >= 1 ? $"｜耗时 {(int)ts.TotalHours}小时{ts.Minutes}分" : $"｜耗时 {(int)ts.TotalMinutes}分钟";
        }
        string lootLine = snap.SessionTotalLootCount > 0
            ? $"本次收获：{snap.SessionTotalLootCount} 件" +
              (snap.SessionNahidaBonusCount > 0 ? $"（含草神补录 +{snap.SessionNahidaBonusCount}）" : "") +
              " · " + string.Join("、", snap.SessionLoot.Take(6).Select(x => $"{x.Name}×{x.Count}"))
            : "本次收获：暂无拾取记录";
        return $"任务已完成｜{acc}\n任务：{snap.GroupName}{elapsed}\n{lootLine}\n{nextStepHint}";
    }

    private void EmitAlert(string message, bool attachScreenshot = false)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _logger.Info("Alert", message);
        AlertMessageGenerated?.Invoke(message);
        AlertMessageWithPhotoRequested?.Invoke(message, attachScreenshot);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
