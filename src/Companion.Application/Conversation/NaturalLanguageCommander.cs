using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Companion.Application.Diagnostics;
using Companion.Application.Operations;
using Companion.Application.Orchestration;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Knowledge;
using Companion.Core.Nlu;
using Companion.Core.Operations;
using Companion.Core.Scheduling;
using Companion.Core.StateMachine;

namespace Companion.Application.Conversation;

/// <summary>
/// 交互按钮定义（供 QQ 按钮卡片和主控台沙盒展示复用）
/// </summary>
public sealed record ActionButton(string Label, string Command, bool EnterImmediately = true);

/// <summary>
/// 统一自然语言执行回复（同时供 QQ 机器人和主控台「指令沙盒」使用！）
/// </summary>
public sealed class CommandReply
{
    public string Text { get; set; } = string.Empty;
    public byte[]? ImageJpegBytes { get; set; }
    public string? ImageCaption { get; set; }
    public List<List<ActionButton>>? ButtonRows { get; set; }
    public NluResolutionReport? NluReport { get; set; }
}

/// <summary>
/// 统一对话指令执行器：
/// 串行互斥（Bug-12）+ AsyncLocal 秒回执 + 4 阶段 NLU 管道 + 12 分钟上下文过期 + 冷却拦截确认 + AI 大模型兜底！
/// </summary>
public sealed partial class NaturalLanguageCommander
{
    private readonly CommandOrchestrator _orchestrator;
    private readonly ITargetCatalogProvider _catalog;
    private readonly IAccountVaultStore _vault;
    private readonly ICooldownStore _cooldowns;
    private readonly ISettingsStore _settings;
    private readonly IBgiAutomationDriver _driver;
    private readonly HealthDiagnosticsService _diagnostics;
    private readonly IAiIntentClient? _aiClient;
    private readonly IAuditLogger _logger;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly AsyncLocal<Func<string, Task>?> _progressAck = new();
    private readonly AsyncLocal<OperationSessionContext?> _activeSession = new();
    private readonly ConcurrentDictionary<string, SessionPendingContext> _sessions = new(StringComparer.OrdinalIgnoreCase);

    private OperationCoordinatorService? Operations => _orchestrator.Operations;
    private OperationSessionContext CurrentSession => _activeSession.Value ?? OperationSessionContext.QqPrivate();
    private SessionPendingContext CurrentCtx => _sessions.GetOrAdd(CurrentSession.SessionKey, _ => new SessionPendingContext());

    /// <summary>
    /// 跨端 04 会话隔离草案上下文：私聊 / 群聊 / 主控台分别维护独立待确认草案，并绑定目标账号与计划签名！
    /// </summary>
    private sealed class SessionPendingContext
    {
        public DateTime LastContextAt { get; set; } = DateTime.MinValue;
        public string BoundAccountKey { get; set; } = string.Empty;
        public string BoundPlanSignature { get; set; } = string.Empty;
        public List<TargetOption> PendingCandidates { get; set; } = new();
        public DispatchScheduleMode PendingScheduleMode { get; set; } = DispatchScheduleMode.Default;
        public int PendingDuration { get; set; }
        public int PendingCount { get; set; }
        public OperationGoalMode PendingGoalMode { get; set; } = OperationGoalMode.RoutesOnly;
        public TargetOption? PendingCooldownTarget { get; set; }
        public List<TargetOption> PendingCharBundle { get; set; } = new();
        public List<FarmStage> PendingPresetStages { get; set; } = new();
        public string PendingPresetTitle { get; set; } = string.Empty;
        public string PendingPresetSuffix { get; set; } = string.Empty;
        public List<string> PendingParties { get; set; } = new();
        public string PendingCharName { get; set; } = string.Empty;
        public string LastDiscussedMaterial { get; set; } = string.Empty;
        public FarmPlan? PendingCollisionPlan { get; set; }
        public string PendingCollisionSummary { get; set; } = string.Empty;
        public string PendingCollisionPrefix { get; set; } = string.Empty;
        public string PendingCollisionSuffix { get; set; } = string.Empty;
        public List<string> PendingAiCommands { get; } = new();
        public DateTime PendingAiCreatedAt { get; set; } = DateTime.MinValue;
        public List<(string Role, string Content)> RecentHistory { get; } = new();

        public bool HasFreshContext => (DateTime.Now - LastContextAt).TotalMinutes <= 12;
        public bool HasAnyPending =>
            PendingAiCommands.Count > 0 || PendingCollisionPlan != null || PendingCooldownTarget != null ||
            PendingCandidates.Count > 0 || PendingCharBundle.Count > 0 || PendingPresetStages.Count > 0 || PendingParties.Count > 0;

        public void ClearPending()
        {
            PendingAiCommands.Clear();
            PendingAiCreatedAt = DateTime.MinValue;
            PendingCollisionPlan = null;
            PendingCollisionSummary = string.Empty;
            PendingCollisionPrefix = string.Empty;
            PendingCollisionSuffix = string.Empty;
            PendingCooldownTarget = null;
            PendingCandidates.Clear();
            PendingCharBundle.Clear();
            PendingPresetStages.Clear();
            PendingPresetTitle = string.Empty;
            PendingPresetSuffix = string.Empty;
            PendingParties.Clear();
            PendingCharName = string.Empty;
            PendingScheduleMode = DispatchScheduleMode.Default;
            PendingGoalMode = OperationGoalMode.RoutesOnly;
            BoundAccountKey = string.Empty;
            BoundPlanSignature = string.Empty;
            LastContextAt = DateTime.MinValue;
        }
    }

    private bool HasFreshContext => CurrentCtx.HasFreshContext;

    public NaturalLanguageCommander(
        CommandOrchestrator orchestrator,
        ITargetCatalogProvider catalog,
        IAccountVaultStore vault,
        ICooldownStore cooldowns,
        ISettingsStore settings,
        IBgiAutomationDriver driver,
        HealthDiagnosticsService diagnostics,
        IAuditLogger logger,
        IAiIntentClient? aiClient = null)
    {
        _orchestrator = orchestrator;
        _catalog = catalog;
        _vault = vault;
        _cooldowns = cooldowns;
        _settings = settings;
        _driver = driver;
        _diagnostics = diagnostics;
        _logger = logger;
        _aiClient = aiClient;
    }

    /// <summary>
    /// 仅做离线沙盒解析（不执行真实动作！供主控台「自然语言沙盒模拟器」实时测试任何一句话的拆解结果）
    /// </summary>
    public NluResolutionReport SimulateParse(string rawInput, OperationSessionContext? session = null)
    {
        var aliases = CollectKnownAliases();
        var ctx = _sessions.TryGetValue((session ?? OperationSessionContext.DesktopStudio).SessionKey, out var found) ? found : null;
        return IntentPipeline.Parse(rawInput, aliases, ctx is { HasFreshContext: true, HasAnyPending: true }, ctx is { HasFreshContext: true, PendingCooldownTarget: not null });
    }

    public Task<CommandReply> ExecuteAsync(string rawMessage, Func<string, Task>? onProgressAck = null, CancellationToken ct = default) =>
        ExecuteAsync(rawMessage, session: null, onProgressAck, ct);

    public async Task<CommandReply> ExecuteAsync(string rawMessage, OperationSessionContext? session, Func<string, Task>? onProgressAck = null, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        var prevAck = _progressAck.Value;
        var prevSession = _activeSession.Value;
        _progressAck.Value = onProgressAck;
        _activeSession.Value = session ?? OperationSessionContext.QqPrivate();
        try
        {
            var ctx = CurrentCtx;
            var stateBefore = _orchestrator.CurrentSnapshot;

            // 快捷口语处理：分账号「有无草神」与「挖矿/打怪/采集默认队伍」配置（严格按号隔离，立即生效并回报确认！）
            string? prefReply = TryHandleAccountPrefShortcut(rawMessage, stateBefore);
            if (!string.IsNullOrWhiteSpace(prefReply))
            {
                return new CommandReply
                {
                    Text = AppendFarmedProgressSummary(prefReply, stateBefore, _orchestrator.CurrentSnapshot)
                };
            }

            var aliases = CollectKnownAliases();
            bool hasPending = ctx.HasFreshContext && ctx.HasAnyPending;
            bool hasCdPending = ctx.HasFreshContext && ctx.PendingCooldownTarget != null;

            var report = IntentPipeline.Parse(rawMessage, aliases, hasPending, hasCdPending);
            _logger.Info("NLU", $"[{CurrentSession.SessionKey}] 收到指令 \"{PrivacySanitizer.SanitizeFreeText(rawMessage, 80)}\" -> {report.ExplainSummary}");

            // 实机 Bug #7 守卫：长段吐槽/Bug 记录绝不进 AI 兜底、绝不误判刷图！
            if (report.Slots.IsLongFeedbackOrNote)
            {
                string noteReply = "📝 已收到您的文字说明/问题反馈（系统已识别为非控制文本，未触发任何刷图或游戏操作）。";
                RecordConversationTurn(rawMessage, noteReply);
                return new CommandReply { Text = noteReply, NluReport = report };
            }

            // A01 安全护栏：明确否定指令直接拦截，零写端口调用，严禁掉入 AI 兜底或候选执行！
            if (report.Primary.Kind == IntentKind.NegatedAction || report.Slots.HasNegationBeforeAction)
            {
                Operations?.RecordDraftOrRejection(
                    "REJECTED",
                    $"拦截否定指令「{PrivacySanitizer.SanitizeFreeText(rawMessage, 32)}」",
                    CurrentSession,
                    stateBefore.CurrentAccount.AccountKey,
                    stateBefore.CurrentAccount.DisplayLabel,
                    "识别为明确否定指令，按安全护栏未执行任何刷图、换号、巡航或关机操作",
                    "如需中止当前任务请发「停止」，如需制定方案请说明具体目标",
                    isRejected: true);
                string negText = "已识别为明确否定指令，未执行任何刷图、养成、换号、巡航或关机操作。\n👉 如需中止当前任务或撤销已有预约，请直接发送「停止」「取消巡航」或「取消关机」。";
                RecordConversationTurn(rawMessage, negText);
                return new CommandReply { Text = negText, NluReport = report };
            }

            // E02 安全护栏：AI 大模型兜底仅可自动执行只读白名单；任何写操作/高危操作/偏好修改均须主人亲自确认，且禁止 AI 生成确认/取消元指令！
            if (report.Primary.Kind == IntentKind.Unknown && _settings.Current.AiBrainEnabled && _aiClient != null)
            {
                var snap = _orchestrator.CurrentSnapshot;
                var allTargets = _catalog.GetUnifiedTargets(snap.BgiRootPath);
                var relevantTargets = SelectMostRelevantTargetsForAi(rawMessage, allTargets, 25);
                var extraCtx = BuildAiAgentContext(snap);

                var (commands, naturalReply) = await _aiClient.TryTranslateAsync(
                    _settings.Current, rawMessage, snap, relevantTargets, aliases, ct, extraCtx).ConfigureAwait(false);
                if (commands is { Count: > 0 })
                {
                    var readOnlyReplies = new List<string>();
                    var pendingWriteCmds = new List<(string Cmd, string RiskTag)>();
                    byte[]? subImg = null;
                    string? subCap = null;
                    List<List<ActionButton>>? subBtns = null;
                    NluResolutionReport? lastSubReport = null;
                    bool includedStatusReport = false;

                    foreach (string cmd in commands.Take(5))
                    {
                        string trimmedCmd = (cmd ?? string.Empty).Trim();
                        if (string.IsNullOrWhiteSpace(trimmedCmd)) continue;

                        // 偏好快捷写入属于写操作，绝不绕过安全白名单直接生效！
                        if (IsAccountPrefShortcutCommand(trimmedCmd))
                        {
                            pendingWriteCmds.Add((trimmedCmd, "配置写入"));
                            continue;
                        }

                        // 解析 AI 子指令时强制 hasFreshPendingContext=false，彻底杜绝 AI 借用或确认主人已有待确认上下文！
                        var subReport = IntentPipeline.Parse(trimmedCmd, aliases, hasFreshPendingContext: false, hasPendingCooldownConfirm: false);
                        lastSubReport = subReport;
                        if (subReport.Intents.Count == 0 || subReport.Intents.Any(i => AiExecutionPolicy.IsForbiddenMetaIntent(i.Kind)))
                        {
                            _logger.Warn("AiGuard", $"已拦截 AI 输出的非法/元控制子指令：{PrivacySanitizer.SanitizeFreeText(trimmedCmd, 60)}");
                            continue;
                        }

                        // P0 共用授权门禁：无论是规则层还是 AI 兜底，只要原句或子句包含等待确认/咨询标记，绝不自动执行写动作！
                        bool userWithheldApproval = report.Slots.RequiresUserApproval || report.Slots.IsAdvisoryOrConsultation
                            || subReport.Slots.RequiresUserApproval || subReport.Slots.IsAdvisoryOrConsultation;
                        bool allReadOnly = subReport.Intents.All(AiExecutionPolicy.IsReadOnlyAllowedForAi);
                        if (allReadOnly)
                        {
                            if (subReport.Intents.Any(i => i.Kind is IntentKind.Status or IntentKind.Menu or IntentKind.QueryTodayDomains or IntentKind.QueryRecentOperation))
                                includedStatusReport = true;
                            var subReply = await DispatchIntentsAsync(subReport, ct).ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(subReply.Text)) readOnlyReplies.Add(subReply.Text);
                            if (subReply.ImageJpegBytes != null) { subImg = subReply.ImageJpegBytes; subCap = subReply.ImageCaption; }
                            if (subReply.ButtonRows != null) subBtns = subReply.ButtonRows;
                        }
                        else
                        {
                            string riskTag = userWithheldApproval
                                ? "待授权"
                                : (subReport.Intents.Any(i => AiExecutionPolicy.IsHighImpactIntent(i.Kind)) ? "高风险" : "写操作");
                            pendingWriteCmds.Add((trimmedCmd, riskTag));
                        }
                    }

                    if (pendingWriteCmds.Count > 0)
                    {
                        ClearPendingContext();
                        ctx.PendingAiCommands.AddRange(pendingWriteCmds.Select(x => x.Cmd));
                        ctx.PendingAiCreatedAt = DateTime.Now;
                        ctx.BoundAccountKey = snap.CurrentAccount.AccountKey;
                        ctx.LastContextAt = DateTime.Now;

                        var confirmSb = new StringBuilder();
                        confirmSb.AppendLine("🛡️ AI 安全确认门禁（当前未执行以下写操作）：");
                        confirmSb.AppendLine($"• 目标账号：{snap.CurrentAccount.DisplayLabel} ({snap.CurrentAccount.MaskedUid})");
                        for (int i = 0; i < pendingWriteCmds.Count; i++)
                        {
                            confirmSb.AppendLine($"  {i + 1}. [{pendingWriteCmds[i].RiskTag}] {pendingWriteCmds[i].Cmd}");
                        }
                        confirmSb.Append("👉 请核对无误后在当前会话亲自回复「确认」执行，或回复「取消」放弃（5 分钟内有效，切号自动失效）。");
                        readOnlyReplies.Add(confirmSb.ToString());
                        subBtns ??= new List<List<ActionButton>>
                        {
                            new() { new("确认执行", "确认"), new("取消", "取消") }
                        };
                    }

                    if (readOnlyReplies.Count > 0 || subImg != null)
                    {
                        string combined = string.Join("\n\n", readOnlyReplies);
                        if (!includedStatusReport && pendingWriteCmds.Count == 0 && !string.IsNullOrWhiteSpace(combined))
                        {
                            combined = AppendFarmedProgressSummary(combined, stateBefore, _orchestrator.CurrentSnapshot);
                        }
                        RecordConversationTurn(rawMessage, combined);
                        return new CommandReply
                        {
                            Text = combined,
                            ImageJpegBytes = subImg,
                            ImageCaption = subCap,
                            ButtonRows = subBtns,
                            NluReport = lastSubReport ?? report
                        };
                    }
                }
                if (!string.IsNullOrWhiteSpace(naturalReply))
                {
                    string aiText = AppendFarmedProgressSummary(naturalReply, stateBefore, _orchestrator.CurrentSnapshot);
                    RecordConversationTurn(rawMessage, aiText);
                    return new CommandReply
                    {
                        Text = aiText,
                        NluReport = report
                    };
                }
            }

            var reply = await DispatchIntentsAsync(report, ct).ConfigureAwait(false);
            reply.NluReport = report;

            // 手机端执行控制/换号动作后，附带紧凑 2 行进度与收获速览（纯查询/咨询方案/首单回执/配置/菜单类不刷屏，避免首单回执附带无意义的宿主 0/1！）
            bool skipFooter = report.Intents.Any(i => i.Kind is
                IntentKind.Status or IntentKind.Menu or IntentKind.BrowseCatalog or IntentKind.QueryQueue or
                IntentKind.ListCooldowns or IntentKind.ListAccounts or IntentKind.QueryCharacterBuild or IntentKind.QueryWeaponBuild or
                IntentKind.QueryWhoUsesMaterial or IntentKind.QueryCombatStrategy or IntentKind.RunHealthDiagnostics or
                IntentKind.SetAutoReport or IntentKind.QueryTodayDomains or IntentKind.QueryRecentOperation or
                IntentKind.ConsultDelegationPlan or IntentKind.ModifyDelegationStage or IntentKind.GreetingOrOnboarding or
                IntentKind.QueryModifyStatus or IntentKind.SubscribeOperationResult or IntentKind.ResumeOperationShortfall or
                IntentKind.FarmStart or IntentKind.FarmEnqueue or IntentKind.FarmInterrupt or IntentKind.Unknown);
            if (!skipFooter && !string.IsNullOrWhiteSpace(reply.Text))
            {
                reply.Text = AppendFarmedProgressSummary(reply.Text, stateBefore, _orchestrator.CurrentSnapshot);
            }
            RecordConversationTurn(rawMessage, reply.Text);
            return reply;
        }
        finally
        {
            _progressAck.Value = prevAck;
            _activeSession.Value = prevSession;
            _lock.Release();
        }
    }

    private async Task<CommandReply> DispatchIntentsAsync(NluResolutionReport report, CancellationToken ct)
    {
        var state = _orchestrator.CurrentSnapshot;
        var replies = new List<string>();
        byte[]? imgBytes = null;
        string? imgCaption = null;
        List<List<ActionButton>>? buttons = null;

        foreach (var intent in report.Intents)
        {
            var slots = intent.Slots;
            switch (intent.Kind)
            {
                case IntentKind.Menu:
                    return new CommandReply { Text = BuildContextualMenu(state, report.RawInput), ButtonRows = BuildQuickButtons(state) };

                case IntentKind.GreetingOrOnboarding:
                    return BuildOnboardingReply(state, report.RawInput);

                case IntentKind.Status:
                    replies.Add(BuildStatusReport(state, report.RawInput));
                    buttons ??= BuildQuickButtons(state);
                    break;

                case IntentKind.Screenshot:
                    var (jpg, cap) = await _driver.CaptureScreenshotAsync(IntPtr.Zero, _settings.Current.QqMaskScreenshotUid).ConfigureAwait(false);
                    imgBytes = jpg;
                    imgCaption = cap;
                    if (jpg == null) replies.Add($"⚠ {cap}");
                    else if (report.Intents.Count == 1) replies.Add($"📸 {cap}");
                    break;

                case IntentKind.Pause:
                case IntentKind.Resume:
                    var pr = await _orchestrator.SetPauseStateAsync(intent.Kind == IntentKind.Pause, CurrentSession.SourceChannel).ConfigureAwait(false);
                    replies.Add(pr.Ok ? pr.Message : $"⚠ {pr.Message}");
                    break;

                case IntentKind.Stop:
                    var st = await _orchestrator.StopCurrentTaskAsync().ConfigureAwait(false);
                    replies.Add(st.Ok ? $"⏹ {st.Message}" : $"⚠ {st.Message}");
                    break;

                case IntentKind.ArmPauseAfterCurrent:
                    _orchestrator.ArmPauseAfterCurrent = true;
                    _orchestrator.ArmedGroupName = state.GroupName;
                    _orchestrator.ArmedBaselineCompleted = state.ThisRunCompletedCount;
                    replies.Add($"⏳ 已预约：当前这条路线（{state.CurrentTaskName}）跑完交界瞬间自动暂停！");
                    break;

                case IntentKind.SkipStage:
                    replies.Add(_orchestrator.SkipCurrentStage().Message);
                    break;

                case IntentKind.ResumeInterruptedStack:
                    replies.Add(_orchestrator.ResumeInterruptedStack().Message);
                    break;

                case IntentKind.UndoLastCommand:
                    replies.Add(_orchestrator.UndoLastCommand().Message);
                    break;

                case IntentKind.ClearQueue:
                    replies.Add(_orchestrator.ClearQueue().Message);
                    break;

                case IntentKind.QueryQueue:
                    Operations?.SaveQueuePresentation(CurrentSession.SessionKey, state);
                    replies.Add(BuildQueueReport(state));
                    buttons ??= new()
                    {
                        new() { new("📊 状态", "状态"), new("⏭ 跳过当前", "下一段"), new("↩ 撤回待生效", "撤回"), new("🗑 清空排队", "清空排队") }
                    };
                    break;

                case IntentKind.RemoveQueueAt:
                    int reqOneBased = (slots.QueueRemoveIndex ?? 0) + 1;
                    if (Operations != null)
                    {
                        var resolved = Operations.ResolveRemovalFromPresentation(CurrentSession.SessionKey, reqOneBased, state);
                        if (!resolved.Ok)
                        {
                            replies.Add($"⚠️ {resolved.ErrorMessage}");
                            break;
                        }
                        var rmRes = _orchestrator.RemoveQueueAt(resolved.ZeroBasedIndex, resolved.StageId);
                        replies.Add(rmRes.Ok
                            ? $"🗑 已请求删除排队任务【{resolved.TargetLabel}】（锁定 ID={resolved.StageId}，当前路线结束后生效）。"
                            : $"⚠️ {rmRes.Message}");
                    }
                    else
                    {
                        replies.Add(_orchestrator.RemoveQueueAt(slots.QueueRemoveIndex ?? 0).Message);
                    }
                    break;

                case IntentKind.QueryRecentOperation:
                    var qOp = slots.QueryOperationNumber.HasValue
                        ? Operations?.TryGetByNumber(slots.QueryOperationNumber.Value)
                        : Operations?.TryGetLatest(state.CurrentAccount.AccountKey);
                    replies.Add(Operations != null
                        ? Operations.QueryOperationReport(slots.QueryOperationNumber, state.CurrentAccount.AccountKey, state.CurrentAccount.DisplayLabel)
                        : "当前未启用本地任务结果账本，请发送「状态」查看实时情况。");
                    if (qOp != null) buttons ??= BuildOperationContextButtons(qOp);
                    break;

                case IntentKind.QueryModifyStatus:
                    replies.Add(Operations != null
                        ? Operations.QueryLatestModifyStatusReport(state.CurrentAccount.AccountKey)
                        : "当前未启用任务账本，无法查询改单确认状态。");
                    break;

                case IntentKind.SubscribeOperationResult:
                    var subReply = HandleSubscribeOperationResult(state);
                    replies.Add(subReply.Text);
                    if (subReply.ButtonRows != null) buttons ??= subReply.ButtonRows;
                    break;

                case IntentKind.ResumeOperationShortfall:
                    replies.Add(await HandleResumeOperationShortfallAsync(state, slots.QueryOperationNumber).ConfigureAwait(false));
                    break;

                case IntentKind.ConsultDelegationPlan:
                    replies.Add(HandleConsultDelegationPlan(state, slots));
                    break;

                case IntentKind.ModifyDelegationStage:
                    replies.Add(await HandleModifyDelegationStageAsync(state, slots).ConfigureAwait(false));
                    break;

                case IntentKind.SwitchParty:
                    await SendProgressAckIfSlowAsync($"收到，正在为你切换队伍【{slots.PartyName}】...").ConfigureAwait(false);
                    var sp = await _orchestrator.SwitchPartyAsync(slots.PartyName!, CurrentSession).ConfigureAwait(false);
                    replies.Add(sp.Message);
                    break;

                case IntentKind.SetTimerPause:
                    int mins = slots.TimerPauseMinutes ?? 0;
                    _orchestrator.TimerPauseDeadline = mins > 0 ? DateTime.Now.AddMinutes(mins) : null;
                    string clockNote = slots.StopAtClockTime.HasValue ? $"（约 {slots.StopAtClockTime:MM-dd HH:mm}）" : "";
                    replies.Add(mins > 0 ? $"⏱ 已设定：{mins} 分钟后{clockNote}自动暂停挂机！" : "⏱ 已取消定时自动暂停。");
                    break;

                case IntentKind.SetPostPowerAction:
                    var requestedPower = slots.PostPowerAction ?? PostCompletionPowerAction.None;
                    _orchestrator.SetPendingPowerAction(requestedPower, boundRunId: state.EngineRunId);
                    replies.Add(requestedPower switch
                    {
                        PostCompletionPowerAction.Shutdown => "已预约：当前运行任务正常完成后 30 秒倒计时关机（人工停止或新开任务将自动取消）。",
                        PostCompletionPowerAction.Hibernate => "已预约：当前运行任务正常完成后 30 秒倒计时休眠（人工停止或新开任务将自动取消）。",
                        _ => "已取消任务完成后的电源动作并清空任何进行中的倒计时。"
                    });
                    break;

                case IntentKind.SetAutoReport:
                    int repMin = Math.Clamp(slots.AutoReportIntervalMinutes ?? 0, 0, 240);
                    _settings.Current.QqAutoReportIntervalMinutes = repMin;
                    _settings.Save();
                    replies.Add(repMin > 0
                        ? $"已开启定时进度播报：挂机期间每隔 {repMin} 分钟自动汇报一次进度与收获。"
                        : "已关闭定时进度播报（任务全部完成或出现异常时仍会主动通知）。");
                    break;

                case IntentKind.BrowseCatalog:
                    replies.Add(HandleBrowseCatalog(state.BgiRootPath, slots.FarmTargetQuery));
                    break;

                case IntentKind.ListAccounts:
                    replies.Add(BuildAccountListText(state));
                    break;

                case IntentKind.SaveAccountAlias:
                    var up = _vault.UpdateAlias(slots.AliasSelector!, slots.AliasNewName!, _settings.Current.AccountAliases);
                    if (up.Ok) _settings.Save();
                    replies.Add(up.Message);
                    break;

                case IntentKind.LogoutToNoAccountStandby:
                    await SendProgressAckIfSlowAsync("收到，正在停稳任务并安全关闭原神进入空号待命...").ConfigureAwait(false);
                    var lo = await _orchestrator.EnterNoAccountStandbyAsync().ConfigureAwait(false);
                    replies.Add(lo.Message);
                    buttons = new() { new() { new("🔄 改刷另一个号", "换号"), new("🔑 换回我的号", "换回我的号") } };
                    break;

                case IntentKind.EnterRestorePrimaryAccount:
                    await SendProgressAckIfSlowAsync("收到，正在自动切回原号并拉起原神恢复挂机...").ConfigureAwait(false);
                    var en = await _orchestrator.RestorePrimaryAccountAsync().ConfigureAwait(false);
                    replies.Add(en.Message);
                    break;

                case IntentKind.SwitchAccount:
                    await SendProgressAckIfSlowAsync("收到，正在保存旧号断点并全自动切换账号重启原神...").ConfigureAwait(false);
                    string targetAccKey = ResolveTargetAccountKeyForSwitch(state, slots);
                    FarmPlan? overridePlan = ResolvePlanFromSlots(state.BgiRootPath, slots, targetAccKey, out string? unresolvedNote);
                    if (!string.IsNullOrWhiteSpace(unresolvedNote))
                    {
                        replies.Add(unresolvedNote);
                        break;
                    }
                    var swRes = await _orchestrator.SwitchAccountFromVaultAsync(slots.PcTargetSwitchOther ? null : slots.PcTargetAccountQuery, overridePlan).ConfigureAwait(false);
                    replies.Add(swRes.Message);
                    break;

                case IntentKind.FarmStart:
                case IntentKind.FarmInterrupt:
                case IntentKind.FarmEnqueue:
                    replies.Add(await HandleFarmIntentAsync(state, intent.Kind, slots).ConfigureAwait(false));
                    break;

                case IntentKind.LaunchOneDragon:
                    await SendProgressAckIfSlowAsync("收到，正在启动 BetterGI 一条龙...").ConfigureAwait(false);
                    var od = await _orchestrator.LaunchOneDragonAsync(slots.OneDragonConfig ?? "默认配置").ConfigureAwait(false);
                    replies.Add(od.Message);
                    break;

                case IntentKind.CheckInventory:
                    replies.Add(await HandleInventoryAsync(state, slots.FarmTargetQuery).ConfigureAwait(false));
                    break;

                case IntentKind.QueryCharacterBuild:
                    replies.Add(await HandleCharacterBuildAsync(state, slots.FarmTargetQuery ?? "", slots.AutoExecuteCharacterBuild, slots.ScheduleMode).ConfigureAwait(false));
                    break;

                case IntentKind.QueryWeaponBuild:
                    replies.Add(await HandleWeaponBuildAsync(state, slots.FarmTargetQuery ?? "", slots.AutoExecuteCharacterBuild, slots.ScheduleMode).ConfigureAwait(false));
                    break;

                case IntentKind.QueryWhoUsesMaterial:
                    string matQ = slots.FarmTargetQuery ?? "";
                    var charUsers = CharacterMaterialCatalog.FindCharactersUsingMaterial(matQ);
                    var weaponUsers = WeaponMaterialCatalog.FindWeaponsUsingMaterial(matQ);
                    if (charUsers.Count == 0 && weaponUsers.Count == 0)
                    {
                        replies.Add($"暂未查到使用「{matQ}」的角色或武器突破记录。");
                    }
                    else
                    {
                        var whoSb = new StringBuilder();
                        whoSb.AppendLine($"🔍 使用【{matQ}】的养成清单：");
                        if (charUsers.Count > 0)
                            whoSb.AppendLine($"• 角色（{charUsers.Count} 位）：{string.Join("、", charUsers.Select(u => u.Name))}");
                        if (weaponUsers.Count > 0)
                            whoSb.AppendLine($"• 武器（{weaponUsers.Count} 把）：{string.Join("、", weaponUsers.Select(w => w.Name))}");
                        replies.Add(whoSb.ToString().TrimEnd());
                    }
                    break;

                case IntentKind.ListCooldowns:
                    var cds = _cooldowns.GetActiveCooldowns(state.CurrentAccount.AccountKey);
                    replies.Add(cds.Count == 0
                        ? "✅ 当前账号暂无处于刷新冷却中的特产/矿石，随时可刷！"
                        : "🧊 当前账号冷却中清单：\n" + string.Join("\n", cds.Select(c => $"• {c.GroupName}（剩 {c.RemainingText}，{c.ReadyAt:MM-dd HH:mm} 刷新）")));
                    break;

                case IntentKind.ClearCooldown:
                    bool cleared = _cooldowns.ClearCooldown(state.CurrentAccount.AccountKey, slots.FarmTargetQuery);
                    replies.Add(cleared ? "✅ 已重置对应冷却记忆，现在可以直接开刷！" : "ℹ 未找到匹配的冷却记录。");
                    break;

                case IntentKind.QueryCombatStrategy:
                    replies.Add(BuildCombatStrategySummary(state));
                    break;

                case IntentKind.RunHealthDiagnostics:
                    var items = _diagnostics.RunFullCheck(state);
                    replies.Add("🩺 系统一键健康体检：\n" + string.Join("\n", items.Select(i => $"{(i.IsHealthy ? "✅" : "⚠️")} {i.Title}：{i.Detail}")));
                    break;

                case IntentKind.QueryAccountWho:
                    replies.Add($"👤 当前挂机账号：【{state.CurrentAccount.DisplayLabel}】（UID: {state.CurrentAccount.MaskedUid}）\n状态：{state.PhaseDisplayName}");
                    break;

                case IntentKind.QueryEta:
                    replies.Add(state.EstimatedRemainingMinutes.HasValue
                        ? $"⏱ 当前【{state.GroupName}】进度 {state.CompletedTasks}/{state.TotalTasks}，预计还需约 {Math.Max(1, (int)Math.Ceiling(state.EstimatedRemainingMinutes.Value))} 分钟完成。"
                        : $"ℹ 当前状态为【{state.PhaseDisplayName}】，暂无法估算剩余完成时间。");
                    break;

                case IntentKind.QuerySingleLootCount:
                    string qItem = slots.FarmTargetQuery ?? "";
                    int todayCnt = state.AccountTodayLoot.Where(l => l.Name.Contains(qItem, StringComparison.OrdinalIgnoreCase)).Sum(l => l.Count);
                    replies.Add($"🎒 本号今日【{qItem}】累计拾取：{todayCnt} 个。");
                    break;

                case IntentKind.ConfirmPending:
                    replies.Add(await HandleConfirmPendingAsync(state, slots.ScheduleMode).ConfigureAwait(false));
                    break;

                case IntentKind.CancelPending:
                    ClearPendingContext();
                    replies.Add("好的，已取消刚才的待确认操作。");
                    break;

                case IntentKind.SelectCandidateNumber:
                    replies.Add(await HandleCandidateSelectionAsync(state, slots.SelectedCandidateNumber ?? 1).ConfigureAwait(false));
                    break;

                case IntentKind.QueryTodayDomains:
                    replies.Add(GenshinKnowledgeGraph.GetTodayOpenSummary(serverRegion: GetActiveServerRegion(state), isAllDomainsOpenEvent: IsDomainAllOpenActive()));
                    break;

                case IntentKind.ClaimDailyRewards:
                    var claimPlan = new FarmPlan
                    {
                        StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                        Stages = new() { new() { TaskKind = FarmTaskKinds.ClaimDaily, GroupName = "领取历练点奖励", SourceKey = "claim:daily" } }
                    };
                    replies.Add(await DispatchPlanWithCollisionGuardAsync(state, claimPlan, slots.ScheduleMode).ConfigureAwait(false));
                    break;

                case IntentKind.RunAutoStygian:
                    var stygPlan = new FarmPlan
                    {
                        StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                        Stages = new() { new() { TaskKind = FarmTaskKinds.AutoStygian, GroupName = "幽境危战", SourceKey = "stygian:auto" } }
                    };
                    replies.Add(await DispatchPlanWithCollisionGuardAsync(state, stygPlan, slots.ScheduleMode).ConfigureAwait(false));
                    break;

                case IntentKind.StartMultiAccountAutopilot:
                    var powerAction = slots.PostPowerAction ?? PostCompletionPowerAction.None;
                    var apRes = _orchestrator.StartMultiAccountAutopilot(slots.AutopilotMode ?? "一条龙", powerAction);
                    replies.Add(apRes.Message);
                    break;

                case IntentKind.CancelMultiAccountAutopilot:
                    replies.Add(_orchestrator.CancelMultiAccountAutopilot().Message);
                    break;

                default:
                    replies.Add(await HandleSmartUnknownFallbackAsync(state, report.RawInput).ConfigureAwait(false));
                    break;
            }
        }

        return new CommandReply
        {
            Text = string.Join("\n\n", replies.Where(r => !string.IsNullOrWhiteSpace(r))),
            ImageJpegBytes = imgBytes,
            ImageCaption = imgCaption,
            ButtonRows = buttons
        };
    }

    private static DispatchScheduleMode ResolveEffectiveScheduleMode(IntentKind mode, DispatchScheduleMode slotMode)
    {
        if (slotMode != DispatchScheduleMode.Default) return slotMode;
        return mode switch
        {
            IntentKind.FarmEnqueue => DispatchScheduleMode.Enqueue,
            IntentKind.FarmInterrupt => DispatchScheduleMode.Interrupt,
            _ => DispatchScheduleMode.Default
        };
    }

    /// <summary>
    /// 全局防任务冲撞保护闸门：
    /// 1. 显式排队/插队 -> 0 冲撞安全排入队尾或压栈插队；
    /// 2. 显式替换或当前空闲/待命 -> 立即执行；
    /// 3. 当前正在运行任务且新指令未显式说明执行时机 -> 绝不擅自顶掉！拦截暂存并给出 1.排队 / 2.插队 / 3.替换 单指决策。
    /// </summary>
    private async Task<string> DispatchPlanWithCollisionGuardAsync(
        SessionSnapshot state,
        FarmPlan plan,
        DispatchScheduleMode scheduleMode,
        string? successPrefix = null,
        string? successSuffix = null,
        string? followUpNativeTarget = null,
        bool followUpIsPulonia = false,
        int scopedAutoReportMinutes = 0,
        bool notifyOnComplete = false)
    {
        string planSummary = string.Join(" → ", plan.Stages.Select(s => s.GroupName));

        bool isBusyOrPaused = state.IsActivelyWorking || state.Phase == SessionRunPhase.Paused;
        if (scheduleMode == DispatchScheduleMode.Default && isBusyOrPaused)
        {
            return ArmCollisionConfirm(state, plan, planSummary, successPrefix, successSuffix);
        }

        var res = await _orchestrator.DispatchFarmPlanAsync(
            plan,
            isInterrupt: scheduleMode == DispatchScheduleMode.Interrupt,
            isEnqueue: scheduleMode == DispatchScheduleMode.Enqueue,
            requireExplicitModeWhenBusy: scheduleMode == DispatchScheduleMode.Default,
            session: CurrentSession,
            followUpNativeTarget: followUpNativeTarget,
            followUpIsPulonia: followUpIsPulonia,
            scopedAutoReportMinutes: scopedAutoReportMinutes,
            notifyOnComplete: notifyOnComplete).ConfigureAwait(false);

        if (!res.Ok && string.Equals(res.ErrorCode, "BUSY_COLLISION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            // A02 修复：获锁前到锁内期间另一入口恰好启动了任务，自动无缝转入防冲撞三选一确认，绝不覆盖！
            return ArmCollisionConfirm(_orchestrator.CurrentSnapshot, plan, planSummary, successPrefix, successSuffix);
        }

        string text = res.Message;
        if (res.Ok && !string.IsNullOrWhiteSpace(successPrefix)) text = $"{successPrefix}\n{text}";
        if (res.Ok && !string.IsNullOrWhiteSpace(successSuffix)) text = $"{text}{successSuffix}";
        return text;
    }

    private string ArmCollisionConfirm(SessionSnapshot state, FarmPlan plan, string planSummary, string? successPrefix, string? successSuffix)
    {
        var ctx = CurrentCtx;
        ClearPendingContext();
        ctx.PendingCollisionPlan = plan;
        ctx.PendingCollisionSummary = planSummary;
        ctx.PendingCollisionPrefix = successPrefix ?? string.Empty;
        ctx.PendingCollisionSuffix = successSuffix ?? string.Empty;
        ctx.BoundAccountKey = state.CurrentAccount.AccountKey;
        ctx.BoundPlanSignature = CommandOrchestrator.BuildPlanSignature(plan);
        ctx.LastContextAt = DateTime.Now;

        string curProg = state.TotalTasks > 0
            ? $"（{state.CompletedTasks}/{state.TotalTasks}）"
            : string.Empty;
        string stateDesc = state.Phase == SessionRunPhase.Paused ? "已暂停挂起" : "正在执行";
        return $"⚠️ 防冲撞保护：当前{stateDesc}【{state.GroupName}】{curProg}，为避免直接顶掉现有任务，请选择新任务【{planSummary}】的执行方式（12 分钟内仅本会话有效，切号自动失效）：\n" +
               "  1. 排队接力（推荐：当前任务跑完自动接着刷）\n" +
               "  2. 插队优先（冻结当前进度，新任务刷完自动恢复）\n" +
               "  3. 立即替换（中止当前任务，立刻改刷新任务）\n" +
               "回复「1 / 排队」「2 / 插队」「3 / 替换」，或回复「取消」保持现状。";
    }

    private async Task<string> HandleFarmIntentAsync(SessionSnapshot state, IntentKind mode, ExtractedSlots slots)
    {
        var ctx = CurrentCtx;
        var effMode = ResolveEffectiveScheduleMode(mode, slots.ScheduleMode);
        if (!string.IsNullOrWhiteSpace(slots.SoloTaskName))
        {
            var soloPlan = new FarmPlan
            {
                StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                Stages = new() { new() { GroupName = slots.SoloDisplayName ?? slots.SoloTaskName, TaskKind = FarmTaskKinds.Solo, SoloTaskName = slots.SoloTaskName } }
            };
            return await DispatchPlanWithCollisionGuardAsync(state, soloPlan, effMode).ConfigureAwait(false);
        }

        // 证据 6 & 9：把“单子跑着的时候每5分钟汇报一次”与“做完把结果发给我”透传到本张委托（绝不改全局设置！）
        int scopedRepMin = (slots.AutoReportScopeCurrentTaskOnly && slots.AutoReportIntervalMinutes.HasValue)
            ? slots.AutoReportIntervalMinutes.Value
            : 0;
        bool notifyDone = slots.NotifyOnCompleteRequested;

        // 支持一句多目标自动连刷（如「刷 慕风蘑菇 和 风车菊」「先刷 水晶块 30分钟 再刷 植绒草 50个」）
        if (slots.MultiFarmTargets is { Count: >= 2 })
        {
            return await ExecuteMultiFarmSegmentsAsync(state, effMode, slots.MultiFarmTargets, slots.FollowUpNativeGroup, slots.FollowUpIsPulonia, scopedRepMin, notifyDone).ConfigureAwait(false);
        }

        string query = slots.FarmTargetQuery ?? string.Empty;
        if (string.IsNullOrWhiteSpace(query) && ctx.HasFreshContext && !string.IsNullOrWhiteSpace(ctx.LastDiscussedMaterial))
            query = ctx.LastDiscussedMaterial;

        // 1. 优先走原神领域知识图谱：地脉花 -> 首领 BOSS -> 秘境副本（含凌晨 4 点换日、非开放日提醒与周日精准序号）
        var kLey = GenshinKnowledgeGraph.ResolveLeyLine(query);
        if (kLey != null)
        {
            string country = !string.IsNullOrWhiteSpace(slots.LeyLineCountry) ? slots.LeyLineCountry! : kLey.Country;
            var leyOpt = new TargetOption
            {
                GroupName = kLey.DisplayName,
                SourceKey = $"leyline:{kLey.LeyLineType}",
                Category = "地脉与首领",
                EnabledPathingCount = 1
            };
            ctx.LastDiscussedMaterial = kLey.DisplayName;
            ctx.LastContextAt = DateTime.Now;
            var stage = CommandOrchestrator.CreateStageFromTargetOption(leyOpt, 0, slots.TargetCount, leyLineCountry: country);
            var lPlan = new FarmPlan
            {
                ResumeFromBreakpoint = false,
                StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                Stages = new() { stage }
            };
            return await DispatchPlanWithCollisionGuardAsync(state, lPlan, effMode, successSuffix: "\n（已启用脆弱树脂保护：仅消耗原粹与浓缩树脂）").ConfigureAwait(false);
        }

        var kBoss = GenshinKnowledgeGraph.ResolveBoss(query);
        if (kBoss != null)
        {
            var bossOpt = new TargetOption
            {
                GroupName = kBoss.BossName,
                SourceKey = $"boss:{kBoss.BossName}",
                Category = "地脉与首领",
                Region = kBoss.Region,
                EnabledPathingCount = 1
            };
            ctx.LastDiscussedMaterial = kBoss.BossName;
            ctx.LastContextAt = DateTime.Now;
            var stage = CommandOrchestrator.CreateStageFromTargetOption(bossOpt, 0, slots.TargetCount);
            var bPlan = new FarmPlan
            {
                ResumeFromBreakpoint = false,
                StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                Stages = new() { stage }
            };
            return await DispatchPlanWithCollisionGuardAsync(state, bPlan, effMode, successSuffix: "\n（已启用脆弱树脂保护：仅消耗原粹与浓缩树脂）").ConfigureAwait(false);
        }

        var (kDomain, kSundayIdx, kOpenToday, kScheduleNote) = GenshinKnowledgeGraph.ResolveDomain(
            query, serverRegion: GetActiveServerRegion(state), isAllDomainsOpenEvent: IsDomainAllOpenActive());
        if (kDomain != null && !kOpenToday)
        {
            return $"{kScheduleNote}\n\n{GenshinKnowledgeGraph.GetTodayOpenSummary(serverRegion: GetActiveServerRegion(state), isAllDomainsOpenEvent: IsDomainAllOpenActive())}";
        }
        if (kDomain != null)
        {
            var domainOpt = new TargetOption
            {
                GroupName = kDomain.DomainName,
                SourceKey = $"domain:{kDomain.DomainName}",
                Category = "秘境副本",
                Region = kDomain.Region,
                EnabledPathingCount = 1
            };
            ctx.LastDiscussedMaterial = kDomain.DomainName;
            ctx.LastContextAt = DateTime.Now;
            var stage = CommandOrchestrator.CreateStageFromTargetOption(domainOpt, 0, slots.TargetCount, sundaySelectedValue: kSundayIdx);
            var dPlan = new FarmPlan
            {
                ResumeFromBreakpoint = false,
                StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                Stages = new() { stage }
            };
            string extraNote = string.IsNullOrWhiteSpace(kScheduleNote)
                ? "\n（已启用脆弱树脂保护：仅消耗原粹与浓缩树脂）"
                : $"\n（{kScheduleNote}；已启用脆弱树脂保护：仅消耗原粹与浓缩树脂）";
            return await DispatchPlanWithCollisionGuardAsync(state, dPlan, effMode, successSuffix: extraNote).ConfigureAwait(false);
        }

        var (exact, cands) = _catalog.ResolveTarget(state.BgiRootPath, query);
        if (exact != null)
        {
            ctx.LastDiscussedMaterial = exact.GroupName;
            ctx.LastContextAt = DateTime.Now;
            return await ExecuteResolvedTargetAsync(state, exact, effMode, slots.DurationMinutes, slots.TargetCount, bypassCooldown: false, slots.LeyLineCountry, slots.GoalMode, slots.FollowUpNativeGroup, slots.FollowUpIsPulonia, scopedRepMin, notifyDone).ConfigureAwait(false);
        }

        if (cands.Count > 0)
        {
            ClearPendingContext();
            ctx.PendingCandidates = cands.Take(8).ToList();
            ctx.PendingScheduleMode = effMode;
            ctx.PendingDuration = slots.DurationMinutes;
            ctx.PendingCount = slots.TargetCount;
            ctx.PendingGoalMode = slots.GoalMode;
            ctx.BoundAccountKey = state.CurrentAccount.AccountKey;
            ctx.LastContextAt = DateTime.Now;

            var sb = new StringBuilder();
            sb.AppendLine($"找到 {cands.Count} 个匹配目标，回复序号执行（12 分钟内有效）：");
            for (int i = 0; i < ctx.PendingCandidates.Count; i++)
                sb.AppendLine($"  {i + 1}. {ctx.PendingCandidates[i].DisplayText}");
            if (ctx.PendingCandidates.Count == 1) sb.Append("回复「1」「确认」「排队」或「插队」执行。");
            return sb.ToString();
        }

        return $"本地路线库暂未找到「{query}」的可用路线。\n👉 如刚安装 BetterGI，请先在主控台「任务排班」或「系统设置」点击「同步官方脚本库」下载路线后再重试；也可发「列出 特产」或「列出 怪物」浏览当前已有目标。";
    }

    private async Task<string> ExecuteMultiFarmSegmentsAsync(
        SessionSnapshot state,
        DispatchScheduleMode scheduleMode,
        IReadOnlyList<FarmTargetSegment> segments,
        string? followUpNativeTarget = null,
        bool followUpIsPulonia = false,
        int scopedAutoReportMinutes = 0,
        bool notifyOnComplete = false)
    {
        var stages = new List<FarmStage>();
        var skippedCooldown = new List<string>();
        var unresolved = new List<string>();

        foreach (var seg in segments.Take(6))
        {
            var (exact, cands) = _catalog.ResolveTarget(state.BgiRootPath, seg.TargetQuery);
            var chosen = exact ?? (cands.Count == 1 ? cands[0] : null);
            if (chosen == null)
            {
                unresolved.Add(seg.TargetQuery);
                continue;
            }
            if (_settings.Current.EnableCooldownGuard)
            {
                var (onCd, _, _) = _cooldowns.CheckCooldown(state.CurrentAccount.AccountKey, chosen.GroupName, chosen.Category);
                if (onCd)
                {
                    skippedCooldown.Add(chosen.GroupName);
                    continue;
                }
            }
            stages.Add(CommandOrchestrator.CreateStageFromTargetOption(chosen, seg.DurationMinutes, seg.TargetCount));
        }

        // 证据 2 修复：多目标下单时只要有任何指定材料缺少本机路线，绝不静默丢掉该项只跑一半！明确告知缺哪项并指引同步官方脚本库。
        if (unresolved.Count > 0)
        {
            string missingNames = string.Join("、", unresolved);
            string readyTip = stages.Count > 0
                ? $"\n（如果你只想先刷已有路线的项，可单独发送「刷 {stages[0].GroupName}{(stages[0].TargetItemCount > 0 ? $" {stages[0].TargetItemCount} 个" : "")}」）"
                : string.Empty;
            return $"本次连刷暂未启动：本机路线库暂缺【{missingNames}】的采集路线。\n👉 请先在电脑端「任务排班」或「系统设置」点击「同步官方脚本库」下载路线后再重试。{readyTip}";
        }

        if (stages.Count == 0)
        {
            var notes = new List<string>();
            if (skippedCooldown.Count > 0) notes.Add($"均在冷却中：{string.Join("、", skippedCooldown)}（可先「清冷却」或单独强刷）");
            return "本次连刷未启动：" + string.Join("；", notes);
        }

        var plan = new FarmPlan
        {
            ResumeFromBreakpoint = true,
            StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
            Stages = stages
        };
        var extra = new List<string>();
        if (skippedCooldown.Count > 0) extra.Add($"已自动跳过冷却中项：{string.Join("、", skippedCooldown)}");
        string suffix = extra.Count > 0 ? $"\n（{string.Join("；", extra)}）" : string.Empty;
        return await DispatchPlanWithCollisionGuardAsync(state, plan, scheduleMode, successSuffix: suffix, followUpNativeTarget: followUpNativeTarget, followUpIsPulonia: followUpIsPulonia, scopedAutoReportMinutes: scopedAutoReportMinutes, notifyOnComplete: notifyOnComplete).ConfigureAwait(false);
    }

    private string HandleBrowseCatalog(string bgiRoot, string? filter)
    {
        var items = _catalog.FilterByCategoryOrKeyword(bgiRoot, filter);
        if (items.Count == 0)
        {
            return $"目录「{filter}」暂无可用目标。若刚安装 BetterGI，可在主控台点击「同步脚本库」自动下载官方路线。";
        }
        var ctx = CurrentCtx;
        ClearPendingContext();
        ctx.PendingCandidates = items.Take(10).ToList();
        ctx.PendingScheduleMode = DispatchScheduleMode.Default;
        ctx.BoundAccountKey = _orchestrator.CurrentSnapshot.CurrentAccount.AccountKey;
        ctx.LastContextAt = DateTime.Now;

        var sb = new StringBuilder();
        sb.AppendLine($"目录「{filter}」（共 {items.Count} 项，展示前 {ctx.PendingCandidates.Count} 项，回复序号选择执行）：");
        for (int i = 0; i < ctx.PendingCandidates.Count; i++)
            sb.AppendLine($"  {i + 1}. {ctx.PendingCandidates[i].DisplayText}");
        return sb.ToString().TrimEnd();
    }

    private async Task<string> ExecuteResolvedTargetAsync(
        SessionSnapshot state,
        TargetOption target,
        DispatchScheduleMode scheduleMode,
        int durationMinutes,
        int targetCount,
        bool bypassCooldown,
        string? leyLineCountry = null,
        OperationGoalMode goalMode = OperationGoalMode.RoutesOnly,
        string? followUpNativeTarget = null,
        bool followUpIsPulonia = false,
        int scopedAutoReportMinutes = 0,
        bool notifyOnComplete = false)
    {
        if (target.IsWeaponTarget)
        {
            return await HandleWeaponBuildAsync(state, target.GroupName, autoExecute: true, scheduleMode).ConfigureAwait(false);
        }

        if (!bypassCooldown && _settings.Current.EnableCooldownGuard && !target.IsDomainTarget && !target.IsLeyLineTarget && !target.IsBossTarget && !target.IsJsScript && !target.IsNativeScriptGroup)
        {
            var (onCd, _, reason) = _cooldowns.CheckCooldown(state.CurrentAccount.AccountKey, target.GroupName, target.Category);
            if (onCd)
            {
                var ctx = CurrentCtx;
                ClearPendingContext();
                ctx.PendingCooldownTarget = target;
                ctx.PendingScheduleMode = scheduleMode;
                ctx.PendingDuration = durationMinutes;
                ctx.PendingCount = targetCount;
                ctx.PendingGoalMode = goalMode;
                ctx.BoundAccountKey = state.CurrentAccount.AccountKey;
                ctx.LastContextAt = DateTime.Now;
                Operations?.RecordDraftOrRejection("REJECTED", $"冷却拦截【{target.GroupName}】", CurrentSession, state.CurrentAccount.AccountKey, state.CurrentAccount.DisplayLabel, reason, "如仍需强刷请回复「确认」或「强刷」", isRejected: true);
                return $"🧊 防空跑提醒：{reason}\n👉 如果确认仍要强制刷取，请回复「确认」「强刷」或「排队」；否则回复「取消」。";
            }
        }

        var stage = CommandOrchestrator.CreateStageFromTargetOption(target, durationMinutes, targetCount, leyLineCountry: leyLineCountry, goalMode: goalMode);
        var plan = new FarmPlan
        {
            ResumeFromBreakpoint = true,
            StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
            Stages = new() { stage }
        };

        return await DispatchPlanWithCollisionGuardAsync(state, plan, scheduleMode, followUpNativeTarget: followUpNativeTarget, followUpIsPulonia: followUpIsPulonia, scopedAutoReportMinutes: scopedAutoReportMinutes, notifyOnComplete: notifyOnComplete).ConfigureAwait(false);
    }

}
