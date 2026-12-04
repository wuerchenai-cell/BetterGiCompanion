using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Companion.Application.Diagnostics;
using Companion.Application.Orchestration;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Operations;
using Companion.Core.Scheduling;
using Companion.Core.StateMachine;
using Companion.Infrastructure.BetterGi;

namespace Companion.Desktop.ViewModels;

/// <summary>
/// 实时运行队列单项视图模型（支持在概览页与任务排班页一键单项移除）
/// </summary>
public sealed record LiveQueueItemView(int Index, string DisplayIndex, string GroupName, string StageId = "");

/// <summary>
/// 页面 1：运行概览（开箱初始化引导 + 3 大快捷入口 + 实时任务与队列白盒控台 + 收获明细 + QQ/系统实时动态流）
/// </summary>
public sealed partial class DashboardViewModel : ObservableObject
{
    private readonly CommandOrchestrator _orchestrator;
    private readonly HealthDiagnosticsService _diagnostics;
    private readonly ISchedulerEngineBridge _bridge;
    private readonly IScriptRepoSyncService _scriptSync;
    private readonly IAuditLogger _logger;
    private readonly Func<string> _bgiRootResolver;
    private readonly Action<int> _navigateAction;
    private string _lastSessionLootFp = string.Empty;
    private string _lastTodayLootFp = string.Empty;
    private string _lastEventsFp = string.Empty;
    private string _lastLiveQueueFp = string.Empty;
    private string _lastPendingCmdFp = string.Empty;
    private DateTime _lastLibInspectAt = DateTime.MinValue;
    private bool _cachedNeedsPathingSync;
    private bool _checkedSetupOnce;

    [ObservableProperty] private string _phaseDisplayName = "待命中";
    [ObservableProperty] private string _liveActionBadge = string.Empty;
    [ObservableProperty] private string _sessionModeBadge = "主桌面模式";
    [ObservableProperty] private string _accountHeadline = "未识别账号";
    [ObservableProperty] private string _groupName = "暂无运行中任务";
    [ObservableProperty] private string _currentTaskName = "可通过上方入口启动一条龙或任务排班";
    [ObservableProperty] private string _progressText = "待命";
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _etaText = string.Empty;
    [ObservableProperty] private string _sessionLootHeadline = "0 件";
    [ObservableProperty] private string _rateSubtitle = "宝箱 0 · 战斗 0 场";
    [ObservableProperty] private string _todayLootHeadline = "0 件";
    [ObservableProperty] private string _combatStrategyHeadline = "等待进入战斗";
    [ObservableProperty] private string _partySubtitle = "进入战斗后自动识别队伍与战斗策略";
    [ObservableProperty] private string _pauseBtnLabel = "暂停任务";
    [ObservableProperty] private string _feedbackBanner = string.Empty;
    [ObservableProperty] private bool _hasFeedback;
    [ObservableProperty] private string _queueSummaryText = string.Empty;
    [ObservableProperty] private bool _hasQueueSummary;
    [ObservableProperty] private bool _hasLivePipelineBox;
    [ObservableProperty] private bool _hasLiveQueueItems;
    [ObservableProperty] private bool _hasPendingCommands;
    [ObservableProperty] private bool _hasSuspendedStack;
    [ObservableProperty] private string _suspendedStackText = string.Empty;
    [ObservableProperty] private bool _hasReservationSummary;
    [ObservableProperty] private string _reservationSummaryText = string.Empty;
    [ObservableProperty] private bool _hasRecentEvents;
    [ObservableProperty] private bool _isArmPauseEnabled;
    [ObservableProperty] private bool _isSessionLootEmpty = true;
    [ObservableProperty] private bool _isTodayLootEmpty = true;

    // 环境初始化检测引导条（证据 1 & 2：缺 BetterGI 宿主时聚焦安装/选目录，有宿主后再展开具体缺项）
    [ObservableProperty] private bool _needsQuickSetup;
    [ObservableProperty] private bool _isMissingBetterGiHost;
    [ObservableProperty] private bool _hasOtherSetupIssues;
    [ObservableProperty] private string _quickSetupHeadline = "检测到运行环境尚未完成初始化";
    [ObservableProperty] private string _quickSetupHint = string.Empty;
    [ObservableProperty] private bool _needsPathingSync;
    [ObservableProperty] private bool _isSyncingScripts;
    [ObservableProperty] private string _syncScriptsBtnText = "同步官方脚本库";
    [ObservableProperty] private bool _hasLatestOperation;
    [ObservableProperty] private string _latestOperationSummary = string.Empty;
    [ObservableProperty] private string _hostCapabilitySummary = "未探测 BetterGI 0.67.0 外部能力（默认本地日志流模式）";
    /// <summary>证据 3：出门前放心走摘要（真正渲染在 DashboardView.xaml），只汇报已验证事实</summary>
    [ObservableProperty] private string _departureReadinessSummary = "正在核对本机与手机端就绪状态...";
    [ObservableProperty] private string _phoneVerificationStepsText = "手机往返验证：等待开启 QQ 网关";
    [ObservableProperty] private bool _isPhoneRoundTripVerified;
    [ObservableProperty] private bool _isQqReadyWaitingPhoneTest;
    [ObservableProperty] private string _qqNextStepHint = string.Empty;

    [ObservableProperty] private SolidColorBrush _phaseAccentBrush = PhaseVisualHelper.GetPhaseAccentBrush(SessionRunPhase.Offline);
    [ObservableProperty] private SolidColorBrush _phaseSoftBrush = PhaseVisualHelper.GetPhaseSoftBackground(SessionRunPhase.Offline);

    public ObservableCollection<LootEntry> SessionLootItems { get; } = new();
    public ObservableCollection<LootEntry> TodayLootItems { get; } = new();
    public ObservableCollection<AuditEvent> RecentEvents { get; } = new();
    public ObservableCollection<LiveQueueItemView> LiveQueuedItems { get; } = new();
    public ObservableCollection<PendingEngineCommand> LivePendingCommands { get; } = new();
    public ObservableCollection<TrackedOperationRecord> RecentOperations { get; } = new();
    private string _lastOpsFp = string.Empty;

    public DashboardViewModel(
        CommandOrchestrator orchestrator,
        HealthDiagnosticsService diagnostics,
        ISchedulerEngineBridge bridge,
        IScriptRepoSyncService scriptSync,
        IAuditLogger logger,
        Func<string> bgiRootResolver,
        Action<int> navigateAction)
    {
        _orchestrator = orchestrator;
        _diagnostics = diagnostics;
        _bridge = bridge;
        _scriptSync = scriptSync;
        _logger = logger;
        _bgiRootResolver = bgiRootResolver;
        _navigateAction = navigateAction;
    }

    public void UpdateFromSnapshot(SessionSnapshot s)
    {
        PhaseDisplayName = s.PhaseDisplayName;
        LiveActionBadge = string.IsNullOrWhiteSpace(s.LiveActionBadge) ? (s.IsBgiProcessRunning ? "已连接 BetterGI" : "BetterGI 未打开") : s.LiveActionBadge;
        SessionModeBadge = s.IsChildSession ? "桌面分身运行中" : "主桌面模式";
        AccountHeadline = string.IsNullOrWhiteSpace(s.CurrentAccount.MaskedUid)
            ? s.CurrentAccount.DisplayLabel
            : $"{s.CurrentAccount.DisplayLabel} ({s.CurrentAccount.MaskedUid})";
        GroupName = s.IsActivelyWorking || s.TotalTasks > 0 ? s.GroupName : "暂无运行中任务";
        CurrentTaskName = s.CurrentTaskName == "--"
            ? "可通过上方入口启动一条龙或进入任务排班"
            : $"当前路线：{s.CurrentTaskName}";
        ProgressText = s.TotalTasks > 0 ? $"{s.CompletedTasks} / {s.TotalTasks} ({s.ProgressPercent:F0}%)" : "待命";
        ProgressPercent = s.ProgressPercent;
        EtaText = s.EstimatedRemainingMinutes.HasValue
            ? $"预计剩余 {Math.Max(1, (int)Math.Ceiling(s.EstimatedRemainingMinutes.Value))} 分钟"
            : string.Empty;
        SessionLootHeadline = $"{s.SessionTotalLootCount} 件";
        RateSubtitle = s.ItemsPerHour >= 1
            ? $"约 {s.ItemsPerHour:F0} 件/小时 · 宝箱 {s.SessionChestCount} · 战斗 {s.SessionFightCount} 场"
            : $"宝箱 {s.SessionChestCount} · 战斗 {s.SessionFightCount} 场";
        TodayLootHeadline = $"{s.AccountTodayTotalLootCount} 件";
        CombatStrategyHeadline = string.IsNullOrWhiteSpace(s.ActiveCombatStrategyName) ? "等待进入战斗" : s.ActiveCombatStrategyName;
        PartySubtitle = string.IsNullOrWhiteSpace(s.DetectedPartyMembers)
            ? "进入战斗后自动识别当前队伍"
            : $"当前队伍：{s.DetectedPartyMembers}";
        PauseBtnLabel = s.Phase == SessionRunPhase.Paused ? "继续任务" : "暂停任务";
        IsArmPauseEnabled = _orchestrator.ArmPauseAfterCurrent;

        // 实时白盒同步：已生效排队 + 插队冻结栈 + 待生效热命令（0ms 与 QQ 指令完全同步！）
        string liveQfp = string.Join("|", s.SchedulerQueuedGroups) + "##" + string.Join("|", s.SchedulerQueuedStageIds);
        if (!string.Equals(liveQfp, _lastLiveQueueFp, StringComparison.Ordinal))
        {
            _lastLiveQueueFp = liveQfp;
            LiveQueuedItems.Clear();
            for (int i = 0; i < s.SchedulerQueuedGroups.Count; i++)
            {
                string sid = i < s.SchedulerQueuedStageIds.Count ? s.SchedulerQueuedStageIds[i] : string.Empty;
                LiveQueuedItems.Add(new LiveQueueItemView(i, $"#{i + 1}", s.SchedulerQueuedGroups[i], sid));
            }
        }
        HasLiveQueueItems = LiveQueuedItems.Count > 0;

        string pendFp = string.Join("|", s.PendingEngineCommands.Select(c => $"{c.Seq}:{c.Summary}"));
        if (!string.Equals(pendFp, _lastPendingCmdFp, StringComparison.Ordinal))
        {
            _lastPendingCmdFp = pendFp;
            LivePendingCommands.Clear();
            foreach (var c in s.PendingEngineCommands) LivePendingCommands.Add(c);
        }
        HasPendingCommands = LivePendingCommands.Count > 0;

        if (s.SchedulerSuspendedStack.Count > 0)
        {
            SuspendedStackText = string.Join(" → ", s.SchedulerSuspendedStack);
            HasSuspendedStack = true;
        }
        else if (s.SchedulerIsInterrupted && !string.IsNullOrWhiteSpace(s.SchedulerSuspendedSummary))
        {
            SuspendedStackText = s.SchedulerSuspendedSummary;
            HasSuspendedStack = true;
        }
        else
        {
            SuspendedStackText = string.Empty;
            HasSuspendedStack = false;
        }

        var resParts = new List<string>();
        if (_orchestrator.ArmPauseAfterCurrent) resParts.Add("本条路线跑完自动暂停");
        if (_orchestrator.TimerPauseDeadline.HasValue)
        {
            int remMin = Math.Max(1, (int)Math.Ceiling((_orchestrator.TimerPauseDeadline.Value - DateTime.Now).TotalMinutes));
            resParts.Add($"约 {remMin} 分钟后自动暂停");
        }
        if (_orchestrator.PendingPowerAction != PostCompletionPowerAction.None)
            resParts.Add(_orchestrator.PendingPowerAction == PostCompletionPowerAction.Shutdown ? "全部刷完自动关机" : "全部刷完自动休眠");
        if (_orchestrator.IsAutopilotRunning && !string.IsNullOrWhiteSpace(_orchestrator.AutopilotStatusText))
            resParts.Add(_orchestrator.AutopilotStatusText);
        ReservationSummaryText = resParts.Count > 0 ? "预约动作：" + string.Join(" · ", resParts) : string.Empty;
        HasReservationSummary = resParts.Count > 0;

        HasLivePipelineBox = HasLiveQueueItems || HasPendingCommands || HasSuspendedStack || HasReservationSummary;

        var upcoming = s.EffectiveUpcomingGroups;
        if (upcoming.Count > 0)
        {
            QueueSummaryText = $"后续排班（{upcoming.Count}项）：" + string.Join(" → ", upcoming);
            HasQueueSummary = true;
        }
        else if (HasSuspendedStack)
        {
            QueueSummaryText = $"已冻结原任务（插队后自动恢复）：{SuspendedStackText}";
            HasQueueSummary = true;
        }
        else
        {
            QueueSummaryText = string.Empty;
            HasQueueSummary = false;
        }

        // 实时检查是否还需要萌新初始化（证据 1 & 2：缺 BetterGI 宿主时聚焦装/选，不把热键和路线库全糊在一张卡片里）
        bool missingHotkeys = !s.HasSuspendHotkey || !s.HasCancelHotkey;
        string bgiRoot = s.BgiRootPath;
        bool missingDir = string.IsNullOrWhiteSpace(bgiRoot) || !System.IO.File.Exists(System.IO.Path.Combine(bgiRoot, "BetterGI.exe"));
        bool missingJs = !missingDir && !System.IO.File.Exists(System.IO.Path.Combine(bgiRoot, "User", "JsScript", "HudTimeScheduler", "main.js"));
        if (!missingDir && (DateTime.UtcNow - _lastLibInspectAt).TotalSeconds >= 30)
        {
            _lastLibInspectAt = DateTime.UtcNow;
            _cachedNeedsPathingSync = _scriptSync.InspectLibraryStatus(bgiRoot).NeedsPathingSync;
        }
        NeedsPathingSync = !missingDir && _cachedNeedsPathingSync;
        IsMissingBetterGiHost = missingDir;
        HasOtherSetupIssues = !missingDir && (missingHotkeys || missingJs || NeedsPathingSync);
        NeedsQuickSetup = IsMissingBetterGiHost || HasOtherSetupIssues;

        if (IsMissingBetterGiHost)
        {
            QuickSetupHeadline = "第一步：先找到电脑上的 BetterGI";
            QuickSetupHint = "游戏任务由电脑上的 BetterGI 执行，Companion 负责接你的 QQ 消息。目前还没找到 BetterGI.exe：没安装可先下载，已安装请直接选择 BetterGI 文件夹。";
        }
        else if (HasOtherSetupIssues)
        {
            var issues = new List<string>();
            if (missingHotkeys) issues.Add("暂停/停止热键 F9/F10（用于手机远程随时暂停或急停）");
            if (missingJs) issues.Add("内置调度与通用战斗脚本（用于接力多目标采集）");
            if (NeedsPathingSync) issues.Add("官方地图采集路线库（当前少于 20 条，仅作全局库规模提示；实际下单会按你点的材料逐项检查路线）");
            QuickSetupHeadline = "BetterGI 已找到，还差几项即可开跑大世界采集";
            QuickSetupHint = "待完成项：" + string.Join("；", issues) + "。（若只想先测试手机 QQ 遥控，可直接跳过本步前往「远程控制」）";
        }
        else if (!_checkedSetupOnce)
        {
            _checkedSetupOnce = true;
            QuickSetupHint = string.Empty;
        }

        PhaseAccentBrush = PhaseVisualHelper.GetPhaseAccentBrush(s.Phase);
        PhaseSoftBrush = PhaseVisualHelper.GetPhaseSoftBackground(s.Phase);

        var sessTop = s.SessionLoot.Take(24).ToList();
        IsSessionLootEmpty = sessTop.Count == 0;
        string sessFp = string.Join(";", sessTop.Select(x => $"{x.Name}:{x.Count}:{x.IconFilePath}"));
        if (!string.Equals(sessFp, _lastSessionLootFp, StringComparison.Ordinal))
        {
            _lastSessionLootFp = sessFp;
            SessionLootItems.Clear();
            foreach (var l in sessTop) SessionLootItems.Add(l);
        }

        var todayTop = s.AccountTodayLoot.Take(24).ToList();
        IsTodayLootEmpty = todayTop.Count == 0;
        string todayFp = string.Join(";", todayTop.Select(x => $"{x.Name}:{x.Count}:{x.IconFilePath}"));
        if (!string.Equals(todayFp, _lastTodayLootFp, StringComparison.Ordinal))
        {
            _lastTodayLootFp = todayFp;
            TodayLootItems.Clear();
            foreach (var l in todayTop) TodayLootItems.Add(l);
        }

        var evs = _logger.GetRecentEvents(12).Reverse().ToList();
        string evFp = string.Join(";", evs.Select(e => $"{e.TimeText}:{e.Category}:{e.TraceId}:{e.Message}"));
        if (!string.Equals(evFp, _lastEventsFp, StringComparison.Ordinal))
        {
            _lastEventsFp = evFp;
            RecentEvents.Clear();
            foreach (var ev in evs) RecentEvents.Add(ev);
        }
        HasRecentEvents = RecentEvents.Count > 0;

        // 三端同源任务卡摘要同步
        if (_orchestrator.Operations != null)
        {
            var ops = _orchestrator.Operations.GetRecentOperations(8);
            string opsFp = string.Join("|", ops.Select(o => $"{o.ShortNumber}:{o.ExecutionState}:{o.GoalOutcome}:{o.VerifiedDelta}:{o.DeliveryState}"));
            if (!string.Equals(opsFp, _lastOpsFp, StringComparison.Ordinal))
            {
                _lastOpsFp = opsFp;
                RecentOperations.Clear();
                foreach (var o in ops) RecentOperations.Add(o);
            }
            var latestOp = ops.FirstOrDefault();
            HasLatestOperation = latestOp != null;
            LatestOperationSummary = latestOp != null ? latestOp.FormatPlayerSummary(includeDetails: false) : string.Empty;
        }
    }

    public void ShowExternalFeedback(string msg) => SetFeedback(msg);

    /// <summary>
    /// 证据 3：出门前放心走状态聚合——仅汇报已验证的事实（本机准备度 + QQ 分步绑定诊断 + 手机往返 3 步状态），无手机回包绝不伪造已连通！
    /// </summary>
    public void UpdateRemoteReadiness(bool isBotRunning, bool isBotConnected, DateTime? lastRoundTripUtc, string? lastRoundTripSummary)
    {
        UpdateRemoteReadiness(isBotRunning, isBotConnected, null, null, null, null, lastRoundTripUtc, lastRoundTripSummary);
    }

    public void UpdateRemoteReadiness(
        bool isBotRunning,
        bool isBotConnected,
        QqBindingDiagnostic? bindingDiag,
        DateTime? lastOwnerMessageReceivedUtc,
        DateTime? lastOwnerReplySubmittedUtc,
        string? lastOwnerReplyError,
        DateTime? lastRoundTripUtc,
        string? lastRoundTripSummary)
    {
        string localPart = IsMissingBetterGiHost
            ? "本机待定位 BetterGI.exe"
            : (HasOtherSetupIssues ? "BetterGI 已就绪（采集热键/路线待完善）" : "本机目录/热键/引擎已就绪");

        string phonePart;
        if (isBotConnected)
        {
            phonePart = "QQ 网关已连上平台";
        }
        else if (isBotRunning)
        {
            phonePart = "QQ 网关正在连接平台";
        }
        else if (bindingDiag != null && !bindingDiag.IsReadyToStart)
        {
            phonePart = $"QQ 遥控待配置（{bindingDiag.Headline}）";
        }
        else
        {
            phonePart = "QQ 遥控未开启";
        }

        if (isBotConnected)
        {
            if (lastOwnerMessageReceivedUtc.HasValue && lastRoundTripUtc.HasValue && string.IsNullOrWhiteSpace(lastOwnerReplyError))
            {
                IsPhoneRoundTripVerified = true;
                IsQqReadyWaitingPhoneTest = false;
                PhoneVerificationStepsText = $"① 等待手机消息 ✅ → ② 已收到({lastOwnerMessageReceivedUtc.Value.ToLocalTime():HH:mm:ss}) ✅ → ③ 回复已提交({lastRoundTripUtc.Value.ToLocalTime():HH:mm:ss} · {lastRoundTripSummary}) ✅";
                QqNextStepHint = string.Empty;
            }
            else if (lastOwnerMessageReceivedUtc.HasValue && !string.IsNullOrWhiteSpace(lastOwnerReplyError))
            {
                IsPhoneRoundTripVerified = false;
                IsQqReadyWaitingPhoneTest = true;
                PhoneVerificationStepsText = $"① 等待手机消息 ✅ → ② 已收到({lastOwnerMessageReceivedUtc.Value.ToLocalTime():HH:mm:ss}) ✅ → ③ 回复提交失败 ❌";
                QqNextStepHint = $"已收到手机消息，但提交 QQ 回复失败：{lastOwnerReplyError}。请在手机重发「状态」或到「远程控制」排查。";
            }
            else if (lastOwnerMessageReceivedUtc.HasValue)
            {
                IsPhoneRoundTripVerified = false;
                IsQqReadyWaitingPhoneTest = false;
                PhoneVerificationStepsText = $"① 等待手机消息 ✅ → ② 已收到({lastOwnerMessageReceivedUtc.Value.ToLocalTime():HH:mm:ss}) ✅ → ③ 正在提交回复...";
                QqNextStepHint = string.Empty;
            }
            else
            {
                IsPhoneRoundTripVerified = false;
                IsQqReadyWaitingPhoneTest = true;
                PhoneVerificationStepsText = "① 等待手机消息（进行中） → ② 已收到 → ③ 回复已提交";
                QqNextStepHint = "已连上 QQ 平台。现在用刚绑定的 QQ 私聊机器人，发「状态」，这一步不会启动游戏。";
            }
        }
        else
        {
            IsPhoneRoundTripVerified = false;
            IsQqReadyWaitingPhoneTest = false;
            PhoneVerificationStepsText = bindingDiag != null && !bindingDiag.IsReadyToStart
                ? $"手机联调卡点：{bindingDiag.NextActionText}"
                : (isBotRunning ? "正在连接 QQ 平台，请稍候..." : "尚未开启手机 QQ 遥控（前往「远程控制」完成绑定并开启后，用手机发「状态」即可实测）。");
            QqNextStepHint = string.Empty;
        }

        string rtPart = lastRoundTripUtc.HasValue
            ? $"最近手机实测往返：{lastRoundTripUtc.Value.ToLocalTime():HH:mm:ss}（{lastRoundTripSummary}）"
            : "尚未完成手机端实测往返";
        DepartureReadinessSummary = $"{localPart} · {phonePart} · {rtPart}";
    }

    private void SetFeedback(string msg)
    {
        FeedbackBanner = msg;
        HasFeedback = !string.IsNullOrWhiteSpace(msg);
    }

    [RelayCommand]
    private void OpenBetterGiDownload()
    {
        try
        {
            Process.Start(new ProcessStartInfo(SettingsViewModel.BetterGiDownloadUrl) { UseShellExecute = true });
            SetFeedback("已打开 BetterGI 官方下载页。下载安装并运行一次后，点击「重新检测」或选择 BetterGI 文件夹即可。");
        }
        catch (Exception ex)
        {
            SetFeedback($"打开 BetterGI 官方下载页失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void SelectBetterGiFolder()
    {
        SetFeedback("已为你打开「系统设置」页面：请在常规设置中点击「浏览...」选择包含 BetterGI.exe 的文件夹，并点击「保存设置」。");
        _navigateAction(4);
    }

    [RelayCommand]
    private void ReDetectEnvironment()
    {
        _lastLibInspectAt = DateTime.MinValue;
        string root = _bgiRootResolver();
        if (BetterGiEnvironmentService.IsValidBgiRoot(root))
        {
            _cachedNeedsPathingSync = _scriptSync.InspectLibraryStatus(root).NeedsPathingSync;
            IsMissingBetterGiHost = false;
            SetFeedback($"✅ 已检测到 BetterGI 目录：{root}");
        }
        else
        {
            IsMissingBetterGiHost = true;
            SetFeedback("仍未检测到 BetterGI.exe。如已安装，请点击「已安装，选择文件夹」手动定位；如未安装请先下载 BetterGI。");
        }
    }

    [RelayCommand]
    private void OneClickAutoSetup()
    {
        string root = _bgiRootResolver();
        if (!BetterGiEnvironmentService.IsValidBgiRoot(root))
        {
            SetFeedback("还没找到 BetterGI.exe，已为你跳转到「系统设置」页面，点一下「浏览...」选中 BetterGI 文件夹即可。");
            _navigateAction(4);
            return;
        }
        var msgs = new List<string>();
        var eng = _bridge.EnsureEngineDeployed(root, forceOverwriteScript: false);
        msgs.Add(eng.Ok ? eng.Message : eng.Message);

        var snap = _orchestrator.CurrentSnapshot;
        if (!snap.HasSuspendHotkey || !snap.HasCancelHotkey)
        {
            var hk = BetterGiEnvironmentService.BindRecommendedHotkeys(root);
            msgs.Add(hk.Message);
        }
        _lastLibInspectAt = DateTime.MinValue;
        SetFeedback(string.Join("；", msgs));
    }

    [RelayCommand]
    private async Task SyncOfficialScriptsAsync()
    {
        if (IsSyncingScripts) return;
        string root = _bgiRootResolver();
        if (!BetterGiEnvironmentService.IsValidBgiRoot(root))
        {
            SetFeedback("还没找到 BetterGI.exe，请先在「系统设置」选中 BetterGI 文件夹。");
            _navigateAction(4);
            return;
        }

        IsSyncingScripts = true;
        SyncScriptsBtnText = "下载中...";
        try
        {
            var progress = new Progress<string>(msg => SetFeedback(msg));
            var res = await _scriptSync.SyncOfficialRepositoryAsync(root, progress);
            _lastLibInspectAt = DateTime.MinValue;
            if (res.Ok) _cachedNeedsPathingSync = false;
            NeedsPathingSync = _cachedNeedsPathingSync;
            SetFeedback(res.Message);
        }
        finally
        {
            IsSyncingScripts = false;
            SyncScriptsBtnText = "同步官方脚本库";
        }
    }

    [RelayCommand]
    private void GoToPickMaterial() => _navigateAction(1);

    [RelayCommand]
    private void GoToAccounts() => _navigateAction(2);

    [RelayCommand]
    private void GoToRemoteBot() => _navigateAction(3);

    [RelayCommand]
    private void GoToSettings() => _navigateAction(4);

    [RelayCommand]
    private async Task TogglePauseAsync() => SetFeedback((await _orchestrator.SetPauseStateAsync(_orchestrator.CurrentSnapshot.Phase != SessionRunPhase.Paused, "主控台")).Message);

    [RelayCommand]
    private async Task ProbeHostCapabilitiesAsync()
    {
        var cap = await _orchestrator.ProbeHostCapabilitiesAsync();
        HostCapabilitySummary = cap.SummaryNote;
        SetFeedback($"BetterGI 宿主能力探测：{cap.SummaryNote}");
    }

    [RelayCommand]
    private async Task StopTaskAsync() => SetFeedback((await _orchestrator.StopCurrentTaskAsync()).Message);

    [RelayCommand]
    private void ToggleArmPause()
    {
        var s = _orchestrator.CurrentSnapshot;
        _orchestrator.ArmPauseAfterCurrent = !_orchestrator.ArmPauseAfterCurrent;
        if (_orchestrator.ArmPauseAfterCurrent)
        {
            _orchestrator.ArmedGroupName = s.GroupName;
            _orchestrator.ArmedBaselineCompleted = s.ThisRunCompletedCount;
            SetFeedback($"已预约：当前这条路线跑完后会自动暂停。");
        }
        else
        {
            SetFeedback("已取消预约跑完暂停。");
        }
        IsArmPauseEnabled = _orchestrator.ArmPauseAfterCurrent;
    }

    [RelayCommand]
    private void SkipStage() => SetFeedback(_orchestrator.SkipCurrentStage().Message);

    [RelayCommand]
    private void UndoLastCommand() => SetFeedback(_orchestrator.UndoLastCommand().Message);

    [RelayCommand]
    private void RemoveLiveQueueItem(LiveQueueItemView? item)
    {
        if (item == null) return;
        SetFeedback(_orchestrator.RemoveQueueAt(item.Index, item.StageId).Message);
    }

    [RelayCommand]
    private void ClearLiveQueue() => SetFeedback(_orchestrator.ClearQueue().Message);

    [RelayCommand]
    private void ResumeSuspendedStack() => SetFeedback(_orchestrator.ResumeInterruptedStack().Message);

    [RelayCommand]
    private async Task LaunchOneDragonAsync() => SetFeedback((await _orchestrator.LaunchOneDragonAsync()).Message);
}
