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
    private IntentKind _pendingFarmMode = IntentKind.FarmStart;
    private int _pendingDuration;
    private int _pendingCount;
    private TargetOption? _pendingCooldownTarget;
    private List<TargetOption> _pendingCharBundle = new();
    private string _pendingCharName = string.Empty;
    private string _lastDiscussedMaterial = string.Empty;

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

            // 若规则未命中且开启了 AI 大模型大脑，逐条顺序执行 AI 翻译出的每条标准命令（绝不递归调 AI，彻底杜绝多条命令拼接丢失！）
            if (report.Primary.Kind == IntentKind.Unknown && _settings.Current.AiBrainEnabled && _aiClient != null)
            {
                var snap = _orchestrator.CurrentSnapshot;
                var sampleTargets = _catalog.GetUnifiedTargets(snap.BgiRootPath).Take(30).Select(t => t.GroupName).ToList();
                var (commands, naturalReply) = await _aiClient.TryTranslateAsync(_settings.Current, rawMessage, snap, sampleTargets, aliases, ct).ConfigureAwait(false);
                if (commands is { Count: > 0 })
                {
                    var subTexts = new List<string>();
                    byte[]? subImg = null;
                    string? subCap = null;
                    List<List<ActionButton>>? subBtns = null;
                    NluResolutionReport? lastSubReport = null;
                    bool includedStatusReport = false;

                    foreach (string cmd in commands.Take(3))
                    {
                        var subReport = IntentPipeline.Parse(cmd, aliases, HasFreshContext && HasAnyPending(), HasFreshContext && _pendingCooldownTarget != null);
                        lastSubReport = subReport;
                        if (subReport.Primary.Kind == IntentKind.Unknown) continue;
                        if (subReport.Intents.Any(i => i.Kind is IntentKind.Status or IntentKind.Menu)) includedStatusReport = true;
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
                    return new CommandReply
                    {
                        Text = AppendFarmedProgressSummary(naturalReply, stateBefore, _orchestrator.CurrentSnapshot),
                        NluReport = report
                    };
                }
            }

            var reply = await DispatchIntentsAsync(report, ct).ConfigureAwait(false);
            reply.NluReport = report;

            // 手机端发送任意指令后，自动附带「当前已刷进度与收获内容速览」（本身已含完整状态报告或纯菜单时不重复叠加）
            bool skipFooter = report.Intents.Any(i => i.Kind is IntentKind.Status or IntentKind.Menu);
            if (!skipFooter && !string.IsNullOrWhiteSpace(reply.Text))
            {
                reply.Text = AppendFarmedProgressSummary(reply.Text, stateBefore, _orchestrator.CurrentSnapshot);
            }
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
                        PostCompletionPowerAction.Shutdown => "⏻ 已预约：全部任务刷完后 30 秒倒计时自动关机！",
                        PostCompletionPowerAction.Hibernate => "🌙 已预约：全部任务刷完后 30 秒倒计时自动休眠！",
                        _ => "✅ 已取消完后电源动作。"
                    });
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
                    replies.Add(HandleCharacterBuild(state.BgiRootPath, slots.FarmTargetQuery ?? ""));
                    break;

                case IntentKind.QueryWhoUsesMaterial:
                    var users = CharacterMaterialCatalog.FindCharactersUsingMaterial(slots.FarmTargetQuery ?? "");
                    replies.Add(users.Count > 0
                        ? $"🔍 需要【{slots.FarmTargetQuery}】的角色共 {users.Count} 位：{string.Join("、", users.Select(u => u.Name))}"
                        : $"暂未查到使用「{slots.FarmTargetQuery}」的角色突破记录。");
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
                    replies.Add(await HandleConfirmPendingAsync(state).ConfigureAwait(false));
                    break;

                case IntentKind.CancelPending:
                    ClearPendingContext();
                    replies.Add("好的，已取消刚才的待确认操作。");
                    break;

                case IntentKind.SelectCandidateNumber:
                    replies.Add(await HandleCandidateSelectionAsync(state, slots.SelectedCandidateNumber ?? 1).ConfigureAwait(false));
                    break;

                default:
                    replies.Add("🤔 没太明白你的意思～发「状态」「截屏」「刷 慕风蘑菇」「换号」「换队 队伍名」或「菜单」查看全部指令。");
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

    private async Task<string> HandleFarmIntentAsync(SessionSnapshot state, IntentKind mode, ExtractedSlots slots)
    {
        if (!string.IsNullOrWhiteSpace(slots.SoloTaskName))
        {
            var soloPlan = new FarmPlan
            {
                StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                Stages = new() { new() { GroupName = slots.SoloDisplayName ?? slots.SoloTaskName, TaskKind = FarmTaskKinds.Solo, SoloTaskName = slots.SoloTaskName } }
            };
            var res = await _orchestrator.DispatchFarmPlanAsync(soloPlan, isInterrupt: mode == IntentKind.FarmInterrupt, isEnqueue: mode == IntentKind.FarmEnqueue).ConfigureAwait(false);
            return res.Message;
        }

        string query = slots.FarmTargetQuery ?? string.Empty;
        if (string.IsNullOrWhiteSpace(query) && HasFreshContext && !string.IsNullOrWhiteSpace(_lastDiscussedMaterial))
            query = _lastDiscussedMaterial;

        var (exact, cands) = _catalog.ResolveTarget(state.BgiRootPath, query);
        if (exact != null)
        {
            _lastDiscussedMaterial = exact.GroupName;
            _lastContextAt = DateTime.Now;
            return await ExecuteResolvedTargetAsync(state, exact, mode, slots.DurationMinutes, slots.TargetCount, bypassCooldown: false).ConfigureAwait(false);
        }

        if (cands.Count > 0)
        {
            _pendingCandidates = cands.Take(8).ToList();
            _pendingFarmMode = mode;
            _pendingDuration = slots.DurationMinutes;
            _pendingCount = slots.TargetCount;
            _pendingCooldownTarget = null;
            _pendingCharBundle.Clear();
            _lastContextAt = DateTime.Now;

            var sb = new StringBuilder();
            sb.AppendLine($"🔍 找到 {cands.Count} 个相近目标，回复数字序号即可开刷（仅 12 分钟内有效）：");
            for (int i = 0; i < _pendingCandidates.Count; i++)
                sb.AppendLine($"  {i + 1}. {_pendingCandidates[i].DisplayText}");
            if (_pendingCandidates.Count == 1) sb.Append("👉 你是不是要刷它？直接回复「对」或「1」立即开刷！");
            return sb.ToString();
        }

        return $"未在配置组或全图鉴中找到「{query}」，发「找 特产」或「找 怪物」可浏览可用目标。";
    }

    private async Task<string> ExecuteResolvedTargetAsync(
        SessionSnapshot state,
        TargetOption target,
        IntentKind mode,
        int durationMinutes,
        int targetCount,
        bool bypassCooldown)
    {
        if (!bypassCooldown && _settings.Current.EnableCooldownGuard)
        {
            var (onCd, _, reason) = _cooldowns.CheckCooldown(state.CurrentAccount.AccountKey, target.GroupName, target.Category);
            if (onCd)
            {
                _pendingCooldownTarget = target;
                _pendingFarmMode = mode;
                _pendingDuration = durationMinutes;
                _pendingCount = targetCount;
                _pendingCandidates.Clear();
                _lastContextAt = DateTime.Now;
                return $"🧊 防空跑提醒：{reason}\n👉 如果确认仍要强制刷取，请回复「确认」或「强刷」；否则回复「取消」。";
            }
        }

        var plan = new FarmPlan
        {
            ResumeFromBreakpoint = true,
            StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
            Stages = new()
            {
                new FarmStage
                {
                    GroupName = target.GroupName,
                    SourceKey = target.SourceKey,
                    DurationMinutes = durationMinutes,
                    TargetItemName = targetCount > 0 ? target.GroupName : string.Empty,
                    TargetItemCount = targetCount,
                    RouteCount = target.EnabledPathingCount
                }
            }
        };

        var res = await _orchestrator.DispatchFarmPlanAsync(
            plan,
            isInterrupt: mode == IntentKind.FarmInterrupt,
            isEnqueue: mode == IntentKind.FarmEnqueue).ConfigureAwait(false);
        return res.Message;
    }

    private async Task<string> HandleConfirmPendingAsync(SessionSnapshot state)
    {
        if (_pendingCooldownTarget != null)
        {
            var t = _pendingCooldownTarget;
            var m = _pendingFarmMode;
            int d = _pendingDuration, c = _pendingCount;
            ClearPendingContext();
            return await ExecuteResolvedTargetAsync(state, t, m, d, c, bypassCooldown: true).ConfigureAwait(false);
        }
        if (_pendingCharBundle.Count > 0)
        {
            var stages = _pendingCharBundle.Select(b => new FarmStage { GroupName = b.GroupName, SourceKey = b.SourceKey, RouteCount = b.EnabledPathingCount }).ToList();
            ClearPendingContext();
            var res = await _orchestrator.DispatchFarmPlanAsync(new FarmPlan { ResumeFromBreakpoint = true, StandbyOnComplete = true, Stages = stages }).ConfigureAwait(false);
            return res.Message;
        }
        if (_pendingCandidates.Count > 0)
        {
            return await HandleCandidateSelectionAsync(state, 1).ConfigureAwait(false);
        }
        return "当前没有待确认的选项哦。";
    }

    private async Task<string> HandleCandidateSelectionAsync(SessionSnapshot state, int oneBasedIdx)
    {
        if (oneBasedIdx < 1 || oneBasedIdx > _pendingCandidates.Count)
            return $"序号超出范围，请输入 1~{_pendingCandidates.Count}。";
        var chosen = _pendingCandidates[oneBasedIdx - 1];
        var m = _pendingFarmMode;
        int d = _pendingDuration, c = _pendingCount;
        ClearPendingContext();
        return await ExecuteResolvedTargetAsync(state, chosen, m, d, c, bypassCooldown: false).ConfigureAwait(false);
    }

    private async Task<string> HandleInventoryAsync(SessionSnapshot state, string? query)
    {
        string target = string.IsNullOrWhiteSpace(query) ? (HasFreshContext ? _lastDiscussedMaterial : string.Empty) : query.Trim();
        if (string.IsNullOrWhiteSpace(target)) return "请告诉我你想查哪种材料库存，例如「查背包 植绒草」。";
        var plan = new FarmPlan
        {
            StandbyOnComplete = true,
            Stages = new() { new() { GroupName = $"查背包({target})", TaskKind = FarmTaskKinds.Inventory, InventoryItemNames = new() { target } } }
        };
        var res = await _orchestrator.DispatchFarmPlanAsync(plan, isInterrupt: true).ConfigureAwait(false);
        return res.Message;
    }

    private string HandleCharacterBuild(string bgiRoot, string charName)
    {
        var prof = CharacterMaterialCatalog.TryMatchCharacter(charName, allowLooseAlias: true);
        if (prof == null) return $"📘 暂未收录新角色「{charName}」的突破材料表，你可以直接发「刷 特产名」或「刷 怪物名」开刷（也欢迎在 GitHub 仓库提 issue 补充这位角色）。";

        var bundle = new List<TargetOption>();
        var (sp, _) = _catalog.ResolveTarget(bgiRoot, prof.Specialty);
        var (mo, _) = _catalog.ResolveTarget(bgiRoot, prof.MonsterDrop);
        if (sp != null) bundle.Add(sp);
        if (mo != null) bundle.Add(mo);

        _pendingCharBundle = bundle;
        _pendingCharName = prof.Name;
        _lastDiscussedMaterial = prof.Specialty;
        _lastContextAt = DateTime.Now;

        return $"📘 【{prof.Name}】（{prof.Region}）培养核心材料：\n• 突破特产：{prof.Specialty}\n• 怪物掉落：{prof.MonsterDrop}\n👉 直接回复「全刷」或「行」可一键先刷特产再刷怪物！";
    }

    private FarmPlan? ResolvePlanFromSlots(string bgiRoot, ExtractedSlots slots, out string? unresolvedNote)
    {
        unresolvedNote = null;
        if (!string.IsNullOrWhiteSpace(slots.SoloTaskName))
        {
            return new FarmPlan
            {
                StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                Stages = new() { new() { GroupName = slots.SoloDisplayName ?? slots.SoloTaskName, TaskKind = FarmTaskKinds.Solo, SoloTaskName = slots.SoloTaskName } }
            };
        }
        if (string.IsNullOrWhiteSpace(slots.FarmTargetQuery)) return null;

        var (exact, _) = _catalog.ResolveTarget(bgiRoot, slots.FarmTargetQuery);
        if (exact == null)
        {
            unresolvedNote = $"未识别刷取目标「{slots.FarmTargetQuery}」，已暂缓切换（请核对材料名）。";
            return null;
        }
        return new FarmPlan
        {
            ResumeFromBreakpoint = true,
            StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
            Stages = new() { new() { GroupName = exact.GroupName, SourceKey = exact.SourceKey, DurationMinutes = slots.DurationMinutes, TargetItemCount = slots.TargetCount, RouteCount = exact.EnabledPathingCount } }
        };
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
    /// 手机端发送任意指令后自动附带的「当前已刷进度与内容速览」，让玩家每次操作完立刻一眼看到刷了多少东西！
    /// </summary>
    private static string AppendFarmedProgressSummary(string replyText, SessionSnapshot before, SessionSnapshot after)
    {
        if (string.IsNullOrWhiteSpace(replyText)) return replyText;
        if (replyText.Contains("挂机实况", StringComparison.Ordinal) || replyText.Contains("当前已刷进度与内容", StringComparison.Ordinal))
            return replyText;

        // 若刚执行完换号导致本次基线刚重置，用切换前刚统计到的本次收获兜底展示，避免成果“瞬间变 0”
        var s = after;
        var sessionLootSource = after.SessionTotalLootCount > 0 ? after : before;

        var sb = new StringBuilder();
        sb.AppendLine(replyText.TrimEnd());
        sb.AppendLine("──────────────");
        sb.AppendLine("📦 当前已刷进度与内容：");

        string prog = s.TotalTasks > 0
            ? $"{s.GroupName}（{s.CompletedTasks}/{s.TotalTasks}，{s.ProgressPercent:F0}%）"
            : $"{s.GroupName}（{s.PhaseDisplayName}）";
        if (s.SessionStartTime.HasValue && s.EffectiveElapsedSeconds >= 60)
        {
            var ts = TimeSpan.FromSeconds(s.EffectiveElapsedSeconds);
            string elapsed = ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}h{ts.Minutes}m" : $"{(int)ts.TotalMinutes}分钟";
            prog += $"｜耗时 {elapsed}";
        }
        sb.AppendLine($"• 进度：{prog}");

        if (sessionLootSource.SessionTotalLootCount > 0)
        {
            string label = ReferenceEquals(sessionLootSource, before) && after.SessionTotalLootCount == 0 ? "切换前本次已刷" : "本次已刷";
            string bonusPart = sessionLootSource.SessionNahidaBonusCount > 0 ? $"，含草神补录 +{sessionLootSource.SessionNahidaBonusCount}" : "";
            sb.AppendLine($"• {label}：{sessionLootSource.SessionTotalLootCount} 件{bonusPart}（{FormatLootTopList(sessionLootSource.SessionLoot, 6)}）");
        }
        else
        {
            sb.AppendLine("• 本次已刷：暂无拾取");
        }

        if (s.AccountTodayTotalLootCount > 0)
        {
            sb.AppendLine($"• 今日累计：{s.AccountTodayTotalLootCount} 件（{FormatLootTopList(s.AccountTodayLoot, 6)}）");
        }
        else
        {
            sb.AppendLine("• 今日累计：0 件");
        }

        return sb.ToString().TrimEnd();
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
        return $"📖 BetterGI Companion v2.2 全功能口令手册\n" +
               $"当前：{s.PhaseDisplayName} · {accLabel}\n\n" +
               "① 看状态与收获\n" +
               "• 「状态」「截屏」「今天 慕风蘑菇 刷了几个」\n" +
               "• 「战斗方案」「查配队」「体检」\n\n" +
               "② 刷材料 · 限时限量 · 插队排队\n" +
               "• 「刷 慕风蘑菇」「刷 水晶块 30分钟」「刷 晶蝶 50个」\n" +
               "• 「插队 风车菊」（先刷完再自动续跑原任务）\n" +
               "• 「排队 钩钩果」「跳过」「撤回」「列出 特产」\n\n" +
               "③ 角色养成 · 反查用途 · 查背包\n" +
               "• 「养 阿罗夏」（自动查特产+怪物一键连刷）\n" +
               "• 「谁用 植绒草」「查背包 植绒草 慕风蘑菇」\n\n" +
               "④ 自动切队与分号草神偏好（按号隔离）\n" +
               "• 「换队 队伍名」「设置挖矿队 挖矿队」「设置打怪队 主力队」「设置采集队 草神队」\n" +
               "• 「本号有草神」「本号无草神」「朋友没草神」\n\n" +
               "⑤ 暂停控制 · 定时闹钟 · 刷完关机\n" +
               "• 「暂停」「继续」「停止」「跑完停」\n" +
               "• 「30分钟后暂停」「取消定时」\n" +
               "• 「刷完关机」「刷完休眠」「取消关机」\n\n" +
               "⑥ 多号免密与防顶号\n" +
               "• 「账号」「换号」「切号 朋友 刷 植绒草」\n" +
               "• 「我要上线」「空号待命」（关游戏防顶号）「换回我的号」\n\n" +
               "⑦ 一条龙 · 独立任务 · 冷却防白跑\n" +
               "• 「一条龙」「自动秘境」「自动伐木」「自动钓鱼」\n" +
               "• 「冷却」「清冷却 慕风蘑菇」\n" +
               "💡 不会记口令也没关系，直接说大白话也能听懂！";
    }

    private string? TryHandleAccountPrefShortcut(string? rawMessage, SessionSnapshot state)
    {
        if (string.IsNullOrWhiteSpace(rawMessage)) return null;
        string msg = rawMessage.Trim();
        string curKey = state.CurrentAccount.AccountKey;
        string curLabel = state.CurrentAccount.DisplayLabel;

        // 1. 查看当前账号配队与草神设置
        if (msg is "查配队" or "查看配队" or "查看本号配置" or "本号配置" or "配队配置")
        {
            var p = _settings.Current.TryGetAccountPreference(curKey);
            bool nahida = p?.HasNahida ?? NahidaBagSyncAdvisor.HasNahidaInParty(state.DetectedPartyMembers);
            return $"🧭 当前账号【{curLabel}】刷图偏好：\n" +
                   $"• 草神路线：{(nahida ? "有草神（优先草神高效路线）" : "无草神（优先无草神通用路线）")}\n" +
                   $"• 挖矿自动切队：{(string.IsNullOrWhiteSpace(p?.MiningPartyName) ? "未设置" : p.MiningPartyName)}\n" +
                   $"• 打怪自动切队：{(string.IsNullOrWhiteSpace(p?.CombatPartyName) ? "未设置" : p.CombatPartyName)}\n" +
                   $"• 采花自动切队：{(string.IsNullOrWhiteSpace(p?.GatherPartyName) ? "未设置" : p.GatherPartyName)}\n" +
                   "👉 发送「本号无草神」「设置挖矿队 队伍名」「设置打怪队 队伍名」「设置采集队 队伍名」可随时修改！";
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
                return "⚠️ 暂未识别到具体账号 UID，请先进入一次游戏大世界后再设置本号草神偏好。";

            var pref = _settings.Current.GetOrCreateAccountPreference(targetKey);
            pref.HasNahida = hasNahida;
            _settings.Save();
            return hasNahida
                ? $"✅ 已保存：账号【{targetLabel}】标记为「有草神」，后续将优先选用草神高效路线并自动按背包差值补录数量！"
                : $"✅ 已保存：账号【{targetLabel}】标记为「无草神」，后续刷特产将自动避开草神专属路线、优先选用无草神通用路线！";
        }

        // 3. 设置/清空 挖矿队 / 打怪队 / 采集队（兼容逗号/冒号/空格分隔，统一清洗标点）
        var partyMatch = System.Text.RegularExpressions.Regex.Match(
            msg,
            @"^(?<act>设置|修改|绑定|清空|取消)?(?:本号|当前号?)?(?<role>挖矿|采矿|矿石|打怪|战斗|打架|锄地|采花|采集|特产)队(?:伍)?[\s,，、:：\-—]*(?:为|设为|改成|是)?[\s,，、:：\-—]*(?<name>.*)$");
        if (partyMatch.Success)
        {
            string act = partyMatch.Groups["act"].Value;
            string role = partyMatch.Groups["role"].Value;
            string partyName = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(partyMatch.Groups["name"].Value);
            bool isClear = act is "清空" or "取消" || partyName is "无" or "空" or "不换" or "取消";
            if (!isClear && string.IsNullOrWhiteSpace(partyName)) return null;
            if (string.IsNullOrWhiteSpace(curKey) || curKey == "default")
                return "⚠️ 暂未识别到具体账号 UID，请先进入一次游戏大世界后再设置队伍。";

            var pref = _settings.Current.GetOrCreateAccountPreference(curKey);
            string finalName = isClear ? string.Empty : partyName;
            string roleTitle;
            if (role is "挖矿" or "采矿" or "矿石") { pref.MiningPartyName = finalName; roleTitle = "挖矿"; }
            else if (role is "打怪" or "战斗" or "打架" or "锄地") { pref.CombatPartyName = finalName; roleTitle = "打怪/秘境"; }
            else { pref.GatherPartyName = finalName; roleTitle = "采花/特产"; }

            _settings.Save();
            return isClear
                ? $"✅ 已清空账号【{curLabel}】的{roleTitle}自动切队设置。"
                : $"✅ 已为账号【{curLabel}】保存：{roleTitle}任务自动切到队伍【{finalName}】！（连刷不同任务时会自动切换）";
        }

        return null;
    }

    private static List<List<ActionButton>> BuildQuickButtons(SessionSnapshot s) =>
        new()
        {
            new() { new("📊 状态", "状态"), new("📸 截屏", "截屏"), new("⏸ 暂停", "暂停"), new("⏹ 停止", "停止") },
            new() { new("🔄 换号", "换号"), new("🚪 空号待命", "空号待命"), new("📘 查配队", "查配队"), new("🧊 冷却", "冷却") },
            new() { new("⚡ 一条龙", "一条龙"), new("🩺 体检", "体检"), new("📋 全部菜单", "菜单") }
        };

    private IReadOnlyList<string> CollectKnownAliases()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "自己", "朋友" };
        foreach (var p in _vault.GetProfiles()) if (!string.IsNullOrWhiteSpace(p.Alias)) set.Add(p.Alias);
        foreach (var v in _settings.Current.AccountAliases.Values) if (!string.IsNullOrWhiteSpace(v)) set.Add(v);
        return set.ToList();
    }

    private bool HasAnyPending() => _pendingCooldownTarget != null || _pendingCandidates.Count > 0 || _pendingCharBundle.Count > 0;

    private void ClearPendingContext()
    {
        _pendingCooldownTarget = null;
        _pendingCandidates.Clear();
        _pendingCharBundle.Clear();
        _pendingCharName = string.Empty;
        _lastContextAt = DateTime.MinValue;
    }

    private async Task SendProgressAckIfSlowAsync(string msg)
    {
        var cb = _progressAck.Value;
        if (cb != null) try { await cb(msg).ConfigureAwait(false); } catch { }
    }
}
