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
using Companion.Core.StateMachine;
using Companion.Infrastructure.BetterGi;

namespace Companion.Desktop.ViewModels;

/// <summary>
/// 页面 1：萌新友好首页（开箱一键配置 + 3 大直觉场景入口 + 实时进度控台 + 高清材料收获墙）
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
    private DateTime _lastLibInspectAt = DateTime.MinValue;
    private bool _cachedNeedsPathingSync;
    private bool _checkedSetupOnce;

    [ObservableProperty] private string _phaseDisplayName = "待命中";
    [ObservableProperty] private string _liveActionBadge = string.Empty;
    [ObservableProperty] private string _sessionModeBadge = "主桌面模式";
    [ObservableProperty] private string _accountHeadline = "未识别账号";
    [ObservableProperty] private string _groupName = "还没开始挂机";
    [ObservableProperty] private string _currentTaskName = "点击下方「一键清日常」或「去挑材料刷」即可开始";
    [ObservableProperty] private string _progressText = "待命中";
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _etaText = string.Empty;
    [ObservableProperty] private string _sessionLootHeadline = "0 件";
    [ObservableProperty] private string _rateSubtitle = "宝箱 0 · 战斗 0 场";
    [ObservableProperty] private string _todayLootHeadline = "0 件";
    [ObservableProperty] private string _combatStrategyHeadline = "暂未进入战斗";
    [ObservableProperty] private string _partySubtitle = "进入战斗后会自动显示队伍与脚本";
    [ObservableProperty] private string _pauseBtnLabel = "暂停挂机";
    [ObservableProperty] private string _feedbackBanner = string.Empty;
    [ObservableProperty] private bool _hasFeedback;
    [ObservableProperty] private string _queueSummaryText = string.Empty;
    [ObservableProperty] private bool _hasQueueSummary;
    [ObservableProperty] private bool _isArmPauseEnabled;
    [ObservableProperty] private bool _isSessionLootEmpty = true;
    [ObservableProperty] private bool _isTodayLootEmpty = true;

    // 萌新开箱自动体检引导条（含官方脚本与路线库缺失自动提示）
    [ObservableProperty] private bool _needsQuickSetup;
    [ObservableProperty] private string _quickSetupHint = string.Empty;
    [ObservableProperty] private bool _needsPathingSync;
    [ObservableProperty] private bool _isSyncingScripts;
    [ObservableProperty] private string _syncScriptsBtnText = "一键装齐路线库";

    [ObservableProperty] private SolidColorBrush _phaseAccentBrush = PhaseVisualHelper.GetPhaseAccentBrush(SessionRunPhase.Offline);
    [ObservableProperty] private SolidColorBrush _phaseSoftBrush = PhaseVisualHelper.GetPhaseSoftBackground(SessionRunPhase.Offline);

    public ObservableCollection<LootEntry> SessionLootItems { get; } = new();
    public ObservableCollection<LootEntry> TodayLootItems { get; } = new();
    public ObservableCollection<AuditEvent> RecentEvents { get; } = new();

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
        GroupName = s.IsActivelyWorking || s.TotalTasks > 0 ? s.GroupName : "当前没有正在刷的任务";
        CurrentTaskName = s.CurrentTaskName == "--"
            ? "点上方「一键清日常」或「去挑材料刷」就能直接开挂"
            : $"正在跑：{s.CurrentTaskName}";
        ProgressText = s.TotalTasks > 0 ? $"{s.CompletedTasks} / {s.TotalTasks} ({s.ProgressPercent:F0}%)" : "待命中";
        ProgressPercent = s.ProgressPercent;
        EtaText = s.EstimatedRemainingMinutes.HasValue
            ? $"大约还需 {Math.Max(1, (int)Math.Ceiling(s.EstimatedRemainingMinutes.Value))} 分钟"
            : string.Empty;
        SessionLootHeadline = $"{s.SessionTotalLootCount} 件";
        RateSubtitle = s.ItemsPerHour >= 1
            ? $"约 {s.ItemsPerHour:F0} 件/小时 · 宝箱 {s.SessionChestCount} · 战斗 {s.SessionFightCount} 场"
            : $"宝箱 {s.SessionChestCount} · 战斗 {s.SessionFightCount} 场";
        TodayLootHeadline = $"{s.AccountTodayTotalLootCount} 件";
        CombatStrategyHeadline = string.IsNullOrWhiteSpace(s.ActiveCombatStrategyName) ? "等待进战斗" : s.ActiveCombatStrategyName;
        PartySubtitle = string.IsNullOrWhiteSpace(s.DetectedPartyMembers)
            ? "进入战斗后会自动显示队伍"
            : $"当前队伍：{s.DetectedPartyMembers}";
        PauseBtnLabel = s.Phase == SessionRunPhase.Paused ? "继续挂机" : "暂停挂机";
        IsArmPauseEnabled = _orchestrator.ArmPauseAfterCurrent;

        if (s.SchedulerQueuedGroups.Count > 0)
        {
            QueueSummaryText = $"接下来还会继续刷：" + string.Join(" → ", s.SchedulerQueuedGroups);
            HasQueueSummary = true;
        }
        else if (s.SchedulerIsInterrupted)
        {
            QueueSummaryText = $"已临时暂停原任务（稍后自动接着刷）：{s.SchedulerSuspendedSummary}";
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
            if (missingDir) issues.Add("还没找到 BetterGI 文件夹");
            if (missingHotkeys) issues.Add("还没设置暂停/停止快捷键 (F9/F10)");
            if (missingJs) issues.Add("还没安装自带调度与通用战斗脚本");
            if (NeedsPathingSync) issues.Add("还没装地图采集路线库（可点「一键装齐路线库」自动下载）");
            QuickSetupHint = "初次使用只需点右侧按钮，软件帮你全自动搞定：" + string.Join("、", issues);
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

        var evs = _logger.GetRecentEvents(20);
        string evFp = string.Join(";", evs.Select(e => $"{e.TimeText}:{e.Category}:{e.TraceId}:{e.Message}"));
        if (!string.Equals(evFp, _lastEventsFp, StringComparison.Ordinal))
        {
            _lastEventsFp = evFp;
            RecentEvents.Clear();
            foreach (var ev in evs) RecentEvents.Add(ev);
        }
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
            SyncScriptsBtnText = "一键装齐路线库";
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
    private async Task LaunchOneDragonAsync() => SetFeedback((await _orchestrator.LaunchOneDragonAsync()).Message);
}
