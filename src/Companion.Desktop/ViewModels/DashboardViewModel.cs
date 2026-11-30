using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Companion.Application.Diagnostics;
using Companion.Application.Orchestration;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Scheduling;
using Companion.Core.StateMachine;
using Companion.Infrastructure.BetterGi;

namespace Companion.Desktop.ViewModels;

/// <summary>
/// 实时运行队列单项视图模型（支持在概览页与任务排班页一键单项移除）
/// </summary>
public sealed record LiveQueueItemView(int Index, string DisplayIndex, string GroupName);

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

    // 环境初始化检测引导条
    [ObservableProperty] private bool _needsQuickSetup;
    [ObservableProperty] private string _quickSetupHint = string.Empty;
    [ObservableProperty] private bool _needsPathingSync;
    [ObservableProperty] private bool _isSyncingScripts;
    [ObservableProperty] private string _syncScriptsBtnText = "同步官方脚本库";

    [ObservableProperty] private SolidColorBrush _phaseAccentBrush = PhaseVisualHelper.GetPhaseAccentBrush(SessionRunPhase.Offline);
    [ObservableProperty] private SolidColorBrush _phaseSoftBrush = PhaseVisualHelper.GetPhaseSoftBackground(SessionRunPhase.Offline);

    public ObservableCollection<LootEntry> SessionLootItems { get; } = new();
    public ObservableCollection<LootEntry> TodayLootItems { get; } = new();
    public ObservableCollection<AuditEvent> RecentEvents { get; } = new();
    public ObservableCollection<LiveQueueItemView> LiveQueuedItems { get; } = new();
    public ObservableCollection<PendingEngineCommand> LivePendingCommands { get; } = new();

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
        string liveQfp = string.Join("|", s.SchedulerQueuedGroups);
        if (!string.Equals(liveQfp, _lastLiveQueueFp, StringComparison.Ordinal))
        {
            _lastLiveQueueFp = liveQfp;
            LiveQueuedItems.Clear();
            for (int i = 0; i < s.SchedulerQueuedGroups.Count; i++)
                LiveQueuedItems.Add(new LiveQueueItemView(i, $"#{i + 1}", s.SchedulerQueuedGroups[i]));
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

        // 实时检查是否还需要萌新一键初始化（目录缺失 / 未绑 F9F10 / 未装自带调度脚本 / 还没装地图路线库）
        bool missingHotkeys = !s.HasSuspendHotkey || !s.HasCancelHotkey;
        string bgiRoot = s.BgiRootPath;
        bool missingJs = !string.IsNullOrWhiteSpace(bgiRoot) && !System.IO.File.Exists(System.IO.Path.Combine(bgiRoot, "User", "JsScript", "HudTimeScheduler", "main.js"));
        bool missingDir = string.IsNullOrWhiteSpace(bgiRoot) || !System.IO.File.Exists(System.IO.Path.Combine(bgiRoot, "BetterGI.exe"));
        if (!missingDir && (DateTime.UtcNow - _lastLibInspectAt).TotalSeconds >= 30)
        {
            _lastLibInspectAt = DateTime.UtcNow;
            _cachedNeedsPathingSync = _scriptSync.InspectLibraryStatus(bgiRoot).NeedsPathingSync;
        }
        NeedsPathingSync = !missingDir && _cachedNeedsPathingSync;
        NeedsQuickSetup = missingDir || missingHotkeys || missingJs || NeedsPathingSync;
        if (NeedsQuickSetup)
        {
            var issues = new List<string>();
            if (missingDir) issues.Add("未定位 BetterGI 目录");
            if (missingHotkeys) issues.Add("未绑定暂停/停止热键 (F9/F10)");
            if (missingJs) issues.Add("未部署内置调度与通用战斗脚本");
            if (NeedsPathingSync) issues.Add("未同步官方地图追踪路线库");
            QuickSetupHint = "待完成项：" + string.Join("、", issues);
        }
        else if (!_checkedSetupOnce)
        {
            _checkedSetupOnce = true;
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
    }

    public void ShowExternalFeedback(string msg) => SetFeedback(msg);

    private void SetFeedback(string msg)
    {
        FeedbackBanner = msg;
        HasFeedback = !string.IsNullOrWhiteSpace(msg);
    }

    [RelayCommand]
    private void OneClickAutoSetup()
    {
        string root = _bgiRootResolver();
        if (!BetterGiEnvironmentService.IsValidBgiRoot(root))
        {
            SetFeedback("还没找到 BetterGI.exe，已为你跳转到「检查与设置」页面，点一下「浏览」选中 BetterGI 文件夹即可。");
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
            SetFeedback("还没找到 BetterGI.exe，请先在「检查与设置」选中 BetterGI 文件夹。");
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
    private async Task TogglePauseAsync() => SetFeedback((await _orchestrator.TogglePauseResumeAsync()).Message);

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
        SetFeedback(_orchestrator.RemoveQueueAt(item.Index).Message);
    }

    [RelayCommand]
    private void ClearLiveQueue() => SetFeedback(_orchestrator.ClearQueue().Message);

    [RelayCommand]
    private void ResumeSuspendedStack() => SetFeedback(_orchestrator.ResumeInterruptedStack().Message);

    [RelayCommand]
    private async Task LaunchOneDragonAsync() => SetFeedback((await _orchestrator.LaunchOneDragonAsync()).Message);
}
