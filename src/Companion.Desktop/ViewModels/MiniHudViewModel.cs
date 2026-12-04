using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Companion.Application.Orchestration;
using Companion.Core.Contracts;
using Companion.Core.StateMachine;
using Companion.Infrastructure.BetterGi;

namespace Companion.Desktop.ViewModels;

/// <summary>
/// 三态实用伴随浮窗 ViewModel：
/// • 态 1（IsMiniOrbMode=true）：游戏最小化/被其他软件遮挡时，自动变为屏幕底角极小悬浮球（仅显示状态圆点 + 进度 + 收获数，绝不挡屏！）
/// • 态 2A（IsMiniOrbMode=false, IsExpanded=false）：游戏可见时停靠在用户自定义相对位置（默认左下安全区）的极微贴字胶囊条；
/// • 态 2B（IsMiniOrbMode=false, IsExpanded=true）：向上弹出的精致实用伴随面板（图文材料采集清单 + 3页签 + 战斗方案 + 全高频控制 + BGI深度联动）！
/// </summary>
public sealed partial class MiniHudViewModel : ObservableObject
{
    private readonly CommandOrchestrator _orchestrator;
    private readonly ISessionSnapshotSource _snapshotSource;
    private readonly IBgiAutomationDriver _driver;
    private readonly IRemoteBotGateway _qqBot;
    private readonly ISettingsStore _settings;
    private readonly Action<int?> _openStudioAtTabAction;
    private readonly Action _resetPositionAction;
    private readonly Action _settingsChangedAction;
    private readonly Action _restoreGameWindowAction;

    private SessionSnapshot _latest = new();
    private int _activeLootTab; // 0=本次收获, 1=本号今日, 2=异常路线
    private string _lastLootFingerprint = string.Empty;
    private DateTime _toastExpireAt = DateTime.MinValue;

    // 形态状态
    [ObservableProperty] private bool _isMiniOrbMode;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isMoreToolsExpanded;

    // 迷你悬浮球与常驻胶囊摘要
    [ObservableProperty] private string _orbCompactText = "待命";
    [ObservableProperty] private string _capsuleSummaryText = "就绪 · 今日 0 件";
    [ObservableProperty] private string _capsuleActionBtnText = "⏸";
    [ObservableProperty] private string _expandChevronText = "▴";

    // 徽章与状态
    [ObservableProperty] private bool _isChildSession;
    [ObservableProperty] private bool _isActivelyWorking;
    [ObservableProperty] private bool _isPausedState;
    [ObservableProperty] private bool _isBgiOffline;
    [ObservableProperty] private bool _hasQueueBadge;
    [ObservableProperty] private string _queueBadgeText = string.Empty;
    [ObservableProperty] private bool _hasLiveQueueLine;
    [ObservableProperty] private string _liveQueueLineText = string.Empty;
    [ObservableProperty] private string _accountBadgeText = "默认账号";
    [ObservableProperty] private string _qqBadgeText = "QQ 离线";
    [ObservableProperty] private bool _isQqConnected;
    [ObservableProperty] private bool _hasIncompleteWarning;
    [ObservableProperty] private string _incompleteWarningText = string.Empty;

    // 进度与战斗透视
    [ObservableProperty] private string _groupTitle = "空闲就绪";
    [ObservableProperty] private string _progressBadgeText = "0 / 0";
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _currentTaskText = "等待任务...";
    [ObservableProperty] private string _etaText = string.Empty;
    [ObservableProperty] private string _detailStatsText = "成功 0 · 异常 0 · 阵亡 0";
    [ObservableProperty] private string _rateAndElapsedText = "00:00";
    [ObservableProperty] private string _combatStrategyText = "等待首次自动战斗触发...";

    // 高频控台按钮视觉文本（纯干净中文，配合矢量 SymbolIcon 显示！）
    [ObservableProperty] private string _pauseButtonText = "暂停";
    [ObservableProperty] private string _armPauseBtnText = "跑完停";
    [ObservableProperty] private bool _isArmPauseActive;
    [ObservableProperty] private string _timerPauseBtnText = "定时";
    [ObservableProperty] private bool _isTimerPauseActive;
    [ObservableProperty] private string _postPowerBtnText = "完后";
    [ObservableProperty] private bool _isPostPowerActive;

    // 图文采集物 3 页签
    [ObservableProperty] private bool _isSessionTabActive = true;
    [ObservableProperty] private bool _isTodayTabActive;
    [ObservableProperty] private bool _isIssueTabActive;
    [ObservableProperty] private string _todayTabLabel = "今日累计";
    [ObservableProperty] private string _issueTabLabel = "异常(0)";
    [ObservableProperty] private string _lootSummaryText = "0 件 · 0 种";
    [ObservableProperty] private string _seriesSummaryText = string.Empty;
    [ObservableProperty] private bool _hasSeriesSummary;
    [ObservableProperty] private string _extraStatsLine = "宝箱 0 · 战斗 0 场";
    [ObservableProperty] private bool _isLootListEmpty = true;
    [ObservableProperty] private string _emptyListHint = "暂无拾取记录（点击任意材料卡片可设为追踪目标）";

    // 与 BetterGI 联动即时开关与透明度
    [ObservableProperty] private bool _attachToTarget;
    [ObservableProperty] private bool _onlyLockGameWindow;
    [ObservableProperty] private bool _autoExitWithBgi;
    [ObservableProperty] private bool _pinWhenMinimized;
    [ObservableProperty] private string _opacityBtnText = "超透";
    [ObservableProperty] private SolidColorBrush _capsuleBgBrush = Freeze("#3A0D121B");
    [ObservableProperty] private SolidColorBrush _capsuleBorderBrush = Freeze("#30FFFFFF");

    [ObservableProperty] private SolidColorBrush _phaseAccentBrush = PhaseVisualHelper.GetPhaseAccentBrush(SessionRunPhase.Offline);
    [ObservableProperty] private string _toastMessage = string.Empty;
    [ObservableProperty] private bool _hasToast;

    // 软件内常驻版本更新引导（即使不打开主控台也能一眼看见并一键前往下载）
    [ObservableProperty] private bool _hasUpdateAvailable;
    [ObservableProperty] private string _updateBadgeText = string.Empty;
    [ObservableProperty] private string _updateDetailText = string.Empty;
    [ObservableProperty] private string _updateDownloadUrl = string.Empty;

    public ObservableCollection<LootEntry> ActiveLootItems { get; } = new();
    public ObservableCollection<RouteIssueEntry> ActiveRouteIssues { get; } = new();

    public MiniHudViewModel(
        CommandOrchestrator orchestrator,
        ISessionSnapshotSource snapshotSource,
        IBgiAutomationDriver driver,
        IRemoteBotGateway qqBot,
        ISettingsStore settings,
        Action<int?> openStudioAtTabAction,
        Action resetPositionAction,
        Action settingsChangedAction,
        Action restoreGameWindowAction)
    {
        _orchestrator = orchestrator;
        _snapshotSource = snapshotSource;
        _driver = driver;
        _qqBot = qqBot;
        _settings = settings;
        _openStudioAtTabAction = openStudioAtTabAction;
        _resetPositionAction = resetPositionAction;
        _settingsChangedAction = settingsChangedAction;
        _restoreGameWindowAction = restoreGameWindowAction;

        SyncSettingsToUi();
    }

    public void SyncSettingsToUi()
    {
        var s = _settings.Current;
        AttachToTarget = s.AttachToTarget;
        OnlyLockGameWindow = s.OnlyLockGameWindow;
        AutoExitWithBgi = s.AutoExitWithBgi;
        PinWhenMinimized = s.ShowMiniOrbWhenMinimized;
        ApplyTransparencyVisual();
    }

    partial void OnAttachToTargetChanged(bool value)
    {
        if (_settings.Current.AttachToTarget == value) return;
        _settings.Current.AttachToTarget = value;
        _settings.Save();
        _settingsChangedAction();
    }

    partial void OnOnlyLockGameWindowChanged(bool value)
    {
        if (_settings.Current.OnlyLockGameWindow == value) return;
        _settings.Current.OnlyLockGameWindow = value;
        _settings.Save();
        _settingsChangedAction();
        ShowToast(value ? "已开启「只锁游戏」：仅附着原神或桌面分身画面" : "已关闭「只锁游戏」：BGI 主窗与游戏画面均附着");
    }

    partial void OnAutoExitWithBgiChanged(bool value)
    {
        if (_settings.Current.AutoExitWithBgi == value) return;
        _settings.Current.AutoExitWithBgi = value;
        _settings.Save();
        ShowToast(value ? "已开启「随 BGI 退出」：关闭 BetterGI 后浮窗自动退出" : "已关闭「随 BGI 退出」：关闭 BetterGI 后浮窗保持运行");
    }

    partial void OnPinWhenMinimizedChanged(bool value)
    {
        if (_settings.Current.ShowMiniOrbWhenMinimized == value) return;
        _settings.Current.ShowMiniOrbWhenMinimized = value;
        _settings.Current.PinWhenMinimized = value;
        _settings.Save();
        _settingsChangedAction();
        ShowToast(value ? "已开启「切屏缩球」：最小化或切屏时缩成角落悬浮球" : "已关闭「切屏缩球」：最小化时自动隐藏进托盘 (Alt+~ 呼出)");
    }

    partial void OnIsExpandedChanged(bool value)
    {
        ExpandChevronText = value ? "▾" : "▴";
    }

    public void EnterMiniOrbMode(bool miniOrb)
    {
        if (IsMiniOrbMode == miniOrb) return;
        if (miniOrb && IsExpanded) IsExpanded = false;
        IsMiniOrbMode = miniOrb;
    }

    public void ApplyTransparencyVisual()
    {
        int lv = Math.Clamp(_settings.Current.TransparencyLevel, 0, 2);
        switch (lv)
        {
            case 0:
                OpacityBtnText = "超透";
                CapsuleBgBrush = Freeze("#660E131D");
                CapsuleBorderBrush = Freeze("#38FFFFFF");
                break;
            case 1:
                OpacityBtnText = "轻透";
                CapsuleBgBrush = Freeze("#A8121826");
                CapsuleBorderBrush = Freeze("#44FFFFFF");
                break;
            default:
                OpacityBtnText = "磨砂";
                CapsuleBgBrush = Freeze("#EC141B29");
                CapsuleBorderBrush = Freeze("#556B82A8");
                break;
        }
    }

    public void UpdateFromSnapshot(SessionSnapshot s)
    {
        _latest = s;

        if (HasToast && DateTime.Now >= _toastExpireAt)
        {
            HasToast = false;
            ToastMessage = string.Empty;
        }

        PhaseAccentBrush = PhaseVisualHelper.GetPhaseAccentBrush(s.Phase);
        IsChildSession = s.IsChildSession;
        IsActivelyWorking = s.IsActivelyWorking;
        IsPausedState = s.Phase == SessionRunPhase.Paused;
        IsBgiOffline = !s.IsBgiProcessRunning;

        AccountBadgeText = string.IsNullOrWhiteSpace(s.CurrentAccount.MaskedUid)
            ? s.CurrentAccount.DisplayLabel
            : $"{s.CurrentAccount.DisplayLabel} · {s.CurrentAccount.MaskedUid}";
        IsQqConnected = _qqBot.IsConnected;
        QqBadgeText = _qqBot.IsConnected ? "QQ 在线" : (_qqBot.IsRunning ? "QQ 连接中" : "QQ 关闭");

        int total = Math.Max(0, s.TotalTasks);
        int done = Math.Max(0, s.CompletedTasks);
        string prog = total > 0 ? $"{done}/{total}" : (s.IsActivelyWorking ? $"{done}" : "待命");

        string targetChip = string.Empty;
        if (!string.IsNullOrWhiteSpace(_settings.Current.TrackedLootName) && _settings.Current.TrackedLootTargetCount > 0)
        {
            int cur = s.SessionLoot.Where(x => x.Name == _settings.Current.TrackedLootName).Sum(x => x.Count);
            targetChip = $" · 目标 {cur}/{_settings.Current.TrackedLootTargetCount}";
        }

        // 未完整刷完或最近任务部分完成/未核实警示（三端同源，绝不谎报跑完！）
        var latestOp = _orchestrator.Operations?.TryGetLatest(s.CurrentAccount.AccountKey);
        if (latestOp != null && latestOp.GoalOutcome is Companion.Core.Operations.OperationGoalOutcome.Partial
                or Companion.Core.Operations.OperationGoalOutcome.Unverified
                or Companion.Core.Operations.OperationGoalOutcome.Failed &&
            !s.IsActivelyWorking)
        {
            HasIncompleteWarning = true;
            IncompleteWarningText = $"{latestOp.ShortTag} {latestOp.FormatGoalProgressText()}" +
                                    (string.IsNullOrWhiteSpace(latestOp.FailureReason) ? string.Empty : $"（{latestOp.FailureReason}）");
        }
        else
        {
            HasIncompleteWarning = s.LastRunWasIncomplete && !s.IsActivelyWorking;
            IncompleteWarningText = HasIncompleteWarning
                ? $"上次【{s.GroupName}】未完整跑完：{s.LastIncompleteReason}"
                : string.Empty;
        }

        // 1. 胶囊条 + 迷你小悬浮球紧凑文案（纯清晰文字，配合原生矢量图标！）
        if (!s.IsBgiProcessRunning)
        {
            CapsuleSummaryText = "BetterGI 未启动";
            OrbCompactText = "未启动";
            CapsuleActionBtnText = "启动";
            PauseButtonText = "启动BGI";
        }
        else if (s.IsActivelyWorking)
        {
            string act = string.IsNullOrEmpty(s.LiveActionBadge) ? "运行中" : s.LiveActionBadge;
            string etaShort = s.EstimatedRemainingMinutes.HasValue ? $" · 剩 {FormatShortEta(s.EstimatedRemainingMinutes.Value)}" : "";
            CapsuleSummaryText = $"{act} {prog}{etaShort} · {s.SessionTotalLootCount} 件{targetChip}";
            OrbCompactText = $"{prog} · {s.SessionTotalLootCount}件";
            CapsuleActionBtnText = "暂停";
            PauseButtonText = "暂停";
        }
        else if (s.Phase == SessionRunPhase.Paused)
        {
            CapsuleSummaryText = $"已暂停 {prog} · {s.SessionTotalLootCount} 件{targetChip}";
            OrbCompactText = $"暂停 {prog}";
            CapsuleActionBtnText = "继续";
            PauseButtonText = "继续";
        }
        else if (s.Phase is SessionRunPhase.StandbyReady or SessionRunPhase.GateStandby)
        {
            CapsuleSummaryText = $"原地待命 · 今日 {s.AccountTodayTotalLootCount} 件{targetChip}";
            OrbCompactText = $"待命 · {s.AccountTodayTotalLootCount}件";
            CapsuleActionBtnText = "暂停";
            PauseButtonText = "暂停";
        }
        else if (s.Phase == SessionRunPhase.NoAccountStandby)
        {
            CapsuleSummaryText = "空号不登录待命";
            OrbCompactText = "空号待命";
            CapsuleActionBtnText = "上号";
            PauseButtonText = "恢复上号";
        }
        else
        {
            string statusTag = s.LastRunWasIncomplete ? $"未完 {prog}" : "就绪";
            CapsuleSummaryText = $"{statusTag} · 今日 {s.AccountTodayTotalLootCount} 件{targetChip}";
            OrbCompactText = $"{statusTag} · {s.AccountTodayTotalLootCount}件";
            CapsuleActionBtnText = "暂停";
            PauseButtonText = "暂停";
        }

        // 2. 排班/插队/待生效队列徽章与明细行（0 延迟同步 QQ 排队指令！）
        var upcoming = s.EffectiveUpcomingGroups;
        int pendCnt = s.PendingEngineCommands.Count;
        if (s.SchedulerIsInterrupted)
        {
            HasQueueBadge = true;
            QueueBadgeText = upcoming.Count > 0 ? $"插队 · 队列+{upcoming.Count}" : $"插队 ({s.SchedulerInterruptDepth})";
        }
        else if (upcoming.Count > 0)
        {
            HasQueueBadge = true;
            QueueBadgeText = pendCnt > 0 ? $"队列 +{upcoming.Count} (含待生效)" : $"排队 +{upcoming.Count}";
        }
        else if (pendCnt > 0)
        {
            HasQueueBadge = true;
            QueueBadgeText = $"待生效 ({pendCnt})";
        }
        else if (s.Phase == SessionRunPhase.RunningScheduler && s.SchedulerTotalStages > 0)
        {
            HasQueueBadge = true;
            QueueBadgeText = $"排班 {s.SchedulerStageIndex}/{s.SchedulerTotalStages}";
        }
        else if (s.Phase == SessionRunPhase.StandbyReady)
        {
            HasQueueBadge = true;
            QueueBadgeText = "待命中";
        }
        else
        {
            HasQueueBadge = false;
            QueueBadgeText = string.Empty;
        }

        if (upcoming.Count > 0)
        {
            HasLiveQueueLine = true;
            LiveQueueLineText = "后续排队：" + string.Join(" → ", upcoming);
        }
        else if (pendCnt > 0)
        {
            HasLiveQueueLine = true;
            LiveQueueLineText = "待生效：" + string.Join("；", s.PendingEngineCommands.Select(c => c.Summary));
        }
        else if (s.SchedulerIsInterrupted && !string.IsNullOrWhiteSpace(s.SchedulerSuspendedSummary))
        {
            HasLiveQueueLine = true;
            LiveQueueLineText = $"挂起原任务：{s.SchedulerSuspendedSummary}";
        }
        else
        {
            HasLiveQueueLine = false;
            LiveQueueLineText = string.Empty;
        }

        // 3. 详细进度与战斗方案
        GroupTitle = s.GroupName;
        ProgressBadgeText = total > 0 ? $"{done} / {total} ({s.ProgressPercent:F0}%)" : $"{done} / --";
        ProgressPercent = s.ProgressPercent;
        CurrentTaskText = s.CurrentTaskName == "--" ? "当前无活动路线" : s.CurrentTaskName;
        EtaText = s.EstimatedRemainingMinutes.HasValue ? $"约剩 {FormatShortEta(s.EstimatedRemainingMinutes.Value)}" : string.Empty;
        string stuckPart = s.RecentStuckRecoveries > 0 ? $" · 卡顿 {s.RecentStuckRecoveries}" : "";
        DetailStatsText = $"成功 {s.SuccessCount} · 异常 {s.IncompleteCount} · 阵亡 {s.SessionDeathCount}{stuckPart}";

        string elapsed = "--:--";
        if (s.SessionStartTime.HasValue)
        {
            var ts = TimeSpan.FromSeconds(Math.Max(0, s.EffectiveElapsedSeconds));
            elapsed = ts.TotalHours >= 1 ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
        }
        RateAndElapsedText = s.ItemsPerHour >= 1 ? $"{elapsed} · {s.ItemsPerHour:F0} 件/h" : elapsed;

        CombatStrategyText = string.IsNullOrWhiteSpace(s.ActiveCombatStrategyName)
            ? "等待进入战斗后自动显示"
            : s.ActiveCombatStrategyName + (string.IsNullOrWhiteSpace(s.DetectedPartyMembers) ? "" : $"（{s.DetectedPartyMembers}）");

        // 4. 预约/定时/电源状态按钮文案
        IsArmPauseActive = _orchestrator.ArmPauseAfterCurrent;
        ArmPauseBtnText = IsArmPauseActive ? "已预约" : "跑完停";

        IsTimerPauseActive = _orchestrator.TimerPauseDeadline.HasValue;
        if (IsTimerPauseActive)
        {
            int rem = Math.Max(1, (int)Math.Ceiling((_orchestrator.TimerPauseDeadline!.Value - DateTime.Now).TotalMinutes));
            TimerPauseBtnText = $"{rem}分钟";
        }
        else
        {
            TimerPauseBtnText = "定时";
        }

        IsPostPowerActive = _orchestrator.PendingPowerAction != PostCompletionPowerAction.None;
        PostPowerBtnText = _orchestrator.PendingPowerAction switch
        {
            PostCompletionPowerAction.Hibernate => "完休眠",
            PostCompletionPowerAction.Shutdown => "完关机",
            _ => "完后"
        };

        // 5. 更新图文采集物清单
        TodayTabLabel = s.CurrentAccount.TodayAccountCount > 1 ? "本号今天" : "今天一共";
        IssueTabLabel = $"异常 ({s.RouteIssues.Count})";
        string multiAcc = s.CurrentAccount.TodayAccountCount > 1 ? $" · 全部 {s.CurrentAccount.TodayAccountCount} 个号共 {s.TodayTotalLootCount} 件" : "";
        string nahidaPart = s.SessionNahidaBonusCount > 0
            ? $" · 草神补录 +{s.SessionNahidaBonusCount}"
            : (s.SessionNahidaScanCount > 0 ? $" · 草神扫码 {s.SessionNahidaScanCount} 次" : "");
        ExtraStatsLine = $"宝箱 {s.SessionChestCount} · 战斗 {s.SessionFightCount} 场{nahidaPart}{multiAcc}";

        RefreshActiveTabContent(s);
    }

    private void RefreshActiveTabContent(SessionSnapshot s)
    {
        if (_activeLootTab == 2)
        {
            string fp = "ISS|" + string.Join(";", s.RouteIssues.Select(i => $"{i.ScriptName}:{i.Reason}:{i.Count}"));
            LootSummaryText = $"共 {s.RouteIssues.Count} 条异常记录";
            HasSeriesSummary = false;
            IsLootListEmpty = s.RouteIssues.Count == 0;
            EmptyListHint = "今日暂未发现未正常走完、报错或阵亡路线";
            if (!string.Equals(fp, _lastLootFingerprint, StringComparison.Ordinal))
            {
                _lastLootFingerprint = fp;
                ActiveRouteIssues.Clear();
                foreach (var it in s.RouteIssues.Take(30)) ActiveRouteIssues.Add(it);
            }
            return;
        }

        var list = _activeLootTab == 0 ? s.SessionLoot : s.AccountTodayLoot;
        int totalCnt = _activeLootTab == 0 ? s.SessionTotalLootCount : s.AccountTodayTotalLootCount;
        var series = _activeLootTab == 0 ? s.SessionSeriesSummaries : s.AccountTodaySeriesSummaries;

        LootSummaryText = $"{totalCnt} 个 · {list.Count} 种";
        IsLootListEmpty = list.Count == 0;
        EmptyListHint = "暂无拾取记录（点击任意材料卡片可设为追踪目标）";

        if (series.Count > 0)
        {
            SeriesSummaryText = "3合1折算：" + string.Join(" · ", series.Take(3).Select(x => x.ShortLabel));
            HasSeriesSummary = true;
        }
        else
        {
            HasSeriesSummary = false;
            SeriesSummaryText = string.Empty;
        }

        string lootFp = $"{_activeLootTab}|" + string.Join(";", list.Take(40).Select(x => $"{x.Name}:{x.Count}:{x.IconFilePath}"));
        if (!string.Equals(lootFp, _lastLootFingerprint, StringComparison.Ordinal))
        {
            _lastLootFingerprint = lootFp;
            ActiveLootItems.Clear();
            foreach (var it in list.Take(40)) ActiveLootItems.Add(it);
        }
    }

    public void ShowToast(string msg, int seconds = 4)
    {
        if (string.IsNullOrWhiteSpace(msg)) return;
        ToastMessage = msg;
        HasToast = true;
        _toastExpireAt = DateTime.Now.AddSeconds(seconds);
    }

    private static string FormatShortEta(double mins) =>
        mins >= 60 ? $"{mins / 60.0:F1}h" : $"{Math.Ceiling(mins):F0}分";

    private static SolidColorBrush Freeze(string hex)
    {
        var b = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    [RelayCommand]
    private void ToggleExpand() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private void ToggleMoreTools() => IsMoreToolsExpanded = !IsMoreToolsExpanded;

    [RelayCommand]
    private void ClickMiniOrb() => _restoreGameWindowAction();

    [RelayCommand]
    private void OpenStudio() => _openStudioAtTabAction(null);

    [RelayCommand]
    private void OpenScheduleTab() => _openStudioAtTabAction(1);

    [RelayCommand]
    private void OpenAccountsTab() => _openStudioAtTabAction(2);

    [RelayCommand]
    private void OpenRemoteBotTab() => _openStudioAtTabAction(3);

    [RelayCommand]
    private void SwitchLootTab(string tabIndexStr)
    {
        if (!int.TryParse(tabIndexStr, out int idx)) return;
        _activeLootTab = idx;
        IsSessionTabActive = idx == 0;
        IsTodayTabActive = idx == 1;
        IsIssueTabActive = idx == 2;
        _lastLootFingerprint = string.Empty;
        RefreshActiveTabContent(_latest);
    }

    [RelayCommand]
    private void ToggleTrackLootItem(LootEntry? item)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.Name)) return;
        if (string.Equals(_settings.Current.TrackedLootName, item.Name, StringComparison.OrdinalIgnoreCase))
        {
            _settings.Current.TrackedLootName = string.Empty;
            _settings.Current.TrackedLootTargetCount = 0;
            _settings.Save();
            ShowToast($"已取消追踪【{item.Name}】");
        }
        else
        {
            int nextGoal = Math.Max(20, ((item.Count / 10) + 2) * 10);
            _settings.Current.TrackedLootName = item.Name;
            _settings.Current.TrackedLootTargetCount = nextGoal;
            _settings.Save();
            ShowToast($"已设为追踪目标：【{item.Name}】目标 {nextGoal} 个（可在主控台设置页修改）");
        }
        UpdateFromSnapshot(_latest);
    }

    [RelayCommand]
    private async Task CapsulePrimaryActionAsync()
    {
        if (!_latest.IsBgiProcessRunning)
        {
            var r = await _driver.LaunchBetterGiAsync(_latest.BgiRootPath);
            ShowToast(r.Message);
            return;
        }
        if (_latest.Phase == SessionRunPhase.NoAccountStandby)
        {
            ShowToast("正在恢复原账号...");
            var r = await _orchestrator.RestorePrimaryAccountAsync();
            ShowToast(r.Message.Split('\n')[0]);
            return;
        }
        var res = await _orchestrator.SetPauseStateAsync(_latest.Phase != SessionRunPhase.Paused, "游戏浮窗");
        ShowToast(res.Message);
    }

    [RelayCommand]
    private async Task StopTaskAsync()
    {
        var r = await _orchestrator.StopCurrentTaskAsync();
        ShowToast(r.Message);
    }

    [RelayCommand]
    private void ToggleArmPause()
    {
        if (!_latest.IsActivelyWorking)
        {
            ShowToast("仅在任务运行中才支持预约「跑完当前路线再暂停」。");
            return;
        }
        _orchestrator.ArmPauseAfterCurrent = !_orchestrator.ArmPauseAfterCurrent;
        if (_orchestrator.ArmPauseAfterCurrent)
        {
            _orchestrator.ArmedGroupName = _latest.GroupName;
            _orchestrator.ArmedBaselineCompleted = _latest.ThisRunCompletedCount;
            ShowToast("已预约：当前路线跑完交界瞬间自动暂停");
        }
        else ShowToast("已取消预约跑完停");
    }

    [RelayCommand]
    private void CycleTimerPause()
    {
        int nextMin = 15;
        if (_orchestrator.TimerPauseDeadline.HasValue)
        {
            int curRem = (int)Math.Ceiling((_orchestrator.TimerPauseDeadline.Value - DateTime.Now).TotalMinutes);
            nextMin = curRem <= 16 ? 30 : (curRem <= 31 ? 60 : 0);
        }
        _orchestrator.TimerPauseDeadline = nextMin > 0 ? DateTime.Now.AddMinutes(nextMin) : null;
        ShowToast(nextMin > 0 ? $"已设定 {nextMin} 分钟后自动暂停挂机" : "已关闭定时自动暂停");
    }

    [RelayCommand]
    private void CyclePostPowerAction()
    {
        _orchestrator.PendingPowerAction = _orchestrator.PendingPowerAction switch
        {
            PostCompletionPowerAction.None => PostCompletionPowerAction.Hibernate,
            PostCompletionPowerAction.Hibernate => PostCompletionPowerAction.Shutdown,
            _ => PostCompletionPowerAction.None
        };
        ShowToast(_orchestrator.PendingPowerAction switch
        {
            PostCompletionPowerAction.Hibernate => "已设定：全部跑完后 30 秒倒计时休眠",
            PostCompletionPowerAction.Shutdown => "已设定：全部跑完后 30 秒倒计时关机",
            _ => "已取消完后电源动作"
        });
    }

    [RelayCommand]
    private void ResetSessionStats()
    {
        _snapshotSource.ResetSessionBaseline(_latest.BgiRootPath);
        ShowToast("已清零「本次收获」基线（今日累计不受影响）");
    }

    [RelayCommand]
    private void ToggleQqRemote()
    {
        if (_qqBot.IsRunning)
        {
            _qqBot.Stop();
            _settings.Current.EnableQqRemoteControl = false;
            ShowToast("已暂停 QQ 远程控制网关");
        }
        else
        {
            _settings.Current.EnableQqRemoteControl = true;
            _qqBot.Start();
            ShowToast("正在连接官方 QQ 远程控制网关...");
        }
        _settings.Save();
    }

    [RelayCommand]
    private void CycleTransparency()
    {
        _settings.Current.TransparencyLevel = (_settings.Current.TransparencyLevel + 1) % 3;
        _settings.Save();
        ApplyTransparencyVisual();
    }

    [RelayCommand]
    private void ResetAnchorPosition()
    {
        _resetPositionAction();
        ShowToast("已复位到游戏左下角安全区");
    }

    [RelayCommand]
    private void CopyTextReport()
    {
        try
        {
            System.Windows.Clipboard.SetText(BetterGiEnvironmentService.BuildPlainTextReport(_latest));
            ShowToast("已复制今日挂机战报到剪贴板");
        }
        catch (Exception ex) { ShowToast($"复制失败：{ex.Message}"); }
    }

    [RelayCommand]
    private async Task QuickSwitchAccountAsync()
    {
        ShowToast("正在执行全自动免密换号...");
        var r = await _orchestrator.SwitchAccountFromVaultAsync(null, null);
        ShowToast(r.Message.Split('\n')[0], 6);
    }

    /// <summary>
    /// 将 GitHub Releases 检查结果同步到游戏伴随浮窗（展开横幅 + 底部胶囊徽章），引导用户下载更新
    /// </summary>
    public void ApplyUpdateCheckResult(UpdateCheckResult res)
    {
        if (res.HasUpdate)
        {
            HasUpdateAvailable = true;
            UpdateBadgeText = $"发现新版本 v{res.LatestVersion}（当前 v{res.CurrentVersion}）";
            UpdateDetailText = string.IsNullOrWhiteSpace(res.ReleaseNotes)
                ? "点右侧「前往下载」即可获取最新版 BgiHudPlugin.exe 覆盖升级"
                : res.ReleaseNotes;
            UpdateDownloadUrl = !string.IsNullOrWhiteSpace(res.ReleaseUrl) ? res.ReleaseUrl : res.DownloadUrl;
        }
        else if (res.CheckedSuccessfully)
        {
            HasUpdateAvailable = false;
            UpdateBadgeText = string.Empty;
            UpdateDetailText = string.Empty;
        }
    }

    [RelayCommand]
    private void OpenUpdateDownload()
    {
        string url = string.IsNullOrWhiteSpace(UpdateDownloadUrl)
            ? $"https://github.com/{_settings.Current.UpdateRepoOwnerAndName}/releases"
            : UpdateDownloadUrl;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            ShowToast("已在浏览器打开最新版下载页，下载后直接替换 BgiHudPlugin.exe 即可升级", 6);
        }
        catch (Exception ex)
        {
            ShowToast($"打开下载页失败：{ex.Message}", 5);
        }
    }

    [RelayCommand]
    private void DismissUpdateNotice()
    {
        HasUpdateAvailable = false;
    }
}
