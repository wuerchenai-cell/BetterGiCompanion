using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Companion.Application.Orchestration;
using Companion.Core.Contracts;
using Companion.Core.StateMachine;
using Companion.Infrastructure.BetterGi;

namespace Companion.Desktop.ViewModels;

/// <summary>
/// 页面 5：系统设置、版本自动更新与完后电源策略 ViewModel
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsStore _settings;
    private readonly CommandOrchestrator _orchestrator;
    private readonly IAppUpdateService _updateService;
    private readonly Action _onAppearanceChanged;
    private readonly Action<UpdateCheckResult>? _onUpdateChecked;

    [ObservableProperty] private string _bgiRootPath = string.Empty;
    [ObservableProperty] private bool _openStudioOnStartup;
    [ObservableProperty] private bool _attachToTarget;
    [ObservableProperty] private bool _onlyLockGameWindow;
    [ObservableProperty] private bool _autoExitWithBgi;
    [ObservableProperty] private bool _autoLaunchBgiOnStart;
    [ObservableProperty] private bool _pinWhenMinimized;
    [ObservableProperty] private bool _enableGlobalToggleHotkey;
    [ObservableProperty] private bool _enableCooldownGuard;
    [ObservableProperty] private bool _enableNahidaBagSync;
    [ObservableProperty] private bool _autoCheckUpdateOnStartup = true;
    [ObservableProperty] private string _currentVersionText = "v2.3.0";
    [ObservableProperty] private string _updateStatusText = "启动后将自动检查最新版本，也可手动点击检查";
    [ObservableProperty] private bool _hasUpdateDownload;
    [ObservableProperty] private string _updateReleaseUrl = string.Empty;
    [ObservableProperty] private int _capsuleOpacityLevel;
    [ObservableProperty] private string _trackedLootName = string.Empty;
    [ObservableProperty] private int _trackedLootTargetCount;
    [ObservableProperty] private bool _pauseWhenTargetReached;
    [ObservableProperty] private int _selectedPowerActionIndex;
    [ObservableProperty] private string _feedbackMessage = string.Empty;
    [ObservableProperty] private bool _hasFeedback;

    // 与 MiniHudViewModel.ApplyTransparencyVisual (0=超透, 1=轻透, 2=磨砂) 顺序 100% 对齐！
    public IReadOnlyList<string> OpacityOptions { get; } = new[] { "超透玻璃 (推荐)", "轻透半磨砂", "深色不透磨砂" };
    public IReadOnlyList<string> PowerActionOptions { get; } = new[] { "全部刷完后：原地待命（不关机）", "全部刷完后：30 秒倒计时休眠", "全部刷完后：30 秒倒计时关机" };

    public SettingsViewModel(
        ISettingsStore settings,
        CommandOrchestrator orchestrator,
        IAppUpdateService updateService,
        Action onAppearanceChanged,
        Action<UpdateCheckResult>? onUpdateChecked = null)
    {
        _settings = settings;
        _orchestrator = orchestrator;
        _updateService = updateService;
        _onAppearanceChanged = onAppearanceChanged;
        _onUpdateChecked = onUpdateChecked;
        CurrentVersionText = $"v{_updateService.CurrentVersion}";
        LoadFromStore();
    }

    public void LoadFromStore()
    {
        var s = _settings.Current;
        BgiRootPath = BetterGiEnvironmentService.DiscoverBetterGiRoot(s.BgiRootPath);
        OpenStudioOnStartup = s.OpenStudioOnStartup;
        AttachToTarget = s.AttachToTarget;
        OnlyLockGameWindow = s.OnlyLockGameWindow;
        AutoExitWithBgi = s.AutoExitWithBgi;
        AutoLaunchBgiOnStart = s.AutoLaunchBgiOnStart;
        PinWhenMinimized = s.ShowMiniOrbWhenMinimized;
        EnableGlobalToggleHotkey = s.EnableGlobalToggleHotkey;
        EnableCooldownGuard = s.EnableCooldownGuard;
        EnableNahidaBagSync = s.EnableNahidaBagSync;
        AutoCheckUpdateOnStartup = s.AutoCheckUpdateOnStartup;
        CapsuleOpacityLevel = Math.Clamp(s.TransparencyLevel, 0, 2);
        TrackedLootName = s.TrackedLootName;
        TrackedLootTargetCount = s.TrackedLootTargetCount;
        PauseWhenTargetReached = s.PauseWhenTargetReached;
        SelectedPowerActionIndex = (int)_orchestrator.PendingPowerAction;
    }

    private void Notify(string msg)
    {
        FeedbackMessage = msg;
        HasFeedback = !string.IsNullOrWhiteSpace(msg);
    }

    [RelayCommand]
    private void BrowseBgiRoot()
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "请选择 BetterGI 根目录（包含 BetterGI.exe）",
            SelectedPath = BgiRootPath
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            BgiRootPath = dlg.SelectedPath;
        }
    }

    [RelayCommand]
    private void AutoDetectBgiRoot()
    {
        BgiRootPath = BetterGiEnvironmentService.DiscoverBetterGiRoot(null);
        Notify(BetterGiEnvironmentService.IsValidBgiRoot(BgiRootPath)
            ? $"✅ 已自动定位到有效 BetterGI 目录：{BgiRootPath}"
            : $"⚠ 未在常见路径检测到 BetterGI.exe，当前路径：{BgiRootPath}");
    }

    [RelayCommand]
    private void SaveSettings()
    {
        var s = _settings.Current;
        s.BgiRootPath = (BgiRootPath ?? string.Empty).Trim();
        s.OpenStudioOnStartup = OpenStudioOnStartup;
        s.AttachToTarget = AttachToTarget;
        s.OnlyLockGameWindow = OnlyLockGameWindow;
        s.AutoExitWithBgi = AutoExitWithBgi;
        s.AutoLaunchBgiOnStart = AutoLaunchBgiOnStart;
        s.ShowMiniOrbWhenMinimized = PinWhenMinimized;
        s.PinWhenMinimized = PinWhenMinimized;
        s.EnableGlobalToggleHotkey = EnableGlobalToggleHotkey;
        s.EnableCooldownGuard = EnableCooldownGuard;
        s.EnableNahidaBagSync = EnableNahidaBagSync;
        s.AutoCheckUpdateOnStartup = AutoCheckUpdateOnStartup;
        s.TransparencyLevel = Math.Clamp(CapsuleOpacityLevel, 0, 2);
        s.CapsuleOpacityLevel = s.TransparencyLevel;
        s.TrackedLootName = (TrackedLootName ?? string.Empty).Trim();
        s.TrackedLootTargetCount = Math.Max(0, TrackedLootTargetCount);
        s.PauseWhenTargetReached = PauseWhenTargetReached;
        _settings.Save();

        _orchestrator.PendingPowerAction = (PostCompletionPowerAction)Math.Clamp(SelectedPowerActionIndex, 0, 2);
        _onAppearanceChanged();
        Notify("✅ 全部系统设置已保存并立即生效！");
    }

    public void ApplyUpdateCheckResult(UpdateCheckResult res)
    {
        UpdateStatusText = res.StatusMessage;
        HasUpdateDownload = res.HasUpdate;
        UpdateReleaseUrl = !string.IsNullOrWhiteSpace(res.ReleaseUrl) ? res.ReleaseUrl : res.DownloadUrl;
    }

    [RelayCommand]
    private async Task CheckUpdateNowAsync()
    {
        UpdateStatusText = "正在连接 GitHub Releases 检查最新版本...";
        var res = await _updateService.CheckForUpdateAsync(_settings.Current.UpdateRepoOwnerAndName);
        ApplyUpdateCheckResult(res);
        _onUpdateChecked?.Invoke(res);
        Notify(res.StatusMessage);
    }

    [RelayCommand]
    private void OpenReleaseDownloadPage()
    {
        string url = string.IsNullOrWhiteSpace(UpdateReleaseUrl)
            ? $"https://github.com/{_settings.Current.UpdateRepoOwnerAndName}/releases"
            : UpdateReleaseUrl;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Notify($"打开浏览器失败：{ex.Message}"); }
    }
}
