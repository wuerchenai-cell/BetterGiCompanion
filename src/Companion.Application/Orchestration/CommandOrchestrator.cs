using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Companion.Application.Operations;
using Companion.Core.Accounts;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Knowledge;
using Companion.Core.Operations;
using Companion.Core.Scheduling;
using Companion.Core.StateMachine;

namespace Companion.Application.Orchestration;

/// <summary>
/// 企业级统一指令编排器（Command Orchestrator & Saga Engine）：
/// 所有来自极简浮窗、Studio 主控台、QQ 机器人或定时器的写操作全部经过此处！
/// 特性：
/// 1. 每次操作分配唯一 TraceId 并全程记录结构化审计日志；
/// 2. 内置异步事务互斥锁防并发踩踏；
/// 3. 完整闭环：破 F9+F10 死锁停止 → 换队自动接力普通配置组 → 跨分身/主桌面 UIA 启动 → 心跳确认 → 自动聚焦原神；
/// 4. 全自动免密换号带 90 秒保护锁 + 原子凭证切换 + 分号独立进度与排班计划，零顶号风险！
/// </summary>
public sealed partial class CommandOrchestrator
{
    private readonly IBgiAutomationDriver _driver;
    private readonly ISchedulerEngineBridge _bridge;
    private readonly ITargetCatalogProvider _catalog;
    private readonly IAccountVaultStore _vault;
    private readonly ICooldownStore _cooldowns;
    private readonly ISettingsStore _settings;
    private readonly IAuditLogger _logger;
    private readonly OperationCoordinatorService? _operations;
    private readonly IBetterGiExternalProbe? _externalProbe;

    private readonly SemaphoreSlim _txLock = new(1, 1);
    private readonly SemaphoreSlim _pauseLock = new(1, 1);
    private readonly object _autopilotLock = new();
    private readonly object _powerLock = new();
    private bool? _lastPauseTargetSent;
    private DateTime _lastPauseSentUtc = DateTime.MinValue;

    public OperationCoordinatorService? Operations => _operations;
    public IBetterGiExternalProbe? ExternalProbe => _externalProbe;

    // 跨端 11：受控串行接力待办（仅当父任务卡真实 Achieved 且无外部冲突时触发，失败/取消/重启不盲目接力）
    public sealed record PendingNativeFollowUp(string ParentOperationId, string TargetName, bool IsPuloniaPlan, string AccountKey, DateTime CreatedAtUtc);
    private readonly object _followUpLock = new();
    private readonly List<PendingNativeFollowUp> _pendingNativeFollowUps = new();

    /// <summary>当前已登记等待父目标验收的受控原生接力任务数量</summary>
    public int PendingNativeFollowUpCount
    {
        get { lock (_followUpLock) return _pendingNativeFollowUps.Count; }
    }

    // 事务态标志（喂给 SessionStateReducer）
    public bool IsSwitchingAccount { get; private set; }
    public bool IsInNoAccountStandby { get; private set; }
    public bool IsAutopilotRunning => _autopilotCts != null && !_autopilotCts.IsCancellationRequested;
    public string AutopilotStatusText { get; private set; } = string.Empty;
    private CancellationTokenSource? _autopilotCts;
    private string _autopilotOwnerAccountKey = string.Empty;
    private volatile bool _autopilotPreemptedByUser;
    private volatile bool _isInsideAutopilotCall;
    public string AccountKeyBeforeAway { get; private set; } = string.Empty;

    // E05 加固：电源预约绑定运行 ID、人工停止时间戳与版本号，确保取消/重开新任务立即清零旧倒计时，巡航收尾显式触发倒计时
    private PostCompletionPowerAction _pendingPowerAction = PostCompletionPowerAction.None;
    public PostCompletionPowerAction PendingPowerAction
    {
        get { lock (_powerLock) return _pendingPowerAction; }
        set { SetPendingPowerAction(value); }
    }
    public string PendingPowerBoundRunId { get; private set; } = string.Empty;
    public long PowerReservationVersion { get; private set; }
    public DateTime LastManualStopUtc { get; private set; } = DateTime.MinValue;
    private PostCompletionPowerAction _immediatePowerTrigger = PostCompletionPowerAction.None;

    public DateTime? TimerPauseDeadline { get; set; }
    public bool ArmPauseAfterCurrent { get; set; }
    public string ArmedGroupName { get; set; } = string.Empty;
    public int ArmedBaselineCompleted { get; set; }

    public void SetPendingPowerAction(PostCompletionPowerAction action, string? boundRunId = null, bool triggerImmediately = false)
    {
        lock (_powerLock)
        {
            _pendingPowerAction = action;
            PendingPowerBoundRunId = action == PostCompletionPowerAction.None ? string.Empty : (boundRunId ?? string.Empty);
            _immediatePowerTrigger = (action != PostCompletionPowerAction.None && triggerImmediately) ? action : PostCompletionPowerAction.None;
            PowerReservationVersion++;
        }
    }

    public void InvalidateActivePowerCountdown(string reason)
    {
        lock (_powerLock)
        {
            if (_pendingPowerAction != PostCompletionPowerAction.None || _immediatePowerTrigger != PostCompletionPowerAction.None)
            {
                _logger.Info("Power", $"因【{reason}】自动作废已有电源预约 ({_pendingPowerAction})");
                _pendingPowerAction = PostCompletionPowerAction.None;
                PendingPowerBoundRunId = string.Empty;
                _immediatePowerTrigger = PostCompletionPowerAction.None;
                PowerReservationVersion++;
            }
        }
    }

    public bool ConsumeImmediatePowerCountdown(out PostCompletionPowerAction action)
    {
        lock (_powerLock)
        {
            if (_immediatePowerTrigger != PostCompletionPowerAction.None)
            {
                action = _immediatePowerTrigger;
                _immediatePowerTrigger = PostCompletionPowerAction.None;
                return true;
            }
            action = PostCompletionPowerAction.None;
            return false;
        }
    }

    private Func<SessionSnapshot> _snapshotProvider = () => new SessionSnapshot();
    private Action<string, TimeSpan>? _lockAccountSwitchCallback;
    private Action<string>? _forceReportUidCallback;
    private Action? _resetSessionBaselineCallback;
    private Func<IntPtr> _hudHwndProvider = () => IntPtr.Zero;

    public event Action<string>? ProactiveNotificationRequested;

    public CommandOrchestrator(
        IBgiAutomationDriver driver,
        ISchedulerEngineBridge bridge,
        ITargetCatalogProvider catalog,
        IAccountVaultStore vault,
        ICooldownStore cooldowns,
        ISettingsStore settings,
        IAuditLogger logger,
        OperationCoordinatorService? operations = null,
        IBetterGiExternalProbe? externalProbe = null)
    {
        _driver = driver;
        _bridge = bridge;
        _catalog = catalog;
        _vault = vault;
        _cooldowns = cooldowns;
        _settings = settings;
        _logger = logger;
        _operations = operations;
        _externalProbe = externalProbe;
    }

    public void BindRuntimeHooks(
        Func<SessionSnapshot> snapshotProvider,
        Func<IntPtr> hudHwndProvider,
        Action<string, TimeSpan> lockAccountSwitchCallback,
        Action<string> forceReportUidCallback,
        Action resetSessionBaselineCallback)
    {
        _snapshotProvider = snapshotProvider;
        _hudHwndProvider = hudHwndProvider;
        _lockAccountSwitchCallback = lockAccountSwitchCallback;
        _forceReportUidCallback = forceReportUidCallback;
        _resetSessionBaselineCallback = resetSessionBaselineCallback;
    }

    public SessionSnapshot CurrentSnapshot => _snapshotProvider();

    public static string NewTraceId() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>
    /// 统一工厂：将任意 TargetOption（普通配置组 / 含 JS 原生配置组 / 独立 JS 脚本 / 秘境 / 地脉 / 首领 / 历练点 / 图鉴素材）
    /// 无损转换为强类型 FarmStage，主控台与 QQ 机器人共用同一份映射契约。
    /// </summary>
    public static FarmStage CreateStageFromTargetOption(
        TargetOption target,
        int durationMinutes = 0,
        int countOrRounds = 0,
        string? partyName = null,
        string? leyLineCountry = null,
        int sundaySelectedValue = 0,
        OperationGoalMode goalMode = OperationGoalMode.RoutesOnly)
    {
        string cleanParty = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(partyName);
        if (target.IsNativeScriptGroup)
        {
            return new FarmStage
            {
                TaskKind = FarmTaskKinds.NativeGroup,
                GroupName = target.GroupName,
                SourceKey = target.SourceKey,
                RouteCount = Math.Max(1, target.EnabledPathingCount),
                PartyName = cleanParty
            };
        }
        if (target.IsJsScript)
        {
            string folder = target.SourceKey["js:".Length..];
            return new FarmStage
            {
                TaskKind = FarmTaskKinds.JsScript,
                GroupName = target.GroupName,
                SourceKey = target.SourceKey,
                JsFolderName = folder,
                RouteCount = 1,
                PartyName = cleanParty
            };
        }
        if (target.IsDomainTarget)
        {
            string domain = target.SourceKey["domain:".Length..];
            return new FarmStage
            {
                TaskKind = FarmTaskKinds.AutoDomain,
                GroupName = target.GroupName,
                SourceKey = target.SourceKey,
                DomainName = domain,
                RoundCount = Math.Max(0, countOrRounds),
                SundaySelectedValue = Math.Max(0, sundaySelectedValue),
                AllowFragileResin = false,
                PartyName = cleanParty,
                RouteCount = Math.Max(1, countOrRounds == 0 ? 1 : countOrRounds)
            };
        }
        if (target.IsLeyLineTarget)
        {
            string leyType = target.SourceKey["leyline:".Length..];
            return new FarmStage
            {
                TaskKind = FarmTaskKinds.AutoLeyLine,
                GroupName = target.GroupName,
                SourceKey = target.SourceKey,
                LeyLineType = string.IsNullOrWhiteSpace(leyType) ? "藏金之花" : leyType,
                LeyLineCountry = string.IsNullOrWhiteSpace(leyLineCountry) ? "蒙德" : leyLineCountry.Trim(),
                RoundCount = Math.Max(0, countOrRounds),
                AllowFragileResin = false,
                PartyName = cleanParty,
                RouteCount = Math.Max(1, countOrRounds == 0 ? 1 : countOrRounds)
            };
        }
        if (target.IsBossTarget)
        {
            string boss = target.SourceKey["boss:".Length..];
            int rounds = Math.Max(1, countOrRounds);
            return new FarmStage
            {
                TaskKind = FarmTaskKinds.AutoBoss,
                GroupName = target.GroupName,
                SourceKey = target.SourceKey,
                BossName = boss,
                RoundCount = rounds,
                AllowFragileResin = false,
                PartyName = cleanParty,
                RouteCount = rounds
            };
        }
        if (target.IsStygianTarget)
        {
            return new FarmStage
            {
                TaskKind = FarmTaskKinds.AutoStygian,
                GroupName = "幽境危战",
                SourceKey = target.SourceKey,
                PartyName = cleanParty,
                RouteCount = 1
            };
        }
        if (target.IsClaimDailyTarget)
        {
            return new FarmStage
            {
                TaskKind = FarmTaskKinds.ClaimDaily,
                GroupName = "领取历练点奖励",
                SourceKey = target.SourceKey,
                RouteCount = 1
            };
        }

        return new FarmStage
        {
            TaskKind = FarmTaskKinds.Pathing,
            GroupName = target.GroupName,
            SourceKey = target.SourceKey,
            DurationMinutes = Math.Max(0, durationMinutes),
            TargetItemName = countOrRounds > 0 ? target.GroupName : string.Empty,
            TargetItemCount = Math.Max(0, countOrRounds),
            GoalMode = countOrRounds > 0
                ? (goalMode == OperationGoalMode.TargetStock ? "stock" : "delta")
                : "routes",
            PartyName = cleanParty,
            RouteCount = target.EnabledPathingCount
        };
    }

    /// <summary>
    /// 武器全维养成智能混排构建器：
    /// 自动联动原神凌晨 4 点换日星期日历，今日武器突破秘境开放时首段编入 AutoDomain 清体力（严守脆弱树脂红线 + 周日序号），
    /// 随后自动衔接本机真实存在的精英怪与普通小怪地图追踪阶段（自动去重并由 6 场景自动切队分别切至秘境队与战斗队）。
    /// </summary>
    public static List<FarmStage> BuildWeaponStages(
        string bgiRoot,
        ITargetCatalogProvider catalog,
        WeaponMaterialProfile weapon,
        out bool domainOpenToday,
        out string domainName,
        out string domainScheduleNote,
        DateTime? nowOverride = null,
        string? partyOverride = null,
        string? serverRegion = "CN",
        bool isAllDomainsOpenEvent = false)
    {
        var stages = new List<FarmStage>();
        var (kDomain, sunIdx, openToday, schedNote) = GenshinKnowledgeGraph.ResolveDomain(weapon.DomainBook, nowOverride, serverRegion, isAllDomainsOpenEvent);
        domainOpenToday = openToday;
        domainName = kDomain?.DomainName ?? weapon.DomainBook;
        domainScheduleNote = schedNote;

        string cleanParty = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(partyOverride);
        if (kDomain != null && openToday)
        {
            stages.Add(new FarmStage
            {
                TaskKind = FarmTaskKinds.AutoDomain,
                GroupName = $"{kDomain.DomainName}·{weapon.DomainBook}",
                SourceKey = $"domain:{kDomain.DomainName}",
                DomainName = kDomain.DomainName,
                RoundCount = 0, // 自动刷至原粹/浓缩树脂耗尽
                SundaySelectedValue = sunIdx,
                AllowFragileResin = false, // 树脂安全红线：默认绝不烧脆弱树脂！
                PartyName = cleanParty,
                RouteCount = 1
            });
        }

        var seenMonsters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string monster in new[] { weapon.EliteMonster, weapon.CommonMonster })
        {
            if (string.IsNullOrWhiteSpace(monster) || !seenMonsters.Add(monster)) continue;
            var (exact, cands) = catalog.ResolveTarget(bgiRoot, monster);
            var chosen = (exact != null && !exact.IsWeaponTarget)
                ? exact
                : cands.FirstOrDefault(c => !c.IsWeaponTarget && string.Equals(c.GroupName, monster, StringComparison.OrdinalIgnoreCase))
                  ?? cands.FirstOrDefault(c => !c.IsWeaponTarget);
            if (chosen != null)
            {
                stages.Add(CreateStageFromTargetOption(chosen, partyName: cleanParty));
            }
        }

        return stages;
    }

    /// <summary>
    /// 跨端 07 统一目标账号武器计划构造器：桌面预览、QQ 直接执行、带任务换号全部走同一套区服/全开活动/默认配队口径！
    /// </summary>
    public static List<FarmStage> BuildWeaponStagesForAccount(
        string bgiRoot,
        ITargetCatalogProvider catalog,
        WeaponMaterialProfile weapon,
        CompanionSettings settings,
        string? targetAccountKey,
        out bool domainOpenToday,
        out string domainName,
        out string domainScheduleNote,
        DateTime? nowOverride = null,
        string? partyOverride = null)
    {
        var pref = !string.IsNullOrWhiteSpace(targetAccountKey)
            ? settings.TryGetAccountPreference(targetAccountKey)
            : null;
        string serverRegion = !string.IsNullOrWhiteSpace(pref?.ServerRegion)
            ? pref!.ServerRegion
            : (string.IsNullOrWhiteSpace(settings.DefaultServerRegion) ? "CN" : settings.DefaultServerRegion);
        bool allOpen = settings.DomainAllOpenUntil.HasValue && settings.DomainAllOpenUntil.Value > (nowOverride ?? DateTime.Now);

        var stages = BuildWeaponStages(
            bgiRoot,
            catalog,
            weapon,
            out domainOpenToday,
            out domainName,
            out domainScheduleNote,
            nowOverride: nowOverride,
            partyOverride: partyOverride,
            serverRegion: serverRegion,
            isAllDomainsOpenEvent: allOpen);

        if (pref != null && stages.Count > 0)
        {
            var tempPlan = new FarmPlan { OwnerAccountKey = targetAccountKey ?? string.Empty, Stages = stages };
            StagePartyResolver.ApplyDefaultParties(tempPlan, pref);
        }
        return stages;
    }

    /// <summary>
    /// 跨端 02 幂等目标态暂停/恢复控制：
    /// 1. 已处于目标态时不发热键直接幂等返回；
    /// 2. 2.5 秒状态转换合并窗 + 互斥锁，手机/浮窗/主控台同时点暂停至多发 1 次 F9，彻底杜绝二次翻转变成继续！
    /// </summary>
    public async Task<OperationResult> SetPauseStateAsync(bool wantPaused, string source = "manual")
    {
        string traceId = NewTraceId();
        await _pauseLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = _snapshotProvider();
            if (!state.IsBgiProcessRunning) return OperationResult.Fail("BetterGI 当前未运行。", "OFFLINE", traceId);
            if (!state.HasSuspendHotkey) return OperationResult.Fail("尚未绑定暂停快捷键（F9），请在设置页一键绑定。", "NO_HOTKEY", traceId);

            if (wantPaused)
            {
                if (state.Phase == SessionRunPhase.Paused)
                {
                    _logger.Info("Orchestrator", $"幂等暂停命中({source})：当前已处于暂停态，跳过重复热键", traceId);
                    return OperationResult.Success("⏸ 当前已处于暂停状态（无需重复发送热键）。", traceId);
                }
                if (!state.IsActivelyWorking)
                {
                    return OperationResult.Fail($"当前状态为【{state.PhaseDisplayName}】，暂无运行中的任务可暂停。", "NOT_RUNNING", traceId);
                }
            }
            else
            {
                if (state.IsActivelyWorking)
                {
                    _logger.Info("Orchestrator", $"幂等恢复命中({source})：当前已在运行中，跳过重复热键", traceId);
                    return OperationResult.Success("▶ 当前已在运行中（无需重复发送热键）。", traceId);
                }
                if (state.Phase != SessionRunPhase.Paused)
                {
                    return OperationResult.Fail($"当前状态为【{state.PhaseDisplayName}】，没有处于暂停态的任务可继续。", "NOT_PAUSED", traceId);
                }
            }

            // 2.5 秒同目标态去抖合并：防手机与浮窗并发点击在快照未刷新前连发两次 F9 互相抵消
            if (_lastPauseTargetSent == wantPaused && (DateTime.UtcNow - _lastPauseSentUtc).TotalMilliseconds < 2500)
            {
                _logger.Info("Orchestrator", $"并发控制合并({source})：2.5 秒内已发送过相同目标态 wantPaused={wantPaused}，避免二次翻转", traceId);
                return OperationResult.Success(
                    wantPaused ? "⏸ 暂停指令已送出（等待游戏生效，已防重复触发）。" : "▶ 恢复指令已送出（等待游戏生效，已防重复触发）。",
                    traceId);
            }

            _logger.Info("Orchestrator", $"执行目标态控制 wantPaused={wantPaused} (source={source}, 当前阶段={state.Phase})", traceId);
            var res = await _driver.SendSuspendHotkeyAsync(state.SuspendHotkey, state.SuspendHotkeyType, state.IsChildSession, _hudHwndProvider()).ConfigureAwait(false);
            if (res.Ok)
            {
                _lastPauseTargetSent = wantPaused;
                _lastPauseSentUtc = DateTime.UtcNow;
                return OperationResult.Success(
                    wantPaused ? "⏸ 已发送暂停信号（F9）。" : "▶ 已发送恢复运行信号（F9）。",
                    traceId);
            }
            return res with { TraceId = traceId };
        }
        finally
        {
            _pauseLock.Release();
        }
    }

    public Task<OperationResult> TogglePauseResumeAsync()
    {
        var state = _snapshotProvider();
        bool wantPaused = state.Phase != SessionRunPhase.Paused;
        return SetPauseStateAsync(wantPaused, "toggle");
    }

    public async Task<OperationResult> StopCurrentTaskAsync()
    {
        string traceId = NewTraceId();
        ArmPauseAfterCurrent = false;
        LastManualStopUtc = DateTime.UtcNow;
        if (!_isInsideAutopilotCall && IsAutopilotRunning)
        {
            _autopilotPreemptedByUser = true;
        }
        var state = _snapshotProvider();
        if (!state.IsBgiProcessRunning) return OperationResult.Fail("BetterGI 当前未运行。", "OFFLINE", traceId);

        _logger.Info("Orchestrator", $"执行安全停止 (Phase={state.Phase}, NeedsPauseBreak={state.NeedsPauseDeadlockBreak})", traceId);
        var res = await _driver.SendReliableCancelHotkeyAsync(state, _hudHwndProvider()).ConfigureAwait(false);
        return res with { TraceId = traceId };
    }

    public async Task<OperationResult> DispatchFarmPlanAsync(
        FarmPlan plan,
        bool isInterrupt = false,
        bool isEnqueue = false,
        bool forceRestartScheduler = false,
        bool requireExplicitModeWhenBusy = false,
        OperationSessionContext? session = null,
        string? followUpNativeTarget = null,
        bool followUpIsPulonia = false,
        int scopedAutoReportMinutes = 0,
        bool notifyOnComplete = false)
    {
        string traceId = NewTraceId();
        await _txLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = _snapshotProvider();
            string bgiRoot = state.BgiRootPath;
            if (string.IsNullOrWhiteSpace(plan.OwnerAccountKey) && !string.IsNullOrWhiteSpace(state.CurrentAccount.AccountKey))
            {
                plan.OwnerAccountKey = state.CurrentAccount.AccountKey;
            }
            foreach (var st in plan.Stages)
            {
                if (string.IsNullOrWhiteSpace(st.StageId))
                    st.StageId = Guid.NewGuid().ToString("N")[..12];
                // 实验④ 树脂安全红线：指定秘境默认严格要求参数化接口，除非全局显式开启回退
                if (string.Equals(st.TaskKind, FarmTaskKinds.AutoDomain, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(st.DomainName))
                {
                    st.RequireExactDomain = true;
                    st.AllowGenericDomainFallback = st.AllowGenericDomainFallback || _settings.Current.AllowGenericDomainFallback;
                }
            }

            // A02 修复：在事务锁内基于最新实时状态做防冲撞裁决（同时覆盖运行态与 F9 暂停态），杜绝获锁前后的竞态误替换！
            bool isBusyOrPaused = state.IsActivelyWorking || state.Phase == SessionRunPhase.Paused;
            if (requireExplicitModeWhenBusy && !isInterrupt && !isEnqueue && !forceRestartScheduler && isBusyOrPaused)
            {
                return OperationResult.Fail(
                    $"当前任务【{state.GroupName}】处于「{state.PhaseDisplayName}」，为防冲撞已拦截默认替换，请明确选择「排队」「插队」或「替换」。",
                    "BUSY_COLLISION_REQUIRED",
                    traceId);
            }

            // 实机 Bug #7 修复：正在执行【丘丘人】时又发「插队 丘丘人」，直接拦截防止自己冻结自己！
            if (isInterrupt &&
                plan.Stages.Count == 1 &&
                state.Phase == SessionRunPhase.RunningScheduler &&
                string.Equals(state.GroupName, plan.Stages[0].GroupName, StringComparison.OrdinalIgnoreCase))
            {
                return OperationResult.Success(
                    $"ℹ 当前已在执行【{state.GroupName}】，已拦截重复插队以避免自己冻结自己（如需继续刷完后再来一轮请发「排队 {state.GroupName}」）。",
                    traceId);
            }

            bool hasNativeJs = plan.Stages.Any(s =>
                string.Equals(s.TaskKind, FarmTaskKinds.NativeGroup, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.TaskKind, FarmTaskKinds.JsScript, StringComparison.OrdinalIgnoreCase));

            // A03 修复：原生含 JS 配置组 / 独立 JS 脚本无法接入热队列，要求排队或插队时明确拒绝并说明原因，绝不先停旧任务！
            if (hasNativeJs && (isInterrupt || isEnqueue))
            {
                return OperationResult.Fail(
                    "含 JS 脚本的原生配置组 / 独立 JS 脚本由 BetterGI 原生调度器独占运行，暂不支持热排队或热插队（不会停止你当前的任务）。如需运行请先停止当前任务或显式使用「立即执行」。",
                    "NATIVE_JS_NO_QUEUE",
                    traceId);
            }

            // 0. 双模路由：单个原生配置组/独立 JS 脚本在非排队/插队模式下直接由原生调度器直启
            if (plan.Stages.Count == 1 && hasNativeJs)
            {
                return await DispatchNativeScriptOrGroupLockedAsync(state, plan.Stages[0], traceId).ConfigureAwait(false);
            }

            if (hasNativeJs)
            {
                return OperationResult.Fail(
                    "含 JS 脚本的原生配置组/独立 JS 脚本由 BetterGI 原生调度器直启，请单独选中后点「立即执行」，暂不支持与普通路径任务混入同一排班队列。",
                    "NATIVE_JS_SINGLE_ONLY",
                    traceId);
            }

            var accPref = _settings.Current.TryGetAccountPreference(state.CurrentAccount.AccountKey);
            // 分账号草神路线偏好：若本号显式设置则严格遵从；未设置时仅在当前队伍已识别到纳西妲才启用，否则默认安全无草神路线（防止朋友号卡死！）
            bool preferNahida = accPref?.HasNahida ?? NahidaBagSyncAdvisor.HasNahidaInParty(state.DetectedPartyMembers);
            bool enableBagSync = _settings.Current.EnableNahidaBagSync && preferNahida;
            plan.PreferNahidaRoutes = preferNahida;
            plan.EnableBagSync = enableBagSync;

            // 分账号自动补齐队伍（挖矿队 / 打怪队 / 采集队），连刷不同任务自动无缝切队！
            var autoParties = StagePartyResolver.ApplyDefaultParties(plan, accPref);
            if (enableBagSync && NahidaBagSyncAdvisor.HasNahidaInParty(state.DetectedPartyMembers))
            {
                foreach (var st in plan.Stages)
                {
                    if (NahidaBagSyncAdvisor.IsPlantCollectStage(st))
                        st.EnableBagSync = true;
                }
            }
            string chain = string.Join(" → ", plan.Stages.Select(s =>
                string.IsNullOrWhiteSpace(s.PartyName) ? s.GroupName : $"{s.GroupName}[队:{s.PartyName}]"));

            // 证据 6：首单回执逐项复述每个阶段的目标数量/时长，方便玩家一眼确认电脑是否全盘接住！
            static string FormatStageReceipt(FarmStage s, int idx)
            {
                string goalPart = string.Empty;
                if (s.TargetItemCount > 0)
                {
                    goalPart = string.Equals(s.GoalMode, "stock", StringComparison.OrdinalIgnoreCase)
                        ? $"背包凑到 {s.TargetItemCount} 个"
                        : $"再采 {s.TargetItemCount} 个";
                }
                else if (s.RoundCount > 0)
                {
                    goalPart = $"{s.RoundCount} 次";
                }
                else if (s.DurationMinutes > 0)
                {
                    goalPart = $"限时 {s.DurationMinutes} 分钟";
                }
                string partyPart = string.IsNullOrWhiteSpace(s.PartyName) ? string.Empty : $"[队:{s.PartyName}]";
                return string.IsNullOrEmpty(goalPart)
                    ? $"{idx}. {s.GroupName}{partyPart}"
                    : $"{idx}. {s.GroupName}{partyPart}（{goalPart}）";
            }
            string itemizedReceipt = plan.Stages.Count == 1
                ? FormatStageReceipt(plan.Stages[0], 1)[3..]
                : string.Join("；", plan.Stages.Select((s, i) => FormatStageReceipt(s, i + 1)));

            // 跨端统一任务卡登记（带 SourceMessageId 幂等防重 + 跨端短号 #N）
            TrackedOperationRecord? trackedOp = null;
            if (_operations != null && plan.Stages.Count > 0)
            {
                var primary = plan.Stages[0];
                var goalMode = ResolveOperationGoalMode(primary);
                int goalTarget = primary.TargetItemCount > 0 ? primary.TargetItemCount : primary.RoundCount;
                string goalItem = !string.IsNullOrWhiteSpace(primary.TargetItemName) ? primary.TargetItemName : primary.GroupName;
                string actionKind = isInterrupt ? "FARM_INTERRUPT" : (isEnqueue ? "FARM_ENQUEUE" : "FARM_START");
                var (rec, isDup) = _operations.BeginOperation(
                    actionKind,
                    chain,
                    session,
                    plan.OwnerAccountKey,
                    state.CurrentAccount.DisplayLabel,
                    goalMode,
                    goalItem,
                    goalTarget,
                    primary.RoundCount > 0 ? primary.RoundCount : primary.RouteCount);
                if (isDup)
                {
                    return OperationResult.Success($"ℹ 该消息已登记为任务 #{rec.ShortNumber}（无需重复执行）。\n{rec.FormatPlayerSummary()}", traceId);
                }
                trackedOp = rec;
                foreach (var st in plan.Stages)
                {
                    st.OperationId = rec.OperationId;
                }
                // P0-2 修复：把多段计划的全部子阶段逐项挂账，确保每段按 StageId 独立核算并产出整单唯一结论！
                _operations.AttachStages(rec.OperationId, plan.Stages);
                // 证据 6 & 9：挂接本单专属播报间隔与完成后通知约定（绝不污染全局设置！）
                if (scopedAutoReportMinutes > 0 || notifyOnComplete)
                {
                    _operations.ConfigureOperationNotifications(
                        rec.OperationId,
                        scopedAutoReportMinutes > 0 ? scopedAutoReportMinutes : null,
                        notifyOnComplete ? true : null,
                        session?.SessionKey);
                }
                // 跨端 11 生产入口：若用户指定了前置全达成后接力原生配置组/Pulonia，真实登记受控接力！
                if (!string.IsNullOrWhiteSpace(followUpNativeTarget))
                {
                    RegisterNativeFollowUp(rec.OperationId, followUpNativeTarget, followUpIsPulonia, plan.OwnerAccountKey);
                }
            }

            string scopedExtras = string.Empty;
            if (scopedAutoReportMinutes > 0)
                scopedExtras += $"\n⏰ 本单专属播报：只在这单运行时每 {scopedAutoReportMinutes} 分钟汇报一次（不修改全局设置）。";
            if (notifyOnComplete)
                scopedExtras += "\n🔔 已约定：本单结束后将把核验结果发到本私聊。";
            string followUpTip = (!string.IsNullOrWhiteSpace(followUpNativeTarget)
                ? $"\n🔗 已登记受控接力：仅当全部阶段均达标后才自动启动【{followUpNativeTarget}】（任一阶段不足或失败将自动取消接力）。"
                : string.Empty) + scopedExtras;

            string opTag = trackedOp != null ? $" [任务 #{trackedOp.ShortNumber}]" : string.Empty;
            string planSig = BuildPlanSignature(plan);
            _logger.Info("Orchestrator", $"派发刷取计划 [{chain}]{opTag} (preferNahida={preferNahida}, autoParties={autoParties.Count}, interrupt={isInterrupt}, enqueue={isEnqueue}, phase={state.Phase})", traceId);

            // 1. 排班引擎热态 -> 0ms 热队列直达 + 自动确保原神聚焦（防 100 秒焦点墙！）
            if (!forceRestartScheduler && state.CanHotDispatchScheduler)
            {
                _ = _driver.EnsureGenshinFocusedAsync(bgiRoot, state.IsChildSession);

                if (isInterrupt && plan.Stages.Count > 0)
                {
                    var interruptStageDicts = new List<Dictionary<string, object>>();
                    foreach (var s in plan.Stages)
                    {
                        string kind = string.IsNullOrWhiteSpace(s.TaskKind) ? FarmTaskKinds.Pathing : s.TaskKind.Trim().ToLowerInvariant();
                        var routes = kind == FarmTaskKinds.Pathing ? _catalog.ResolveStageRoutes(bgiRoot, s, preferNahida) : new List<string> { s.GroupName };
                        if (kind == FarmTaskKinds.Pathing && routes.Count == 0)
                        {
                            if (trackedOp != null)
                                _operations?.MarkExecutionOutcome(trackedOp.OperationId, OperationExecutionState.Failed, OperationGoalOutcome.Failed, $"「{s.GroupName}」缺少可用路线", "请先同步脚本库", isFailure: true);
                            return OperationResult.Fail($"「{s.GroupName}」中未找到可用地图追踪路线，已取消插队。", "NO_ROUTES", traceId);
                        }
                        interruptStageDicts.Add(BuildStageCommandDict(bgiRoot, s, routes, state.DetectedPartyMembers, enableBagSync));
                    }
                    var qRes = _bridge.EnqueueCommandDetailed(bgiRoot, new Dictionary<string, object>
                    {
                        ["type"] = "INTERRUPT",
                        ["operationId"] = trackedOp?.OperationId ?? string.Empty,
                        ["stage"] = interruptStageDicts[0],
                        ["stages"] = interruptStageDicts
                    });
                    if (qRes.Ok && trackedOp != null)
                    {
                        _operations?.MarkDispatched(trackedOp.OperationId, qRes.Data.QueueGeneration, qRes.Data.Seq, plan.Stages[0].StageId, state.EngineRunId, planSig, $"已写入插队队列 (seq={qRes.Data.Seq})，等待当前路线结束切入");
                    }
                    else if (!qRes.Ok && trackedOp != null)
                    {
                        _operations?.MarkExecutionOutcome(trackedOp.OperationId, OperationExecutionState.Failed, OperationGoalOutcome.Failed, qRes.Message, "请检查引擎队列状态后重试", isFailure: true);
                    }
                    return qRes.Ok
                        ? OperationResult.Success(AppendDispatchAdvisories($"⚡ 已收到外部中断插队任务{opTag}：{itemizedReceipt}（当前路线结束后暂停原任务按序执行，不会丢失原进度；发「查 #{trackedOp?.ShortNumber}」或「刚才那条」随时看进度）。", bgiRoot, plan, state.DetectedPartyMembers, preferNahida, autoParties) + followUpTip, traceId)
                        : OperationResult.Fail(qRes.Message, qRes.ErrorCode, traceId);
                }

                if (isEnqueue)
                {
                    var stageDicts = new List<Dictionary<string, object>>();
                    foreach (var s in plan.Stages)
                    {
                        string kind = string.IsNullOrWhiteSpace(s.TaskKind) ? FarmTaskKinds.Pathing : s.TaskKind.Trim().ToLowerInvariant();
                        var routes = kind == FarmTaskKinds.Pathing ? _catalog.ResolveStageRoutes(bgiRoot, s, preferNahida) : new List<string> { s.GroupName };
                        if (kind == FarmTaskKinds.Pathing && routes.Count == 0)
                        {
                            if (trackedOp != null)
                                _operations?.MarkExecutionOutcome(trackedOp.OperationId, OperationExecutionState.Failed, OperationGoalOutcome.Failed, $"「{s.GroupName}」缺少可用路线", "请先同步脚本库", isFailure: true);
                            return OperationResult.Fail($"「{s.GroupName}」中未找到可用地图追踪路线，已取消排队。", "NO_ROUTES", traceId);
                        }
                        stageDicts.Add(BuildStageCommandDict(bgiRoot, s, routes, state.DetectedPartyMembers, enableBagSync));
                    }
                    var qRes = _bridge.EnqueueCommandDetailed(bgiRoot, new Dictionary<string, object>
                    {
                        ["type"] = "ENQUEUE",
                        ["operationId"] = trackedOp?.OperationId ?? string.Empty,
                        ["stages"] = stageDicts
                    });
                    if (qRes.Ok && trackedOp != null)
                    {
                        _operations?.MarkDispatched(trackedOp.OperationId, qRes.Data.QueueGeneration, qRes.Data.Seq, plan.Stages[0].StageId, state.EngineRunId, planSig, $"已写入后续排队队列 (seq={qRes.Data.Seq})");
                    }
                    else if (!qRes.Ok && trackedOp != null)
                    {
                        _operations?.MarkExecutionOutcome(trackedOp.OperationId, OperationExecutionState.Failed, OperationGoalOutcome.Failed, qRes.Message, "请稍后重试", isFailure: true);
                    }
                    return qRes.Ok
                        ? OperationResult.Success(AppendDispatchAdvisories($"📋 已收到并加入后续排队{opTag}：{itemizedReceipt}（不打断当前任务，前面跑完后自动接力；发「查队列」或「刚才那条」随时查看）。", bgiRoot, plan, state.DetectedPartyMembers, preferNahida, autoParties) + followUpTip, traceId)
                        : OperationResult.Fail(qRes.Message, qRes.ErrorCode, traceId);
                }

                var saveRes = _bridge.SaveAndDeployPlan(bgiRoot, plan);
                if (!saveRes.Ok)
                {
                    if (trackedOp != null)
                        _operations?.MarkExecutionOutcome(trackedOp.OperationId, OperationExecutionState.Failed, OperationGoalOutcome.Failed, saveRes.Message, "请检查路线与脚本配置", isFailure: true);
                    return OperationResult.Fail(saveRes.Message, saveRes.ErrorCode, traceId);
                }

                var replaceStages = plan.Stages.Select(s => BuildStageCommandDict(bgiRoot, s, _catalog.ResolveStageRoutes(bgiRoot, s, preferNahida), state.DetectedPartyMembers, enableBagSync)).ToList();
                var repRes = _bridge.EnqueueCommandDetailed(bgiRoot, new Dictionary<string, object>
                {
                    ["type"] = "REPLACE_ALL",
                    ["operationId"] = trackedOp?.OperationId ?? string.Empty,
                    ["standbyOnComplete"] = plan.StandbyOnComplete,
                    ["resumeFromBreakpoint"] = plan.ResumeFromBreakpoint,
                    ["stages"] = replaceStages
                });
                if (repRes.Ok && trackedOp != null)
                {
                    _operations?.MarkDispatched(trackedOp.OperationId, repRes.Data.QueueGeneration, repRes.Data.Seq, plan.Stages[0].StageId, state.EngineRunId, planSig, $"已向热态引擎下发替换计划 (seq={repRes.Data.Seq})");
                }
                else if (!repRes.Ok && trackedOp != null)
                {
                    _operations?.MarkExecutionOutcome(trackedOp.OperationId, OperationExecutionState.Failed, OperationGoalOutcome.Failed, repRes.Message, "请稍后重试", isFailure: true);
                }
                string repHeader = state.IsActivelyWorking ? $"✅ 已切换新任务{opTag}" : $"✅ 已收到新任务{opTag}";
                string interruptNote = state.IsActivelyWorking ? "（已按请求切换替换当前运行）" : "（当前待命，不打断其他任务）";
                return repRes.Ok
                    ? OperationResult.Success(AppendDispatchAdvisories($"{repHeader}：{itemizedReceipt}{interruptNote}。正在等电脑接单，发「到哪一步了」或「刚才那条」可随时查进度。", bgiRoot, plan, state.DetectedPartyMembers, preferNahida, autoParties) + followUpTip, traceId)
                    : OperationResult.Fail(repRes.Message, repRes.ErrorCode, traceId);
            }

            // 2. 非排班热态下如果要求插队/排队且正在跑普通配置组 -> 自动拼接续跑；
            //    A02/A03 兜底加固：若要求「排队(isEnqueue)」但无法把正在跑的普通配置组拆解为可续跑路径，绝不可强停当前普通组！
            if ((isInterrupt || isEnqueue) &&
                state.Phase is SessionRunPhase.RunningNormalGroup or SessionRunPhase.Paused &&
                !string.IsNullOrWhiteSpace(state.GroupName) &&
                state.GroupName != "未检测到活动配置组" &&
                !string.Equals(state.GroupName, _bridge.ScriptGroupName, StringComparison.OrdinalIgnoreCase))
            {
                var origRoutes = _catalog.ResolveStageRoutes(bgiRoot, new FarmStage { GroupName = state.GroupName }, preferNahida);
                if (origRoutes.Count > 0)
                {
                    _bridge.SaveSingleGroupBreakpoint(bgiRoot, state.GroupName, Math.Max(0, state.CompletedTasks));
                    var orig = new FarmStage { GroupName = state.GroupName, RouteCount = origRoutes.Count };
                    if (isEnqueue) plan.Stages.Insert(0, orig);
                    else plan.Stages.Add(orig);
                }
                else if (isEnqueue)
                {
                    if (trackedOp != null)
                        _operations?.MarkExecutionOutcome(trackedOp.OperationId, OperationExecutionState.Rejected, OperationGoalOutcome.Failed, $"当前普通配置组【{state.GroupName}】无法无损拆解为排班续跑，为防打断当前任务已拦截排队", "请等待当前任务完成，或明确选择「替换」", isFailure: true);
                    return OperationResult.Fail(
                        $"当前正在运行普通配置组【{state.GroupName}】且无法拆解为可续跑路径，为防止打断您当前这趟任务已安全拦截本次排队。请等待其完成后再运行，或明确选择「替换」。",
                        "NORMAL_GROUP_CANNOT_ENQUEUE",
                        traceId);
                }
            }

            var depRes = _bridge.SaveAndDeployPlan(bgiRoot, plan);
            if (!depRes.Ok)
            {
                if (trackedOp != null)
                    _operations?.MarkExecutionOutcome(trackedOp.OperationId, OperationExecutionState.Failed, OperationGoalOutcome.Failed, depRes.Message, "请先检查路线或脚本目录", isFailure: true);
                return OperationResult.Fail(depRes.Message, depRes.ErrorCode, traceId);
            }

            // 3. 优雅停稳旧任务（A05 修复：若旧任务在 6.5 秒内仍未停稳，中止后续拉起并明确回报超时！）
            bool stoppedOld = await WaitStopOldTaskGracefullyAsync(state, traceId).ConfigureAwait(false);
            if (!stoppedOld)
            {
                if (trackedOp != null)
                    _operations?.MarkExecutionOutcome(trackedOp.OperationId, OperationExecutionState.Failed, OperationGoalOutcome.Failed, "旧任务未能在 6.5 秒内停稳", "请先停止旧任务后重试", isFailure: true);
                return OperationResult.Fail("旧任务未能在 6.5 秒内停稳，已中止覆盖拉起以防任务冲突，请先确认游戏状态或手动停止。", "STOP_OLD_TIMEOUT", traceId);
            }

            if (!_isInsideAutopilotCall && IsAutopilotRunning) _autopilotPreemptedByUser = true;

            // 4. 启动 BetterGI 调度引擎并校验心跳 + 聚焦原神（若偶发 UIA 按钮未渲染则自动清场重试！）
            var actRes = await ActivateSchedulerAndConfirmAsync(bgiRoot, state.IsChildSession, $"【{itemizedReceipt}】{opTag}", traceId).ConfigureAwait(false);
            if (actRes.Ok)
            {
                if (trackedOp != null)
                {
                    var latestAfter = _snapshotProvider();
                    _operations?.MarkDispatched(trackedOp.OperationId, latestAfter.QueueGeneration, 0, plan.Stages[0].StageId, latestAfter.EngineRunId, planSig, actRes.Message, OperationExecutionState.Running);
                }
                return actRes with { Message = AppendDispatchAdvisories(actRes.Message, bgiRoot, plan, state.DetectedPartyMembers, preferNahida, autoParties) + followUpTip };
            }
            if (trackedOp != null)
            {
                _operations?.MarkExecutionOutcome(trackedOp.OperationId, OperationExecutionState.Failed, OperationGoalOutcome.Failed, actRes.Message, "请发「截屏」或检查 BetterGI 窗口状态", isFailure: true);
            }
            if (depRes.Data && string.Equals(actRes.ErrorCode, "GroupNotFound", StringComparison.OrdinalIgnoreCase))
            {
                return OperationResult.Fail(
                    $"首次自动创建了调度配置组「{_bridge.ScriptGroupName}」，当前运行的 BetterGI 尚未加载新建配置组。请重启一次 BetterGI 后重新点击执行。",
                    "NEED_RESTART_BGI",
                    traceId);
            }
            return actRes;
        }
        finally
        {
            _txLock.Release();
        }
    }

    /// <summary>
    /// 双模路由专用通道：原生直启含 JS/键鼠的 BetterGI 配置组，或为独立 JS 脚本自动建立桥接配置组后原生触发运行。
    /// </summary>
    private async Task<OperationResult> DispatchNativeScriptOrGroupLockedAsync(SessionSnapshot state, FarmStage stage, string traceId)
    {
        string bgiRoot = state.BgiRootPath;
        bool isJs = string.Equals(stage.TaskKind, FarmTaskKinds.JsScript, StringComparison.OrdinalIgnoreCase);
        string targetGroupName = stage.GroupName;
        bool newlyCreated = false;

        if (isJs)
        {
            string folder = string.IsNullOrWhiteSpace(stage.JsFolderName)
                ? (stage.SourceKey.StartsWith("js:", StringComparison.OrdinalIgnoreCase) ? stage.SourceKey["js:".Length..] : stage.GroupName)
                : stage.JsFolderName.Trim();
            string safeGroup = $"JS_{folder}";
            foreach (char c in System.IO.Path.GetInvalidFileNameChars()) safeGroup = safeGroup.Replace(c, '_');

            string sgPath = System.IO.Path.Combine(bgiRoot, "User", "ScriptGroup", $"{safeGroup}.json");
            newlyCreated = !System.IO.File.Exists(sgPath);
            var createRes = _bridge.CreatePresetScriptGroup(bgiRoot, safeGroup, new[] { folder });
            if (!createRes.Ok) return createRes with { TraceId = traceId };
            targetGroupName = safeGroup;
        }

        _logger.Info("Orchestrator", $"双模原生直启 {(isJs ? "JS脚本" : "原生含JS配置组")} [{targetGroupName}]", traceId);
        bool stoppedOld = await WaitStopOldTaskGracefullyAsync(state, traceId).ConfigureAwait(false);
        if (!stoppedOld)
        {
            return OperationResult.Fail("旧任务未能在 6.5 秒内停稳，已中止启动原生配置组以防冲突。", "STOP_OLD_TIMEOUT", traceId);
        }

        var act = await _driver.TriggerGroupOrOneDragonAsync(bgiRoot, isOneDragon: false, targetGroupName, state.IsChildSession).ConfigureAwait(false);
        if (!act.Ok)
        {
            if (newlyCreated || string.Equals(act.ErrorCode, "GroupNotFound", StringComparison.OrdinalIgnoreCase))
            {
                return OperationResult.Fail(
                    $"配置组「{targetGroupName}」在当前运行中的 BetterGI 调度器里尚未加载（常见于刚新建配置组）。请重启一次 BetterGI 后再点击执行即可原生运行全部 JS 脚本。",
                    "NEED_RESTART_BGI",
                    traceId);
            }
            return OperationResult.Fail($"原生启动「{stage.GroupName}」失败：{act.Message}", act.ErrorCode, traceId);
        }

        _ = _driver.EnsureGenshinFocusedAsync(bgiRoot, state.IsChildSession);
        string kindLabel = isJs ? "JS 脚本" : "原生配置组(含 JS)";
        return OperationResult.Success(
            $"已通过 BetterGI 原生调度器直启{kindLabel}【{stage.GroupName}】（{act.Data}），将完整执行组内全部 JS 脚本与地图追踪。",
            traceId);
    }

    private string AppendDispatchAdvisories(
        string baseMessage,
        string bgiRoot,
        FarmPlan plan,
        string? detectedParty,
        bool preferNahida,
        List<(string GroupName, string PartyName, StagePartyResolver.StageRole Role)> autoParties)
    {
        var sb = new System.Text.StringBuilder(baseMessage);
        if (autoParties.Count > 0)
        {
            string summary = string.Join("、", autoParties.Select(x => $"{x.GroupName}→{x.PartyName}"));
            sb.Append($"\n🛡 已按本号配置自动绑定切队：{summary}");
        }

        // 实机 Bug #2 修复：仅当未配自动挖矿队且当前已实测识别到最新队伍阵容（非换队后清空待刷新状态）时才给挖矿队提醒！
        bool allMiningHasParty = plan.Stages
            .Where(s => MiningPartyAdvisor.IsRockMiningTarget(s.GroupName, s.SourceKey))
            .All(s => !string.IsNullOrWhiteSpace(s.PartyName));
        if (!allMiningHasParty && !string.IsNullOrWhiteSpace(detectedParty))
        {
            string? advisory = MiningPartyAdvisor.GetDispatchAdvisory(plan, detectedParty);
            if (!string.IsNullOrWhiteSpace(advisory)) sb.Append('\n').Append(advisory);
        }

        // 若当前账号无草神，但本地图鉴中某个目标确实只有草神专属路线，明确提醒玩家！
        if (!preferNahida)
        {
            var nahidaOnlyTargets = new List<string>();
            foreach (var st in plan.Stages)
            {
                if (!string.IsNullOrWhiteSpace(st.TaskKind) && !string.Equals(st.TaskKind, FarmTaskKinds.Pathing, StringComparison.OrdinalIgnoreCase))
                    continue;
                var routes = _catalog.ResolveStageRoutes(bgiRoot, st, preferNahidaRoutes: false);
                if (routes.Count > 0 && NahidaBagSyncAdvisor.RoutesContainNahidaCollect(bgiRoot, routes))
                {
                    nahidaOnlyTargets.Add(st.GroupName);
                }
            }
            if (nahidaOnlyTargets.Count > 0)
            {
                sb.Append($"\n🌿 提醒：当前账号已设为无草神，但本地图鉴中【{string.Join("、", nahidaOnlyTargets)}】仅收录了草神专属路线，可能部分高处点位采不到。");
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 高可靠远程换队（含同音错字智能纠偏如 永动队→永冻队 + 跨端任务卡追踪 + 换完队自动断点续刷）
    /// </summary>
    public async Task<OperationResult> SwitchPartyAsync(string partyName, OperationSessionContext? session = null)
    {
        string traceId = NewTraceId();
        string rawClean = (partyName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(rawClean)) return OperationResult.Fail("请指定目标队伍名称。", "EMPTY_PARTY", traceId);

        await _txLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = _snapshotProvider();
            if (!state.IsBgiProcessRunning) return OperationResult.Fail("BetterGI 当前未运行，无法换队。", "OFFLINE", traceId);
            string bgiRoot = state.BgiRootPath;

            // 实机 Bug #3b 修复：自动基于本号/全号已配置常用队名做同音纠偏（如 永动队 → 永冻队）
            var knownParties = CollectKnownPartyNames(state.CurrentAccount.AccountKey);
            var (clean, wasCorrected, _) = PartyNameFuzzyMatcher.ResolveKnownPartyName(rawClean, knownParties);
            string correctionNote = wasCorrected ? $"（已自动纠偏：{rawClean} → {clean}）" : string.Empty;

            TrackedOperationRecord? trackedOp = null;
            if (_operations != null)
            {
                var (rec, isDup) = _operations.BeginOperation(
                    "SWITCH_PARTY",
                    $"切换队伍【{clean}】",
                    session,
                    state.CurrentAccount.AccountKey,
                    state.CurrentAccount.DisplayLabel,
                    OperationGoalMode.RoutesOnly,
                    clean);
                if (isDup)
                {
                    return OperationResult.Success($"ℹ 该换队指令已登记为任务 #{rec.ShortNumber}（无需重复执行）。", traceId);
                }
                trackedOp = rec;
            }
            string opTag = trackedOp != null ? $" [任务 #{trackedOp.ShortNumber}]" : string.Empty;

            _logger.Info("Orchestrator", $"执行远程换队 [{clean}]{correctionNote}{opTag} (phase={state.Phase}, group={state.GroupName})", traceId);

            // 1. 排班引擎运行或待命中 -> 热队列直达（V11 自动合并连发换队并先传七天神像安全点再切队！）
            if (state.CanHotDispatchScheduler)
            {
                var qRes = _bridge.EnqueueCommandDetailed(bgiRoot, new Dictionary<string, object>
                {
                    ["type"] = "SWITCH_PARTY",
                    ["partyName"] = clean,
                    ["operationId"] = trackedOp?.OperationId ?? string.Empty
                });
                if (!qRes.Ok)
                {
                    if (trackedOp != null)
                        _operations?.MarkExecutionOutcome(trackedOp.OperationId, OperationExecutionState.Failed, OperationGoalOutcome.Failed, qRes.Message, "请稍后重试", isFailure: true);
                    return OperationResult.Fail(qRes.Message, qRes.ErrorCode, traceId);
                }
                if (trackedOp != null)
                {
                    _operations?.MarkDispatched(trackedOp.OperationId, qRes.Data.QueueGeneration, qRes.Data.Seq, string.Empty, state.EngineRunId, $"SWITCH_PARTY:{clean}", $"已写入热队列 (seq={qRes.Data.Seq})，等待引擎切队");
                }
                return state.Phase == SessionRunPhase.RunningScheduler
                    ? OperationResult.Success($"🛡 已安排换队【{clean}】{correctionNote}{opTag}，当前路线结束后将先传送神像安全点再自动切队并继续刷【{state.GroupName}】！", traceId)
                    : OperationResult.Success($"🛡 已向待命引擎下发换队【{clean}】{correctionNote}{opTag}（等待引擎真实回执）！", traceId);
            }

            // 2. 正在跑普通配置组（如遗迹守卫）-> 自动接力断点续刷，绝不换完队就停任务！
            var resumeStages = new List<FarmStage>();
            if (state.Phase is SessionRunPhase.RunningNormalGroup or SessionRunPhase.Paused &&
                !string.IsNullOrWhiteSpace(state.GroupName) &&
                state.GroupName != "未检测到活动配置组" &&
                !string.Equals(state.GroupName, _bridge.ScriptGroupName, StringComparison.OrdinalIgnoreCase))
            {
                var prevRoutes = _catalog.ResolveStageRoutes(bgiRoot, new FarmStage { GroupName = state.GroupName });
                if (prevRoutes.Count > 0)
                {
                    _bridge.SaveSingleGroupBreakpoint(bgiRoot, state.GroupName, Math.Max(0, state.CompletedTasks));
                    resumeStages.Add(new FarmStage { GroupName = state.GroupName, RouteCount = prevRoutes.Count });
                }
            }

            var plan = new FarmPlan { ResumeFromBreakpoint = true, StandbyOnComplete = true, Stages = resumeStages };
            var dep = _bridge.SaveAndDeployPlan(bgiRoot, plan, new Dictionary<string, object>
            {
                ["type"] = "SWITCH_PARTY",
                ["partyName"] = clean,
                ["operationId"] = trackedOp?.OperationId ?? string.Empty
            });
            if (!dep.Ok)
            {
                if (trackedOp != null)
                    _operations?.MarkExecutionOutcome(trackedOp.OperationId, OperationExecutionState.Failed, OperationGoalOutcome.Failed, dep.Message, "请检查引擎部署状态", isFailure: true);
                return OperationResult.Fail(dep.Message, dep.ErrorCode, traceId);
            }

            bool stoppedOld = await WaitStopOldTaskGracefullyAsync(state, traceId).ConfigureAwait(false);
            if (!stoppedOld)
            {
                if (trackedOp != null)
                    _operations?.MarkExecutionOutcome(trackedOp.OperationId, OperationExecutionState.Failed, OperationGoalOutcome.Failed, "旧任务未能在 6.5 秒内停稳", "请先停止旧任务", isFailure: true);
                return OperationResult.Fail("旧任务未能在 6.5 秒内停稳，已中止换队以免任务冲突。", "STOP_OLD_TIMEOUT", traceId);
            }
            var act = await ActivateSchedulerAndConfirmAsync(bgiRoot, state.IsChildSession, $"换队【{clean}】{opTag}", traceId).ConfigureAwait(false);
            if (!act.Ok)
            {
                if (trackedOp != null)
                    _operations?.MarkExecutionOutcome(trackedOp.OperationId, OperationExecutionState.Failed, OperationGoalOutcome.Failed, act.Message, "请发「截屏」检查画面", isFailure: true);
                return act;
            }
            if (trackedOp != null)
            {
                var latestAfter = _snapshotProvider();
                _operations?.MarkDispatched(trackedOp.OperationId, latestAfter.QueueGeneration, 0, string.Empty, latestAfter.EngineRunId, $"SWITCH_PARTY:{clean}", act.Message, OperationExecutionState.Running);
            }

            string resumeTip = resumeStages.Count > 0
                ? $"\n🔄 换完队后会自动从断点继续刷【{resumeStages[0].GroupName}】，无需重发指令！"
                : string.Empty;
            return OperationResult.Success($"🛡 正在把队伍换成【{clean}】{correctionNote}{opTag}！{resumeTip}", traceId);
        }
        finally
        {
            _txLock.Release();
        }
    }

    private List<string> CollectKnownPartyNames(string accountKey)
    {
        var list = new List<string>();
        void AddPref(AccountFarmPreference? p)
        {
            if (p == null) return;
            foreach (string? n in new[] { p.MiningPartyName, p.CombatPartyName, p.GatherPartyName, p.DomainPartyName, p.BossPartyName, p.FriendshipPartyName })
            {
                if (!string.IsNullOrWhiteSpace(n) && !list.Contains(n.Trim(), StringComparer.OrdinalIgnoreCase))
                    list.Add(n.Trim());
            }
        }
        AddPref(_settings.Current.TryGetAccountPreference(accountKey));
        foreach (var kv in _settings.Current.AccountPreferences)
            AddPref(kv.Value);
        return list;
    }

    public static OperationGoalMode ResolveOperationGoalMode(FarmStage stage)
    {
        string gm = (stage.GoalMode ?? string.Empty).Trim().ToLowerInvariant();
        if (gm == "stock") return OperationGoalMode.TargetStock;
        if (gm == "delta") return OperationGoalMode.DeltaCount;
        if (stage.TargetItemCount > 0) return OperationGoalMode.DeltaCount;
        if (stage.RoundCount > 0 && stage.TaskKind is FarmTaskKinds.AutoDomain or FarmTaskKinds.AutoLeyLine or FarmTaskKinds.AutoBoss)
            return OperationGoalMode.RunCount;
        return OperationGoalMode.RoutesOnly;
    }

    public static string BuildPlanSignature(FarmPlan plan)
    {
        if (plan.Stages == null || plan.Stages.Count == 0) return $"{plan.OwnerAccountKey}:EMPTY";
        string stageSig = string.Join("|", plan.Stages.Select(s =>
            $"{s.TaskKind}:{s.GroupName}:{s.DurationMinutes}:{s.TargetItemCount}:{s.RoundCount}:{s.PartyName}:{s.GoalMode}"));
        return $"{plan.OwnerAccountKey}::{stageSig}";
    }

    /// <summary>
    /// 跨端 11：登记受控原生串行接力（第一步任务卡真实 Achieved 后才拉起原生配置组或 Pulonia 计划；失败/取消/重启绝不盲目接力）。
    /// </summary>
    public void RegisterNativeFollowUp(string parentOperationId, string nativeTargetName, bool isPuloniaPlan, string accountKey)
    {
        if (string.IsNullOrWhiteSpace(parentOperationId) || string.IsNullOrWhiteSpace(nativeTargetName)) return;
        lock (_followUpLock)
        {
            _pendingNativeFollowUps.Add(new PendingNativeFollowUp(
                parentOperationId, nativeTargetName.Trim(), isPuloniaPlan, accountKey ?? string.Empty, DateTime.UtcNow));
        }
    }

    public List<PendingNativeFollowUp> ConsumeReadyOrAbortedFollowUps(
        IReadOnlyList<TrackedOperationRecord> updatedOps,
        out List<(PendingNativeFollowUp Item, string AbortReason)> aborted)
    {
        var ready = new List<PendingNativeFollowUp>();
        aborted = new List<(PendingNativeFollowUp, string)>();
        if (updatedOps.Count == 0) return ready;

        lock (_followUpLock)
        {
            for (int i = _pendingNativeFollowUps.Count - 1; i >= 0; i--)
            {
                var f = _pendingNativeFollowUps[i];
                var match = updatedOps.FirstOrDefault(o => string.Equals(o.OperationId, f.ParentOperationId, StringComparison.OrdinalIgnoreCase));
                if (match == null || !match.IsTerminal) continue;

                _pendingNativeFollowUps.RemoveAt(i);
                if (match.GoalOutcome == OperationGoalOutcome.Achieved && match.ExecutionState == OperationExecutionState.Completed)
                {
                    ready.Add(f);
                }
                else
                {
                    aborted.Add((f, $"前置任务 #{match.ShortNumber} 结束态为「{match.GoalOutcome} / {match.ExecutionState}」，已安全取消后续原生接力【{f.TargetName}】"));
                }
            }
        }
        return ready;
    }

    public async Task<OperationResult> LaunchOneDragonAsync(string configName = "默认配置")
    {
        string traceId = NewTraceId();
        await _txLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = _snapshotProvider();
            bool stoppedOld = await WaitStopOldTaskGracefullyAsync(state, traceId).ConfigureAwait(false);
            if (!stoppedOld)
                return OperationResult.Fail("旧任务未能在 6.5 秒内停稳，已中止启动一条龙以免冲突。", "STOP_OLD_TIMEOUT", traceId);
            if (!_isInsideAutopilotCall && IsAutopilotRunning) _autopilotPreemptedByUser = true;
            var res = await _driver.TriggerGroupOrOneDragonAsync(state.BgiRootPath, isOneDragon: true, configName, state.IsChildSession).ConfigureAwait(false);
            if (!res.Ok && state.IsBgiProcessRunning)
            {
                // 自愈重试：偶发旧任务刚释放或一条龙按钮尚未渲染完成，补停清场 900ms 后自动重试一次！
                _logger.Warn("Orchestrator", $"首次启动一条龙失败 ({res.ErrorCode}): {res.Message}，正在清场并自动重试...", traceId);
                var latestSnap = _snapshotProvider();
                if (latestSnap.IsBgiProcessRunning && latestSnap.HasCancelHotkey)
                {
                    try { await _driver.SendReliableCancelHotkeyAsync(latestSnap, _hudHwndProvider()).ConfigureAwait(false); } catch { }
                }
                await Task.Delay(900).ConfigureAwait(false);
                res = await _driver.TriggerGroupOrOneDragonAsync(state.BgiRootPath, isOneDragon: true, configName, state.IsChildSession).ConfigureAwait(false);
            }
            return res.Ok
                ? OperationResult.Success($"🐉 已通过【{res.Data}】启动 BetterGI 一条龙：【{configName}】！", traceId)
                : OperationResult.Fail($"启动一条龙失败：{res.Message}", res.ErrorCode, traceId);
        }
        finally { _txLock.Release(); }
    }

    /// <summary>
    /// P1 中途改单（跨端定位同一委托的第 N 项）：
    /// 区分待运行(queued)、正在运行(running)、已结束(completed/failed/cancelled)三态精准处理，其余阶段原样保留，绝不假装撤销已完成动作！
    /// </summary>
    public async Task<OperationResult> ModifyDelegationStageAsync(
        int oneBasedStageIndex,
        int? newTargetCount,
        int? newDurationMinutes,
        OperationGoalMode? newGoalMode,
        OperationSessionContext? session = null)
    {
        string traceId = NewTraceId();
        if (oneBasedStageIndex < 1)
            return OperationResult.Fail("阶段序号必须从 1 开始（例如「第二项只采 2 个」）。", "BAD_STAGE_INDEX", traceId);
        if (!newTargetCount.HasValue && !newDurationMinutes.HasValue)
            return OperationResult.Fail("请说明要调整的新数量或时长，例如「第二项只采 2 个」或「第二项改为 20 分钟」。", "EMPTY_MODIFY_PARAMS", traceId);

        await _txLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var snap = _snapshotProvider();
            var op = _operations?.TryResolveOperationForRun(snap.EngineRunId, snap.CurrentAccount.AccountKey, snap.RecentGoalResults)
                     ?? _operations?.TryGetLatest(snap.CurrentAccount.AccountKey);
            if (op == null || op.Stages == null || op.Stages.Count == 0)
            {
                return OperationResult.Fail("当前账号下没有找到可调整的多段/在途委托任务。", "NO_ACTIVE_DELEGATION", traceId);
            }
            if (oneBasedStageIndex > op.Stages.Count)
            {
                return OperationResult.Fail($"当前委托 {op.ShortTag} 共 {op.Stages.Count} 项，不存在第 {oneBasedStageIndex} 项。", "STAGE_INDEX_OOB", traceId);
            }

            var stage = op.Stages.FirstOrDefault(s => s.StageIndex == oneBasedStageIndex) ?? op.Stages[oneBasedStageIndex - 1];
            string stageTitle = $"第 {oneBasedStageIndex} 项【{stage.GroupName}】";

            // 态 1：该阶段已结束 -> 如实报告既成事实，绝不假装撤销！
            if (stage.IsTerminal)
            {
                return OperationResult.Fail(
                    $"委托 {op.ShortTag} 的{stageTitle}已经结束（{stage.FormatStageLine()}），已完成的执行无法撤销或回退；其余未开始项保持原样。",
                    "STAGE_ALREADY_TERMINAL",
                    traceId);
            }

            string changeDesc = newTargetCount.HasValue
                ? (newGoalMode == OperationGoalMode.TargetStock ? $"背包凑到 {newTargetCount.Value} 个" : $"只采 {newTargetCount.Value} 个")
                : $"限时 {newDurationMinutes!.Value} 分钟";

            bool isActiveRunning = !string.IsNullOrWhiteSpace(snap.ActiveStageId) &&
                                   string.Equals(snap.ActiveStageId, stage.StageId, StringComparison.OrdinalIgnoreCase) &&
                                   (snap.IsActivelyWorking || snap.Phase == SessionRunPhase.Paused);

            bool isInLiveQueue = snap.SchedulerQueuedStageIds.Any(id =>
                string.Equals(id, stage.StageId, StringComparison.OrdinalIgnoreCase));

            var payload = new Dictionary<string, object>
            {
                ["type"] = isActiveRunning ? "UPDATE_ACTIVE_STAGE" : "UPDATE_QUEUED_STAGE",
                ["operationId"] = op.OperationId,
                ["stageId"] = stage.StageId
            };
            if (newTargetCount.HasValue) payload["targetItemCount"] = newTargetCount.Value;
            if (newDurationMinutes.HasValue) payload["durationMinutes"] = newDurationMinutes.Value;
            if (newGoalMode.HasValue && newGoalMode.Value != OperationGoalMode.RoutesOnly)
                payload["goalMode"] = newGoalMode.Value == OperationGoalMode.TargetStock ? "stock" : "delta";

            if (snap.CanHotDispatchScheduler && (isActiveRunning || isInLiveQueue || snap.Phase == SessionRunPhase.RunningScheduler))
            {
                var qRes = _bridge.EnqueueCommandDetailed(snap.BgiRootPath, payload);
                if (!qRes.Ok)
                    return OperationResult.Fail($"热改单下发失败：{qRes.Message}", qRes.ErrorCode, traceId);

                // 证据 8 修复：入列成功后仅登记 PendingEngineAck，等引擎实际回 applied 再正式改写目标；且不向玩家暴露内部 StageId！
                _operations?.MarkStageModifyPending(
                    op.OperationId,
                    oneBasedStageIndex,
                    qRes.Data.QueueGeneration,
                    qRes.Data.Seq,
                    newTargetCount,
                    newDurationMinutes,
                    newGoalMode);

                var otherParts = op.Stages
                    .Where(s => s.StageIndex != oneBasedStageIndex)
                    .OrderBy(s => s.StageIndex)
                    .Select(s => s.GoalTargetCount > 0 ? $"第 {s.StageIndex} 项【{s.GroupName}】仍是 {s.GoalTargetCount} 个" : $"第 {s.StageIndex} 项【{s.GroupName}】不变")
                    .ToList();
                string othersNote = otherParts.Count > 0 ? $"，{string.Join("，", otherParts)}，其余阶段全部按原计划保留" : "";
                string oldToNew = newTargetCount.HasValue && stage.GoalTargetCount > 0
                    ? $"{stage.GoalTargetCount} → {newTargetCount.Value}"
                    : changeDesc;

                if (isActiveRunning)
                {
                    return OperationResult.Success(
                        $"📝 {op.ShortTag} {stageTitle}【正在运行中】：已向电脑发送剩余部分调整请求（{oldToNew}，已采部分保留{othersNote}）。正在等待引擎确认生效，发「改好了没」可查确认结果。",
                        traceId);
                }
                return OperationResult.Success(
                    $"📝 {op.ShortTag} 待运行的{stageTitle} {oldToNew}{othersNote}。已发给电脑，正在等待引擎确认生效，发「改好了没」可查确认结果。",
                    traceId);
            }

            // 冷态或磁盘计划待启动时同步更新任务卡与本地 schedule.json
            _operations?.UpdateStageGoalParameters(op.OperationId, oneBasedStageIndex, newTargetCount, newDurationMinutes, newGoalMode);
            return OperationResult.Success(
                $"✏️ 已更新委托 {op.ShortTag} 的{stageTitle}目标记录为「{changeDesc}」（当前引擎非热运行态，其余阶段保留不变）。",
                traceId);
        }
        finally
        {
            _txLock.Release();
        }
    }

    public OperationResult SkipCurrentStage()
    {
        var s = _snapshotProvider();
        if (!s.CanHotDispatchScheduler) return OperationResult.Fail("当前不在排班运行中。");
        return _bridge.EnqueueCommand(s.BgiRootPath, new Dictionary<string, object> { ["type"] = "SKIP_STAGE" });
    }

    public OperationResult ResumeInterruptedStack()
    {
        var s = _snapshotProvider();
        if (!s.CanHotDispatchScheduler) return OperationResult.Fail("当前不在排班运行中。");
        return _bridge.EnqueueCommand(s.BgiRootPath, new Dictionary<string, object> { ["type"] = "RESUME_STACK" });
    }

    public OperationResult RemoveQueueAt(int zeroBasedIdx, string? expectedStageId = null)
    {
        var snap = _snapshotProvider();
        string stageId = (expectedStageId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(stageId) &&
            zeroBasedIdx >= 0 &&
            zeroBasedIdx < snap.SchedulerQueuedStageIds.Count)
        {
            stageId = snap.SchedulerQueuedStageIds[zeroBasedIdx];
        }
        var cmd = new Dictionary<string, object>
        {
            ["type"] = "REMOVE_QUEUE_AT",
            ["index"] = zeroBasedIdx
        };
        if (!string.IsNullOrWhiteSpace(stageId))
        {
            cmd["stageId"] = stageId;
        }
        return _bridge.EnqueueCommand(snap.BgiRootPath, cmd);
    }

    public OperationResult ClearQueue() =>
        _bridge.EnqueueCommand(_snapshotProvider().BgiRootPath, new Dictionary<string, object> { ["type"] = "CLEAR_QUEUE" });

    public OperationResult<string> UndoLastCommand() =>
        _bridge.UndoLastPendingCommand(_snapshotProvider().BgiRootPath);

}
