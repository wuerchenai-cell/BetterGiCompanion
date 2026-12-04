using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Companion.Application.Operations;
using Companion.Application.Orchestration;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Operations;
using Companion.Core.Scheduling;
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
    private readonly OperationCoordinatorService? _operations;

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
    private long _observedPowerVersion;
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
    /// <summary>跨端 09 精准归属事件：(诊断文案, 是否附带截图, 关联的 OperationId——避免两任务交错提醒归错卡片！)</summary>
    public event Action<string, bool, string?>? AlertMessageForOperationRequested;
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
        ISchedulerEngineBridge? bridge = null,
        OperationCoordinatorService? operations = null)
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
        _operations = operations ?? orchestrator.Operations;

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

        // 0. 跨端统一任务卡同步（引擎真实回执 + 玩家目标判定 + 跨端 11 受控原生串行接力）
        List<TrackedOperationRecord> updatedOps = new();
        if (_operations != null)
        {
            updatedOps = _operations.SyncFromSnapshot(snap);
            if (updatedOps.Count > 0)
            {
                var readyFollowUps = _orchestrator.ConsumeReadyOrAbortedFollowUps(updatedOps, out var abortedFollowUps);
                foreach (var (abItem, reason) in abortedFollowUps)
                {
                    EmitAlert($"⚠️ {reason}", operationId: abItem.ParentOperationId);
                }
                foreach (var ready in readyFollowUps)
                {
                    // 严格验证当前无其他运行中任务且账号未漂移，绝不盲目接力
                    bool accountOk = string.IsNullOrWhiteSpace(ready.AccountKey) ||
                                     string.Equals(ready.AccountKey, snap.CurrentAccount.AccountKey, StringComparison.OrdinalIgnoreCase);
                    if (accountOk && !snap.IsActivelyWorking)
                    {
                        var followItem = ready;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                OperationResult fRes = followItem.IsPuloniaPlan
                                    ? await _orchestrator.LaunchPuloniaPlanAsync(followItem.TargetName, OperationSessionContext.SchedulerTimer).ConfigureAwait(false)
                                    : await _orchestrator.DispatchFarmPlanAsync(new FarmPlan
                                    {
                                        OwnerAccountKey = followItem.AccountKey,
                                        Stages = new() { new() { TaskKind = FarmTaskKinds.NativeGroup, GroupName = followItem.TargetName, SourceKey = $"nativegroup:{followItem.TargetName}" } }
                                    }, session: OperationSessionContext.SchedulerTimer).ConfigureAwait(false);
                                EmitAlert(fRes.Ok
                                    ? $"🔗 前置任务已真实达成，已自动接力启动【{followItem.TargetName}】！"
                                    : $"⚠️ 前置任务已完成，但自动接力【{followItem.TargetName}】失败：{fRes.Message}");
                            }
                            catch (Exception ex)
                            {
                                _logger.Warn("FollowUp", $"受控原生接力异常：{ex.Message}");
                            }
                        });
                    }
                    else
                    {
                        EmitAlert($"⚠️ 前置任务已完成，但检测到当前账号变化或已有其他任务运行，为防冲突未自动接力【{ready.TargetName}】（待核实）。");
                    }
                }
            }
        }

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
                _logger.Info("Account", $"检测到自然换号 {PrivacySanitizer.MaskAccountKey(_lastObservedAccountKey)} -> {PrivacySanitizer.MaskAccountKey(curAccKey)}，已自动对调独立断点 progress.json");
            }
            _lastObservedAccountKey = curAccKey;
        }

        // 3b. 自动归档当前活跃账号的免密凭证（受防串号 __LastUid__ + 保护锁双重守卫，失败明确记告警）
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
                else if (uidChanged || (DateTime.UtcNow - _lastVaultAutoSaveUtc).TotalMinutes >= 10)
                {
                    _lastVaultAutoSaveUtc = DateTime.UtcNow;
                    _logger.Warn("AccountVault", $"自动归档账号免密凭证失败（{snap.CurrentAccount.MaskedUid}）：{saveRes.Message}");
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
                int count = snap.SessionDeathCount;
                _lastDeathAlertCount = count;
                // 实机 Bug #6 修复：退避聚合提醒（第 1、3、5 次及之后每 5 次发一次，彻底杜绝连续阵亡 42 条刷屏！）并展示真实阶段名与当前阵容
                bool shouldNotifyDeath = count is 1 or 3 or 5 || (count > 5 && count % 5 == 0);
                if (shouldNotifyDeath)
                {
                    string stageTitle = !string.IsNullOrWhiteSpace(snap.GroupName) && snap.GroupName != "未检测到活动配置组"
                        ? snap.GroupName
                        : snap.CurrentTaskName;
                    string partyHint = string.IsNullOrWhiteSpace(snap.DetectedPartyMembers)
                        ? string.Empty
                        : $"｜当前队伍：{snap.DetectedPartyMembers}";
                    EmitAlert($"💀 角色阵亡提醒：本次挂机累计触发复苏界面 {count} 次（阶段：{stageTitle}{partyHint}）。\n建议检查治疗/护盾队伍或回复「换队 队伍名」切换稳妥阵容。", attachScreenshot: count <= 3);
                }
            }
        }
        else
        {
            if (!snap.IsActivelyWorking)
            {
                _lastDeathAlertCount = snap.SessionDeathCount;
            }
        }

        // 6. 预约「当前路线跑完自动暂停」（跨端 02：幂等目标态暂停，绝不把已暂停任务误翻转回运行！）
        if (_orchestrator.ArmPauseAfterCurrent &&
            snap.IsActivelyWorking &&
            string.Equals(snap.GroupName, _orchestrator.ArmedGroupName, StringComparison.OrdinalIgnoreCase) &&
            snap.ThisRunCompletedCount > _orchestrator.ArmedBaselineCompleted)
        {
            _orchestrator.ArmPauseAfterCurrent = false;
            _logger.Info("Monitor", "预约跑完当前路线条件已触发，自动发送幂等暂停！");
            _ = _orchestrator.SetPauseStateAsync(true, "monitor_arm_pause");
            EmitAlert($"⏸ 已按预约在【{snap.GroupName}】路线交界处自动暂停！");
        }

        // 7. 定时自动暂停
        if (_orchestrator.TimerPauseDeadline.HasValue && DateTime.Now >= _orchestrator.TimerPauseDeadline.Value)
        {
            _orchestrator.TimerPauseDeadline = null;
            if (snap.IsActivelyWorking)
            {
                _logger.Info("Monitor", "到达设定定时暂停时间，自动执行幂等暂停！");
                _ = _orchestrator.SetPauseStateAsync(true, "monitor_timer_pause");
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
                    _ = _orchestrator.SetPauseStateAsync(true, "monitor_target_reached");
                }
            }
            else if (curCount < trackedTarget)
            {
                _targetReachedNotified = false;
            }
        }

        // 9. E05 加固：全部任务自然成功完成或巡航显式收尾时才启动 30 秒电源倒计时；
        //    人工停止/未完成路线绝不关机；取消预约或新任务启动立刻清零残余倒计时！
        long curPowerVer = _orchestrator.PowerReservationVersion;
        if (curPowerVer != _observedPowerVersion)
        {
            _observedPowerVersion = curPowerVer;
            if (_powerCountdownDeadline.HasValue)
            {
                _powerCountdownDeadline = null;
                PowerCountdownTicked?.Invoke(PostCompletionPowerAction.None, 0);
            }
        }

        if (_orchestrator.ConsumeImmediatePowerCountdown(out var immediatePowerAct) && !_powerCountdownDeadline.HasValue)
        {
            _powerCountdownDeadline = DateTime.Now.AddSeconds(30);
            string actName = immediatePowerAct == PostCompletionPowerAction.Shutdown ? "关机" : "休眠";
            EmitAlert(BuildCompletionReport(snap, $"巡航已全部完成，将在 30 秒后自动{actName}，发送「取消关机」可立即中止。"));
        }

        // 若倒计时期间新任务重新开跑，立刻作废旧倒计时与旧预约，防止正在刷图时误关机！
        if (_powerCountdownDeadline.HasValue && (snap.IsActivelyWorking || _orchestrator.PendingPowerAction == PostCompletionPowerAction.None))
        {
            _powerCountdownDeadline = null;
            if (snap.IsActivelyWorking)
            {
                _orchestrator.InvalidateActivePowerCountdown("检测到新任务开始运行");
                _observedPowerVersion = _orchestrator.PowerReservationVersion;
            }
            PowerCountdownTicked?.Invoke(PostCompletionPowerAction.None, 0);
        }

        bool transitionedToDone =
            (_previousPhase is SessionRunPhase.RunningNormalGroup or SessionRunPhase.RunningScheduler) &&
            (snap.Phase is SessionRunPhase.Idle or SessionRunPhase.StandbyReady);

        if (transitionedToDone)
        {
            bool recentlyStoppedManually = (DateTime.UtcNow - _orchestrator.LastManualStopUtc).TotalSeconds < 15;
            // 实机 Bug #4 修复：人工按「停止」或 BetterGI 收到 F10/CANCELLED 停止时，绝不推送“任务已完成｜当前已进入待命状态”！
            bool wasCancelled = recentlyStoppedManually || snap.LastRunWasCancelled;

            // P0-2 彻底修复：整单是否达标由任务卡聚合结果（全阶段木桶原则）与全部 RecentGoalResults 共同裁决，
            // 绝不再只看 RecentGoalResults.LastOrDefault()！无论 5/5→2/5 还是 2/5→5/5，只要任意一段未达标都严禁报完成、严禁倒计时关机/休眠！
            var linkedOp = _operations?.TryResolveOperationForRun(snap.EngineRunId, snap.CurrentAccount.AccountKey, snap.RecentGoalResults);
            bool anyGoalResultNotAchieved = snap.RecentGoalResults.Any(g =>
                !string.Equals(g.Status, "achieved", StringComparison.OrdinalIgnoreCase));
            bool opNotFullyAchieved = linkedOp != null && linkedOp.GoalOutcome != OperationGoalOutcome.Achieved;
            bool goalNotFullyAchieved = opNotFullyAchieved || anyGoalResultNotAchieved;
            string? notifyOpId = linkedOp?.OperationId;

            string boundRun = _orchestrator.PendingPowerBoundRunId;
            bool runMatches = string.IsNullOrWhiteSpace(boundRun) ||
                              string.IsNullOrWhiteSpace(snap.EngineRunId) ||
                              string.Equals(boundRun, snap.EngineRunId, StringComparison.Ordinal);

            bool allowAlertForLinkedOp = _settings.Current.QqProactiveAlertEnabled || (linkedOp?.NotifyOnCompleteRequested == true);
            if (_orchestrator.PendingPowerAction != PostCompletionPowerAction.None &&
                !_powerCountdownDeadline.HasValue &&
                !wasCancelled &&
                !snap.LastRunWasIncomplete &&
                !goalNotFullyAchieved &&
                runMatches)
            {
                _powerCountdownDeadline = DateTime.Now.AddSeconds(30);
                string actName = _orchestrator.PendingPowerAction == PostCompletionPowerAction.Shutdown ? "关机" : "休眠";
                EmitAlert(BuildCompletionReport(snap, linkedOp, $"将在 30 秒后自动{actName}，发送「取消关机」可立即中止。"), operationId: notifyOpId);
                if (linkedOp != null) _operations?.MarkCompletionNotified(linkedOp.OperationId, BuildOutcomeNotificationSignature(linkedOp));
            }
            else if (_orchestrator.PendingPowerAction != PostCompletionPowerAction.None && (wasCancelled || snap.LastRunWasIncomplete || goalNotFullyAchieved))
            {
                string skipReason = wasCancelled
                    ? "人工停止/已取消"
                    : (goalNotFullyAchieved ? $"整单目标未全部达成({linkedOp?.GoalOutcome.ToString() ?? "partial/failed"})" : "存在未完成/失败路线");
                _logger.Warn("Power", $"任务因【{skipReason}】结束，已安全跳过自动电源动作（{_orchestrator.PendingPowerAction}）并清除预约");
                _orchestrator.InvalidateActivePowerCountdown(skipReason);
                _observedPowerVersion = _orchestrator.PowerReservationVersion;
                if (!wasCancelled && allowAlertForLinkedOp)
                {
                    EmitAlert(BuildCompletionReport(snap, linkedOp, $"已安全跳过自动电源动作（{skipReason}），发送「查结果」可看明细。"), operationId: notifyOpId);
                    if (linkedOp != null) _operations?.MarkCompletionNotified(linkedOp.OperationId, BuildOutcomeNotificationSignature(linkedOp));
                }
            }
            else if (allowAlertForLinkedOp && !snap.LastRunWasIncomplete && !wasCancelled)
            {
                EmitAlert(BuildCompletionReport(snap, linkedOp, BuildPostCompletionHint(linkedOp)), operationId: notifyOpId);
                if (linkedOp != null) _operations?.MarkCompletionNotified(linkedOp.OperationId, BuildOutcomeNotificationSignature(linkedOp));
            }
        }

        // 9b. 证据 9 修复：按单号独立结算通知与晚到真实证据更正补发！
        // 即使后一单正在接跑（未触发 transitionedToDone），前一单结束也会独立发出自己的结算结果；
        // 关闭全局提醒时，玩家对某单单独约定「做完把结果发给我」(NotifyOnCompleteRequested) 仍会只发这一单；
        // 晚到真实证据改变原 Unverified 结论时，按新结果签名仅补发一次更正通知！
        if (_operations != null && updatedOps.Count > 0)
        {
            foreach (var staleOp in updatedOps)
            {
                // 必须回查持久化最新副本，防止同一 tick 内第 9 节刚标记 CompletionNotificationEmitted 后被陈旧克隆再次双发！
                var op = _operations.Ledger.FindByIdOrNumber(staleOp.OperationId) ?? staleOp;
                if (op.ActionKind is "CONSULT_DRAFT" or "REJECTED" or "SWITCH_PARTY") continue;
                if (!op.IsTerminal || op.ExecutionState == OperationExecutionState.Cancelled) continue;
                bool canNotify = _settings.Current.QqProactiveAlertEnabled || op.NotifyOnCompleteRequested;
                if (!canNotify) continue;

                string sig = BuildOutcomeNotificationSignature(op);
                bool alreadySame = op.CompletionNotificationEmitted &&
                                   string.Equals(op.LastNotifiedOutcomeSignature, sig, StringComparison.Ordinal);
                if (alreadySame) continue;

                bool isCorrection = op.CompletionNotificationEmitted && !string.IsNullOrEmpty(op.LastNotifiedOutcomeSignature);
                string hint = isCorrection
                    ? $"（已收到晚到的核验结果并更正原结论）{BuildPostCompletionHint(op)}"
                    : BuildPostCompletionHint(op);
                EmitAlert(BuildCompletionReport(snap, op, hint), operationId: op.OperationId);
                _operations.MarkCompletionNotified(op.OperationId, sig);
            }
        }

        if (_powerCountdownDeadline.HasValue)
        {
            int remSec = (int)Math.Ceiling((_powerCountdownDeadline.Value - DateTime.Now).TotalSeconds);
            if (remSec <= 0)
            {
                var action = _orchestrator.PendingPowerAction;
                _powerCountdownDeadline = null;
                _orchestrator.SetPendingPowerAction(PostCompletionPowerAction.None);
                _observedPowerVersion = _orchestrator.PowerReservationVersion;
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

        // 10. 证据 6 修复：定时自动进度播报优先遵循当前活跃单的本单专属播报间隔（不污染全局设置），否则回退全局间隔！
        var activeScopedOp = snap.IsActivelyWorking
            ? _operations?.TryResolveOperationForRun(snap.EngineRunId, snap.CurrentAccount.AccountKey, snap.RecentGoalResults)
            : null;
        if (activeScopedOp != null && activeScopedOp.ScopedAutoReportMinutes > 0 && !activeScopedOp.IsTerminal)
        {
            var lastRep = activeScopedOp.LastScopedReportUtc ?? activeScopedOp.CreatedAtUtc;
            if ((DateTime.UtcNow - lastRep).TotalMinutes >= activeScopedOp.ScopedAutoReportMinutes)
            {
                _operations?.TouchScopedAutoReportTime(activeScopedOp.OperationId, DateTime.UtcNow);
                string stageProg = activeScopedOp.Stages.Count > 0
                    ? "\n" + string.Join("\n", activeScopedOp.Stages.OrderBy(s => s.StageIndex).Select(s => "  " + s.FormatStageLine()))
                    : string.Empty;
                EmitAlert($"⏰ 本单定时播报 [{activeScopedOp.ShortTag}]｜{snap.CurrentAccount.DisplayLabel}\n📍 正在执行：{snap.GroupName}{stageProg}", operationId: activeScopedOp.OperationId);
            }
        }
        else
        {
            int reportMin = _settings.Current.QqAutoReportIntervalMinutes;
            if (reportMin > 0 && snap.IsActivelyWorking && (DateTime.UtcNow - _lastAutoReportUtc).TotalMinutes >= reportMin)
            {
                _lastAutoReportUtc = DateTime.UtcNow;
                EmitAlert($"⏰ 定时进度播报｜{snap.CurrentAccount.DisplayLabel}\n📍 {snap.GroupName}（{snap.CompletedTasks}/{snap.TotalTasks}）\n🎁 本次收获 {snap.SessionTotalLootCount} 件（约 {snap.ItemsPerHour:F0}/h）");
            }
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

    private static string BuildCompletionReport(SessionSnapshot snap, string nextStepHint) =>
        BuildCompletionReport(snap, null, nextStepHint);

    private static string BuildCompletionReport(SessionSnapshot snap, TrackedOperationRecord? linkedOp, string nextStepHint)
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

        // P0-2 统一使用整单聚合结果生成标题与逐段明细（与手机「查结果」、浮窗、自动休眠 100% 一致！）
        string header = "任务已完成";
        string goalLine = string.Empty;
        string opTag = linkedOp != null ? $" [{linkedOp.ShortTag}]" : string.Empty;

        if (linkedOp != null)
        {
            header = linkedOp.GoalOutcome switch
            {
                OperationGoalOutcome.Achieved => "任务已完成",
                OperationGoalOutcome.Partial => "路线已跑完（目标部分完成）",
                OperationGoalOutcome.Unverified => "路线已结束（数量待核实）",
                OperationGoalOutcome.Failed => "任务未完成（已保护拦截/失败）",
                OperationGoalOutcome.Cancelled => "任务已中止",
                _ => "任务已结束"
            };
            if (linkedOp.Stages.Count >= 2)
            {
                goalLine = "\n分段核验：\n" + string.Join("\n", linkedOp.Stages.OrderBy(x => x.StageIndex).Select(x => "  " + x.FormatStageLine()));
            }
            else if (!string.IsNullOrWhiteSpace(linkedOp.FormatGoalProgressText()))
            {
                goalLine = $"\n目标核验：{linkedOp.FormatGoalProgressText()}";
            }
        }
        else if (snap.RecentGoalResults.Count > 0)
        {
            var nonAchieved = snap.RecentGoalResults.Where(g => !string.Equals(g.Status, "achieved", StringComparison.OrdinalIgnoreCase)).ToList();
            if (nonAchieved.Any(g => string.Equals(g.Status, "failed", StringComparison.OrdinalIgnoreCase)))
                header = "任务未完成（已保护拦截/失败）";
            else if (nonAchieved.Any(g => string.Equals(g.Status, "partial", StringComparison.OrdinalIgnoreCase)))
                header = "路线已跑完（目标部分完成）";
            else if (nonAchieved.Any(g => string.Equals(g.Status, "unverified", StringComparison.OrdinalIgnoreCase)))
                header = "路线已结束（数量待核实）";

            var lines = snap.RecentGoalResults.Select(g =>
            {
                string st = (g.Status ?? string.Empty).Trim().ToLowerInvariant();
                if (st == "partial")
                {
                    int got = g.GainedCount ?? 0;
                    int rem = Math.Max(0, g.GoalCount - got);
                    return $"  • {g.GroupName}：实际取得 {got}/{g.GoalCount}，还差 {rem} 个";
                }
                if (st == "unverified") return $"  • {g.GroupName}：背包读取缺失，数量待核实";
                if (st == "failed") return $"  • {g.GroupName}：失败（{g.Reason}）";
                return $"  • {g.GroupName}：已达标（{g.GainedCount ?? g.GoalCount}/{g.GoalCount}）";
            });
            goalLine = "\n目标核验：\n" + string.Join("\n", lines);
        }

        string taskLabel = linkedOp != null && !string.IsNullOrWhiteSpace(linkedOp.Summary) ? linkedOp.Summary : snap.GroupName;
        // 证据 9 修复：当任务卡已有本单核验数据时，以本单核验结果为主摘要，绝不再拼矛盾的“本次收获：暂无拾取记录”！
        bool hasVerifiedGoalDetail = !string.IsNullOrWhiteSpace(goalLine);
        string effectiveLootSection = snap.SessionTotalLootCount > 0
            ? $"\n{lootLine}"
            : (hasVerifiedGoalDetail ? "\n（以上以本单背包核验结果为准，此次无独立拾取日志）" : $"\n{lootLine}");
        return $"{header}{opTag}｜{acc}\n任务：{taskLabel}{elapsed}{goalLine}{effectiveLootSection}\n{nextStepHint}";
    }

    private static string BuildOutcomeNotificationSignature(TrackedOperationRecord op)
    {
        string stagesSig = string.Join(";", op.Stages.OrderBy(s => s.StageIndex).Select(s => $"{s.StageIndex}:{s.GoalOutcome}:{s.VerifiedDelta}:{s.FinalCount}/{s.GoalTargetCount}"));
        return $"{op.ExecutionState}|{op.GoalOutcome}|{op.VerifiedDelta}|{op.FinalCount}|{stagesSig}";
    }

    private static string BuildPostCompletionHint(TrackedOperationRecord? op)
    {
        if (op != null)
        {
            var shortfalls = op.GetShortfallStages();
            if (shortfalls.Count > 0)
            {
                int totalRem = shortfalls.Sum(x => x.RemainingCount);
                return $"可回复「补剩下 {totalRem} 个」只补采差额，或发「查 {op.ShortTag}」查看明细。";
            }
            return $"发送「查 {op.ShortTag}」可回看完整核验明细，或直接发新材料名继续排班。";
        }
        return "当前已进入待命状态，发送新材料名或「刚才那条」可继续排班/查明细。";
    }

    private void EmitAlert(string message, bool attachScreenshot = false, string? operationId = null)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _logger.Info("Alert", message);
        AlertMessageGenerated?.Invoke(message);
        AlertMessageWithPhotoRequested?.Invoke(message, attachScreenshot);
        AlertMessageForOperationRequested?.Invoke(message, attachScreenshot, operationId);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
