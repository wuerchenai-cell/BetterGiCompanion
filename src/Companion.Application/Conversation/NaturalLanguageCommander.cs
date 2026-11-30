using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Companion.Application.Diagnostics;
using Companion.Application.Orchestration;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Knowledge;
using Companion.Core.Nlu;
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
public sealed class NaturalLanguageCommander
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

    // 对话上下文记忆（统一 12 分钟 TTL，彻底解决 Bug-12 过期误触发！）
    private DateTime _lastContextAt = DateTime.MinValue;
    private List<TargetOption> _pendingCandidates = new();
    private DispatchScheduleMode _pendingScheduleMode = DispatchScheduleMode.Default;
    private int _pendingDuration;
    private int _pendingCount;
    private TargetOption? _pendingCooldownTarget;
    private List<TargetOption> _pendingCharBundle = new();
    private List<FarmStage> _pendingPresetStages = new();
    private string _pendingPresetTitle = string.Empty;
    private string _pendingPresetSuffix = string.Empty;
    private List<string> _pendingParties = new();
    private string _pendingCharName = string.Empty;
    private string _lastDiscussedMaterial = string.Empty;
    // 运行中防任务冲撞待确认计划（当正在执行任务且新指令未显式指定「排队/插队/替换」时拦截暂存，绝不擅自顶掉！）
    private FarmPlan? _pendingCollisionPlan;
    private string _pendingCollisionSummary = string.Empty;
    private string _pendingCollisionPrefix = string.Empty;
    private string _pendingCollisionSuffix = string.Empty;
    // L3 多轮上下文滑动窗口（保存最近 6 轮共 12 条消息，喂给大模型 Agent 做跨轮指代与多步规划）
    private readonly List<(string Role, string Content)> _recentHistory = new();

    private bool HasFreshContext => (DateTime.Now - _lastContextAt).TotalMinutes <= 12;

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
    public NluResolutionReport SimulateParse(string rawInput)
    {
        var aliases = CollectKnownAliases();
        return IntentPipeline.Parse(rawInput, aliases, HasFreshContext && HasAnyPending(), HasFreshContext && _pendingCooldownTarget != null);
    }

    public async Task<CommandReply> ExecuteAsync(string rawMessage, Func<string, Task>? onProgressAck = null, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        var prevAck = _progressAck.Value;
        _progressAck.Value = onProgressAck;
        try
        {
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
            bool hasPending = HasFreshContext && HasAnyPending();
            bool hasCdPending = HasFreshContext && _pendingCooldownTarget != null;

            var report = IntentPipeline.Parse(rawMessage, aliases, hasPending, hasCdPending);
            _logger.Info("NLU", $"收到指令 \"{rawMessage}\" -> {report.ExplainSummary}");

            // 若规则未命中且开启了 AI 大模型大脑，注入近 6 轮对话历史 + 动态检索 Top-25 真实目标 + 今日秘境日历 + 6 场景配队 + 冷却表！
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
                    var subTexts = new List<string>();
                    byte[]? subImg = null;
                    string? subCap = null;
                    List<List<ActionButton>>? subBtns = null;
                    NluResolutionReport? lastSubReport = null;
                    bool includedStatusReport = false;

                    foreach (string cmd in commands.Take(5))
                    {
                        string? subPref = TryHandleAccountPrefShortcut(cmd, _orchestrator.CurrentSnapshot);
                        if (!string.IsNullOrWhiteSpace(subPref))
                        {
                            subTexts.Add(subPref);
                            continue;
                        }
                        var subReport = IntentPipeline.Parse(cmd, aliases, HasFreshContext && HasAnyPending(), HasFreshContext && _pendingCooldownTarget != null);
                        lastSubReport = subReport;
                        if (subReport.Primary.Kind == IntentKind.Unknown) continue;
                        if (subReport.Intents.Any(i => i.Kind is IntentKind.Status or IntentKind.Menu or IntentKind.QueryTodayDomains)) includedStatusReport = true;
                        var subReply = await DispatchIntentsAsync(subReport, ct).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(subReply.Text)) subTexts.Add(subReply.Text);
                        if (subReply.ImageJpegBytes != null) { subImg = subReply.ImageJpegBytes; subCap = subReply.ImageCaption; }
                        if (subReply.ButtonRows != null) subBtns = subReply.ButtonRows;
                    }

                    if (subTexts.Count > 0 || subImg != null)
                    {
                        string combined = string.Join("\n\n", subTexts);
                        if (!includedStatusReport && !string.IsNullOrWhiteSpace(combined))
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

            // 手机端执行控制/刷图/换号动作后，附带紧凑 2 行进度与收获速览（纯查询/配置/菜单类不刷屏）
            bool skipFooter = report.Intents.Any(i => i.Kind is
                IntentKind.Status or IntentKind.Menu or IntentKind.BrowseCatalog or IntentKind.QueryQueue or
                IntentKind.ListCooldowns or IntentKind.ListAccounts or IntentKind.QueryCharacterBuild or IntentKind.QueryWeaponBuild or
                IntentKind.QueryWhoUsesMaterial or IntentKind.QueryCombatStrategy or IntentKind.RunHealthDiagnostics or
                IntentKind.SetAutoReport or IntentKind.QueryTodayDomains or IntentKind.Unknown);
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
                    return new CommandReply { Text = BuildContextualMenu(state), ButtonRows = BuildQuickButtons(state) };

                case IntentKind.Status:
                    replies.Add(BuildStatusReport(state));
                    buttons ??= BuildQuickButtons(state);
                    break;

                case IntentKind.Screenshot:
                    var (jpg, cap) = await _driver.CaptureScreenshotAsync(IntPtr.Zero).ConfigureAwait(false);
                    imgBytes = jpg;
                    imgCaption = cap;
                    if (jpg == null) replies.Add($"⚠ {cap}");
                    else if (report.Intents.Count == 1) replies.Add($"📸 {cap}");
                    break;

                case IntentKind.Pause:
                case IntentKind.Resume:
                    var pr = await _orchestrator.TogglePauseResumeAsync().ConfigureAwait(false);
                    replies.Add(pr.Ok ? (intent.Kind == IntentKind.Pause ? "⏸ 已发送暂停信号（F9）。" : "▶ 已发送恢复运行信号（F9）。") : $"⚠ {pr.Message}");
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
                    replies.Add(BuildQueueReport(state));
                    buttons ??= new()
                    {
                        new() { new("📊 状态", "状态"), new("⏭ 跳过当前", "下一段"), new("↩ 撤回待生效", "撤回"), new("🗑 清空排队", "清空排队") }
                    };
                    break;

                case IntentKind.RemoveQueueAt:
                    replies.Add(_orchestrator.RemoveQueueAt(slots.QueueRemoveIndex ?? 0).Message);
                    break;

                case IntentKind.SwitchParty:
                    await SendProgressAckIfSlowAsync($"收到，正在为你切换队伍【{slots.PartyName}】...").ConfigureAwait(false);
                    var sp = await _orchestrator.SwitchPartyAsync(slots.PartyName!).ConfigureAwait(false);
                    replies.Add(sp.Message);
                    break;

                case IntentKind.SetTimerPause:
                    int mins = slots.TimerPauseMinutes ?? 0;
                    _orchestrator.TimerPauseDeadline = mins > 0 ? DateTime.Now.AddMinutes(mins) : null;
                    string clockNote = slots.StopAtClockTime.HasValue ? $"（约 {slots.StopAtClockTime:MM-dd HH:mm}）" : "";
                    replies.Add(mins > 0 ? $"⏱ 已设定：{mins} 分钟后{clockNote}自动暂停挂机！" : "⏱ 已取消定时自动暂停。");
                    break;

                case IntentKind.SetPostPowerAction:
                    _orchestrator.PendingPowerAction = slots.PostPowerAction ?? PostCompletionPowerAction.None;
                    replies.Add(_orchestrator.PendingPowerAction switch
                    {
                        PostCompletionPowerAction.Shutdown => "已预约：全部任务完成后 30 秒倒计时关机。",
                        PostCompletionPowerAction.Hibernate => "已预约：全部任务完成后 30 秒倒计时休眠。",
                        _ => "已取消任务完成后的电源动作。"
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
                    FarmPlan? overridePlan = ResolvePlanFromSlots(state.BgiRootPath, slots, out string? unresolvedNote);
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
                    replies.Add(GenshinKnowledgeGraph.GetTodayOpenSummary());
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
        string? successSuffix = null)
    {
        string planSummary = string.Join(" → ", plan.Stages.Select(s => s.GroupName));

        if (scheduleMode == DispatchScheduleMode.Default && state.IsActivelyWorking)
        {
            ClearPendingContext();
            _pendingCollisionPlan = plan;
            _pendingCollisionSummary = planSummary;
            _pendingCollisionPrefix = successPrefix ?? string.Empty;
            _pendingCollisionSuffix = successSuffix ?? string.Empty;
            _lastContextAt = DateTime.Now;

            string curProg = state.TotalTasks > 0
                ? $"（{state.CompletedTasks}/{state.TotalTasks}）"
                : string.Empty;
            return $"⚠️ 防冲撞保护：当前正在执行【{state.GroupName}】{curProg}，为避免直接顶掉正在跑的任务，请选择新任务【{planSummary}】的执行方式（12 分钟内有效）：\n" +
                   "  1. 排队接力（推荐：当前任务跑完自动接着刷）\n" +
                   "  2. 插队优先（冻结当前进度，新任务刷完自动恢复）\n" +
                   "  3. 立即替换（中止当前任务，立刻改刷新任务）\n" +
                   "回复「1 / 排队」「2 / 插队」「3 / 替换」，或回复「取消」保持现状。";
        }

        var res = await _orchestrator.DispatchFarmPlanAsync(
            plan,
            isInterrupt: scheduleMode == DispatchScheduleMode.Interrupt,
            isEnqueue: scheduleMode == DispatchScheduleMode.Enqueue).ConfigureAwait(false);

        string text = res.Message;
        if (res.Ok && !string.IsNullOrWhiteSpace(successPrefix)) text = $"{successPrefix}\n{text}";
        if (res.Ok && !string.IsNullOrWhiteSpace(successSuffix)) text = $"{text}{successSuffix}";
        return text;
    }

    private async Task<string> HandleFarmIntentAsync(SessionSnapshot state, IntentKind mode, ExtractedSlots slots)
    {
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

        // 支持一句多目标自动连刷（如「刷 慕风蘑菇 和 风车菊」「先刷 水晶块 30分钟 再刷 植绒草 50个」）
        if (slots.MultiFarmTargets is { Count: >= 2 })
        {
            return await ExecuteMultiFarmSegmentsAsync(state, effMode, slots.MultiFarmTargets).ConfigureAwait(false);
        }

        string query = slots.FarmTargetQuery ?? string.Empty;
        if (string.IsNullOrWhiteSpace(query) && HasFreshContext && !string.IsNullOrWhiteSpace(_lastDiscussedMaterial))
            query = _lastDiscussedMaterial;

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
            _lastDiscussedMaterial = kLey.DisplayName;
            _lastContextAt = DateTime.Now;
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
            _lastDiscussedMaterial = kBoss.BossName;
            _lastContextAt = DateTime.Now;
            var stage = CommandOrchestrator.CreateStageFromTargetOption(bossOpt, 0, slots.TargetCount);
            var bPlan = new FarmPlan
            {
                ResumeFromBreakpoint = false,
                StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                Stages = new() { stage }
            };
            return await DispatchPlanWithCollisionGuardAsync(state, bPlan, effMode, successSuffix: "\n（已启用脆弱树脂保护：仅消耗原粹与浓缩树脂）").ConfigureAwait(false);
        }

        var (kDomain, kSundayIdx, kOpenToday, kScheduleNote) = GenshinKnowledgeGraph.ResolveDomain(query);
        if (kDomain != null && !kOpenToday)
        {
            return $"{kScheduleNote}\n\n{GenshinKnowledgeGraph.GetTodayOpenSummary()}";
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
            _lastDiscussedMaterial = kDomain.DomainName;
            _lastContextAt = DateTime.Now;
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
            _lastDiscussedMaterial = exact.GroupName;
            _lastContextAt = DateTime.Now;
            return await ExecuteResolvedTargetAsync(state, exact, effMode, slots.DurationMinutes, slots.TargetCount, bypassCooldown: false, slots.LeyLineCountry).ConfigureAwait(false);
        }

        if (cands.Count > 0)
        {
            ClearPendingContext();
            _pendingCandidates = cands.Take(8).ToList();
            _pendingScheduleMode = effMode;
            _pendingDuration = slots.DurationMinutes;
            _pendingCount = slots.TargetCount;
            _lastContextAt = DateTime.Now;

            var sb = new StringBuilder();
            sb.AppendLine($"找到 {cands.Count} 个匹配目标，回复序号执行（12 分钟内有效）：");
            for (int i = 0; i < _pendingCandidates.Count; i++)
                sb.AppendLine($"  {i + 1}. {_pendingCandidates[i].DisplayText}");
            if (_pendingCandidates.Count == 1) sb.Append("回复「1」「确认」「排队」或「插队」执行。");
            return sb.ToString();
        }

        return $"未找到目标「{query}」，发送「列出 特产」或「列出 怪物」可浏览全部可用目标。";
    }

    private async Task<string> ExecuteMultiFarmSegmentsAsync(
        SessionSnapshot state,
        DispatchScheduleMode scheduleMode,
        IReadOnlyList<FarmTargetSegment> segments)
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

        if (stages.Count == 0)
        {
            var notes = new List<string>();
            if (skippedCooldown.Count > 0) notes.Add($"均在冷却中：{string.Join("、", skippedCooldown)}（可先「清冷却」或单独强刷）");
            if (unresolved.Count > 0) notes.Add($"未识别：{string.Join("、", unresolved)}");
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
        if (unresolved.Count > 0) extra.Add($"未匹配项：{string.Join("、", unresolved)}");
        string suffix = extra.Count > 0 ? $"\n（{string.Join("；", extra)}）" : string.Empty;
        return await DispatchPlanWithCollisionGuardAsync(state, plan, scheduleMode, successSuffix: suffix).ConfigureAwait(false);
    }

    private string HandleBrowseCatalog(string bgiRoot, string? filter)
    {
        var items = _catalog.FilterByCategoryOrKeyword(bgiRoot, filter);
        if (items.Count == 0)
        {
            return $"目录「{filter}」暂无可用目标。若刚安装 BetterGI，可在主控台点击「同步脚本库」自动下载官方路线。";
        }
        ClearPendingContext();
        _pendingCandidates = items.Take(10).ToList();
        _pendingScheduleMode = DispatchScheduleMode.Default;
        _lastContextAt = DateTime.Now;

        var sb = new StringBuilder();
        sb.AppendLine($"目录「{filter}」（共 {items.Count} 项，展示前 {_pendingCandidates.Count} 项，回复序号选择执行）：");
        for (int i = 0; i < _pendingCandidates.Count; i++)
            sb.AppendLine($"  {i + 1}. {_pendingCandidates[i].DisplayText}");
        return sb.ToString().TrimEnd();
    }

    private async Task<string> ExecuteResolvedTargetAsync(
        SessionSnapshot state,
        TargetOption target,
        DispatchScheduleMode scheduleMode,
        int durationMinutes,
        int targetCount,
        bool bypassCooldown,
        string? leyLineCountry = null)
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
                ClearPendingContext();
                _pendingCooldownTarget = target;
                _pendingScheduleMode = scheduleMode;
                _pendingDuration = durationMinutes;
                _pendingCount = targetCount;
                _lastContextAt = DateTime.Now;
                return $"🧊 防空跑提醒：{reason}\n👉 如果确认仍要强制刷取，请回复「确认」「强刷」或「排队」；否则回复「取消」。";
            }
        }

        var stage = CommandOrchestrator.CreateStageFromTargetOption(target, durationMinutes, targetCount, leyLineCountry: leyLineCountry);
        var plan = new FarmPlan
        {
            ResumeFromBreakpoint = true,
            StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
            Stages = new() { stage }
        };

        return await DispatchPlanWithCollisionGuardAsync(state, plan, scheduleMode).ConfigureAwait(false);
    }

    private async Task<string> HandleConfirmPendingAsync(SessionSnapshot state, DispatchScheduleMode confirmMode)
    {
        if (_pendingCollisionPlan != null)
        {
            if (confirmMode == DispatchScheduleMode.Default)
            {
                return $"⚠️ 为防冲撞当前任务【{state.GroupName}】，请明确回复「1 / 排队」「2 / 插队」「3 / 替换」，或回复「取消」保持现状。";
            }
            var plan = _pendingCollisionPlan;
            string prefix = _pendingCollisionPrefix;
            string suffix = _pendingCollisionSuffix;
            ClearPendingContext();
            return await DispatchPlanWithCollisionGuardAsync(state, plan, confirmMode, prefix, suffix).ConfigureAwait(false);
        }
        if (_pendingCooldownTarget != null)
        {
            var t = _pendingCooldownTarget;
            var m = confirmMode != DispatchScheduleMode.Default ? confirmMode : _pendingScheduleMode;
            int d = _pendingDuration, c = _pendingCount;
            ClearPendingContext();
            return await ExecuteResolvedTargetAsync(state, t, m, d, c, bypassCooldown: true).ConfigureAwait(false);
        }
        if (_pendingPresetStages.Count > 0)
        {
            string title = _pendingPresetTitle;
            string suffix = _pendingPresetSuffix;
            var stages = _pendingPresetStages.ToList();
            var effMode = confirmMode != DispatchScheduleMode.Default ? confirmMode : _pendingScheduleMode;
            ClearPendingContext();
            var plan = new FarmPlan
            {
                ResumeFromBreakpoint = true,
                StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                Stages = stages
            };
            string prefix = string.IsNullOrWhiteSpace(title)
                ? string.Empty
                : $"【{title}】养成编排（{string.Join(" → ", stages.Select(s => s.GroupName))}）：";
            return await DispatchPlanWithCollisionGuardAsync(state, plan, effMode, prefix, suffix).ConfigureAwait(false);
        }
        if (_pendingCharBundle.Count > 0)
        {
            string charName = _pendingCharName;
            var stages = _pendingCharBundle.Select(b => CommandOrchestrator.CreateStageFromTargetOption(b)).ToList();
            var effMode = confirmMode != DispatchScheduleMode.Default ? confirmMode : _pendingScheduleMode;
            ClearPendingContext();
            var plan = new FarmPlan
            {
                ResumeFromBreakpoint = true,
                StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                Stages = stages
            };
            string prefix = string.IsNullOrWhiteSpace(charName)
                ? string.Empty
                : $"【{charName}】养成编排（{string.Join(" → ", stages.Select(s => s.GroupName))}）：";
            return await DispatchPlanWithCollisionGuardAsync(state, plan, effMode, prefix).ConfigureAwait(false);
        }
        if (_pendingCandidates.Count > 0)
        {
            if (confirmMode != DispatchScheduleMode.Default) _pendingScheduleMode = confirmMode;
            return await HandleCandidateSelectionAsync(state, 1).ConfigureAwait(false);
        }
        return "当前没有待确认的选项。";
    }

    private async Task<string> HandleCandidateSelectionAsync(SessionSnapshot state, int oneBasedIdx)
    {
        if (_pendingCollisionPlan != null)
        {
            var chosenMode = oneBasedIdx switch
            {
                1 => DispatchScheduleMode.Enqueue,
                2 => DispatchScheduleMode.Interrupt,
                3 => DispatchScheduleMode.ForceReplace,
                _ => DispatchScheduleMode.Default
            };
            if (chosenMode == DispatchScheduleMode.Default)
                return "请输入 1（排队接力）、2（插队优先）、3（立即替换），或回复「取消」。";

            var plan = _pendingCollisionPlan;
            string prefix = _pendingCollisionPrefix;
            string suffix = _pendingCollisionSuffix;
            ClearPendingContext();
            return await DispatchPlanWithCollisionGuardAsync(state, plan, chosenMode, prefix, suffix).ConfigureAwait(false);
        }
        if (_pendingParties.Count > 0)
        {
            if (oneBasedIdx < 1 || oneBasedIdx > _pendingParties.Count)
                return $"序号超出范围，请输入 1~{_pendingParties.Count}。";
            string party = _pendingParties[oneBasedIdx - 1];
            ClearPendingContext();
            await SendProgressAckIfSlowAsync($"正在切换队伍【{party}】...").ConfigureAwait(false);
            var sp = await _orchestrator.SwitchPartyAsync(party).ConfigureAwait(false);
            return sp.Message;
        }
        if (oneBasedIdx < 1 || oneBasedIdx > _pendingCandidates.Count)
            return $"序号超出范围，请输入 1~{_pendingCandidates.Count}。";
        var chosen = _pendingCandidates[oneBasedIdx - 1];
        var m = _pendingScheduleMode;
        int d = _pendingDuration, c = _pendingCount;
        ClearPendingContext();
        return await ExecuteResolvedTargetAsync(state, chosen, m, d, c, bypassCooldown: false).ConfigureAwait(false);
    }

    private async Task<string> HandleInventoryAsync(SessionSnapshot state, string? query)
    {
        string target = string.IsNullOrWhiteSpace(query) ? (HasFreshContext ? _lastDiscussedMaterial : string.Empty) : query.Trim();
        if (string.IsNullOrWhiteSpace(target)) return "请指定需要盘点的材料名称，例如「查背包 植绒草」。";
        var plan = new FarmPlan
        {
            StandbyOnComplete = true,
            Stages = new() { new() { GroupName = $"查背包({target})", TaskKind = FarmTaskKinds.Inventory, InventoryItemNames = new() { target } } }
        };
        var res = await _orchestrator.DispatchFarmPlanAsync(plan, isInterrupt: true).ConfigureAwait(false);
        return res.Message;
    }

    private async Task<string> HandleCharacterBuildAsync(SessionSnapshot state, string charName, bool autoExecute, DispatchScheduleMode scheduleMode = DispatchScheduleMode.Default)
    {
        var prof = CharacterMaterialCatalog.TryMatchCharacter(charName, allowLooseAlias: true);
        if (prof == null) return $"暂未收录角色「{charName}」的突破材料表，可直接发送「刷 特产名」或「刷 怪物名」启动采集。";

        var bundle = new List<TargetOption>();
        var (sp, _) = _catalog.ResolveTarget(state.BgiRootPath, prof.Specialty);
        var (mo, _) = _catalog.ResolveTarget(state.BgiRootPath, prof.MonsterDrop);
        if (sp != null) bundle.Add(sp);
        if (mo != null) bundle.Add(mo);

        if (autoExecute && bundle.Count > 0)
        {
            ClearPendingContext();
            var stages = bundle.Select(b => CommandOrchestrator.CreateStageFromTargetOption(b)).ToList();
            var plan = new FarmPlan
            {
                ResumeFromBreakpoint = true,
                StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                Stages = stages
            };
            string modeLabel = scheduleMode switch
            {
                DispatchScheduleMode.Enqueue => $"已为【{prof.Name}】排队加入养成连刷（{string.Join(" → ", bundle.Select(b => b.GroupName))}）",
                DispatchScheduleMode.Interrupt => $"已为【{prof.Name}】插队执行养成连刷（{string.Join(" → ", bundle.Select(b => b.GroupName))}）",
                _ => $"已启动【{prof.Name}】养成连刷（{string.Join(" → ", bundle.Select(b => b.GroupName))}）"
            };
            return await DispatchPlanWithCollisionGuardAsync(state, plan, scheduleMode, modeLabel).ConfigureAwait(false);
        }

        ClearPendingContext();
        _pendingCharBundle = bundle;
        _pendingCharName = prof.Name;
        _pendingScheduleMode = scheduleMode;
        _lastDiscussedMaterial = prof.Specialty;
        _lastContextAt = DateTime.Now;

        string actionHint = state.IsActivelyWorking
            ? $"当前正在执行【{state.GroupName}】，回复「排队」将【{prof.Name}】材料安全排到当前任务之后；回复「插队」优先执行；回复「替换」中止当前并立即改刷（下次也可直接发「排队 养 {prof.Name}」）。"
            : $"回复「全刷」或「行」立即连刷（也可直接发「排队 养 {prof.Name}」或「直接养 {prof.Name}」）。";

        return $"【{prof.Name}】（{prof.Region}）核心养成素材：\n• 突破特产：{prof.Specialty}\n• 怪物掉落：{prof.MonsterDrop}\n{actionHint}";
    }

    private async Task<string> HandleWeaponBuildAsync(SessionSnapshot state, string weaponQuery, bool autoExecute, DispatchScheduleMode scheduleMode = DispatchScheduleMode.Default)
    {
        var prof = WeaponMaterialCatalog.TryMatchWeapon(weaponQuery, allowLooseAlias: true);
        if (prof == null)
            return $"暂未收录武器「{weaponQuery}」的突破材料表，可直接发送「刷 武器材料/秘境名」或「刷 怪物名」启动（发送「列出 武器」可浏览已收录的 {WeaponMaterialCatalog.All.Count} 把主流武器）。";

        var stages = CommandOrchestrator.BuildWeaponStages(
            state.BgiRootPath, _catalog, prof,
            out bool domainOpenToday, out string domainName, out string domainNote);

        string domainStatusLine = domainOpenToday
            ? $"• 武器秘境：{domainName} · {prof.DomainBook}（今日开放，已自动排入首段清体力 · 严守脆弱树脂保护{(string.IsNullOrWhiteSpace(domainNote) ? "" : "；" + domainNote)}）"
            : $"• 武器秘境：{domainName} · {prof.DomainBook}（今日未开放；{domainNote}）";
        string suffixNote = domainOpenToday
            ? "\n（今日武器本已排入首段自动清体力，已开启脆弱树脂保护：绝不消耗脆弱树脂）"
            : $"\n（今日武器本未开放，已自动仅编排大世界精英怪与小怪；{domainNote}）";

        if (stages.Count == 0)
        {
            return $"【{prof.Name}】（{prof.Rarity}★{prof.WeaponType}）突破材料方案：\n" +
                   $"{domainStatusLine}\n" +
                   $"• 精英怪材料：{prof.EliteMonster}\n" +
                   $"• 普通怪材料：{prof.CommonMonster}\n" +
                   "⚠ 当前本机路线库暂未找到对应怪物路径且今日武器本未开放，请先在主控台点击「同步脚本库」补齐官方路线。";
        }

        if (autoExecute)
        {
            ClearPendingContext();
            var plan = new FarmPlan
            {
                ResumeFromBreakpoint = true,
                StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                Stages = stages
            };
            string chain = string.Join(" → ", stages.Select(s => s.GroupName));
            string modeLabel = scheduleMode switch
            {
                DispatchScheduleMode.Enqueue => $"已为武器【{prof.Name}】排队加入养成连刷（{chain}）",
                DispatchScheduleMode.Interrupt => $"已为武器【{prof.Name}】插队执行养成连刷（{chain}）",
                _ => $"已启动武器【{prof.Name}】养成连刷（{chain}）"
            };
            return await DispatchPlanWithCollisionGuardAsync(state, plan, scheduleMode, modeLabel, suffixNote).ConfigureAwait(false);
        }

        ClearPendingContext();
        _pendingPresetStages = stages;
        _pendingPresetTitle = $"{prof.Name}（{prof.Rarity}★{prof.WeaponType}）";
        _pendingPresetSuffix = suffixNote;
        _pendingScheduleMode = scheduleMode;
        _lastDiscussedMaterial = prof.EliteMonster;
        _lastContextAt = DateTime.Now;

        string plannedChain = string.Join(" → ", stages.Select(s => s.GroupName));
        string actionHint = state.IsActivelyWorking
            ? $"当前正在执行【{state.GroupName}】，回复「排队」将【{plannedChain}】安全排到当前任务之后；回复「插队」优先执行；回复「替换」中止当前并改刷（下次也可直接发「排队 养 {prof.Name}」）。"
            : $"今日一键编排：【{plannedChain}】\n回复「全刷」或「行」立即开刷（也可直接发「排队 养 {prof.Name}」或「直接养 {prof.Name}」）。";

        return $"【{prof.Name}】（{prof.Rarity}★{prof.WeaponType}）突破养成方案：\n" +
               $"{domainStatusLine}\n" +
               $"• 精英怪材料：{prof.EliteMonster}\n" +
               $"• 普通怪材料：{prof.CommonMonster}\n" +
               "• 武器经验矿：需要精锻魔矿时可发「刷 萃凝晶 和 水晶块」\n" +
               actionHint;
    }

    /// <summary>
    /// 智能兜底处理器：支持裸发材料名/角色名自动识别、空队名交互选队、查询版本等，减少无效“没听懂”回复。
    /// </summary>
    private async Task<string> HandleSmartUnknownFallbackAsync(SessionSnapshot state, string rawInput)
    {
        string text = (rawInput ?? string.Empty).Trim(' ', '，', ',', '。', '!', '！', '?', '？');
        if (string.IsNullOrWhiteSpace(text)) return BuildContextualMenu(state);

        // 1. 只发了「换队 / 切队」没带队名 -> 自动列出本号保存的全部 6 场景队伍，回复序号一键切队
        if (text is "换队" or "切队" or "切换队伍" or "换队伍")
        {
            var pref = _settings.Current.TryGetAccountPreference(state.CurrentAccount.AccountKey);
            var list = new List<(string Role, string Name)>();
            if (!string.IsNullOrWhiteSpace(pref?.MiningPartyName)) list.Add(("采矿队", pref!.MiningPartyName));
            if (!string.IsNullOrWhiteSpace(pref?.CombatPartyName)) list.Add(("战斗队", pref!.CombatPartyName));
            if (!string.IsNullOrWhiteSpace(pref?.GatherPartyName)) list.Add(("采集队", pref!.GatherPartyName));
            if (!string.IsNullOrWhiteSpace(pref?.DomainPartyName)) list.Add(("秘境队", pref!.DomainPartyName));
            if (!string.IsNullOrWhiteSpace(pref?.BossPartyName)) list.Add(("首领队", pref!.BossPartyName));
            if (!string.IsNullOrWhiteSpace(pref?.FriendshipPartyName)) list.Add(("好感队", pref!.FriendshipPartyName));
            if (list.Count == 0)
                return "当前账号尚未配置常用队伍。发送「换队 队伍名」可直接切换，或发「设置挖矿队 队伍名」保存常用队。";

            ClearPendingContext();
            _pendingParties = list.Select(x => x.Name).ToList();
            _lastContextAt = DateTime.Now;

            var sb = new StringBuilder();
            sb.AppendLine($"当前账号【{state.CurrentAccount.DisplayLabel}】已保存队伍，回复序号直接切换：");
            for (int i = 0; i < list.Count; i++)
                sb.AppendLine($"  {i + 1}. {list[i].Role}：{list[i].Name}");
            return sb.ToString().TrimEnd();
        }

        // 2. 手机查询当前版本信息
        if (text is "版本" or "版本号" or "检查更新" or "查版本")
        {
            string ver = typeof(NaturalLanguageCommander).Assembly.GetName().Version?.ToString(3) ?? "3.2.0";
            return $"当前版本：BetterGI Companion v{ver}\n已启用启动及每 6 小时自动检查更新（开源仓库：{_settings.Current.UpdateRepoOwnerAndName}）。";
        }

        // 3. 裸发已知角色名/武器名/专武俗称（如直接发「阿罗夏」「仆人专武」「雾切」「护摩」）-> 直接给出养成材料并可回复确认开刷
        if (text.Length is >= 2 and <= 10 && !text.Contains("什么") && !text.Contains("怎么"))
        {
            if (text.Contains("专武", StringComparison.Ordinal) || text.Contains("武器", StringComparison.Ordinal))
            {
                var wpCue = WeaponMaterialCatalog.TryMatchWeapon(text, allowLooseAlias: true);
                if (wpCue != null)
                {
                    return await HandleWeaponBuildAsync(state, wpCue.Name, autoExecute: false).ConfigureAwait(false);
                }
            }

            var ch = CharacterMaterialCatalog.TryMatchCharacter(text, allowLooseAlias: true);
            if (ch != null)
            {
                return await HandleCharacterBuildAsync(state, ch.Name, autoExecute: false).ConfigureAwait(false);
            }

            var wp = WeaponMaterialCatalog.TryMatchWeapon(text, allowLooseAlias: true);
            if (wp != null)
            {
                return await HandleWeaponBuildAsync(state, wp.Name, autoExecute: false).ConfigureAwait(false);
            }

            // 4. 裸发已知材料/怪物/矿石/配置组名（如直接发「慕风蘑菇」「水晶块」）-> 智能推荐一键开刷
            var (exact, cands) = _catalog.ResolveTarget(state.BgiRootPath, text);
            var hitList = exact != null ? new List<TargetOption> { exact } : cands.Take(5).ToList();
            if (hitList.Count > 0)
            {
                ClearPendingContext();
                _pendingCandidates = hitList;
                _pendingScheduleMode = DispatchScheduleMode.Default;
                _lastContextAt = DateTime.Now;

                var sb = new StringBuilder();
                if (hitList.Count == 1)
                {
                    sb.AppendLine($"识别到目标：{hitList[0].DisplayText}");
                    sb.Append("回复「1」或「确认」立即执行；如需排队请发「排队 " + hitList[0].GroupName + "」。");
                }
                else
                {
                    sb.AppendLine($"识别到 {hitList.Count} 个相关目标，回复序号立即执行：");
                    for (int i = 0; i < hitList.Count; i++)
                        sb.AppendLine($"  {i + 1}. {hitList[i].DisplayText}");
                }
                return sb.ToString();
            }
        }

        return "未识别该指令。常用指令：「状态」「截屏」「刷 慕风蘑菇 和 风车菊」「直接养 阿罗夏」「换队 队伍名」「换号」，发送「菜单」查看完整说明。";
    }

    private FarmPlan? ResolvePlanFromSlots(string bgiRoot, ExtractedSlots slots, out string? unresolvedNote)
    {
        unresolvedNote = null;
        bool standbyAfter = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None;

        // 1. 换号 + 武器全维养成（如「换号 养 仆人专武」「切朋友号 养雾切」）
        if (!string.IsNullOrWhiteSpace(slots.SwitchAccountWeaponQuery))
        {
            var wp = WeaponMaterialCatalog.TryMatchWeapon(slots.SwitchAccountWeaponQuery, allowLooseAlias: true);
            if (wp == null)
            {
                unresolvedNote = $"暂未收录武器「{slots.SwitchAccountWeaponQuery}」的突破材料表，已暂缓切号（可先发「换号」再发具体目标）。";
                return null;
            }
            var wStages = CommandOrchestrator.BuildWeaponStages(bgiRoot, _catalog, wp, out _, out _, out _);
            if (wStages.Count == 0)
            {
                unresolvedNote = $"本机路线库暂未找到武器「{wp.Name}」所需怪物路径且今日武器本未开放，已暂缓切号。";
                return null;
            }
            return new FarmPlan { ResumeFromBreakpoint = true, StandbyOnComplete = standbyAfter, Stages = wStages };
        }

        // 2. 换号 + 角色全维养成（如「换号 养阿罗夏」「切号 朋友 直接养仆人」）
        if (!string.IsNullOrWhiteSpace(slots.SwitchAccountCharacterQuery))
        {
            var ch = CharacterMaterialCatalog.TryMatchCharacter(slots.SwitchAccountCharacterQuery, allowLooseAlias: true);
            if (ch == null)
            {
                unresolvedNote = $"暂未收录角色「{slots.SwitchAccountCharacterQuery}」的突破材料表，已暂缓切号（可先发「换号」再发「刷 特产名」）。";
                return null;
            }
            var cStages = new List<FarmStage>();
            var (sp, _) = _catalog.ResolveTarget(bgiRoot, ch.Specialty);
            var (mo, _) = _catalog.ResolveTarget(bgiRoot, ch.MonsterDrop);
            if (sp != null) cStages.Add(CommandOrchestrator.CreateStageFromTargetOption(sp));
            if (mo != null) cStages.Add(CommandOrchestrator.CreateStageFromTargetOption(mo));
            if (cStages.Count == 0)
            {
                unresolvedNote = $"本机路线库暂未找到角色「{ch.Name}」对应的路线（{ch.Specialty}/{ch.MonsterDrop}），已暂缓切号。";
                return null;
            }
            return new FarmPlan { ResumeFromBreakpoint = true, StandbyOnComplete = standbyAfter, Stages = cStages };
        }

        // 3. 换号 + 多目标连刷（如「换号 刷 慕风蘑菇 和 风车菊」）
        if (slots.MultiFarmTargets is { Count: >= 2 })
        {
            var mStages = new List<FarmStage>();
            foreach (var seg in slots.MultiFarmTargets.Take(6))
            {
                var (ex, cands) = _catalog.ResolveTarget(bgiRoot, seg.TargetQuery);
                var chosen = ex ?? (cands.Count == 1 ? cands[0] : null);
                if (chosen != null)
                    mStages.Add(CommandOrchestrator.CreateStageFromTargetOption(chosen, seg.DurationMinutes, seg.TargetCount));
            }
            if (mStages.Count == 0)
            {
                unresolvedNote = "未能匹配换号附带的多目标刷取名称，已暂缓切号。";
                return null;
            }
            return new FarmPlan { ResumeFromBreakpoint = true, StandbyOnComplete = standbyAfter, Stages = mStages };
        }

        // 4. 换号 + 无参独立任务（如「换号 清体力」「换号 钓鱼」）
        if (!string.IsNullOrWhiteSpace(slots.SoloTaskName))
        {
            return new FarmPlan
            {
                StandbyOnComplete = standbyAfter,
                Stages = new() { new() { GroupName = slots.SoloDisplayName ?? slots.SoloTaskName, TaskKind = FarmTaskKinds.Solo, SoloTaskName = slots.SoloTaskName } }
            };
        }
        if (string.IsNullOrWhiteSpace(slots.FarmTargetQuery)) return null;

        // 5. 换号 + 原神知识图谱（地脉花 / 首领 BOSS / 秘境副本）
        var kLey = GenshinKnowledgeGraph.ResolveLeyLine(slots.FarmTargetQuery);
        if (kLey != null)
        {
            string ctry = !string.IsNullOrWhiteSpace(slots.LeyLineCountry) ? slots.LeyLineCountry! : kLey.Country;
            var leyOpt = new TargetOption { GroupName = kLey.DisplayName, SourceKey = $"leyline:{kLey.LeyLineType}", Category = "地脉与首领", EnabledPathingCount = 1 };
            return new FarmPlan { ResumeFromBreakpoint = false, StandbyOnComplete = standbyAfter, Stages = new() { CommandOrchestrator.CreateStageFromTargetOption(leyOpt, 0, slots.TargetCount, leyLineCountry: ctry) } };
        }
        var kBoss = GenshinKnowledgeGraph.ResolveBoss(slots.FarmTargetQuery);
        if (kBoss != null)
        {
            var bossOpt = new TargetOption { GroupName = kBoss.BossName, SourceKey = $"boss:{kBoss.BossName}", Category = "地脉与首领", Region = kBoss.Region, EnabledPathingCount = 1 };
            return new FarmPlan { ResumeFromBreakpoint = false, StandbyOnComplete = standbyAfter, Stages = new() { CommandOrchestrator.CreateStageFromTargetOption(bossOpt, 0, slots.TargetCount) } };
        }
        var (kDom, kSunIdx, kOpenToday, kSchedNote) = GenshinKnowledgeGraph.ResolveDomain(slots.FarmTargetQuery);
        if (kDom != null)
        {
            if (!kOpenToday)
            {
                unresolvedNote = $"{kSchedNote}，已暂缓切号。";
                return null;
            }
            var domOpt = new TargetOption { GroupName = kDom.DomainName, SourceKey = $"domain:{kDom.DomainName}", Category = "秘境副本", Region = kDom.Region, EnabledPathingCount = 1 };
            return new FarmPlan { ResumeFromBreakpoint = false, StandbyOnComplete = standbyAfter, Stages = new() { CommandOrchestrator.CreateStageFromTargetOption(domOpt, 0, slots.TargetCount, sundaySelectedValue: kSunIdx) } };
        }

        // 6. 换号 + 大世界素材 / 配置组
        var (exact, _) = _catalog.ResolveTarget(bgiRoot, slots.FarmTargetQuery);
        if (exact == null)
        {
            unresolvedNote = $"未识别刷取目标「{slots.FarmTargetQuery}」，已暂缓切换（请核对材料名）。";
            return null;
        }
        return new FarmPlan
        {
            ResumeFromBreakpoint = true,
            StandbyOnComplete = standbyAfter,
            Stages = new() { CommandOrchestrator.CreateStageFromTargetOption(exact, slots.DurationMinutes, slots.TargetCount, leyLineCountry: slots.LeyLineCountry) }
        };
    }

    private string BuildQueueReport(SessionSnapshot s)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"📋 实时任务队列｜{s.PhaseDisplayName}");
        sb.AppendLine($"👤 账号：{s.CurrentAccount.DisplayLabel} ({s.CurrentAccount.MaskedUid})");

        string prog = s.TotalTasks > 0
            ? $"{s.CompletedTasks}/{s.TotalTasks}（{s.ProgressPercent:F0}%）"
            : (s.IsActivelyWorking ? $"已跑 {s.CompletedTasks} 条" : "空闲/待命");
        string activeTag = s.SchedulerIsInterrupted ? "⚡插队执行中" : (s.IsActivelyWorking ? "▶ 正在执行" : "⏸ 当前状态");
        sb.AppendLine($"{activeTag}：{s.GroupName} · {prog}");

        // 1. 插队挂起栈
        if (s.SchedulerSuspendedStack.Count > 0)
        {
            sb.AppendLine("⏸ 已冻结原任务（插队完成后自动恢复）：");
            for (int i = 0; i < s.SchedulerSuspendedStack.Count; i++)
                sb.AppendLine($"  • {s.SchedulerSuspendedStack[i]}");
        }
        else if (!string.IsNullOrWhiteSpace(s.SchedulerSuspendedSummary))
        {
            sb.AppendLine($"⏸ 已冻结原任务：{s.SchedulerSuspendedSummary}");
        }

        // 2. 引擎已入队的后续排班
        if (s.SchedulerQueuedGroups.Count > 0)
        {
            sb.AppendLine($"📌 后续排队（共 {s.SchedulerQueuedGroups.Count} 项，按顺序自动接力）：");
            for (int i = 0; i < s.SchedulerQueuedGroups.Count; i++)
                sb.AppendLine($"  {i + 1}. {s.SchedulerQueuedGroups[i]}");
        }
        else
        {
            sb.AppendLine("📌 后续排队：暂无已生效的排队任务");
        }

        // 3. 尚未被引擎在路线交界点消费的待生效热命令（0 延迟白盒透视！）
        if (s.PendingEngineCommands.Count > 0)
        {
            sb.AppendLine($"⏳ 待生效指令（共 {s.PendingEngineCommands.Count} 条，当前路线结束后立即生效）：");
            foreach (var cmd in s.PendingEngineCommands)
            {
                string timeHint = string.IsNullOrWhiteSpace(cmd.CreatedAt) ? "" : $"（{cmd.CreatedAt[^8..]}）";
                sb.AppendLine($"  • {cmd.Summary}{timeHint}");
            }
        }

        // 4. 预约控制动作（本条跑完停 / 定时暂停 / 刷完关机 / 多号巡航）
        var timers = BuildActiveReservationSummaries();
        if (timers.Count > 0)
            sb.AppendLine($"⏰ 预约动作：{string.Join(" · ", timers)}");

        // 操作指引
        var tips = new List<string>();
        if (s.SchedulerQueuedGroups.Count > 0) tips.Add("「删排队 1」「清空排队」");
        if (s.PendingEngineCommands.Count > 0) tips.Add("「撤回」撤回最后一条未生效指令");
        if (s.SchedulerIsInterrupted) tips.Add("「返回原任务」");
        if (tips.Count > 0)
            sb.AppendLine($"👉 管理队列：{string.Join(" / ", tips)}");
        else
            sb.AppendLine("👉 追加排队示例：「排队 遗迹守卫」「排队 养 仆人」「排队 养 雾切」");

        return sb.ToString().TrimEnd();
    }

    private List<string> BuildActiveReservationSummaries()
    {
        var list = new List<string>();
        if (_orchestrator.ArmPauseAfterCurrent) list.Add("本条路线跑完暂停");
        if (_orchestrator.TimerPauseDeadline.HasValue)
        {
            int rem = Math.Max(1, (int)Math.Ceiling((_orchestrator.TimerPauseDeadline.Value - DateTime.Now).TotalMinutes));
            list.Add($"约 {rem} 分钟后自动暂停");
        }
        if (_orchestrator.PendingPowerAction != PostCompletionPowerAction.None)
            list.Add(_orchestrator.PendingPowerAction == PostCompletionPowerAction.Shutdown ? "全部刷完自动关机" : "全部刷完自动休眠");
        if (_orchestrator.IsAutopilotRunning && !string.IsNullOrWhiteSpace(_orchestrator.AutopilotStatusText))
            list.Add(_orchestrator.AutopilotStatusText);
        return list;
    }

    private string BuildStatusReport(SessionSnapshot s)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"📊 挂机实况｜{s.PhaseDisplayName}");
        sb.AppendLine($"👤 账号：{s.CurrentAccount.DisplayLabel} ({s.CurrentAccount.MaskedUid})");

        string prog = s.TotalTasks > 0
            ? $"{s.CompletedTasks}/{s.TotalTasks}（{s.ProgressPercent:F0}%）"
            : (s.IsActivelyWorking ? $"已跑 {s.CompletedTasks} 条" : "待命中");
        sb.AppendLine($"📍 任务：{s.GroupName} · {prog}");

        // 实时透视排队、插队挂起与待引擎生效指令（消除黑盒感！）
        if (!string.IsNullOrWhiteSpace(s.SchedulerSuspendedSummary))
            sb.AppendLine($"⏸ 挂起原任务：{s.SchedulerSuspendedSummary}");

        var upcoming = s.EffectiveUpcomingGroups;
        if (upcoming.Count > 0)
            sb.AppendLine($"📋 后续排队（{upcoming.Count}项）：{string.Join(" → ", upcoming)}");

        var nonQueuePending = s.PendingEngineCommands
            .Where(c => !string.Equals(c.Type, "ENQUEUE", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(c.Type, "REPLACE_ALL", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(c.Type, "INTERRUPT", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (nonQueuePending.Count > 0)
            sb.AppendLine($"⏳ 待生效指令：{string.Join("；", nonQueuePending.Select(c => c.Summary))}");

        var reservations = BuildActiveReservationSummaries();
        if (reservations.Count > 0)
            sb.AppendLine($"⏰ 预约动作：{string.Join(" · ", reservations)}");

        if (s.SessionStartTime.HasValue && s.EffectiveElapsedSeconds > 0)
        {
            var ts = TimeSpan.FromSeconds(s.EffectiveElapsedSeconds);
            string elapsedStr = ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}小时{ts.Minutes}分" : $"{Math.Max(1, (int)Math.Ceiling(ts.TotalMinutes))}分钟";
            string etaPart = s.EstimatedRemainingMinutes.HasValue ? $"｜预计还需约 {Math.Max(1, (int)Math.Ceiling(s.EstimatedRemainingMinutes.Value))} 分钟" : "";
            sb.AppendLine($"⏱ 已挂机：{elapsedStr}{etaPart}");
        }
        else if (s.EstimatedRemainingMinutes.HasValue)
        {
            sb.AppendLine($"⏱ 预计还需约 {Math.Max(1, (int)Math.Ceiling(s.EstimatedRemainingMinutes.Value))} 分钟完成");
        }

        if (!string.IsNullOrWhiteSpace(s.ActiveCombatStrategyName))
            sb.AppendLine($"⚔ 战斗方案：{s.ActiveCombatStrategyName}");

        var curPref = _settings.Current.TryGetAccountPreference(s.CurrentAccount.AccountKey);
        bool hasNahidaMode = curPref?.HasNahida ?? NahidaBagSyncAdvisor.HasNahidaInParty(s.DetectedPartyMembers);
        string nahidaModeLabel = hasNahidaMode ? "有草神（优先草神路线+背包补录）" : "无草神（自动避开草神专属路线）";
        var partySummaryParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(curPref?.MiningPartyName)) partySummaryParts.Add($"挖矿→{curPref.MiningPartyName}");
        if (!string.IsNullOrWhiteSpace(curPref?.CombatPartyName)) partySummaryParts.Add($"打怪→{curPref.CombatPartyName}");
        if (!string.IsNullOrWhiteSpace(curPref?.GatherPartyName)) partySummaryParts.Add($"采集→{curPref.GatherPartyName}");
        string autoPartyLabel = partySummaryParts.Count > 0 ? $"｜自动切队：{string.Join("、", partySummaryParts)}" : "";
        sb.AppendLine($"🌿 本号路线：{nahidaModeLabel}{autoPartyLabel}");

        string sessionDetail = FormatLootTopList(s.SessionLoot, 10);
        string nahidaNote = s.SessionNahidaBonusCount > 0 ? $"｜含草神扫码补录 +{s.SessionNahidaBonusCount}" : "";
        sb.AppendLine(s.SessionTotalLootCount > 0
            ? $"🎁 本次已刷（共 {s.SessionTotalLootCount} 件，约 {s.ItemsPerHour:F0}/h｜宝箱 {s.SessionChestCount}｜战斗 {s.SessionFightCount} 场{nahidaNote}）：\n  {sessionDetail}"
            : $"🎁 本次已刷：暂无拾取（宝箱 {s.SessionChestCount}｜战斗 {s.SessionFightCount} 场）");
        if (s.SessionNahidaBonusCount == 0 && s.SessionNahidaScanCount > 0)
        {
            sb.AppendLine($"🌿 本次捕获到草神扫码 {s.SessionNahidaScanCount} 次（通过助手「挑材料刷」或手机发「刷 材料名」可自动按背包差值补录草神扫到的真实数量）");
        }

        string todayDetail = FormatLootTopList(s.AccountTodayLoot, 10);
        string multiAcc = s.CurrentAccount.TodayAccountCount > 1 ? $"（全部 {s.CurrentAccount.TodayAccountCount} 个号共 {s.TodayTotalLootCount} 件）" : "";
        sb.AppendLine(s.AccountTodayTotalLootCount > 0
            ? $"📦 本号今日累计（共 {s.AccountTodayTotalLootCount} 件）{multiAcc}：\n  {todayDetail}"
            : $"📦 本号今日累计：0 件{multiAcc}");

        if (s.AccountTodaySeriesSummaries.Count > 0)
            sb.AppendLine("⚗ 3合1折算：" + string.Join(" · ", s.AccountTodaySeriesSummaries.Take(4).Select(x => x.ShortLabel)));

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 紧凑 2 行当前进度与收获附注（清晰可读、不刷屏）
    /// </summary>
    private static string AppendFarmedProgressSummary(string replyText, SessionSnapshot before, SessionSnapshot after)
    {
        if (string.IsNullOrWhiteSpace(replyText)) return replyText;
        if (replyText.Contains("挂机实况", StringComparison.Ordinal) || replyText.Contains("当前进度：", StringComparison.Ordinal))
            return replyText;

        var s = after;
        var sessionLootSource = after.SessionTotalLootCount > 0 ? after : before;

        string prog = s.TotalTasks > 0
            ? $"{s.GroupName}（{s.CompletedTasks}/{s.TotalTasks}，{s.ProgressPercent:F0}%）"
            : $"{s.GroupName}（{s.PhaseDisplayName}）";

        string bonusPart = sessionLootSource.SessionNahidaBonusCount > 0 ? $"，含草神补录 +{sessionLootSource.SessionNahidaBonusCount}" : "";
        string lootSummary = sessionLootSource.SessionTotalLootCount > 0
            ? $"本次 {sessionLootSource.SessionTotalLootCount} 件{bonusPart}（{FormatLootTopList(sessionLootSource.SessionLoot, 4)}）｜今日 {s.AccountTodayTotalLootCount} 件"
            : $"本次暂无拾取｜今日 {s.AccountTodayTotalLootCount} 件";

        return $"{replyText.TrimEnd()}\n—\n当前进度：{prog}\n收获概览：{lootSummary}";
    }

    private static string FormatLootTopList(IReadOnlyList<LootEntry> items, int maxItems)
    {
        if (items == null || items.Count == 0) return "暂无";
        string top = string.Join("、", items.Take(maxItems).Select(x => $"{x.Name}×{x.Count}"));
        return items.Count > maxItems ? $"{top} 等共 {items.Count} 种" : top;
    }

    private string BuildCombatStrategySummary(SessionSnapshot s)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.IsNullOrWhiteSpace(s.ActiveCombatStrategyName)
            ? "⚔ 当前日志暂未检测到已触发的战斗脚本。"
            : $"⚔ 当前实测生效战斗方案：【{s.ActiveCombatStrategyName}】（识别队伍：{s.DetectedPartyMembers}）");
        var list = _catalog.InspectScriptGroupStrategies(s.BgiRootPath);
        if (list.Count > 0)
        {
            sb.AppendLine($"全局默认：{list[0].GlobalStrategyName}");
            foreach (var item in list.Take(6))
                sb.AppendLine($"• {item.GroupName} → {item.ConfiguredStrategyName}");
        }
        return sb.ToString().TrimEnd();
    }

    private string BuildAccountListText(SessionSnapshot s)
    {
        var profiles = _vault.GetProfiles();
        var sb = new StringBuilder();
        sb.AppendLine($"👤 当前状态：{s.PhaseDisplayName} · {s.CurrentAccount.DisplayLabel} ({s.CurrentAccount.MaskedUid})");
        sb.AppendLine($"🗄️ 免密保险箱已存 {profiles.Count} 个账号：");
        for (int i = 0; i < profiles.Count; i++)
        {
            var p = profiles[i];
            string alias = string.IsNullOrWhiteSpace(p.Alias) ? "未备注" : p.Alias;
            sb.AppendLine($"  {i + 1}. {alias} [{p.MaskedUid}]");
        }
        return sb.ToString().TrimEnd();
    }

    internal static string BuildContextualMenu(SessionSnapshot s)
    {
        string accLabel = string.IsNullOrWhiteSpace(s.CurrentAccount.DisplayLabel) ? "默认账号" : s.CurrentAccount.DisplayLabel;
        return $"BetterGI Companion v3.2 指令手册\n" +
               $"当前状态：{s.PhaseDisplayName} · {accLabel}\n\n" +
               "1. 状态、队列与统计\n" +
               "• 状态 / 查队列（队列/排队状态）/ 截屏 / 今天 慕风蘑菇 刷了几个\n" +
               "• 今日秘境 / 今日武器本 / 战斗方案 / 查配队 / 体检\n\n" +
               "2. 秘境副本、地脉与首领（默认严守绝不消耗脆弱树脂）\n" +
               "• 刷 虹灵的净土 4次 / 刷 仆人圣遗物 / 打 公平 天赋本 / 打 无垢之海\n" +
               "• 刷 摩拉花 4次 / 刷 经验花 / 刷 璃月 摩拉花\n" +
               "• 打 水形幻人 2次 / 打幽境危战 / 领历练点 / 一条龙\n\n" +
               "3. 大世界采集、连刷与原生 JS 脚本\n" +
               "• 刷 慕风蘑菇 / 刷 水晶块 30分钟 / 刷 晶蝶 50个\n" +
               "• 刷 慕风蘑菇 和 风车菊 / 先刷 虹灵的净土 4次 再刷 植绒草\n" +
               "• 跑 尘歌壶洞天百宝购买 / 列出 武器 / 列出 秘境 / 列出 脚本 / 列出 特产\n" +
               "• 插队 风车菊 / 排队 钩钩果 / 跳过 / 撤回\n\n" +
               "4. 角色与武器全维养成（自动联动武器本日历 + 防冲撞）\n" +
               "• 养 仆人 / 排队 养 仆人 / 直接养 阿罗夏\n" +
               "• 养 仆人专武 / 排队 养 雾切 / 插队 养 护摩 / 直接养 龙王专武\n" +
               "• 谁用 植绒草 / 谁用 魔像禁卫 / 查背包 植绒草\n\n" +
               "5. 分账号 6 场景队伍与草神路线\n" +
               "• 换队 / 换队 队伍名 / 查配队\n" +
               "• 设置挖矿队 / 设置打怪队 / 设置采集队 / 设置秘境队 / 设置首领队 / 设置好感队\n" +
               "• 本号有草神 / 本号无草神 / 朋友没草神\n\n" +
               "6. 多账号免密切换与全号巡航\n" +
               "• 账号 / 换号（进大世界待命）/ 换号 养阿罗夏 / 切号 朋友 刷 植绒草\n" +
               "• 全号清日常 / 全号清体力 / 全号清日常完后关机 / 取消巡航\n" +
               "• 我要上线 / 空号待命 / 换回我的号\n\n" +
               "7. 流程控制、冷却与电源\n" +
               "• 暂停 / 继续 / 停止 / 跑完停 / 冷却 / 清冷却\n" +
               "• 30分钟后暂停 / 每30分钟汇报 / 刷完关机 / 取消关机\n" +
               "提示：支持语音错别字自动纠错，直接发送材料/秘境/角色/武器名也可自动识别。";
    }

    private string? TryHandleAccountPrefShortcut(string? rawMessage, SessionSnapshot state)
    {
        if (string.IsNullOrWhiteSpace(rawMessage)) return null;
        string msg = rawMessage.Trim();
        string curKey = state.CurrentAccount.AccountKey;
        string curLabel = state.CurrentAccount.DisplayLabel;

        // 1. 查看当前账号 6 场景配队与草神设置
        if (msg is "查配队" or "查看配队" or "查看本号配置" or "本号配置" or "配队配置")
        {
            var p = _settings.Current.TryGetAccountPreference(curKey);
            bool nahida = p?.HasNahida ?? NahidaBagSyncAdvisor.HasNahidaInParty(state.DetectedPartyMembers);
            string CombatFallback(string? specific, string? fallback, string fbName) =>
                !string.IsNullOrWhiteSpace(specific) ? specific :
                (!string.IsNullOrWhiteSpace(fallback) ? $"未单独设（自动继承{fbName}：{fallback}）" : "未设置");

            return $"当前账号【{curLabel}】6 场景刷图与配队设置：\n" +
                   $"• 草神路线：{(nahida ? "有草神（优先草神高效路线）" : "无草神（优先无草神通用路线）")}\n" +
                   $"• 采矿队伍：{(string.IsNullOrWhiteSpace(p?.MiningPartyName) ? "未设置" : p.MiningPartyName)}\n" +
                   $"• 大世界战斗队：{(string.IsNullOrWhiteSpace(p?.CombatPartyName) ? "未设置" : p.CombatPartyName)}\n" +
                   $"• 特产采集队：{(string.IsNullOrWhiteSpace(p?.GatherPartyName) ? "未设置" : p.GatherPartyName)}\n" +
                   $"• 秘境主力队：{CombatFallback(p?.DomainPartyName, p?.CombatPartyName, "战斗队")}\n" +
                   $"• 首领攻坚队：{CombatFallback(p?.BossPartyName, !string.IsNullOrWhiteSpace(p?.DomainPartyName) ? p.DomainPartyName : p?.CombatPartyName, !string.IsNullOrWhiteSpace(p?.DomainPartyName) ? "秘境队" : "战斗队")}\n" +
                   $"• 地脉好感队：{(string.IsNullOrWhiteSpace(p?.FriendshipPartyName) ? "未设置" : p.FriendshipPartyName)}\n" +
                   "发送「设置秘境队 队名」「设置首领队 队名」「设置好感队 队名」「设置挖矿队 队名」「本号无草神」可随时调整。";
        }

        // 2. 设置有无草神（支持「本号无草神」「朋友没草神」「自己有草神」等）
        var nahidaMatch = System.Text.RegularExpressions.Regex.Match(
            msg,
            @"^(?:设置)?(?<who>[\u4e00-\u9fa5A-Za-z0-9_]{0,12}?)(?:的?号)?(?<neg>没有|无|没|不要|不用|关闭|禁用|有|开启|启用)(?:草神|纳西妲)(?:路线)?$");
        if (nahidaMatch.Success)
        {
            string who = nahidaMatch.Groups["who"].Value.Trim();
            string neg = nahidaMatch.Groups["neg"].Value;
            bool hasNahida = neg is "有" or "开启" or "启用";

            string targetKey = curKey;
            string targetLabel = curLabel;
            if (!string.IsNullOrWhiteSpace(who) && who is not ("本" or "我" or "当前" or "这个"))
            {
                var found = _vault.FindProfile(who, _settings.Current.AccountAliases);
                if (found != null)
                {
                    targetKey = found.AccountKey;
                    targetLabel = string.IsNullOrWhiteSpace(found.Alias) ? found.MaskedUid : found.Alias;
                }
            }

            if (string.IsNullOrWhiteSpace(targetKey) || targetKey == "default")
                return "暂未识别到具体账号 UID，请先进入一次游戏大世界后再设置草神偏好。";

            var pref = _settings.Current.GetOrCreateAccountPreference(targetKey);
            pref.HasNahida = hasNahida;
            _settings.Save();
            return hasNahida
                ? $"已保存：账号【{targetLabel}】标记为「有草神」，后续将优先选用草神路线并自动按背包差值补录数量。"
                : $"已保存：账号【{targetLabel}】标记为「无草神」，后续刷特产将自动避开草神专属路线、优先选用无草神通用路线。";
        }

        // 3. 设置/清空 6 场景自动切队（采矿 / 战斗 / 采集 / 秘境 / 首领 / 地脉好感）
        var partyMatch = System.Text.RegularExpressions.Regex.Match(
            msg,
            @"^(?<act>设置|修改|绑定|清空|取消)?(?:本号|当前号?)?(?<role>挖矿|采矿|矿石|打怪|战斗|打架|锄地|采花|采集|特产|秘境|副本|圣遗物|首领|BOSS|boss|攻坚|好感|地脉好感|地脉)队(?:伍)?[\s,，、:：\-—]*(?:为|设为|改成|是)?[\s,，、:：\-—]*(?<name>.*)$");
        if (partyMatch.Success)
        {
            string act = partyMatch.Groups["act"].Value;
            string role = partyMatch.Groups["role"].Value;
            string partyName = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(partyMatch.Groups["name"].Value);
            bool isClear = act is "清空" or "取消" || partyName is "无" or "空" or "不换" or "取消";
            if (!isClear && string.IsNullOrWhiteSpace(partyName)) return null;
            if (string.IsNullOrWhiteSpace(curKey) || curKey == "default")
                return "暂未识别到具体账号 UID，请先进入一次游戏大世界后再设置队伍。";

            var pref = _settings.Current.GetOrCreateAccountPreference(curKey);
            string finalName = isClear ? string.Empty : partyName;
            string roleTitle;
            if (role is "挖矿" or "采矿" or "矿石") { pref.MiningPartyName = finalName; roleTitle = "采矿"; }
            else if (role is "打怪" or "战斗" or "打架" or "锄地") { pref.CombatPartyName = finalName; roleTitle = "大世界战斗"; }
            else if (role is "秘境" or "副本" or "圣遗物") { pref.DomainPartyName = finalName; roleTitle = "秘境副本"; }
            else if (role is "首领" or "BOSS" or "boss" or "攻坚") { pref.BossPartyName = finalName; roleTitle = "首领 BOSS"; }
            else if (role is "好感" or "地脉好感" or "地脉") { pref.FriendshipPartyName = finalName; roleTitle = "地脉好感"; }
            else { pref.GatherPartyName = finalName; roleTitle = "特产采集"; }

            _settings.Save();
            return isClear
                ? $"已清空账号【{curLabel}】的{roleTitle}自动切队设置。"
                : $"已为账号【{curLabel}】保存：{roleTitle}任务自动切换至队伍【{finalName}】。";
        }

        return null;
    }

    private static List<List<ActionButton>> BuildQuickButtons(SessionSnapshot s) =>
        new()
        {
            new() { new("📊 状态", "状态"), new("📋 查队列", "查队列"), new("📸 截屏", "截屏"), new("⏸ 暂停", "暂停") },
            new() { new("⏹ 停止", "停止"), new("🔄 换号", "换号"), new("🚪 空号待命", "空号待命"), new("📘 查配队", "查配队") },
            new() { new("🧊 冷却", "冷却"), new("⚡ 一条龙", "一条龙"), new("🩺 体检", "体检"), new("📋 全部菜单", "菜单") }
        };

    private IReadOnlyList<string> CollectKnownAliases()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "自己", "朋友" };
        foreach (var p in _vault.GetProfiles()) if (!string.IsNullOrWhiteSpace(p.Alias)) set.Add(p.Alias);
        foreach (var v in _settings.Current.AccountAliases.Values) if (!string.IsNullOrWhiteSpace(v)) set.Add(v);
        return set.ToList();
    }

    private bool HasAnyPending() => _pendingCollisionPlan != null || _pendingCooldownTarget != null || _pendingCandidates.Count > 0 || _pendingCharBundle.Count > 0 || _pendingPresetStages.Count > 0 || _pendingParties.Count > 0;

    private void ClearPendingContext()
    {
        _pendingCollisionPlan = null;
        _pendingCollisionSummary = string.Empty;
        _pendingCollisionPrefix = string.Empty;
        _pendingCollisionSuffix = string.Empty;
        _pendingCooldownTarget = null;
        _pendingCandidates.Clear();
        _pendingCharBundle.Clear();
        _pendingPresetStages.Clear();
        _pendingPresetTitle = string.Empty;
        _pendingPresetSuffix = string.Empty;
        _pendingParties.Clear();
        _pendingCharName = string.Empty;
        _pendingScheduleMode = DispatchScheduleMode.Default;
        _lastContextAt = DateTime.MinValue;
    }

    private async Task SendProgressAckIfSlowAsync(string msg)
    {
        var cb = _progressAck.Value;
        if (cb != null) try { await cb(msg).ConfigureAwait(false); } catch { }
    }

    private void RecordConversationTurn(string userMsg, string? assistantReply)
    {
        if (!string.IsNullOrWhiteSpace(userMsg))
            _recentHistory.Add(("user", userMsg.Trim()));
        if (!string.IsNullOrWhiteSpace(assistantReply))
            _recentHistory.Add(("assistant", assistantReply.Trim()));
        while (_recentHistory.Count > 12) _recentHistory.RemoveAt(0);
    }

    private AiAgentContext BuildAiAgentContext(SessionSnapshot snap)
    {
        var pref = _settings.Current.TryGetAccountPreference(snap.CurrentAccount.AccountKey);
        var parts = new List<string>();
        if (pref != null)
        {
            if (pref.HasNahida.HasValue) parts.Add(pref.HasNahida.Value ? "有草神" : "无草神");
            if (!string.IsNullOrWhiteSpace(pref.MiningPartyName)) parts.Add($"采矿:{pref.MiningPartyName}");
            if (!string.IsNullOrWhiteSpace(pref.CombatPartyName)) parts.Add($"战斗:{pref.CombatPartyName}");
            if (!string.IsNullOrWhiteSpace(pref.GatherPartyName)) parts.Add($"采集:{pref.GatherPartyName}");
            if (!string.IsNullOrWhiteSpace(pref.DomainPartyName)) parts.Add($"秘境:{pref.DomainPartyName}");
            if (!string.IsNullOrWhiteSpace(pref.BossPartyName)) parts.Add($"首领:{pref.BossPartyName}");
            if (!string.IsNullOrWhiteSpace(pref.FriendshipPartyName)) parts.Add($"好感:{pref.FriendshipPartyName}");
        }
        var cooldowns = _cooldowns.GetActiveCooldowns(snap.CurrentAccount.AccountKey)
            .Select(c => $"{c.GroupName}(剩{c.RemainingText})")
            .ToList();
        return new AiAgentContext(
            _recentHistory.ToList(),
            GenshinKnowledgeGraph.GetTodayOpenSummary().Replace("\n", " | "),
            parts.Count > 0 ? string.Join("，", parts) : "未单独配置（自动继承当前队伍）",
            cooldowns);
    }

    private static List<string> SelectMostRelevantTargetsForAi(string userMsg, IReadOnlyList<TargetOption> all, int maxCount)
    {
        if (all.Count == 0) return new List<string>();
        var ranked = all
            .Select(t =>
            {
                double score = ChineseFuzzyMatcher.ComputeSimilarity(userMsg, t.GroupName);
                foreach (string a in t.SearchAliases)
                {
                    if (!string.IsNullOrWhiteSpace(a) && userMsg.Contains(a, StringComparison.OrdinalIgnoreCase))
                        score = Math.Max(score, 0.95);
                    else
                        score = Math.Max(score, ChineseFuzzyMatcher.ComputeSimilarity(userMsg, a));
                }
                if (t.IsUserScriptGroup || t.IsDomainTarget || t.IsLeyLineTarget) score += 0.05;
                return (Name: t.GroupName, Score: score);
            })
            .OrderByDescending(x => x.Score)
            .Select(x => x.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .ToList();
        return ranked;
    }
}
