using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Companion.Application.Orchestration;
using Companion.Core.Contracts;
using Companion.Core.StateMachine;
using Companion.Infrastructure.BetterGi;

namespace Companion.Desktop.ViewModels;

/// <summary>
/// 页面 5：系统设置、目录实时校验、版本自动更新与完后电源策略 ViewModel
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    public const string BetterGiDownloadUrl = "https://www.bettergi.com/download.html";
    public const string BetterGiQuickStartUrl = "https://www.bettergi.com/quickstart.html";

    private readonly ISettingsStore _settings;
    private readonly CommandOrchestrator _orchestrator;
    private readonly IAppUpdateService _updateService;
    private readonly Action _onAppearanceChanged;
    private readonly Action<UpdateCheckResult>? _onUpdateChecked;
    private readonly Action? _onEnvironmentChanged;

    [ObservableProperty] private string _bgiRootPath = string.Empty;
    [ObservableProperty] private bool _isBgiRootValid;
    [ObservableProperty] private bool _isBgiConfigFound;
    [ObservableProperty] private string _bgiRootValidationMessage = string.Empty;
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
    [ObservableProperty] private bool _isFeedbackWarning;

    // 与 MiniHudViewModel.ApplyTransparencyVisual (0=超透, 1=轻透, 2=磨砂) 顺序 100% 对齐！
    public IReadOnlyList<string> OpacityOptions { get; } = new[] { "超透玻璃 (推荐)", "轻透半磨砂", "深色不透磨砂" };
    public IReadOnlyList<string> PowerActionOptions { get; } = new[] { "全部刷完后：原地待命（不关机）", "全部刷完后：30 秒倒计时休眠", "全部刷完后：30 秒倒计时关机" };

    public SettingsViewModel(
        ISettingsStore settings,
        CommandOrchestrator orchestrator,
        IAppUpdateService updateService,
        Action onAppearanceChanged,
        Action<UpdateCheckResult>? onUpdateChecked = null,
        Action? onEnvironmentChanged = null)
    {
        _settings = settings;
        _orchestrator = orchestrator;
        _updateService = updateService;
        _onAppearanceChanged = onAppearanceChanged;
        _onUpdateChecked = onUpdateChecked;
        _onEnvironmentChanged = onEnvironmentChanged;
        CurrentVersionText = $"v{_updateService.CurrentVersion}";
        LoadFromStore();
    }

    public void LoadFromStore()
    {
        var s = _settings.Current;
        string discovered = BetterGiEnvironmentService.DiscoverBetterGiRoot(s.BgiRootPath);
        BgiRootPath = BetterGiEnvironmentService.IsValidBgiRoot(discovered) ? discovered : (s.BgiRootPath ?? string.Empty).Trim();
        ValidateBgiRootPath(BgiRootPath);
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

    partial void OnBgiRootPathChanged(string value) => ValidateBgiRootPath(value);

    /// <summary>
    /// 证据 1 修复：实时校验目录内是否存在 BetterGI.exe 与 User\config.json，选错文件夹当场红字提醒。
    /// </summary>
    public void ValidateBgiRootPath(string? path)
    {
        string trimmed = (path ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            IsBgiRootValid = false;
            IsBgiConfigFound = false;
            BgiRootValidationMessage = "尚未选择 BetterGI 安装目录。如果还没安装，可先点击下方「还没安装 · 下载 BetterGI」。";
            return;
        }

        if (!BetterGiEnvironmentService.IsValidBgiRoot(trimmed))
        {
            IsBgiRootValid = false;
            IsBgiConfigFound = false;
            BgiRootValidationMessage = $"❌ 当前目录未找到 BetterGI.exe（{trimmed}），请重新选择 BetterGI 主程序所在文件夹。";
            return;
        }

        bool hasConfig = File.Exists(Path.Combine(trimmed, "User", "config.json"));
        IsBgiRootValid = true;
        IsBgiConfigFound = hasConfig;
        BgiRootValidationMessage = hasConfig
            ? "✅ 已找到 BetterGI.exe，且已检测到 User\\config.json（点击下方「保存设置」即可生效）。"
            : "✅ 已找到 BetterGI.exe（暂未检测到 User\\config.json，首次打开一次 BetterGI 后会自动生成）。";
    }

    private void Notify(string msg, bool isWarning = false)
    {
        IsFeedbackWarning = isWarning;
        FeedbackMessage = msg;
        HasFeedback = !string.IsNullOrWhiteSpace(msg);
    }

    [RelayCommand]
    private void BrowseBgiRoot()
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "请选择 BetterGI 根目录（包含 BetterGI.exe 的文件夹）",
            SelectedPath = BgiRootPath
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            BgiRootPath = dlg.SelectedPath;
            if (IsBgiRootValid)
                Notify($"✅ 已选中有效的 BetterGI 目录：{BgiRootPath}，点击下方「保存设置」立即生效。");
            else
                Notify($"❌ 选中的文件夹里没有 BetterGI.exe：{BgiRootPath}。请重新选择 BetterGI 主程序所在文件夹，或先下载安装 BetterGI。", isWarning: true);
        }
    }

    [RelayCommand]
    private void AutoDetectBgiRoot()
    {
        string detected = BetterGiEnvironmentService.DiscoverBetterGiRoot(null);
        if (BetterGiEnvironmentService.IsValidBgiRoot(detected))
        {
            BgiRootPath = detected;
            Notify($"✅ 已自动定位到有效 BetterGI 目录：{BgiRootPath}，点击下方「保存设置」立即生效。");
        }
        else
        {
            ValidateBgiRootPath(BgiRootPath);
            Notify("⚠ 未在常见路径检测到 BetterGI.exe。如已安装请点击「浏览...」手动选择文件夹；如未安装请点击「还没安装 · 下载 BetterGI」。", isWarning: true);
        }
    }

    [RelayCommand]
    private void OpenBetterGiDownloadPage()
    {
        try { Process.Start(new ProcessStartInfo(BetterGiDownloadUrl) { UseShellExecute = true }); }
        catch (Exception ex) { Notify($"打开 BetterGI 官方下载页失败：{ex.Message}", isWarning: true); }
    }

    [RelayCommand]
    private void OpenBetterGiQuickStart()
    {
        try { Process.Start(new ProcessStartInfo(BetterGiQuickStartUrl) { UseShellExecute = true }); }
        catch (Exception ex) { Notify($"打开 BetterGI 快速上手文档失败：{ex.Message}", isWarning: true); }
    }

    /// <summary>
    /// 证据 1 修复：遇到无效 BetterGI 目录时绝不谎报“全部系统设置已保存并立即生效”，不覆盖已有有效路径并明确警示。
    /// </summary>
    [RelayCommand]
    private void SaveSettings()
    {
        var s = _settings.Current;
        string candidateRoot = (BgiRootPath ?? string.Empty).Trim();
        ValidateBgiRootPath(candidateRoot);
        bool rootValid = IsBgiRootValid;

        if (rootValid)
        {
            s.BgiRootPath = candidateRoot;
        }
        else if (!BetterGiEnvironmentService.IsValidBgiRoot(s.BgiRootPath))
        {
            // 原配置也无效时清空，避免把错误路径当成已生效配置持久化落盘
            s.BgiRootPath = string.Empty;
        }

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
        _onEnvironmentChanged?.Invoke();

        if (!rootValid)
        {
            string reason = string.IsNullOrWhiteSpace(candidateRoot)
                ? "尚未填写 BetterGI 安装目录"
                : $"所选目录未找到 BetterGI.exe（{candidateRoot}）";
            Notify($"⚠ 其他常规选项已保存，但 BetterGI 目录校验未通过：{reason}。请先选择包含 BetterGI.exe 的文件夹，或点击「还没安装 · 下载 BetterGI」。", isWarning: true);
            return;
        }

        Notify("✅ BetterGI 目录校验通过，全部系统设置已保存并立即生效！");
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
