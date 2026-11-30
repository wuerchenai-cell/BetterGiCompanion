using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Companion.Core.Accounts;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Knowledge;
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
public sealed class CommandOrchestrator
{
    private readonly IBgiAutomationDriver _driver;
    private readonly ISchedulerEngineBridge _bridge;
    private readonly ITargetCatalogProvider _catalog;
    private readonly IAccountVaultStore _vault;
    private readonly ICooldownStore _cooldowns;
    private readonly ISettingsStore _settings;
    private readonly IAuditLogger _logger;

    private readonly SemaphoreSlim _txLock = new(1, 1);

    // 事务态标志（喂给 SessionStateReducer）
    public bool IsSwitchingAccount { get; private set; }
    public bool IsInNoAccountStandby { get; private set; }
    public bool IsAutopilotRunning => _autopilotCts != null && !_autopilotCts.IsCancellationRequested;
    public string AutopilotStatusText { get; private set; } = string.Empty;
    private CancellationTokenSource? _autopilotCts;
    public string AccountKeyBeforeAway { get; private set; } = string.Empty;
    public PostCompletionPowerAction PendingPowerAction { get; set; } = PostCompletionPowerAction.None;
    public DateTime? TimerPauseDeadline { get; set; }
    public bool ArmPauseAfterCurrent { get; set; }
    public string ArmedGroupName { get; set; } = string.Empty;
    public int ArmedBaselineCompleted { get; set; }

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
        IAuditLogger logger)
    {
        _driver = driver;
        _bridge = bridge;
        _catalog = catalog;
        _vault = vault;
        _cooldowns = cooldowns;
        _settings = settings;
        _logger = logger;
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
        int sundaySelectedValue = 0)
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
        string? partyOverride = null)
    {
        var stages = new List<FarmStage>();
        var (kDomain, sunIdx, openToday, schedNote) = GenshinKnowledgeGraph.ResolveDomain(weapon.DomainBook, nowOverride);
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

    public async Task<OperationResult> TogglePauseResumeAsync()
    {
        string traceId = NewTraceId();
        var state = _snapshotProvider();
        if (!state.IsBgiProcessRunning) return OperationResult.Fail("BetterGI 当前未运行。", "OFFLINE", traceId);
        if (!state.HasSuspendHotkey) return OperationResult.Fail("尚未绑定暂停快捷键（F9），请在设置页一键绑定。", "NO_HOTKEY", traceId);

        _logger.Info("Orchestrator", $"执行暂停/继续切换 (当前阶段={state.Phase})", traceId);
        var res = await _driver.SendSuspendHotkeyAsync(state.SuspendHotkey, state.SuspendHotkeyType, state.IsChildSession, _hudHwndProvider()).ConfigureAwait(false);
        return res with { TraceId = traceId };
    }

    public async Task<OperationResult> StopCurrentTaskAsync()
    {
        string traceId = NewTraceId();
        ArmPauseAfterCurrent = false;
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
        bool forceRestartScheduler = false)
    {
        string traceId = NewTraceId();
        await _txLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = _snapshotProvider();
            string bgiRoot = state.BgiRootPath;

            // 0. 双模路由：凡包含 Javascript / KeyMouse / Shell 的原生配置组或独立 JS 脚本，
            //    直接路由至 BetterGI 原生调度器完整执行（所有 JS 与地图追踪 100% 运行，绝不丢弃任何 JS 脚本！）
            if (plan.Stages.Count == 1 && !isInterrupt && !isEnqueue &&
                (string.Equals(plan.Stages[0].TaskKind, FarmTaskKinds.NativeGroup, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(plan.Stages[0].TaskKind, FarmTaskKinds.JsScript, StringComparison.OrdinalIgnoreCase)))
            {
                return await DispatchNativeScriptOrGroupLockedAsync(state, plan.Stages[0], traceId).ConfigureAwait(false);
            }

            if (plan.Stages.Any(s =>
                string.Equals(s.TaskKind, FarmTaskKinds.NativeGroup, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.TaskKind, FarmTaskKinds.JsScript, StringComparison.OrdinalIgnoreCase)))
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
            _logger.Info("Orchestrator", $"派发刷取计划 [{chain}] (preferNahida={preferNahida}, autoParties={autoParties.Count}, interrupt={isInterrupt}, enqueue={isEnqueue}, phase={state.Phase})", traceId);

            // 1. 排班引擎热态 -> 0ms 热队列直达 + 自动确保原神聚焦（防 100 秒焦点墙！）
            if (!forceRestartScheduler && state.CanHotDispatchScheduler)
            {
                _ = _driver.EnsureGenshinFocusedAsync(bgiRoot, state.IsChildSession);

                if (isInterrupt && plan.Stages.Count > 0)
                {
                    var targetStage = plan.Stages[0];
                    string kind = string.IsNullOrWhiteSpace(targetStage.TaskKind) ? FarmTaskKinds.Pathing : targetStage.TaskKind.Trim().ToLowerInvariant();
                    var routes = kind == FarmTaskKinds.Pathing ? _catalog.ResolveStageRoutes(bgiRoot, targetStage, preferNahida) : new List<string> { targetStage.GroupName };
                    if (kind == FarmTaskKinds.Pathing && routes.Count == 0)
                    {
                        return OperationResult.Fail($"「{targetStage.GroupName}」中未找到可用地图追踪路线，已取消插队。", "NO_ROUTES", traceId);
                    }
                    // Bug-10 修复：热队列插队严禁覆写用户保存的 hud_schedule_plan.json 和 schedule.json，仅写 command_queue.json！
                    var qRes = _bridge.EnqueueCommand(bgiRoot, new Dictionary<string, object>
                    {
                        ["type"] = "INTERRUPT",
                        ["stage"] = BuildStageCommandDict(bgiRoot, targetStage, routes, state.DetectedPartyMembers, enableBagSync)
                    });
                    return qRes.Ok
                        ? OperationResult.Success(AppendDispatchAdvisories($"⚡ 已发送外部中断插队：【{targetStage.GroupName}】，当前路线结束后立刻冻结原任务优先执行！", bgiRoot, plan, state.DetectedPartyMembers, preferNahida, autoParties), traceId)
                        : qRes with { TraceId = traceId };
                }

                if (isEnqueue)
                {
                    var stageDicts = new List<Dictionary<string, object>>();
                    foreach (var s in plan.Stages)
                    {
                        string kind = string.IsNullOrWhiteSpace(s.TaskKind) ? FarmTaskKinds.Pathing : s.TaskKind.Trim().ToLowerInvariant();
                        var routes = kind == FarmTaskKinds.Pathing ? _catalog.ResolveStageRoutes(bgiRoot, s, preferNahida) : new List<string> { s.GroupName };
                        if (kind == FarmTaskKinds.Pathing && routes.Count == 0)
                            return OperationResult.Fail($"「{s.GroupName}」中未找到可用地图追踪路线，已取消排队。", "NO_ROUTES", traceId);
                        stageDicts.Add(BuildStageCommandDict(bgiRoot, s, routes, state.DetectedPartyMembers, enableBagSync));
                    }
                    var qRes = _bridge.EnqueueCommand(bgiRoot, new Dictionary<string, object>
                    {
                        ["type"] = "ENQUEUE",
                        ["stages"] = stageDicts
                    });
                    return qRes.Ok
                        ? OperationResult.Success(AppendDispatchAdvisories($"📋 已加入后续排队：【{chain}】，前面任务结束后自动无缝接力！", bgiRoot, plan, state.DetectedPartyMembers, preferNahida, autoParties), traceId)
                        : qRes with { TraceId = traceId };
                }

                var saveRes = _bridge.SaveAndDeployPlan(bgiRoot, plan);
                if (!saveRes.Ok) return OperationResult.Fail(saveRes.Message, saveRes.ErrorCode, traceId);

                var replaceStages = plan.Stages.Select(s => BuildStageCommandDict(bgiRoot, s, _catalog.ResolveStageRoutes(bgiRoot, s, preferNahida), state.DetectedPartyMembers, enableBagSync)).ToList();
                var repRes = _bridge.EnqueueCommand(bgiRoot, new Dictionary<string, object>
                {
                    ["type"] = "REPLACE_ALL",
                    ["standbyOnComplete"] = plan.StandbyOnComplete,
                    ["resumeFromBreakpoint"] = plan.ResumeFromBreakpoint,
                    ["stages"] = replaceStages
                });
                return repRes.Ok
                    ? OperationResult.Success(AppendDispatchAdvisories($"已切换新任务：【{chain}】！", bgiRoot, plan, state.DetectedPartyMembers, preferNahida, autoParties), traceId)
                    : repRes with { TraceId = traceId };
            }

            // 2. 非排班热态下如果要求插队/排队且正在跑普通配置组 -> 自动拼接续跑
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
            }

            var depRes = _bridge.SaveAndDeployPlan(bgiRoot, plan);
            if (!depRes.Ok) return OperationResult.Fail(depRes.Message, depRes.ErrorCode, traceId);

            // 3. 优雅停稳旧任务（若处于 F9 暂停会自动 F10→F9→F10 破死锁！）
            await WaitStopOldTaskGracefullyAsync(state, traceId).ConfigureAwait(false);

            // 4. 启动 BetterGI 调度引擎并校验心跳 + 聚焦原神（若偶发 UIA 按钮未渲染则自动清场重试！）
            var actRes = await ActivateSchedulerAndConfirmAsync(bgiRoot, state.IsChildSession, $"【{chain}】", traceId).ConfigureAwait(false);
            if (actRes.Ok)
            {
                return actRes with { Message = AppendDispatchAdvisories(actRes.Message, bgiRoot, plan, state.DetectedPartyMembers, preferNahida, autoParties) };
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
        await WaitStopOldTaskGracefullyAsync(state, traceId).ConfigureAwait(false);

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

        // 若本号没有配置自动挖矿队才给手动配队提醒；如果已经配好挖矿队则不误报打扰！
        bool allMiningHasParty = plan.Stages
            .Where(s => MiningPartyAdvisor.IsRockMiningTarget(s.GroupName, s.SourceKey))
            .All(s => !string.IsNullOrWhiteSpace(s.PartyName));
        if (!allMiningHasParty)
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
    /// 高可靠远程换队（彻底修复换完队就停任务的问题：正在跑普通配置组时自动接力断点续刷！）
    /// </summary>
    public async Task<OperationResult> SwitchPartyAsync(string partyName)
    {
        string traceId = NewTraceId();
        string clean = (partyName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean)) return OperationResult.Fail("请指定目标队伍名称。", "EMPTY_PARTY", traceId);

        await _txLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = _snapshotProvider();
            if (!state.IsBgiProcessRunning) return OperationResult.Fail("BetterGI 当前未运行，无法换队。", "OFFLINE", traceId);
            string bgiRoot = state.BgiRootPath;
            _logger.Info("Orchestrator", $"执行远程换队 [{clean}] (phase={state.Phase}, group={state.GroupName})", traceId);

            // 1. 排班引擎运行或待命中 -> 热队列直达
            if (state.CanHotDispatchScheduler)
            {
                var qRes = _bridge.EnqueueCommand(bgiRoot, new Dictionary<string, object>
                {
                    ["type"] = "SWITCH_PARTY",
                    ["partyName"] = clean
                });
                if (!qRes.Ok) return qRes with { TraceId = traceId };
                return state.Phase == SessionRunPhase.RunningScheduler
                    ? OperationResult.Success($"🛡 已安排换队【{clean}】，当前路线结束后自动切队并继续刷【{state.GroupName}】！", traceId)
                    : OperationResult.Success($"🛡 已向待命引擎下发换队【{clean}】！", traceId);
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
                ["partyName"] = clean
            });
            if (!dep.Ok) return OperationResult.Fail(dep.Message, dep.ErrorCode, traceId);

            await WaitStopOldTaskGracefullyAsync(state, traceId).ConfigureAwait(false);
            var act = await ActivateSchedulerAndConfirmAsync(bgiRoot, state.IsChildSession, $"换队【{clean}】", traceId).ConfigureAwait(false);
            if (!act.Ok) return act;

            string resumeTip = resumeStages.Count > 0
                ? $"\n🔄 换完队后会自动从断点继续刷【{resumeStages[0].GroupName}】，无需重发指令！"
                : string.Empty;
            return OperationResult.Success($"🛡 正在把队伍换成【{clean}】！{resumeTip}", traceId);
        }
        finally
        {
            _txLock.Release();
        }
    }

    public async Task<OperationResult> LaunchOneDragonAsync(string configName = "默认配置")
    {
        string traceId = NewTraceId();
        await _txLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = _snapshotProvider();
            await WaitStopOldTaskGracefullyAsync(state, traceId).ConfigureAwait(false);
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

    public OperationResult RemoveQueueAt(int zeroBasedIdx) =>
        _bridge.EnqueueCommand(_snapshotProvider().BgiRootPath, new Dictionary<string, object> { ["type"] = "REMOVE_QUEUE_AT", ["index"] = zeroBasedIdx });

    public OperationResult ClearQueue() =>
        _bridge.EnqueueCommand(_snapshotProvider().BgiRootPath, new Dictionary<string, object> { ["type"] = "CLEAR_QUEUE" });

    public OperationResult<string> UndoLastCommand() =>
        _bridge.UndoLastPendingCommand(_snapshotProvider().BgiRootPath);

    /// <summary>
    /// 真·空号不登录待命（先停稳任务 + 关原神释放登录态，再封存最终进度，0 顶号风险！）
    /// </summary>
    public async Task<OperationResult> EnterNoAccountStandbyAsync()
    {
        string traceId = NewTraceId();
        await _txLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var snap = _snapshotProvider();
            string curKey = snap.CurrentAccount.AccountKey;
            string curUid = snap.CurrentAccount.Uid;
            string curLabel = snap.CurrentAccount.DisplayLabel;
            _logger.Info("Orchestrator", $"进入空号不登录待命 (当前={curLabel})", traceId);

            if (!string.IsNullOrWhiteSpace(curUid))
                _vault.SaveCurrentRegistryProfile(curKey, curUid, snap.CurrentAccount.Alias);
            if (!string.IsNullOrWhiteSpace(curKey))
                AccountKeyBeforeAway = curKey;

            // Bug-21 修复：先停稳 BetterGI 任务并关闭原神，再封存最终断点与排班！
            await WaitStopOldTaskGracefullyAsync(snap, traceId).ConfigureAwait(false);
            var (hadGame, allExited) = await _driver.CloseGenshinProcessesSafelyAsync(3000).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(curKey))
            {
                _vault.ArchiveCurrentProgressFile(snap.BgiRootPath, curKey);
                _vault.SwapAccountSchedulePlan(snap.BgiRootPath, curKey, null);
            }
            IsInNoAccountStandby = true;

            string note = !hadGame
                ? "原神原本未运行，现已进入【空号不登录待命】。"
                : (allExited ? "已安全关闭原神，当前电脑不登录任何账号（0 顶号风险、0 显存占用）！" : "已尝试关闭原神但进程尚未完全退出，请检查画面。");

            return OperationResult.Success($"🚪 已为【{curLabel}】封存进度：\n• {note}\n👉 玩完发「我不玩了」或「换回我的号」自动恢复，或发「换号」改刷另一个号！", traceId);
        }
        finally { _txLock.Release(); }
    }

    /// <summary>
    /// 恢复上号 / 切回原号（Bug-01 + V2-Bug-03 修复：绝不在当前已是目标号或已手动切回主号后乱切朋友号！）
    /// </summary>
    public async Task<OperationResult> RestorePrimaryAccountAsync()
    {
        string traceId = NewTraceId();
        var snap = _snapshotProvider();
        string curKey = snap.CurrentAccount.AccountKey;
        string curUid = snap.CurrentAccount.Uid;

        if (!string.IsNullOrWhiteSpace(AccountKeyBeforeAway))
        {
            string target = AccountKeyBeforeAway;
            bool alreadyOnTarget = !IsInNoAccountStandby &&
                                   snap.IsGenshinProcessRunning &&
                                   (string.Equals(target, curKey, StringComparison.OrdinalIgnoreCase) ||
                                    (!string.IsNullOrWhiteSpace(curUid) && string.Equals(target, $"uid:{curUid}", StringComparison.OrdinalIgnoreCase)));
            if (alreadyOnTarget)
            {
                AccountKeyBeforeAway = string.Empty;
                return OperationResult.Success("ℹ 当前已在原账号运行中，无需重新切号（如需切其他号请直接说「换号」或「切号 朋友」）。", traceId);
            }
            var swRes = await SwitchAccountFromVaultAsync(target, null).ConfigureAwait(false);
            if (swRes.Ok) AccountKeyBeforeAway = string.Empty; // 仅在真正切回成功后才清空原号记忆，防止切号失败丢失退路！
            return swRes;
        }
        if (IsInNoAccountStandby || !snap.IsGenshinProcessRunning)
        {
            var first = _vault.GetProfileByIndex(1);
            if (first != null) return await SwitchAccountFromVaultAsync(first.AccountKey, null).ConfigureAwait(false);
        }
        return OperationResult.Success("ℹ 当前已在原账号运行中，无需重新切号（如需切其他号请直接说「换号」或「切号 朋友」）。", traceId);
    }

    /// <summary>
    /// 全自动双号/多号免密切换事务（停稳旧任务 + 90 秒保护锁 + 关旧游戏 + 清理并写新凭证 + 切换独立断点 + 联动重开原神！）
    /// 注意：纯换号（overridePlan == null）默认安全进大世界原地待命，绝不擅自重跑几天前遗留的历史排班！
    /// </summary>
    public async Task<OperationResult> SwitchAccountFromVaultAsync(
        string? query,
        FarmPlan? overridePlan,
        bool autoResumeSavedPlan = false)
    {
        string traceId = NewTraceId();
        await _txLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var snap = _snapshotProvider();
            string bgiRoot = snap.BgiRootPath;
            string prevKey = snap.CurrentAccount.AccountKey;
            string prevUid = snap.CurrentAccount.Uid;

            var profiles = _vault.GetProfiles();
            if (profiles.Count == 0 && !string.IsNullOrWhiteSpace(prevUid))
            {
                _vault.SaveCurrentRegistryProfile(prevKey, prevUid, snap.CurrentAccount.Alias);
                profiles = _vault.GetProfiles();
            }
            if (profiles.Count == 0)
                return OperationResult.Fail("账号保险箱暂无免密凭证。请先登录一次原神进大世界自动归档。", "VAULT_EMPTY", traceId);

            string cleanQ = (query ?? string.Empty).Trim();
            SavedAccountProfile? target;
            if (string.IsNullOrEmpty(cleanQ))
            {
                string exKey = IsInNoAccountStandby && !string.IsNullOrWhiteSpace(AccountKeyBeforeAway) ? AccountKeyBeforeAway : prevKey;
                string exUid = IsInNoAccountStandby ? string.Empty : prevUid;
                target = _vault.FindOtherProfile(exKey, exUid, _settings.Current.AccountAliases) ?? (IsInNoAccountStandby ? profiles[0] : null);
                if (target == null) return OperationResult.Fail("保险箱目前仅存档了 1 个账号，请先在电脑登录第 2 个号自动存档后再双号互切。", "ONLY_ONE_ACC", traceId);
            }
            else if (cleanQ.Length <= 2 && int.TryParse(cleanQ, out int idx))
            {
                target = _vault.GetProfileByIndex(idx);
            }
            else
            {
                target = _vault.FindProfile(cleanQ, _settings.Current.AccountAliases);
            }

            if (target == null)
                return OperationResult.Fail($"未在免密保险箱中找到账号「{cleanQ}」。", "ACC_NOT_FOUND", traceId);

            string targetLabel = !string.IsNullOrWhiteSpace(target.Alias) ? $"{target.Alias} ({target.MaskedUid})" : target.MaskedUid;
            bool isSame = !string.IsNullOrWhiteSpace(prevUid) && string.Equals(prevUid, target.Uid, StringComparison.Ordinal);
            _logger.Info("Orchestrator", $"开始全自动换号事务 -> {targetLabel} (same={isSame})", traceId);

            bool wasInNoAccountStandby = IsInNoAccountStandby;
            if (!wasInNoAccountStandby && !isSame && !string.IsNullOrWhiteSpace(prevUid))
            {
                _vault.SaveCurrentRegistryProfile(prevKey, prevUid, snap.CurrentAccount.Alias);
            }

            // 1. 先停稳旧任务（在置位 IsSwitchingAccount 前完成，避免状态机被遮蔽成 SwitchingAccount 导致白等 6.5 秒超时！）
            await WaitStopOldTaskGracefullyAsync(snap, traceId).ConfigureAwait(false);
            IsSwitchingAccount = true;

            // 安全关闭旧原神（防止旧进程退出时把旧 Token 回写覆盖新号！）
            var (hadOld, oldExited) = await _driver.CloseGenshinProcessesSafelyAsync(3000).ConfigureAwait(false);
            if (hadOld && !oldExited)
                return OperationResult.Fail("旧原神进程未能在 7 秒内退出，为防串号已中止切换。", "GAME_CLOSE_TIMEOUT", traceId);

            // 2. 原子写入新凭证 + 切换独立 progress.json + 切换独立排班计划 + 开启 90 秒保护锁！
            string swapFrom = wasInNoAccountStandby ? string.Empty : prevKey;
            var appRes = _vault.ApplyProfileAndSwapProgress(bgiRoot, swapFrom, target);
            if (!appRes.Ok) return appRes with { TraceId = traceId };

            // V2-Bug-03 + 事务原子性修复：仅在真正关旧号并落盘新凭证成功之后才更新/清空原号记忆，切号失败绝不丢记忆！
            if (!wasInNoAccountStandby && !isSame)
            {
                bool returningHome = !string.IsNullOrWhiteSpace(AccountKeyBeforeAway) &&
                                     (string.Equals(AccountKeyBeforeAway, target.AccountKey, StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(AccountKeyBeforeAway, $"uid:{target.Uid}", StringComparison.OrdinalIgnoreCase));
                if (returningHome)
                {
                    AccountKeyBeforeAway = string.Empty;
                }
                else if (string.IsNullOrWhiteSpace(AccountKeyBeforeAway) && !string.IsNullOrWhiteSpace(prevKey))
                {
                    AccountKeyBeforeAway = prevKey;
                }
            }

            var savedTargetPlan = _vault.SwapAccountSchedulePlan(bgiRoot, swapFrom, target.AccountKey);
            if (!string.IsNullOrWhiteSpace(target.Uid))
            {
                _lockAccountSwitchCallback?.Invoke(target.Uid, TimeSpan.FromSeconds(90));
                _forceReportUidCallback?.Invoke(target.Uid);
            }
            IsInNoAccountStandby = false;
            _resetSessionBaselineCallback?.Invoke();

            // 3. 拉起 BetterGI 联动重开原神：仅在用户明确指定了新任务（或显式授权续刷旧排班）时才开刷，纯换号一律原地待命绝不诈尸跑旧排班！
            var planToRun = (overridePlan != null && overridePlan.Stages.Count > 0)
                ? overridePlan
                : (autoResumeSavedPlan && savedTargetPlan != null && savedTargetPlan.Stages.Count > 0 ? savedTargetPlan : null);

            if (planToRun != null)
            {
                // 切号后立即为目标账号应用该号专属的草神偏好与 6 场景自动队伍！
                var targetPref = _settings.Current.TryGetAccountPreference(target.AccountKey);
                planToRun.PreferNahidaRoutes = targetPref?.HasNahida ?? false;
                planToRun.EnableBagSync = _settings.Current.EnableNahidaBagSync && planToRun.PreferNahidaRoutes;
                StagePartyResolver.ApplyDefaultParties(planToRun, targetPref);

                var dep = _bridge.SaveAndDeployPlan(bgiRoot, planToRun);
                if (!dep.Ok) return OperationResult.Fail(dep.Message, dep.ErrorCode, traceId);
                var act = await ActivateSchedulerAndConfirmAsync(bgiRoot, snap.IsChildSession, $"【{targetLabel}】", traceId).ConfigureAwait(false);
                if (!act.Ok) return act;
                string chain = string.Join(" → ", planToRun.Stages.Select(s => s.GroupName));
                return OperationResult.Success($"🔄 全自动换号成功 → 【{targetLabel}】！\n• 已关旧号、写入新号免密凭证并拉起 BetterGI 联动启动原神；\n• 自动执行：【{chain}】！", traceId);
            }
            else
            {
                var standbyPlan = new FarmPlan { ResumeFromBreakpoint = true, StandbyOnComplete = true, Stages = new() };
                var dep = _bridge.SaveAndDeployPlan(bgiRoot, standbyPlan, new Dictionary<string, object>
                {
                    ["type"] = "AUTO_ENTER_STANDBY",
                    ["accountLabel"] = targetLabel
                });
                if (!dep.Ok) return OperationResult.Fail(dep.Message, dep.ErrorCode, traceId);
                var act = await ActivateSchedulerAndConfirmAsync(bgiRoot, snap.IsChildSession, $"【{targetLabel}】免密进大世界待命", traceId).ConfigureAwait(false);
                if (!act.Ok) return act;

                string oldPlanNote = (savedTargetPlan != null && savedTargetPlan.Stages.Count > 0)
                    ? $"\n• 已安全待命，未自动重跑该号历史排班（{string.Join(" → ", savedTargetPlan.Stages.Select(s => s.GroupName))}），请直接发指令指定新任务！"
                    : string.Empty;
                return OperationResult.Success($"🔄 全自动换号成功 → 【{targetLabel}】！\n• 正在联动重开原神免密进大世界并进入待命，约 20~40 秒后即可直接发指令开刷！{oldPlanNote}", traceId);
            }
        }
        finally
        {
            IsSwitchingAccount = false;
            _txLock.Release();
        }
    }

    public void RaiseProactiveNotification(string message) => ProactiveNotificationRequested?.Invoke(message);

    public OperationResult CancelMultiAccountAutopilot()
    {
        var cts = _autopilotCts;
        if (cts == null || cts.IsCancellationRequested)
            return OperationResult.Fail("当前没有正在运行的多号全自动巡航任务。");
        try { cts.Cancel(); } catch { }
        AutopilotStatusText = "正在中止多号巡航...";
        return OperationResult.Success("已发送中止信号，多号全自动巡航将停止继续切换下一个账号。");
    }

    /// <summary>
    /// 多账号全自动巡航引擎（Multi-Account Autopilot）：
    /// 自动遍历免密保险箱内全部账号 → 逐号安全切号 → 按设定执行（一条龙 / 秘境清体力 / 地脉清体力）→
    /// 单号超时/失败安全熔断不拖累后续账号 → 汇总多号联合战报并执行电源收尾动作！
    /// </summary>
    public OperationResult StartMultiAccountAutopilot(
        string mode = "一条龙",
        PostCompletionPowerAction powerAfter = PostCompletionPowerAction.None,
        string? domainOrLeyLineTarget = null,
        int perAccountTimeoutMinutes = 45)
    {
        string traceId = NewTraceId();
        if (IsAutopilotRunning)
            return OperationResult.Fail($"已有正在进行的多号巡航（{AutopilotStatusText}），请先发「取消巡航」后再重新发起。", "AUTOPILOT_BUSY", traceId);

        var profiles = _vault.GetProfiles().ToList();
        if (profiles.Count == 0)
            return OperationResult.Fail("账号保险箱暂无免密账号。请至少在电脑登录一次原神进大世界自动归档。", "VAULT_EMPTY", traceId);

        var cts = new CancellationTokenSource();
        _autopilotCts = cts;
        string cleanMode = string.IsNullOrWhiteSpace(mode) ? "一条龙" : mode.Trim();
        int timeoutMin = Math.Clamp(perAccountTimeoutMinutes, 5, 180);
        string accountListStr = string.Join(" → ", profiles.Select(p => string.IsNullOrWhiteSpace(p.Alias) ? p.MaskedUid : p.Alias));
        AutopilotStatusText = $"巡航中 ({cleanMode})：共 {profiles.Count} 个账号";

        _logger.Info("Autopilot", $"启动多号全自动巡航 [{cleanMode}]，账号序列={accountListStr}，收尾动作={powerAfter}", traceId);

        _ = Task.Run(async () =>
        {
            var reportLines = new List<string>();
            int okCount = 0;
            int failCount = 0;
            var ct = cts.Token;

            try
            {
                for (int i = 0; i < profiles.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var profile = profiles[i];
                    string label = string.IsNullOrWhiteSpace(profile.Alias) ? profile.MaskedUid : $"{profile.Alias}({profile.MaskedUid})";
                    AutopilotStatusText = $"巡航 ({i + 1}/{profiles.Count})：{label} · {cleanMode}";
                    RaiseProactiveNotification($"[多号巡航 {i + 1}/{profiles.Count}] 开始处理账号【{label}】· 模式：{cleanMode}");

                    try
                    {
                        FarmPlan? planForAccount = BuildAutopilotPlanForAccount(cleanMode, domainOrLeyLineTarget);
                        var swRes = await SwitchAccountFromVaultAsync(profile.AccountKey, planForAccount).ConfigureAwait(false);
                        if (!swRes.Ok)
                        {
                            failCount++;
                            reportLines.Add($"• {label}：切号失败（{swRes.Message}），已跳过");
                            continue;
                        }

                        if (planForAccount == null)
                        {
                            // 一条龙模式：等待免密进入大世界就绪后触发 BetterGI 一条龙
                            bool entered = await WaitUntilConditionAsync(
                                () =>
                                {
                                    var s = _snapshotProvider();
                                    return s.Phase is SessionRunPhase.StandbyReady or SessionRunPhase.Idle && s.IsGenshinProcessRunning;
                                },
                                TimeSpan.FromSeconds(105),
                                ct).ConfigureAwait(false);

                            if (!entered)
                            {
                                failCount++;
                                reportLines.Add($"• {label}：切号进入大世界超时（可能需要重新验证登录），已安全跳过");
                                continue;
                            }

                            var odRes = await LaunchOneDragonAsync("默认配置").ConfigureAwait(false);
                            if (!odRes.Ok)
                            {
                                failCount++;
                                reportLines.Add($"• {label}：触发一条龙失败（{odRes.Message}），已跳过");
                                continue;
                            }
                        }

                        // 等待当前账号任务真实收尾（先等 8 秒让状态进入运行态，再监控直到回到 Idle/StandbyReady 或单号超时熔断）
                        await Task.Delay(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                        bool finished = await WaitUntilConditionAsync(
                            () =>
                            {
                                var s = _snapshotProvider();
                                return s.Phase is SessionRunPhase.StandbyReady or SessionRunPhase.Idle or SessionRunPhase.Offline;
                            },
                            TimeSpan.FromMinutes(timeoutMin),
                            ct).ConfigureAwait(false);

                        var finalSnap = _snapshotProvider();
                        if (finished)
                        {
                            okCount++;
                            reportLines.Add($"• {label}：已完成 · 本次收获 {finalSnap.SessionTotalLootCount} 件");
                        }
                        else
                        {
                            failCount++;
                            await StopCurrentTaskAsync().ConfigureAwait(false);
                            reportLines.Add($"• {label}：超过单号上限 {timeoutMin} 分钟已触发熔断中止，继续下一账号");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        failCount++;
                        reportLines.Add($"• {label}：执行异常（{ex.Message}），已跳过");
                    }
                }

                string powerNote = powerAfter != PostCompletionPowerAction.None
                    ? $"\n已按预定策略启动 30 秒后执行：{powerAfter}（发送「取消关机」可撤销）。"
                    : string.Empty;
                if (powerAfter != PostCompletionPowerAction.None)
                {
                    PendingPowerAction = powerAfter;
                }

                string summary =
                    $"多号全自动巡航已结束（模式：{cleanMode} | 成功 {okCount} / 跳过 {failCount}）\n" +
                    string.Join("\n", reportLines) +
                    powerNote;
                _logger.Info("Autopilot", summary, traceId);
                RaiseProactiveNotification(summary);
            }
            catch (OperationCanceledException)
            {
                string cancelSummary = $"多号全自动巡航已手动中止（已处理 {okCount + failCount}/{profiles.Count} 个账号）\n" + string.Join("\n", reportLines);
                _logger.Info("Autopilot", cancelSummary, traceId);
                RaiseProactiveNotification(cancelSummary);
            }
            finally
            {
                AutopilotStatusText = string.Empty;
                if (ReferenceEquals(_autopilotCts, cts)) _autopilotCts = null;
                cts.Dispose();
            }
        });

        string powerDesc = powerAfter != PostCompletionPowerAction.None ? $"，全部完成后将执行 {powerAfter}" : string.Empty;
        return OperationResult.Success(
            $"已启动多号全自动巡航（模式：{cleanMode}，共 {profiles.Count} 个账号：{accountListStr}）{powerDesc}。\n" +
            $"单号超时上限 {timeoutMin} 分钟，某号异常将自动熔断跳过并最终推送联合战报；发送「取消巡航」可随时终止。",
            traceId);
    }

    private static FarmPlan? BuildAutopilotPlanForAccount(string mode, string? target)
    {
        if (mode.Contains("一条龙", StringComparison.OrdinalIgnoreCase) || mode.Contains("日常", StringComparison.OrdinalIgnoreCase))
            return null; // null 代表切号进大世界后拉起原生一条龙

        if (mode.Contains("地脉", StringComparison.OrdinalIgnoreCase) || mode.Contains("摩拉", StringComparison.OrdinalIgnoreCase) || mode.Contains("经验", StringComparison.OrdinalIgnoreCase))
        {
            string leyType = (mode.Contains("经验", StringComparison.OrdinalIgnoreCase) || (target?.Contains("经验", StringComparison.OrdinalIgnoreCase) == true))
                ? "启示之花"
                : "藏金之花";
            return new FarmPlan
            {
                StandbyOnComplete = true,
                ResumeFromBreakpoint = false,
                Stages = new List<FarmStage>
                {
                    new FarmStage
                    {
                        TaskKind = FarmTaskKinds.AutoLeyLine,
                        GroupName = $"地脉·{leyType}",
                        SourceKey = $"leyline:{leyType}",
                        LeyLineType = leyType,
                        LeyLineCountry = "蒙德",
                        RoundCount = 0, // 0 = 清空原粹/浓缩树脂，严格不耗脆弱树脂
                        AllowFragileResin = false
                    },
                    new FarmStage { TaskKind = FarmTaskKinds.ClaimDaily, GroupName = "领取历练点奖励", SourceKey = "claim:daily" }
                }
            };
        }

        // 清体力秘境 + 顺手领取历练点奖励
        string domain = string.IsNullOrWhiteSpace(target) ? string.Empty : target.Trim();
        var stages = new List<FarmStage>();
        if (!string.IsNullOrWhiteSpace(domain))
        {
            stages.Add(new FarmStage
            {
                TaskKind = FarmTaskKinds.AutoDomain,
                GroupName = domain,
                SourceKey = $"domain:{domain}",
                DomainName = domain,
                RoundCount = 0,
                AllowFragileResin = false
            });
        }
        else
        {
            stages.Add(new FarmStage
            {
                TaskKind = FarmTaskKinds.Solo,
                SoloTaskName = "AutoDomain",
                GroupName = "自动秘境(清体力)"
            });
        }
        stages.Add(new FarmStage { TaskKind = FarmTaskKinds.ClaimDaily, GroupName = "领取历练点奖励", SourceKey = "claim:daily" });
        return new FarmPlan { StandbyOnComplete = true, ResumeFromBreakpoint = false, Stages = stages };
    }

    private static async Task<bool> WaitUntilConditionAsync(Func<bool> predicate, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (predicate()) return true;
            await Task.Delay(2500, ct).ConfigureAwait(false);
        }
        return predicate();
    }

    private async Task WaitStopOldTaskGracefullyAsync(SessionSnapshot currentState, string traceId)
    {
        if (!currentState.IsBgiProcessRunning) return;
        if (currentState.Phase is not (SessionRunPhase.RunningNormalGroup or SessionRunPhase.RunningScheduler or SessionRunPhase.Paused or SessionRunPhase.StandbyReady or SessionRunPhase.GateStandby))
            return;

        await _driver.SendReliableCancelHotkeyAsync(currentState, _hudHwndProvider()).ConfigureAwait(false);

        bool retried = false;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 6500)
        {
            await Task.Delay(250).ConfigureAwait(false);
            var latest = _snapshotProvider();
            if (latest.Phase is SessionRunPhase.Idle or SessionRunPhase.Offline)
            {
                await Task.Delay(350).ConfigureAwait(false);
                return;
            }
            if (!retried && sw.ElapsedMilliseconds >= 2500)
            {
                retried = true;
                _logger.Warn("Orchestrator", $"旧任务停稳超时 ({latest.Phase})，自动补发一次破死锁停止信号", traceId);
                await _driver.SendReliableCancelHotkeyAsync(latest, _hudHwndProvider()).ConfigureAwait(false);
            }
        }
    }

    private async Task<OperationResult> ActivateSchedulerAndConfirmAsync(string bgiRoot, bool preferChild, string desc, string traceId)
    {
        var act = await _driver.TriggerGroupOrOneDragonAsync(bgiRoot, isOneDragon: false, _bridge.ScriptGroupName, preferChild).ConfigureAwait(false);
        if (!act.Ok)
        {
            // 自愈重试：偶发 BetterGI 停留在旧停止/暂停态或右侧「运行」按钮未渲染时，先补发一次 F10 清场并等待 900ms 后自动重试一次！
            _logger.Warn("Orchestrator", $"首次拉起调度引擎失败 ({act.ErrorCode}): {act.Message}，正在自动清场并重试...", traceId);
            var latestSnap = _snapshotProvider();
            if (latestSnap.IsBgiProcessRunning && latestSnap.HasCancelHotkey)
            {
                try { await _driver.SendReliableCancelHotkeyAsync(latestSnap, _hudHwndProvider()).ConfigureAwait(false); } catch { }
            }
            await Task.Delay(900).ConfigureAwait(false);
            act = await _driver.TriggerGroupOrOneDragonAsync(bgiRoot, isOneDragon: false, _bridge.ScriptGroupName, preferChild).ConfigureAwait(false);
        }
        if (!act.Ok)
        {
            _logger.Error("Orchestrator", $"拉起调度引擎失败 ({act.ErrorCode}): {act.Message}", traceId);
            return OperationResult.Fail($"⚠ 自动拉起 {desc} 失败：{act.Message}\n👉 建议检查 BetterGI 窗口是否停留在弹窗/设置页，或在「检查与设置」打开详细日志查看。", act.ErrorCode, traceId);
        }

        // 等待心跳落盘并顺手补一次焦点聚焦
        var sw = Stopwatch.StartNew();
        string rtPath = System.IO.Path.Combine(bgiRoot, "User", "JsScript", "HudTimeScheduler", "runtime_state.json");
        DateTime sendUtc = DateTime.UtcNow.AddMilliseconds(-400);
        bool confirmed = false;
        int maxWait = act.Data?.Contains("冷启动") == true ? 7000 : 4500;
        while (sw.ElapsedMilliseconds < maxWait)
        {
            await Task.Delay(280).ConfigureAwait(false);
            if (System.IO.File.Exists(rtPath) && System.IO.File.GetLastWriteTimeUtc(rtPath) >= sendUtc)
            {
                confirmed = true;
                _ = _driver.EnsureGenshinFocusedAsync(bgiRoot, preferChild);
                break;
            }
        }

        _logger.Info("Orchestrator", $"拉起成功 ({act.Data}, heartbeat={confirmed}) -> {desc}", traceId);
        return OperationResult.Success(
            confirmed
                ? $"✅ 已开跑 {desc}（{act.Data}，已确认引擎心跳并聚焦原神）！"
                : $"🚀 已触发启动 {desc}（{act.Data}，可能正在启动游戏/加载中，稍后可发「状态」或「截屏」确认）。",
            traceId);
    }

    private Dictionary<string, object> BuildStageCommandDict(string bgiRoot, FarmStage s, List<string> routes, string? detectedPartyMembers, bool enableBagSync)
    {
        string bagSyncItem = NahidaBagSyncAdvisor.ResolveBagSyncItemName(
            bgiRoot, s, routes, enableBagSync, detectedPartyMembers);
        return new Dictionary<string, object>
        {
            ["taskKind"] = string.IsNullOrWhiteSpace(s.TaskKind) ? FarmTaskKinds.Pathing : s.TaskKind,
            ["soloTaskName"] = s.SoloTaskName ?? string.Empty,
            ["inventoryItemNames"] = s.InventoryItemNames ?? new List<string>(),
            ["groupName"] = s.GroupName,
            ["sourceKey"] = s.SourceKey ?? string.Empty,
            ["durationMinutes"] = Math.Max(0, s.DurationMinutes),
            ["targetItemName"] = s.TargetItemName ?? string.Empty,
            ["targetItemCount"] = Math.Max(0, s.TargetItemCount),
            ["bagSyncItemName"] = bagSyncItem,
            ["bagSyncInterval"] = 5,
            ["partyName"] = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(s.PartyName),
            ["domainName"] = s.DomainName ?? string.Empty,
            ["roundCount"] = Math.Max(0, s.RoundCount),
            ["sundaySelectedValue"] = s.SundaySelectedValue > 0 ? s.SundaySelectedValue.ToString() : string.Empty,
            ["autoArtifactSalvage"] = s.AutoArtifactSalvage,
            ["allowFragileResin"] = s.AllowFragileResin,
            ["leyLineType"] = s.LeyLineType ?? string.Empty,
            ["leyLineCountry"] = string.IsNullOrWhiteSpace(s.LeyLineCountry) ? "蒙德" : s.LeyLineCountry,
            ["friendshipPartyName"] = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(s.FriendshipPartyName),
            ["bossName"] = s.BossName ?? string.Empty,
            ["routes"] = routes
        };
    }
}
