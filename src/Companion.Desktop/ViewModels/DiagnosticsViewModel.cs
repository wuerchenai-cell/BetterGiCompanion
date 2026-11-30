using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Companion.Application.Diagnostics;
using Companion.Application.Orchestration;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Infrastructure.BetterGi;
using Companion.Infrastructure.Storage;

namespace Companion.Desktop.ViewModels;

/// <summary>
/// 页面 5：8 项系统健康体检、一键修复、结构化 JSONL 审计日志浏览器与脱敏诊断包导出 ViewModel
/// </summary>
public sealed partial class DiagnosticsViewModel : ObservableObject
{
    private readonly HealthDiagnosticsService _diagnostics;
    private readonly CommandOrchestrator _orchestrator;
    private readonly ISchedulerEngineBridge _bridge;
    private readonly IScriptRepoSyncService _scriptSync;
    private readonly ISettingsStore _settings;
    private readonly IAuditLogger _logger;
    private readonly Func<string> _bgiRootResolver;

    [ObservableProperty] private string _selectedLevelFilter = "全部";
    [ObservableProperty] private string _logSearchText = string.Empty;
    [ObservableProperty] private string _healthHeadline = "尚未运行体检";
    [ObservableProperty] private string _feedbackMessage = string.Empty;
    [ObservableProperty] private bool _hasFeedback;
    [ObservableProperty] private bool _isSyncingScripts;
    [ObservableProperty] private string _syncScriptsBtnText = "一键下载/更新脚本库";

    public IReadOnlyList<string> LevelFilters { get; } = new[] { "全部", "INFO", "WARN", "ERR" };
    public ObservableCollection<HealthCheckItem> HealthItems { get; } = new();
    public ObservableCollection<AuditEvent> FilteredLogs { get; } = new();

    public DiagnosticsViewModel(
        HealthDiagnosticsService diagnostics,
        CommandOrchestrator orchestrator,
        ISchedulerEngineBridge bridge,
        IScriptRepoSyncService scriptSync,
        ISettingsStore settings,
        IAuditLogger logger,
        Func<string> bgiRootResolver)
    {
        _diagnostics = diagnostics;
        _orchestrator = orchestrator;
        _bridge = bridge;
        _scriptSync = scriptSync;
        _settings = settings;
        _logger = logger;
        _bgiRootResolver = bgiRootResolver;
    }

    partial void OnSelectedLevelFilterChanged(string value) => RefreshLogs();
    partial void OnLogSearchTextChanged(string value) => RefreshLogs();

    private void Notify(string msg)
    {
        FeedbackMessage = msg;
        HasFeedback = !string.IsNullOrWhiteSpace(msg);
    }

    [RelayCommand]
    public void RunHealthCheck()
    {
        var items = _diagnostics.RunFullCheck(_orchestrator.CurrentSnapshot);
        HealthItems.Clear();
        foreach (var item in items) HealthItems.Add(item);
        int okCount = items.Count(i => i.IsHealthy);
        HealthHeadline = $"体检完成：{okCount} / {items.Count} 项通过（{DateTime.Now:HH:mm:ss}）";
        RefreshLogs();
    }

    [RelayCommand]
    public void RefreshLogs()
    {
        var all = _logger.GetRecentEvents(260);
        string kw = (LogSearchText ?? string.Empty).Trim();
        FilteredLogs.Clear();
        foreach (var ev in all)
        {
            if (SelectedLevelFilter != "全部" && !string.Equals(ev.LevelTag, SelectedLevelFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrEmpty(kw) &&
                !ev.Message.Contains(kw, StringComparison.OrdinalIgnoreCase) &&
                !ev.Category.Contains(kw, StringComparison.OrdinalIgnoreCase) &&
                !ev.TraceId.Contains(kw, StringComparison.OrdinalIgnoreCase))
                continue;
            FilteredLogs.Add(ev);
        }
    }

    [RelayCommand]
    private void OneClickAutoFix()
    {
        string root = _bgiRootResolver();
        if (!BetterGiEnvironmentService.IsValidBgiRoot(root))
        {
            Notify("还没找到 BetterGI 文件夹，请先在下方点击「自动探测」或手动选择 BetterGI.exe 所在目录。");
            return;
        }
        var msgs = new List<string>();
        var eng = _bridge.EnsureEngineDeployed(root, forceOverwriteScript: true);
        msgs.Add(eng.Ok ? "自动排班脚本已更新至最新" : eng.Message);

        var snap = _orchestrator.CurrentSnapshot;
        if (!snap.HasSuspendHotkey || !snap.HasCancelHotkey)
        {
            var hk = BetterGiEnvironmentService.BindRecommendedHotkeys(root);
            msgs.Add(hk.Message);
        }
        RunHealthCheck();
        Notify(string.Join("；", msgs));
    }

    [RelayCommand]
    private void BindRecommendedHotkeys()
    {
        var r = BetterGiEnvironmentService.BindRecommendedHotkeys(_bgiRootResolver());
        Notify(r.Message);
        RunHealthCheck();
    }

    [RelayCommand]
    private void DeploySchedulerEngine()
    {
        var r = _bridge.EnsureEngineDeployed(_bgiRootResolver(), forceOverwriteScript: true);
        Notify(r.Message);
        RunHealthCheck();
    }

    [RelayCommand]
    private async Task SyncOfficialScriptsAsync()
    {
        if (IsSyncingScripts) return;
        IsSyncingScripts = true;
        SyncScriptsBtnText = "正在下载同步...";
        try
        {
            var progress = new Progress<string>(msg => Notify(msg));
            var res = await _scriptSync.SyncOfficialRepositoryAsync(_bgiRootResolver(), progress);
            Notify(res.Message);
            RunHealthCheck();
        }
        finally
        {
            IsSyncingScripts = false;
            SyncScriptsBtnText = "一键下载/更新脚本库";
        }
    }

    [RelayCommand]
    private void OptimizeFightFinishDetect()
    {
        var r = _bridge.OptimizeFightFinishDetectConfig(_bgiRootResolver());
        Notify(r.Message);
        RunHealthCheck();
    }

    [RelayCommand]
    private void ClearBreakpoints()
    {
        var r = _bridge.ClearBreakpoints(_bgiRootResolver());
        Notify(r.Message);
    }

    [RelayCommand]
    private void ExportDiagnosticsBundle()
    {
        var items = _diagnostics.RunFullCheck(_orchestrator.CurrentSnapshot);
        var events = _logger.GetRecentEvents(150);
        string exportDir = Path.Combine(_settings.DataDirectory, "diagnostics");
        var res = BetterGiEnvironmentService.ExportSanitizedDiagnosticsBundle(exportDir, _orchestrator.CurrentSnapshot, events, items);
        Notify(res.Message);
    }

    [RelayCommand]
    private void OpenLogFolder()
    {
        string dir = _logger is StructuredAuditLogger sal ? sal.GetLogDirectory() : Path.Combine(_settings.DataDirectory, "logs");
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch (Exception ex) { Notify($"打开目录失败：{ex.Message}"); }
    }
}
