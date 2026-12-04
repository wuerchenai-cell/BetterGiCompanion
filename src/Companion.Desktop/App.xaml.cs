using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Companion.Application.Conversation;
using Companion.Application.Diagnostics;
using Companion.Application.Monitoring;
using Companion.Application.Operations;
using Companion.Application.Orchestration;
using Companion.Automation.Windows;
using Companion.Bot.QQ;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Operations;
using Companion.Core.StateMachine;
using Companion.Desktop.ViewModels;
using Companion.Desktop.Windows;
using Companion.Infrastructure.Accounts;
using Companion.Infrastructure.BetterGi;
using Companion.Infrastructure.Storage;
using Companion.Infrastructure.Updates;
using Microsoft.Extensions.DependencyInjection;

namespace Companion.Desktop;

/// <summary>
/// BetterGI Companion Studio V2.0 主入口：
/// 1. 处理跨桌面分身静默助手指令（--focus-genshin / --uia-trigger-group / --uia-trigger-onedragon）；
/// 2. 单实例互斥锁保护，防止双开抢占日志文件或 QQ WebSocket；
/// 3. 统一 Microsoft.Extensions.DependencyInjection 容器装配全 6 层服务与双形态 UI（极简胶囊 + 6 页 Fluent Studio 主控台）。
/// </summary>
public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private ServiceProvider? _services;
    private TrayHostService? _tray;
    private MiniHudWindow? _miniHud;
    private StudioWindow? _studioWindow;
    private SessionMonitorService? _monitor;
    private IRemoteBotGateway? _qqBot;
    private bool _isShuttingDown;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 1. 优先拦截跨桌面分身静默助手子命令（绝不弹出任何窗口，执行完立刻退出！）
        if (TryHandleAutomationHelperArgs(e.Args, out int exitCode))
        {
            Shutdown(exitCode);
            return;
        }

        base.OnStartup(e);

        // 2. 单实例互斥锁
        _singleInstanceMutex = new Mutex(true, @"Local\BetterGiCompanionStudio_SingleInstance_V2", out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "BetterGI Companion 已在运行中（可查看右下角系统托盘图标或按 Alt+~ 呼出游戏内浮窗）。",
                "BetterGI Companion Studio",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        // 3. 确定数据目录（与旧版 100% 一致：exe 所在目录，直接无损读取桌面现有 5 份 hud_*.json！）
        string dataDir = AppContext.BaseDirectory;
        try
        {
            string oldExe = Path.Combine(dataDir, "BgiHudPlugin_old.exe");
            if (File.Exists(oldExe)) File.Delete(oldExe);
        }
        catch { }
        var sc = new ServiceCollection();
        ConfigureServices(sc, dataDir);
        _services = sc.BuildServiceProvider();

        var logger = _services.GetRequiredService<IAuditLogger>();
        var settingsStore = _services.GetRequiredService<ISettingsStore>();
        var bridge = _services.GetRequiredService<ISchedulerEngineBridge>();
        var driver = _services.GetRequiredService<IBgiAutomationDriver>();

        string bgiRoot = BetterGiEnvironmentService.DiscoverBetterGiRoot(settingsStore.Current.BgiRootPath);
        if (!string.Equals(settingsStore.Current.BgiRootPath, bgiRoot, StringComparison.OrdinalIgnoreCase) &&
            BetterGiEnvironmentService.IsValidBgiRoot(bgiRoot))
        {
            settingsStore.Current.BgiRootPath = bgiRoot;
            settingsStore.Save();
        }

        var updSvc = _services.GetRequiredService<IAppUpdateService>();
        logger.Info("App", $"BetterGI Companion v{updSvc.CurrentVersion} 启动成功 (DataDir={dataDir}, BgiRoot={bgiRoot})");

        // 4. 自动部署最新 V4 调度引擎（受版本守卫保护，绝不降级回写！）
        if (BetterGiEnvironmentService.IsValidBgiRoot(bgiRoot))
        {
            var dep = bridge.EnsureEngineDeployed(bgiRoot);
            logger.Info("Bootstrap", dep.Message);
            if (settingsStore.Current.AutoLaunchBgiOnStart && !driver.IsBgiProcessRunning())
            {
                _ = driver.LaunchBetterGiAsync(bgiRoot);
            }
        }

        // 5. 构建双形态窗口（默认展示极简贴边胶囊，可选开机直开 Studio 主控台）
        var miniVm = _services.GetRequiredService<MiniHudViewModel>();
        var shellVm = _services.GetRequiredService<ShellViewModel>();

        _miniHud = new MiniHudWindow(miniVm, settingsStore);
        _studioWindow = new StudioWindow(shellVm);

        // 6. 系统托盘图标
        var orchestrator = _services.GetRequiredService<CommandOrchestrator>();
        _tray = new TrayHostService(
            openStudioAction: () => OpenStudioWindow(null),
            toggleMiniHudAction: ToggleMiniHudVisibility,
            resetHudPositionAction: () => _miniHud?.ResetToDefaultBottomLeftAnchor(),
            togglePauseAction: () => _ = orchestrator.SetPauseStateAsync(orchestrator.CurrentSnapshot.Phase != SessionRunPhase.Paused, "系统托盘"),
            quickSwitchAccountAction: () => _ = orchestrator.SwitchAccountFromVaultAsync(null, null),
            exitAppAction: ExitApplication);

        // 7. 绑定监控引擎与 QQ 机器人网关
        _monitor = _services.GetRequiredService<SessionMonitorService>();
        if (driver is WindowsAutomationDriver winDriver)
        {
            // C03 修复：为破暂停热键序列注入实时状态探针，发 F9 前核对最新状态防误按回暂停
            winDriver.SnapshotRefresher = () => _monitor?.LatestSnapshot;
        }
        _qqBot = _services.GetRequiredService<IRemoteBotGateway>();
        _monitor.AutoExitRequested += () => Dispatcher.BeginInvoke(ExitApplication);

        _monitor.SnapshotUpdated += snap =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                miniVm.UpdateFromSnapshot(snap);
                shellVm.UpdateFromSnapshot(snap);
                shellVm.Dashboard.UpdateRemoteReadiness(
                    _qqBot?.IsRunning ?? false,
                    _qqBot?.IsConnected ?? false,
                    _qqBot?.InspectBindingReadiness(),
                    _qqBot?.LastOwnerMessageReceivedUtc,
                    _qqBot?.LastOwnerReplySubmittedUtc,
                    _qqBot?.LastOwnerReplyError,
                    _qqBot?.LastOwnerRoundTripUtc,
                    _qqBot?.LastOwnerRoundTripSummary);
                _tray?.UpdateTooltip($"BetterGI Companion · {snap.PhaseDisplayName} · {snap.CurrentAccount.DisplayLabel}");
                if (!_monitor.PowerCountdownDeadline.HasValue) shellVm.ClearPowerCountdown();
            });
        };

        _monitor.PowerCountdownTicked += (act, sec) =>
        {
            Dispatcher.BeginInvoke(() => shellVm.UpdatePowerCountdown(act, sec));
        };

        // 跨端 09 & 证据 9：优先按事件显式携带的 operationId 归属投递；即使关闭全局主动提醒，单据级订阅（做完发我 / 本单定时汇报）仍必须单独发给 QQ！
        _monitor.AlertMessageForOperationRequested += (alert, attachPhoto, opId) =>
        {
            Dispatcher.BeginInvoke(() => miniVm.ShowToast(alert.Split('\n')[0]));
            var opsSvc = _services.GetRequiredService<OperationCoordinatorService>();
            string? targetOpId = !string.IsNullOrWhiteSpace(opId)
                ? opId
                : opsSvc.TryGetLatest(_monitor.LatestSnapshot.CurrentAccount.AccountKey)?.OperationId;
            bool opScopedSubscription = !string.IsNullOrWhiteSpace(opId)
                && opsSvc.GetRecentOperations(16).Any(o =>
                    string.Equals(o.OperationId, opId, StringComparison.Ordinal) &&
                    (o.NotifyOnCompleteRequested || o.ScopedAutoReportMinutes > 0));
            if (settingsStore.Current.EnableQqRemoteControl && (settingsStore.Current.QqProactiveAlertEnabled || opScopedSubscription))
            {
                if (attachPhoto)
                {
                    _ = Task.Run(async () =>
                    {
                        byte[]? jpeg = null;
                        try
                        {
                            IntPtr hwnd = IntPtr.Zero;
                            Dispatcher.Invoke(() => hwnd = _miniHud != null ? new System.Windows.Interop.WindowInteropHelper(_miniHud).Handle : IntPtr.Zero);
                            var (bytes, _) = await driver.CaptureScreenshotAsync(hwnd, settingsStore.Current.QqMaskScreenshotUid).ConfigureAwait(false);
                            jpeg = bytes;
                        }
                        catch { }
                        var (txtOk, imgOk, detail) = await _qqBot.SendProactiveImageAlertDetailedAsync(alert, jpeg).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(targetOpId))
                        {
                            var delivState = (txtOk, imgOk) switch
                            {
                                (true, true) => OperationDeliveryState.Submitted,
                                (true, false) when jpeg is { Length: > 0 } => OperationDeliveryState.TextSubmittedImageFailed,
                                (true, false) => OperationDeliveryState.Submitted,
                                _ => OperationDeliveryState.FailedSavedLocally
                            };
                            opsSvc.RecordDeliveryOutcome(targetOpId!, delivState, detail);
                        }
                    });
                }
                else
                {
                    _ = Task.Run(async () =>
                    {
                        bool ok = await _qqBot.SendProactiveMessageAsync(alert).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(targetOpId))
                        {
                            opsSvc.RecordDeliveryOutcome(
                                targetOpId!,
                                ok ? OperationDeliveryState.Submitted : OperationDeliveryState.FailedSavedLocally,
                                ok ? "已提交 QQ 平台" : "QQ 主动推送受限未送达，结果已保存本机（发送「刚才那条」可随时查回）");
                        }
                    });
                }
            }
        };

        orchestrator.ProactiveNotificationRequested += note =>
        {
            Dispatcher.BeginInvoke(() => miniVm.ShowToast(note.Split('\n')[0], 6));
            if (settingsStore.Current.EnableQqRemoteControl && settingsStore.Current.QqProactiveAlertEnabled)
            {
                _ = _qqBot.SendProactiveMessageAsync(note);
            }
        };

        _qqBot.StatusChanged += () => Dispatcher.BeginInvoke(() =>
        {
            shellVm.RemoteBot.RefreshBotStatus();
            shellVm.Dashboard.UpdateRemoteReadiness(
                _qqBot?.IsRunning ?? false,
                _qqBot?.IsConnected ?? false,
                _qqBot?.InspectBindingReadiness(),
                _qqBot?.LastOwnerMessageReceivedUtc,
                _qqBot?.LastOwnerReplySubmittedUtc,
                _qqBot?.LastOwnerReplyError,
                _qqBot?.LastOwnerRoundTripUtc,
                _qqBot?.LastOwnerRoundTripSummary);
        });
        _qqBot.RemoteCommandHandled += log => Dispatcher.BeginInvoke(() =>
        {
            shellVm.RemoteBot.AppendCommandLog(log);
            string firstLine = (log ?? string.Empty).Split('\n')[0].Trim();
            if (!string.IsNullOrWhiteSpace(firstLine))
            {
                if (firstLine.Length > 48) firstLine = firstLine[..48] + "...";
                miniVm.ShowToast($"QQ 远程：{firstLine}", 5);
            }
        });

        _monitor.Start(750);
        // 启动对账：核对上次崩溃/退出前未闭环任务，不自动重跑有副作用操作，无法核实的显式标为 Unverified
        _services.GetRequiredService<OperationCoordinatorService>().ReconcileOnStartup(bgiRoot, _monitor.LatestSnapshot);
        if (settingsStore.Current.EnableQqRemoteControl)
        {
            _qqBot.Start();
        }

        // 8. 默认弹出游戏内实用伴随浮窗；H02 修复：若首次启动缺少 BetterGI 目录、热键或地图路线库，自动打开主控台概览页引导新手一键初始化！
        _miniHud.Show();
        bool needsFirstRunSetup = false;
        try
        {
            if (!BetterGiEnvironmentService.IsValidBgiRoot(bgiRoot))
            {
                needsFirstRunSetup = true;
            }
            else
            {
                var snapNow = _monitor.LatestSnapshot;
                string apDir = Path.Combine(bgiRoot, "User", "AutoPathing");
                int routeCount = Directory.Exists(apDir)
                    ? System.Linq.Enumerable.Count(System.Linq.Enumerable.Take(Directory.EnumerateFiles(apDir, "*.json", SearchOption.AllDirectories), 20))
                    : 0;
                if (!snapNow.HasCancelHotkey || !snapNow.HasSuspendHotkey || routeCount < 20)
                {
                    needsFirstRunSetup = true;
                }
            }
        }
        catch { }

        if (settingsStore.Current.OpenStudioOnStartup || needsFirstRunSetup)
        {
            OpenStudioWindow(needsFirstRunSetup ? 0 : null);
            if (needsFirstRunSetup)
            {
                miniVm.ShowToast("检测到 BetterGI 环境尚未初始化，已为您打开主控台「运行概览」引导配置", 8);
            }
        }

        // 9. 开源版启动自动检查最新版本 + 长期挂机每 6 小时后台静默复查（绝不上传任何隐私数据）
        if (settingsStore.Current.AutoCheckUpdateOnStartup)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(2500).ConfigureAwait(false);
                    while (!_isShuttingDown)
                    {
                        if (settingsStore.Current.AutoCheckUpdateOnStartup)
                        {
                            var upd = await shellVm.CheckForUpdatesAsync(silentIfUpToDate: true).ConfigureAwait(false);
                            if (upd.HasUpdate)
                            {
                                logger.Info("Update", $"检测到新版本 v{upd.LatestVersion} (当前 v{upd.CurrentVersion})");
                                _ = Dispatcher.BeginInvoke(() =>
                                {
                                    miniVm.ApplyUpdateCheckResult(upd);
                                    miniVm.ShowToast($"发现新版本 v{upd.LatestVersion}，点击浮窗「有新版」可前往下载升级", 8);
                                });
                            }
                        }
                        await Task.Delay(TimeSpan.FromHours(6)).ConfigureAwait(false);
                    }
                }
                catch { }
            });
        }
    }

    private void ConfigureServices(IServiceCollection services, string dataDir)
    {
        services.AddSingleton<IAuditLogger>(_ => new StructuredAuditLogger(dataDir));
        services.AddSingleton<ISettingsStore>(sp => new JsonSettingsStore(dataDir, logger: sp.GetRequiredService<IAuditLogger>()));
        services.AddSingleton<ICooldownStore>(_ => new JsonCooldownStore(dataDir));
        services.AddSingleton<IOperationLedgerStore>(sp => new JsonOperationLedgerStore(dataDir, sp.GetRequiredService<IAuditLogger>()));
        services.AddSingleton<IBetterGiExternalProbe>(sp => new BetterGiExternalClient(sp.GetRequiredService<IAuditLogger>()));
        services.AddSingleton<IAccountVaultStore>(sp => new AccountVaultStore(dataDir, sp.GetRequiredService<IAuditLogger>()));
        services.AddSingleton(_ => new AccountLedgerStore(dataDir));
        services.AddSingleton(_ => new ItemAssetCatalog(dataDir));

        services.AddSingleton<ITargetCatalogProvider, TargetCatalogProvider>();
        services.AddSingleton<ISchedulerEngineBridge>(sp => new SchedulerEngineBridge(
            dataDir,
            sp.GetRequiredService<ITargetCatalogProvider>(),
            sp.GetRequiredService<IAuditLogger>()));
        services.AddSingleton<IScriptRepoSyncService>(sp => new ScriptRepoSyncService(
            sp.GetRequiredService<ISchedulerEngineBridge>(),
            sp.GetRequiredService<ITargetCatalogProvider>(),
            sp.GetRequiredService<IAuditLogger>()));
        services.AddSingleton(sp => new BgiLogStreamReader(
            sp.GetRequiredService<ISchedulerEngineBridge>(),
            sp.GetRequiredService<ItemAssetCatalog>()));
        services.AddSingleton<ISessionSnapshotSource, BetterGiSessionSource>();
        services.AddSingleton<IBgiAutomationDriver>(sp => new WindowsAutomationDriver(sp.GetRequiredService<IAuditLogger>()));
        services.AddSingleton<IAiIntentClient, OpenAiIntentClient>();
        services.AddSingleton<IAppUpdateService>(_ => new GitHubReleaseUpdateService());

        services.AddSingleton(sp => new OperationCoordinatorService(
            sp.GetRequiredService<IOperationLedgerStore>(),
            sp.GetRequiredService<IAuditLogger>(),
            sp.GetRequiredService<ISchedulerEngineBridge>()));
        services.AddSingleton<CommandOrchestrator>();
        services.AddSingleton<HealthDiagnosticsService>();
        services.AddSingleton<NaturalLanguageCommander>();

        Func<string> bgiRootResolver(IServiceProvider sp) =>
            () => BetterGiEnvironmentService.DiscoverBetterGiRoot(sp.GetRequiredService<ISettingsStore>().Current.BgiRootPath);

        services.AddSingleton(sp => new SessionMonitorService(
            sp.GetRequiredService<ISessionSnapshotSource>(),
            sp.GetRequiredService<IBgiAutomationDriver>(),
            sp.GetRequiredService<CommandOrchestrator>(),
            sp.GetRequiredService<ITargetCatalogProvider>(),
            sp.GetRequiredService<IAccountVaultStore>(),
            sp.GetRequiredService<ICooldownStore>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IAuditLogger>(),
            bgiRootResolver(sp),
            () => _miniHud?.WindowHandle ?? IntPtr.Zero,
            sp.GetRequiredService<ISchedulerEngineBridge>(),
            sp.GetRequiredService<OperationCoordinatorService>()));

        services.AddSingleton<IRemoteBotGateway>(sp => new QqBotGatewayService(
            sp.GetRequiredService<NaturalLanguageCommander>(),
            sp.GetRequiredService<ITargetCatalogProvider>(),
            bgiRootResolver(sp),
            sp.GetRequiredService<IAuditLogger>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IOperationLedgerStore>()));

        // ViewModels
        services.AddSingleton(sp => new MiniHudViewModel(
            sp.GetRequiredService<CommandOrchestrator>(),
            sp.GetRequiredService<ISessionSnapshotSource>(),
            sp.GetRequiredService<IBgiAutomationDriver>(),
            sp.GetRequiredService<IRemoteBotGateway>(),
            sp.GetRequiredService<ISettingsStore>(),
            OpenStudioWindow,
            () => _miniHud?.ResetToDefaultBottomLeftAnchor(),
            () => _miniHud?.ApplySettingsNow(),
            () => _miniHud?.RestoreLinkedGameWindow()));
        services.AddSingleton(sp => new DashboardViewModel(
            sp.GetRequiredService<CommandOrchestrator>(),
            sp.GetRequiredService<HealthDiagnosticsService>(),
            sp.GetRequiredService<ISchedulerEngineBridge>(),
            sp.GetRequiredService<IScriptRepoSyncService>(),
            sp.GetRequiredService<IAuditLogger>(),
            bgiRootResolver(sp),
            tabIdx => OpenStudioWindow(tabIdx)));
        services.AddSingleton(sp => new SchedulerViewModel(
            sp.GetRequiredService<CommandOrchestrator>(),
            sp.GetRequiredService<ITargetCatalogProvider>(),
            sp.GetRequiredService<ISchedulerEngineBridge>(),
            sp.GetRequiredService<IScriptRepoSyncService>(),
            sp.GetRequiredService<ISettingsStore>(),
            bgiRootResolver(sp)));
        services.AddSingleton<AccountsViewModel>();
        services.AddSingleton<RemoteBotViewModel>();
        services.AddSingleton(sp => new DiagnosticsViewModel(
            sp.GetRequiredService<HealthDiagnosticsService>(),
            sp.GetRequiredService<CommandOrchestrator>(),
            sp.GetRequiredService<ISchedulerEngineBridge>(),
            sp.GetRequiredService<IScriptRepoSyncService>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IAuditLogger>(),
            bgiRootResolver(sp)));
        services.AddSingleton(sp => new SettingsViewModel(
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<CommandOrchestrator>(),
            sp.GetRequiredService<IAppUpdateService>(),
            () =>
            {
                sp.GetRequiredService<MiniHudViewModel>().SyncSettingsToUi();
                _miniHud?.ApplySettingsNow();
            },
            upd =>
            {
                sp.GetRequiredService<MiniHudViewModel>().ApplyUpdateCheckResult(upd);
                if (_studioWindow?.DataContext is ShellViewModel sh)
                    sh.ApplyUpdateCheckResult(upd, silentIfUpToDate: false);
            },
            () =>
            {
                sp.GetRequiredService<DiagnosticsViewModel>().RunHealthCheck();
                sp.GetRequiredService<RemoteBotViewModel>().RefreshBotStatus();
            }));
        services.AddSingleton(sp => new ShellViewModel(
            sp.GetRequiredService<CommandOrchestrator>(),
            sp.GetRequiredService<IAppUpdateService>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<DashboardViewModel>(),
            sp.GetRequiredService<SchedulerViewModel>(),
            sp.GetRequiredService<AccountsViewModel>(),
            sp.GetRequiredService<RemoteBotViewModel>(),
            sp.GetRequiredService<DiagnosticsViewModel>(),
            sp.GetRequiredService<SettingsViewModel>(),
            ShowMiniHud));
    }

    private void OpenStudioWindow(int? tabIndex = null)
    {
        if (_studioWindow == null) return;
        if (_studioWindow.DataContext is ShellViewModel shell)
        {
            if (tabIndex.HasValue) shell.NavigateToCommand.Execute(tabIndex.Value.ToString());
            else shell.RefreshActivePage();
        }
        if (!_studioWindow.IsVisible)
        {
            _studioWindow.Show();
        }
        if (_studioWindow.WindowState == WindowState.Minimized)
        {
            _studioWindow.WindowState = WindowState.Normal;
        }
        _studioWindow.Activate();
        _studioWindow.Focus();
    }

    private void ShowMiniHud() => _miniHud?.RevealFromTrayOrHotkey();

    private void ToggleMiniHudVisibility() => _miniHud?.ToggleVisibilityByUser();

    private void ExitApplication()
    {
        if (_isShuttingDown) return;
        _isShuttingDown = true;
        try { _monitor?.Dispose(); } catch { }
        try { _qqBot?.Dispose(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _studioWindow?.ForceClose(); } catch { }
        try { _miniHud?.Close(); } catch { }
        try { _services?.Dispose(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); _singleInstanceMutex?.Dispose(); } catch { }
        Shutdown(0);
    }

    private static bool TryHandleAutomationHelperArgs(string[] args, out int exitCode)
    {
        exitCode = 0;
        var parsed = BetterGiUiaDriver.ParseHelperCliArguments(args);
        if (parsed == null) return false;

        BetterGiUiaDriver.UiaResult res = parsed.Mode switch
        {
            "group" => BetterGiUiaDriver.TriggerScriptGroupInCurrentSession(parsed.BgiRoot, parsed.Target ?? "定时分段排班", parsed.IsChild),
            "onedragon" => BetterGiUiaDriver.TriggerOneDragonInCurrentSession(parsed.BgiRoot, parsed.Target ?? "默认配置", parsed.IsChild),
            "focus" => BetterGiUiaDriver.FocusGenshinInCurrentSession(parsed.BgiRoot, parsed.IsChild),
            _ => new BetterGiUiaDriver.UiaResult { Ok = false, Message = "未知助手命令" }
        };
        BetterGiUiaDriver.WriteResultFile(parsed.ResultFile, res, parsed.BgiRoot);
        exitCode = res.Ok ? 0 : 1;
        return true;
    }
}
