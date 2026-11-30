using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Companion.Application.Orchestration;
using Companion.Core.Contracts;
using Companion.Core.StateMachine;

namespace Companion.Desktop.ViewModels;

/// <summary>
/// Studio 主控台大窗顶层壳 ViewModel：
/// 负责 5 个大白话页面导航切换、顶部实时状态机胶囊、开源版本自动更新横幅与双形态联动。
/// </summary>
public sealed partial class ShellViewModel : ObservableObject
{
    private readonly CommandOrchestrator _orchestrator;
    private readonly IAppUpdateService _updateService;
    private readonly ISettingsStore _settings;
    private readonly Action _showMiniHudAction;

    [ObservableProperty] private int _selectedNavIndex;
    [ObservableProperty] private string _topPhaseText = "未启动";
    [ObservableProperty] private string _topAccountText = "识别中";
    [ObservableProperty] private string _topPowerCountdownText = string.Empty;
    [ObservableProperty] private bool _hasPowerCountdown;
    [ObservableProperty] private SolidColorBrush _topPhaseAccent = PhaseVisualHelper.GetPhaseAccentBrush(SessionRunPhase.Offline);
    [ObservableProperty] private SolidColorBrush _topPhaseSoft = PhaseVisualHelper.GetPhaseSoftBackground(SessionRunPhase.Offline);

    // 开源版启动自动检查更新横幅
    [ObservableProperty] private string _currentVersionBadge = "v2.2.0";
    [ObservableProperty] private bool _hasNewVersionAvailable;
    [ObservableProperty] private string _updateBannerHeadline = string.Empty;
    [ObservableProperty] private string _updateBannerDetail = string.Empty;
    [ObservableProperty] private string _updateDownloadUrl = string.Empty;

    // 与左侧 5 个大白话导航按钮精确同步（0=首页 1=挑材料刷 2=切换账号 3=手机QQ遥控 4=检查与设置）
    public bool IsNav0 => SelectedNavIndex == 0;
    public bool IsNav1 => SelectedNavIndex == 1;
    public bool IsNav2 => SelectedNavIndex == 2;
    public bool IsNav3 => SelectedNavIndex == 3;
    public bool IsNav4 => SelectedNavIndex == 4;

    partial void OnSelectedNavIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsNav0));
        OnPropertyChanged(nameof(IsNav1));
        OnPropertyChanged(nameof(IsNav2));
        OnPropertyChanged(nameof(IsNav3));
        OnPropertyChanged(nameof(IsNav4));
    }

    public DashboardViewModel Dashboard { get; }
    public SchedulerViewModel Scheduler { get; }
    public AccountsViewModel Accounts { get; }
    public RemoteBotViewModel RemoteBot { get; }
    public DiagnosticsViewModel Diagnostics { get; }
    public SettingsViewModel Settings { get; }

    public ShellViewModel(
        CommandOrchestrator orchestrator,
        IAppUpdateService updateService,
        ISettingsStore settings,
        DashboardViewModel dashboard,
        SchedulerViewModel scheduler,
        AccountsViewModel accounts,
        RemoteBotViewModel remoteBot,
        DiagnosticsViewModel diagnostics,
        SettingsViewModel settingsVm,
        Action showMiniHudAction)
    {
        _orchestrator = orchestrator;
        _updateService = updateService;
        _settings = settings;
        Dashboard = dashboard;
        Scheduler = scheduler;
        Accounts = accounts;
        RemoteBot = remoteBot;
        Diagnostics = diagnostics;
        Settings = settingsVm;
        _showMiniHudAction = showMiniHudAction;
        CurrentVersionBadge = $"v{_updateService.CurrentVersion}";
    }

    public void UpdateFromSnapshot(SessionSnapshot s)
    {
        TopPhaseText = s.PhaseDisplayName;
        TopAccountText = $"{s.CurrentAccount.DisplayLabel} ({s.CurrentAccount.MaskedUid})";
        TopPhaseAccent = PhaseVisualHelper.GetPhaseAccentBrush(s.Phase);
        TopPhaseSoft = PhaseVisualHelper.GetPhaseSoftBackground(s.Phase);

        Dashboard.UpdateFromSnapshot(s);
        Scheduler.UpdateCurrentAccount(s.CurrentAccount);
        Accounts.UpdateFromSnapshot(s);
    }

    public void ApplyUpdateCheckResult(UpdateCheckResult res, bool silentIfUpToDate = false)
    {
        if (res.HasUpdate)
        {
            HasNewVersionAvailable = true;
            UpdateBannerHeadline = $"发现新版本 v{res.LatestVersion}（当前 v{res.CurrentVersion}）";
            UpdateBannerDetail = string.IsNullOrWhiteSpace(res.ReleaseNotes) ? "点击右侧按钮前往下载页更新至最新版" : res.ReleaseNotes;
            UpdateDownloadUrl = !string.IsNullOrWhiteSpace(res.ReleaseUrl) ? res.ReleaseUrl : res.DownloadUrl;
        }
        else if (!silentIfUpToDate)
        {
            HasNewVersionAvailable = false;
        }
        Settings.ApplyUpdateCheckResult(res);
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(bool silentIfUpToDate)
    {
        var res = await _updateService.CheckForUpdateAsync(_settings.Current.UpdateRepoOwnerAndName).ConfigureAwait(false);
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => ApplyUpdateCheckResult(res, silentIfUpToDate));
        return res;
    }

    [RelayCommand]
    private void OpenUpdateDownloadPage()
    {
        string url = string.IsNullOrWhiteSpace(UpdateDownloadUrl)
            ? $"https://github.com/{_settings.Current.UpdateRepoOwnerAndName}/releases"
            : UpdateDownloadUrl;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    [RelayCommand]
    private void DismissUpdateBanner() => HasNewVersionAvailable = false;

    public void UpdatePowerCountdown(PostCompletionPowerAction action, int remainingSec)
    {
        string act = action == PostCompletionPowerAction.Shutdown ? "关机" : "休眠";
        TopPowerCountdownText = $"⏻ {remainingSec}s 后自动{act}";
        HasPowerCountdown = remainingSec > 0 && action != PostCompletionPowerAction.None;
    }

    public void ClearPowerCountdown()
    {
        HasPowerCountdown = false;
        TopPowerCountdownText = string.Empty;
    }

    [RelayCommand]
    private void NavigateTo(string indexStr)
    {
        if (int.TryParse(indexStr, out int idx))
        {
            idx = Math.Clamp(idx, 0, 4);
            SelectedNavIndex = idx;
            RefreshActivePage(idx);
        }
    }

    public void RefreshActivePage(int? indexOverride = null)
    {
        int idx = Math.Clamp(indexOverride ?? SelectedNavIndex, 0, 4);
        if (idx == 1) Scheduler.RefreshCatalogAndStrategies();
        else if (idx == 2) Accounts.RefreshLists();
        else if (idx == 3) RemoteBot.RefreshBotStatus();
        else if (idx == 4)
        {
            Diagnostics.RunHealthCheck();
            Settings.LoadFromStore();
        }
    }

    [RelayCommand]
    private void ShowMiniHud() => _showMiniHudAction();

    [RelayCommand]
    private async Task QuickSwitchAccountAsync()
    {
        Dashboard.ShowExternalFeedback("正在帮你自动切换账号...");
        Accounts.ShowExternalFeedback("正在帮你自动切换账号...");
        var r = await _orchestrator.SwitchAccountFromVaultAsync(null, null);
        Dashboard.ShowExternalFeedback(r.Message);
        Accounts.ShowExternalFeedback(r.Message);
    }
}
