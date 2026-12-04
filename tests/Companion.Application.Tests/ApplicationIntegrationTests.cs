using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Companion.Application.Conversation;
using Companion.Application.Diagnostics;
using Companion.Application.Monitoring;
using Companion.Application.Orchestration;
using Companion.Automation.Windows;
using Companion.Core.Accounts;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Scheduling;
using Companion.Core.StateMachine;
using Companion.Infrastructure.Accounts;
using Companion.Infrastructure.BetterGi;
using Companion.Infrastructure.Storage;
using Companion.Infrastructure.Updates;
using Xunit;

namespace Companion.Application.Tests;

/// <summary>
/// Layer 4/2/3 企业级集成与实战事故回归测试套件：
/// 用纯内存/隔离临时目录完整模拟 2026-11-26 全部线上真实事故，锁死绝不回归！
/// </summary>
public sealed class ApplicationIntegrationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bgiRoot;
    private readonly string _dataDir;

    public ApplicationIntegrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "BgiCompanionTests_" + Guid.NewGuid().ToString("N")[..8]);
        _bgiRoot = Path.Combine(_tempRoot, "BetterGI");
        _dataDir = Path.Combine(_tempRoot, "PluginData");
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "log"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "ScriptGroup"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoFight"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "JsScript", "AbundantOre"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "JsScript", "铁匠铺"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "慕风蘑菇"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "遗迹守卫"));
        Directory.CreateDirectory(_dataDir);

        File.WriteAllText(Path.Combine(_bgiRoot, "BetterGI.exe"), "stub");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoFight", "妮露绽放队.txt"), "nahida e");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "慕风蘑菇", "蒙德城-01.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "遗迹守卫", "遗迹守卫-01.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "遗迹守卫", "遗迹守卫-02.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "config.json"), """
        {
          "hotKeyConfig": {
            "suspendHotkey": "F9",
            "suspendHotkeyType": "GlobalRegister",
            "cancelTaskHotkey": "F10",
            "cancelTaskHotkeyType": "GlobalRegister"
          },
          "autoFightConfig": {
            "strategyName": "根据队伍自动选择"
          },
          "genshinStartConfig": {
            "linkedStartEnabled": true,
            "autoEnterGameEnabled": true
          }
        }
        """);

        // 创建一个真实结构的配置组「遗迹守卫.json」
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "ScriptGroup", "遗迹守卫.json"), """
        {
          "name": "遗迹守卫",
          "index": 1,
          "config": {
            "pathingConfig": {
              "enabled": true,
              "autoFightConfig": {
                "strategyName": "根据队伍自动选择",
                "finishDetectConfig": {
                  "beforeDetectDelay": "0.7",
                  "checkEndDelay": "0.85",
                  "fastCheckEnabled": true
                },
                "timeout": 75
              }
            }
          },
          "projects": [
            { "name": "遗迹守卫-01.json", "folderName": "遗迹守卫", "type": "Pathing", "status": "Enabled" },
            { "name": "遗迹守卫-02.json", "folderName": "遗迹守卫", "type": "Pathing", "status": "Enabled" }
          ]
        }
        """);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private sealed class FakeAutomationDriver : IBgiAutomationDriver
    {
        public bool BgiRunning { get; set; } = true;
        public bool GenshinRunning { get; set; } = true;
        public bool ChildSession { get; set; }
        public bool SimulateCloseGameFailure { get; set; }
        public bool SimulateCancelHang { get; set; }
        public Action? OnCancelSucceeded { get; set; }
        public int FailFirstTriggerCount { get; set; }
        public List<string> RecordedCalls { get; } = new();
        public bool LastCancelSawPausedState { get; private set; }

        public bool IsBgiProcessRunning() => BgiRunning;
        public bool IsGenshinProcessRunning() => GenshinRunning;
        public bool TryGetActiveChildSessionId(bool preferChildHint, out uint childSessionId)
        {
            childSessionId = ChildSession ? 3u : 0u;
            return ChildSession;
        }

        public Task<OperationResult> SendSuspendHotkeyAsync(string hotkey, string hotkeyType, bool isChildSession, IntPtr hudHwnd)
        {
            RecordedCalls.Add($"SUSPEND:{hotkey}");
            return Task.FromResult(OperationResult.Success("ok"));
        }

        public Task<OperationResult> SendReliableCancelHotkeyAsync(SessionSnapshot currentState, IntPtr hudHwnd)
        {
            LastCancelSawPausedState = currentState.NeedsPauseDeadlockBreak;
            RecordedCalls.Add(currentState.NeedsPauseDeadlockBreak ? "CANCEL_PAUSE_BREAK" : "CANCEL_NORMAL");
            if (!SimulateCancelHang)
            {
                OnCancelSucceeded?.Invoke();
            }
            return Task.FromResult(OperationResult.Success(currentState.NeedsPauseDeadlockBreak ? "已破暂停死锁停止" : "已停止"));
        }

        public Task<OperationResult<string>> TriggerGroupOrOneDragonAsync(string bgiRoot, bool isOneDragon, string targetName, bool preferChildSession)
        {
            RecordedCalls.Add($"TRIGGER:{(isOneDragon ? "OneDragon" : "Group")}:{targetName}");
            if (FailFirstTriggerCount > 0)
            {
                FailFirstTriggerCount--;
                return Task.FromResult(OperationResult<string>.Fail("未找到「定时分段排班」右侧「运行」按钮", "RunButtonNotFound"));
            }
            // 写一个最新心跳文件模拟调度器成功拉起
            string jsDir = Path.Combine(bgiRoot, "User", "JsScript", "HudTimeScheduler");
            Directory.CreateDirectory(jsDir);
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            File.WriteAllText(Path.Combine(jsDir, "runtime_state.json"),
                $"{{\"mode\":\"running\",\"engineVersion\":10,\"updatedAtUtcMs\":{nowMs},\"engineRunId\":\"fake_run_{nowMs}\"}}");
            return Task.FromResult(OperationResult<string>.Success("模拟UIA直启", "ok"));
        }

        public Task<bool> EnsureGenshinFocusedAsync(string bgiRoot, bool preferChildSession)
        {
            RecordedCalls.Add("FOCUS_GENSHIN");
            return Task.FromResult(true);
        }

        public Task<(bool HadGame, bool AllExited)> CloseGenshinProcessesSafelyAsync(int gracefulWaitMs = 3000)
        {
            RecordedCalls.Add("CLOSE_GENSHIN");
            bool had = GenshinRunning;
            if (SimulateCloseGameFailure) return Task.FromResult((had, false));
            GenshinRunning = false;
            return Task.FromResult((had, true));
        }

        public Task<OperationResult> LaunchBetterGiAsync(string bgiRoot)
        {
            RecordedCalls.Add("LAUNCH_BGI");
            BgiRunning = true;
            return Task.FromResult(OperationResult.Success("launched"));
        }

        public OperationResult ExecutePowerAction(PostCompletionPowerAction action)
        {
            RecordedCalls.Add($"POWER:{action}");
            return OperationResult.Success("power");
        }

        public Task<(byte[]? JpegBytes, string Caption)> CaptureScreenshotAsync(IntPtr selfHudHwnd) =>
            Task.FromResult<(byte[]?, string)>((new byte[] { 0xFF, 0xD8, 0xFF }, "模拟截屏"));

        public Task<string?> TryRecognizeScreenUidAsync(IntPtr selfHudHwnd) => Task.FromResult<string?>(null);
    }

    private sealed class FakeVaultStore : IAccountVaultStore
    {
        public List<SavedAccountProfile> Profiles { get; } = new()
        {
            new SavedAccountProfile { AccountKey = "uid:100000001", Uid = "100000001", Alias = "自己", AdlBase64 = "QUJDREVGR0hJSktMTU5PUA==", SavedAt = DateTime.Now },
            new SavedAccountProfile { AccountKey = "uid:200000002", Uid = "200000002", Alias = "朋友", AdlBase64 = "MTIzNDU2Nzg5MDEyMzQ1Ng==", SavedAt = DateTime.Now.AddMinutes(-10) }
        };
        public List<string> ArchivedProgressKeys { get; } = new();
        public List<(string? From, string? To)> SwappedProgressPairs { get; } = new();
        public int SaveRegistryCallCount { get; private set; }

        public IReadOnlyList<SavedAccountProfile> GetProfiles() => Profiles;
        public SavedAccountProfile? GetProfileByIndex(int oneBasedIndex) => oneBasedIndex >= 1 && oneBasedIndex <= Profiles.Count ? Profiles[oneBasedIndex - 1] : null;
        public SavedAccountProfile? FindProfile(string query, IDictionary<string, string>? aliases = null) =>
            Profiles.FirstOrDefault(p => p.Alias.Equals(query, StringComparison.OrdinalIgnoreCase) || p.Uid == query || p.AccountKey == query);
        public SavedAccountProfile? FindOtherProfile(string? currentAccountKey, string? currentUid, IDictionary<string, string>? aliases = null) =>
            Profiles.FirstOrDefault(p => p.AccountKey != currentAccountKey && p.Uid != currentUid);
        public OperationResult SaveCurrentRegistryProfile(string accountKey, string uid, string alias)
        {
            SaveRegistryCallCount++;
            return OperationResult.Success("saved");
        }
        public OperationResult UpdateAlias(string selector, string newAlias, IDictionary<string, string>? settingsAliases = null) => OperationResult.Success("updated");
        public OperationResult ApplyProfileAndSwapProgress(string bgiRoot, string? fromAccountKey, SavedAccountProfile target) => OperationResult.Success("applied");
        public void ArchiveCurrentProgressFile(string bgiRoot, string accountKey) => ArchivedProgressKeys.Add(accountKey);
        public void SwapProgressFiles(string bgiRoot, string? fromAccountKey, string? toAccountKey) => SwappedProgressPairs.Add((fromAccountKey, toAccountKey));
        public FarmPlan? MockSavedPlanToReturn { get; set; }
        public FarmPlan? SwapAccountSchedulePlan(string bgiRoot, string? fromAccountKey, string? toAccountKey) => MockSavedPlanToReturn;
    }

    private (SessionMonitorService Monitor, CommandOrchestrator Orchestrator, FakeAutomationDriver Driver, JsonCooldownStore Cooldowns, TargetCatalogProvider Catalog, SchedulerEngineBridge Bridge, FakeVaultStore Vault)
        BuildStack(JsonSettingsStore? sharedSettings = null)
    {
        var logger = new StructuredAuditLogger(_dataDir);
        var settings = sharedSettings ?? new JsonSettingsStore(_dataDir);
        settings.Current.BgiRootPath = _bgiRoot;
        var cooldowns = new JsonCooldownStore(_dataDir);
        var catalog = new TargetCatalogProvider();
        var bridge = new SchedulerEngineBridge(_dataDir, catalog, logger);
        var vault = new FakeVaultStore();
        var driver = new FakeAutomationDriver();
        var logReader = new BgiLogStreamReader(bridge);
        var ledger = new AccountLedgerStore(_dataDir, () => ("100000001", DateTime.UtcNow, "Mock"));
        var source = new BetterGiSessionSource(logReader, ledger);
        var orchestrator = new CommandOrchestrator(driver, bridge, catalog, vault, cooldowns, settings, logger);
        var monitor = new SessionMonitorService(source, driver, orchestrator, catalog, vault, cooldowns, settings, logger, () => _bgiRoot);
        driver.OnCancelSucceeded = () =>
        {
            string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
            if (File.Exists(logPath))
            {
                File.AppendAllText(logPath, $"\n[{DateTime.Now:HH:mm:ss.fff}] [INF] 配置组 \"遗迹守卫\" 执行结束\n", Encoding.UTF8);
                monitor.PollOnce();
            }
        };
        return (monitor, orchestrator, driver, cooldowns, catalog, bridge, vault);
    }

    // ==================== 事故 A：F9 暂停态停止必须走破暂停死锁！ ====================
    [Fact]
    public async Task IncidentA_StopWhilePaused_TriggersPauseDeadlockBreak()
    {
        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(logPath, """
            [10:00:01.000] [INF] 配置组 "遗迹守卫" 加载完成，共2个脚本
            [10:00:02.000] [INF] 开始执行地图追踪任务: "遗迹守卫-01.json"
            [10:00:10.000] [INF] 快捷键触发暂停，等待解除
            """);

        var (monitor, orch, driver, _, _, _, _) = BuildStack();
        var snap = monitor.PollOnce();

        Assert.Equal(SessionRunPhase.Paused, snap.Phase);
        Assert.True(snap.NeedsPauseDeadlockBreak);

        var res = await orch.StopCurrentTaskAsync();
        Assert.True(res.Ok);
        Assert.True(driver.LastCancelSawPausedState);
        Assert.Contains("CANCEL_PAUSE_BREAK", driver.RecordedCalls);
    }

    // ==================== 事故 B：100s 焦点超时吞异常 -> 一票否决假完成且绝不锁 48h CD！ ====================
    [Fact]
    public void IncidentB_FocusTimeoutSwallowedException_VetoesFalseCompletionAndSkipsCooldown()
    {
        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(logPath, """
            [11:00:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [11:00:01.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="慕风蘑菇" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT=""
            [11:00:02.000] [INF] [HUD_SCHEDULER] ROUTE 1/1 GROUP="慕风蘑菇"
            [11:00:03.000] [INF] 开始执行地图追踪任务: "蒙德城-01.json"
            """);

        var (monitor, _, driver, cooldowns, _, _, _) = BuildStack();
        var alerts = new List<string>();
        monitor.AlertMessageGenerated += alerts.Add;
        monitor.PollOnce(); // 初始历史读

        // 实时增量追加：焦点连续被 BetterGI 抢占 + 100 秒超时报错 + JS 假报 GROUP_COMPLETED
        File.AppendAllText(logPath, """
            
            [11:00:04.000] [WRN] 当前获取焦点的窗口为: BetterGI，不是原神，暂停
            [11:00:05.000] [WRN] 当前获取焦点的窗口为: BetterGI，不是原神，暂停
            [11:01:45.000] [ERR] 执行地图追踪时候发生错误: 等待原神窗口获取焦点超时(100s)
            [11:01:46.000] [INF] [HUD_SCHEDULER] GROUP_COMPLETED GROUP="慕风蘑菇"
            """);

        var snap = monitor.PollOnce();

        // 1. 假完成被一票否决且错误原因精准提取（不带时间戳乱码）！
        Assert.Contains(alerts, a => a.Contains("并未完整刷完") && a.Contains("一票否决") && a.Contains("等待原神窗口获取焦点超时(100s)"));

        // 2. 绝不能给「慕风蘑菇」锁上 48h 冷却！
        var (onCd, _, _) = cooldowns.CheckCooldown(snap.CurrentAccount.AccountKey, "慕风蘑菇", "特产");
        Assert.False(onCd);
    }

    // ==================== 事故 C：原地待命超过 5 分钟，严禁误报“疑似卡住”！ ====================
    [Fact]
    public void IncidentC_StandbyReadyFor10Minutes_NeverFiresFalseStallAlert()
    {
        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        DateTime tenMinAgo = DateTime.Now.AddMinutes(-10);
        string ts = tenMinAgo.ToString("HH:mm:ss.fff");
        File.WriteAllText(logPath, $"""
            [{ts}] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [{ts}] [INF] [HUD_SCHEDULER] STANDBY REASON="ALL_DONE"
            """);

        var (monitor, _, _, _, _, _, _) = BuildStack();
        var alerts = new List<string>();
        monitor.AlertMessageGenerated += alerts.Add;

        var snap = monitor.PollOnce();
        Assert.Equal(SessionRunPhase.StandbyReady, snap.Phase);
        Assert.False(snap.IsActivelyWorking);
        Assert.Equal(0, snap.StallSeconds);
        Assert.DoesNotContain(alerts, a => a.Contains("疑似卡住"));
    }

    // ==================== 事故 D：运行普通配置组时远程换队，自动接力断点续刷不停任务！ ====================
    [Fact]
    public async Task IncidentD_SwitchPartyDuringNormalGroup_AutoResumesGroupFromBreakpoint()
    {
        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(logPath, """
            [12:00:00.000] [INF] 配置组 "遗迹守卫" 加载完成，共2个脚本
            [12:00:01.000] [INF] 开始执行地图追踪任务: "遗迹守卫-01.json"
            [12:00:25.000] [INF] 脚本执行结束: "遗迹守卫-01.json", 耗时: 24.0秒
            [12:00:26.000] [INF] 开始执行地图追踪任务: "遗迹守卫-02.json"
            """);

        var (monitor, orch, driver, _, _, _, _) = BuildStack();
        var snap = monitor.PollOnce();
        Assert.Equal(SessionRunPhase.RunningNormalGroup, snap.Phase);
        Assert.Equal("遗迹守卫", snap.GroupName);

        var res = await orch.SwitchPartyAsync("妮露绽放队");
        Assert.True(res.Ok);
        Assert.Contains("自动从断点继续刷【遗迹守卫】", res.Message);

        // 验证落盘的 schedule.json 既包含 startupAction=SWITCH_PARTY，又包含接力续跑的「遗迹守卫」阶段！
        string planJson = File.ReadAllText(Path.Combine(_bgiRoot, "User", "JsScript", "HudTimeScheduler", "schedule.json"), Encoding.UTF8);
        Assert.Contains("SWITCH_PARTY", planJson);
        Assert.Contains("妮露绽放队", planJson);
        Assert.Contains("遗迹守卫", planJson);
        Assert.Contains("TRIGGER:Group:定时分段排班", driver.RecordedCalls);
    }

    // ==================== 事故 E：空号待命先停任务关原神，再封存独立进度！ ====================
    [Fact]
    public async Task IncidentE_NoAccountStandby_ClosesGameAndArchivesProgress()
    {
        var (monitor, orch, driver, _, _, _, vault) = BuildStack();
        monitor.PollOnce();

        var res = await orch.EnterNoAccountStandbyAsync();
        Assert.True(res.Ok);
        Assert.True(orch.IsInNoAccountStandby);
        Assert.Contains("CLOSE_GENSHIN", driver.RecordedCalls);
        Assert.Contains("uid:100000001", vault.ArchivedProgressKeys);

        var snap = monitor.PollOnce();
        Assert.Equal(SessionRunPhase.NoAccountStandby, snap.Phase);
    }

    // ==================== 事故 F：桌面分身壳窗过滤 + 战斗策略透视与武器魔矿预设 ====================
    [Fact]
    public void IncidentF_CloneShellFilter_CombatStrategyInspection_AndWeaponOrePreset()
    {
        Assert.True(BetterGiUiaDriver.IsDesktopCloneShellTitle("BetterGI 桌面分身 (Session 3)"));
        Assert.True(BetterGiUiaDriver.IsDesktopCloneShellTitle("ChildSession Host"));
        Assert.False(BetterGiUiaDriver.IsDesktopCloneShellTitle("更好的原神"));

        var (_, _, _, _, catalog, bridge, _) = BuildStack();

        // 1. 战斗方案透视与切换
        var strategies = catalog.InspectScriptGroupStrategies(_bgiRoot);
        Assert.Single(strategies);
        Assert.Equal("遗迹守卫", strategies[0].GroupName);
        Assert.Equal("根据队伍自动选择", strategies[0].ConfiguredStrategyName);

        var upd = catalog.UpdateScriptGroupCombatStrategy(_bgiRoot, "遗迹守卫", "妮露绽放队", allowWhenBgiRunning: true);
        Assert.True(upd.Ok);
        Assert.Equal("妮露绽放队", catalog.InspectScriptGroupStrategies(_bgiRoot)[0].ConfiguredStrategyName);

        // 2. 兼容验证：当本机安装了第三方 JS 脚本时，CreatePresetScriptGroup 仍能生成原生配置组；同时内置预设已零第三方依赖
        var orePreset = BuiltInWorkflowPresets.All.First(p => p.Id == "fast_ore_run");
        Assert.False(orePreset.CreateNativeScriptGroup);
        var cr = bridge.CreatePresetScriptGroup(_bgiRoot, "武器经验魔矿一条龙", new[] { "AbundantOre", "铁匠铺" });
        Assert.True(cr.Ok);
        string groupJson = File.ReadAllText(Path.Combine(_bgiRoot, "User", "ScriptGroup", "武器经验魔矿一条龙.json"), Encoding.UTF8);
        Assert.Contains("AbundantOre", groupJson);
        Assert.Contains("铁匠铺", groupJson);
    }

    // ==================== 事故 G：100% 无损兼容读取旧版桌面 5 份个人 JSON 格式！ ====================
    [Fact]
    public void IncidentG_LegacyFivePersonalJsonFiles_LoadWithoutDataLoss()
    {
        // 写入与旧版桌面完全一致的 5 份 JSON 格式
        File.WriteAllText(Path.Combine(_dataDir, "hud_settings.json"), """
        {
          "BgiRootPath": "D:\\BetterGI",
          "AttachToTarget": true,
          "AccountAliases": { "100000001": "自己", "200000002": "朋友" },
          "EnableQqRemoteControl": true
        }
        """);
        File.WriteAllText(Path.Combine(_dataDir, "hud_account_vault.json"), """
        {
          "Profiles": [
            { "AccountKey": "uid:100000001", "Uid": "100000001", "Alias": "自己", "RegistryBase64Values": { "MIHOYOSDK_ADL_PROD_CN_h1": "QUJDREVGR0hJSktMTU5PUA==" }, "SavedAt": "2026-11-26T10:00:00" },
            { "AccountKey": "uid:200000002", "Uid": "200000002", "Alias": "朋友", "RegistryBase64Values": { "MIHOYOSDK_ADL_PROD_CN_h1": "MTIzNDU2Nzg5MDEyMzQ1Ng==" }, "SavedAt": "2026-11-26T09:00:00" }
          ]
        }
        """);
        File.WriteAllText(Path.Combine(_dataDir, "hud_farm_cooldowns.json"), """
        {
          "Records": [
            { "AccountKey": "uid:100000001", "GroupName": "慕风蘑菇", "Category": "特产", "CompletedAt": "2026-11-26T08:00:00" }
          ]
        }
        """);

        var logger = new StructuredAuditLogger(_dataDir);
        var settings = new JsonSettingsStore(_dataDir);
        Assert.Equal("自己", settings.Current.AccountAliases["100000001"]);
        Assert.Equal("朋友", settings.Current.AccountAliases["200000002"]);

        var vault = new AccountVaultStore(_dataDir, logger);
        Assert.Equal(2, vault.GetProfiles().Count);
        Assert.Equal("自己", vault.FindProfile("自己")!.Alias);
        Assert.True(vault.FindProfile("自己")!.HasValidCredential);
        Assert.Equal("朋友", vault.FindProfile("朋友")!.Alias);
        Assert.True(vault.FindProfile("朋友")!.HasValidCredential);
        // E01 验证：旧版明文 Base64 存档加载后必须已升级为 Windows DPAPI 密文，且解密后能 100% 无损还原原字节！
        string migratedAdl = vault.FindProfile("朋友")!.AdlBase64;
        Assert.StartsWith(WindowsDpapiProtector.CipherPrefix, migratedAdl);
        Assert.True(WindowsDpapiProtector.Instance.TryUnprotectBytes(migratedAdl, out byte[] restoredAdl, out _));
        Assert.Equal("1234567890123456", Encoding.ASCII.GetString(restoredAdl));
        string rawDiskVault = File.ReadAllText(Path.Combine(_dataDir, "hud_account_vault.json"), Encoding.UTF8);
        Assert.DoesNotContain("MTIzNDU2Nzg5MDEyMzQ1Ng==", rawDiskVault);
        // 触发改备注写盘后，确认朋友号的 RegistryBase64Values 凭证绝不被丢弃！
        vault.UpdateAlias("自己", "自己", settings.Current.AccountAliases);
        var reloadedVault = new AccountVaultStore(_dataDir, logger);
        Assert.True(reloadedVault.FindProfile("朋友")!.HasValidCredential);
        Assert.Single(reloadedVault.FindProfile("朋友")!.RegistryBase64Values);

        var cd = new JsonCooldownStore(_dataDir);
        Assert.NotNull(cd);
    }

    // ==================== 事故 H：8 项体检与自然语言沙盒端到端 ====================
    [Fact]
    public async Task IncidentH_HealthDiagnosticsAndSandboxCommander_WorkEndToEnd()
    {
        var (monitor, orch, driver, cooldowns, catalog, bridge, vault) = BuildStack();
        var logger = new StructuredAuditLogger(_dataDir);
        var settings = new JsonSettingsStore(_dataDir);
        var diag = new HealthDiagnosticsService(bridge, catalog, vault);
        var commander = new NaturalLanguageCommander(orch, catalog, vault, cooldowns, settings, driver, diag, logger);

        bridge.EnsureEngineDeployed(_bgiRoot, forceOverwriteScript: true);
        var snap = monitor.PollOnce();

        var checks = diag.RunFullCheck(snap);
        Assert.Equal(10, checks.Count);
        Assert.True(checks.Count(c => c.IsHealthy) >= 7);

        var reply = await commander.ExecuteAsync("体检");
        Assert.Contains("系统一键健康体检", reply.Text);

        var stratReply = await commander.ExecuteAsync("战斗方案");
        Assert.Contains("遗迹守卫", stratReply.Text);
    }

    // ==================== 事故 I：5 条路线里仅 1 条报错失败 -> 严禁假报完成、严禁记 48h 冷却！ ====================
    [Fact]
    public void IncidentI_PartialRouteFailureInMultiRouteStage_StillVetoesFalseCompletionAndCooldown()
    {
        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(logPath, """
            [13:00:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [13:00:01.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="遗迹守卫" LIMIT_MIN=0 ROUTES=5 OFFSET=0 NEXT="原地待命"
            [13:00:02.000] [INF] [HUD_SCHEDULER] ROUTE 1/5 GROUP="遗迹守卫"
            [13:00:10.000] [INF] [HUD_SCHEDULER] ROUTE 2/5 GROUP="遗迹守卫"
            [13:00:20.000] [INF] [HUD_SCHEDULER] ROUTE 3/5 GROUP="遗迹守卫"
            [13:00:30.000] [INF] [HUD_SCHEDULER] ROUTE 4/5 GROUP="遗迹守卫"
            """);

        var (monitor, _, _, cooldowns, _, _, _) = BuildStack();
        var alerts = new List<string>();
        monitor.AlertMessageGenerated += alerts.Add;
        monitor.PollOnce();

        // 真实事故复现：第 4 条报传送点未激活，第 5 条跑完后 JS 误发 GROUP_COMPLETED
        File.AppendAllText(logPath, """

            [13:00:35.000] [ERR] 执行地图追踪时候发生错误: "点击传送点后未出现交互面板，可能是传送点未激活"
            [13:00:36.000] [INF] [HUD_SCHEDULER] ROUTE 5/5 GROUP="遗迹守卫"
            [13:00:50.000] [INF] [HUD_SCHEDULER] GROUP_COMPLETED GROUP="遗迹守卫"
            """);

        var snap = monitor.PollOnce();
        Assert.True(snap.LastRunWasIncomplete);
        Assert.Contains(alerts, a => a.Contains("并未完整刷完") && a.Contains("一票否决"));
        var (onCd, _, _) = cooldowns.CheckCooldown(snap.CurrentAccount.AccountKey, "遗迹守卫", "配置组");
        Assert.False(onCd);
    }

    // ==================== 事故 J：普通配置组存在未正常走完路线 -> 精确区分成功/异常并标未跑完！ ====================
    [Fact]
    public void IncidentJ_NormalGroupPartialFailure_MarksIncompleteAndCountsSuccessAccurately()
    {
        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(logPath, """
            [14:00:00.000] [INF] 配置组 "慕风蘑菇" 加载完成，共3个脚本
            [14:00:01.000] [INF] 开始执行地图追踪任务: "01.json"
            [14:00:20.000] [INF] 脚本执行结束: "01.json", 耗时: 19.0秒
            [14:00:21.000] [INF] 开始执行地图追踪任务: "02.json"
            [14:00:25.000] [WRN] 此追踪脚本未正常走完！
            [14:00:25.100] [INF] 脚本执行结束: "02.json", 耗时: 4.0秒
            [14:00:26.000] [INF] 开始执行地图追踪任务: "03.json"
            [14:00:40.000] [INF] 脚本执行结束: "03.json", 耗时: 14.0秒
            [14:00:41.000] [INF] 配置组 "慕风蘑菇" 执行结束
            """);

        var (monitor, _, _, _, _, _, _) = BuildStack();
        var snap = monitor.PollOnce();
        Assert.Equal(2, snap.SuccessCount);
        Assert.Equal(1, snap.IncompleteCount);
        Assert.True(snap.LastRunWasIncomplete);
        Assert.Contains("1 条未正常走完", snap.LastIncompleteReason);
    }

    // ==================== 事故 K：新配置组清零本次战斗/阵亡统计 + 结束后耗时冻结 + 异常合并去重 ====================
    [Fact]
    public void IncidentK_NewGroupResetsFightDeath_FreezesElapsedOnEnd_AndDeduplicatesIssues()
    {
        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(logPath, """
            [10:00:00.000] [INF] 配置组 "旧组" 加载完成，共1个脚本
            [10:00:01.000] [INF] 开始执行地图追踪任务: "old.json"
            [10:00:05.000] [INF] 识别到的队伍角色: "钟离,胡桃"
            [10:00:08.000] [WRN] 检测到复苏界面
            [10:00:45.000] [WRN] 检测到复苏界面
            [10:00:50.000] [INF] 配置组 "旧组" 执行结束
            [11:00:00.000] [INF] 配置组 "霓裳花" 加载完成，共1个脚本
            [11:00:01.000] [INF] 开始执行地图追踪任务: "01.json"
            [11:02:00.000] [INF] 脚本执行结束: "01.json", 耗时: 1分59.0秒
            [11:02:01.000] [INF] 配置组 "霓裳花" 执行结束
            """);

        var (monitor, _, _, _, _, _, _) = BuildStack();
        var snap = monitor.PollOnce();
        // 新配置组不能继承旧组的战斗与阵亡次数！
        Assert.Equal(0, snap.SessionFightCount);
        Assert.Equal(0, snap.SessionDeathCount);
        // 配置组结束时耗时应冻结在约 121 秒，而不是持续增长到当前时间！
        Assert.InRange(snap.EffectiveElapsedSeconds, 115, 130);
        // 相同路线同原因异常合并为 1 条并累加 Count=2
        Assert.Single(snap.RouteIssues);
        Assert.Equal(2, snap.RouteIssues[0].Count);
    }

    // ==================== 事故 L（P0 修复锁死）：跨分身助手 CLI 参数双向契约测试 ====================
    [Fact]
    public void IncidentL_ChildSessionHelperCliContract_RoundTripsCorrectly()
    {
        string raw = BetterGiUiaDriver.BuildHelperCliArguments("--uia-trigger-group \"定时分段排班\"", @"D:\BetterGI", @"C:\tmp\res.json", isChild: true);
        // 模拟 Windows 命令行拆分（支持带引号参数）
        var argv = new[] { "--uia-trigger-group", "定时分段排班", "--child", "--bgi-root", @"D:\BetterGI", "--result-file", @"C:\tmp\res.json" };
        Assert.Contains("--child", raw);
        Assert.Contains("--result-file", raw);

        var parsed = BetterGiUiaDriver.ParseHelperCliArguments(argv);
        Assert.NotNull(parsed);
        Assert.Equal("group", parsed!.Mode);
        Assert.Equal("定时分段排班", parsed.Target);
        Assert.Equal(@"D:\BetterGI", parsed.BgiRoot);
        Assert.Equal(@"C:\tmp\res.json", parsed.ResultFile);
        Assert.True(parsed.IsChild);

        // 同时向下兼容 --out
        var legacyOut = BetterGiUiaDriver.ParseHelperCliArguments(new[] { "--focus-genshin", "--child", "--out", @"C:\tmp\old.json" });
        Assert.NotNull(legacyOut);
        Assert.Equal("focus", legacyOut!.Mode);
        Assert.Equal(@"C:\tmp\old.json", legacyOut.ResultFile);
        Assert.True(legacyOut.IsChild);
    }

    // ==================== 事故 M（Bug-10 修复锁死）：热态插队绝不覆写多段排班计划！ ====================
    [Fact]
    public async Task IncidentM_HotInterrupt_DoesNotOverwriteSavedMultiStagePlan()
    {
        var (monitor, orch, _, _, _, bridge, _) = BuildStack();
        var twoStagePlan = new FarmPlan
        {
            ResumeFromBreakpoint = true,
            StandbyOnComplete = true,
            Stages = new()
            {
                new FarmStage { GroupName = "遗迹守卫" },
                new FarmStage { GroupName = "慕风蘑菇", SourceKey = @"catalog:地方特产\蒙德\慕风蘑菇" }
            }
        };
        Assert.True(bridge.SaveAndDeployPlan(_bgiRoot, twoStagePlan).Ok);

        // 模拟排班正在热态运行
        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(logPath, """
            [15:00:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [15:00:01.000] [INF] [HUD_SCHEDULER] STAGE 1/2 GROUP="遗迹守卫" LIMIT_MIN=0 ROUTES=2 OFFSET=0 NEXT="慕风蘑菇"
            """);
        var snap = monitor.PollOnce();
        Assert.True(snap.CanHotDispatchScheduler);

        // 发送热态 INTERRUPT 插队
        var intPlan = new FarmPlan { Stages = new() { new FarmStage { GroupName = "慕风蘑菇", SourceKey = @"catalog:地方特产\蒙德\慕风蘑菇" } } };
        var res = await orch.DispatchFarmPlanAsync(intPlan, isInterrupt: true);
        Assert.True(res.Ok);

        // 断言 hud_schedule_plan.json 仍完好保留 2 个阶段！
        string savedJson = File.ReadAllText(Path.Combine(_dataDir, "hud_schedule_plan.json"), Encoding.UTF8);
        Assert.Contains("遗迹守卫", savedJson);
        Assert.Contains("慕风蘑菇", savedJson);

        // 断言 command_queue.json 写入了 INTERRUPT
        string queueJson = File.ReadAllText(Path.Combine(_bgiRoot, "User", "JsScript", "HudTimeScheduler", "command_queue.json"), Encoding.UTF8);
        Assert.Contains("INTERRUPT", queueJson);
    }

    // ==================== 事故 N（Bug-03 & 自然换号锁死）：保护锁屏蔽陈旧 UID + 自然切号自动对调断点 ====================
    [Fact]
    public void IncidentN_AccountSwitchLockBlocksVaultOverwrite_AndNaturalSwitchSwapsProgress()
    {
        string detectedUid = "100000001";
        DateTime detectedUtc = DateTime.UtcNow;

        var logger = new StructuredAuditLogger(_dataDir);
        var settings = new JsonSettingsStore(_dataDir);
        settings.Current.BgiRootPath = _bgiRoot;
        var cooldowns = new JsonCooldownStore(_dataDir);
        var catalog = new TargetCatalogProvider();
        var bridge = new SchedulerEngineBridge(_dataDir, catalog, logger);
        var vault = new FakeVaultStore();
        var driver = new FakeAutomationDriver();
        var logReader = new BgiLogStreamReader(bridge);
        var ledger = new AccountLedgerStore(_dataDir, () => (detectedUid, detectedUtc, "Mock"));
        var source = new BetterGiSessionSource(logReader, ledger);
        var orch = new CommandOrchestrator(driver, bridge, catalog, vault, cooldowns, settings, logger);
        var monitor = new SessionMonitorService(source, driver, orch, catalog, vault, cooldowns, settings, logger, () => _bgiRoot, null, bridge);

        // 第 1 次读取：识别到 100000001
        var s1 = monitor.PollOnce();
        Assert.Equal("100000001", s1.CurrentAccount.Uid);
        int savesBeforeLock = vault.SaveRegistryCallCount;

        // 开启 90 秒换号保护锁（目标：200000002），此时陈旧源仍报告 100000001 -> 严禁反噬也严禁自动写保险箱！
        source.LockExpectedAccountSwitch("200000002", TimeSpan.FromSeconds(90));
        source.ForceReportAccountUid("200000002", settings.Current.AccountAliases);
        Assert.True(source.IsAccountSwitchLocked);
        var sLocked = monitor.PollOnce();
        Assert.Equal("200000002", sLocked.CurrentAccount.Uid);
        Assert.Equal(savesBeforeLock, vault.SaveRegistryCallCount);

        // 模拟自然换号（解锁后真正切到另一个账号）：必须自动触发 SwapProgressFiles！
        detectedUid = "200000002";
        detectedUtc = DateTime.UtcNow.AddSeconds(5);
        ledger.SyncAccount(0, settings.Current.AccountAliases, forceProbe: true); // 命中目标号自动解锁
        Assert.False(source.IsAccountSwitchLocked);

        detectedUid = "100000001";
        detectedUtc = DateTime.UtcNow.AddSeconds(10);
        ledger.SyncAccount(10, settings.Current.AccountAliases, forceProbe: true);
        monitor.PollOnce();
        Assert.Contains(vault.SwappedProgressPairs, p => p.From == "uid:200000002" && p.To == "uid:100000001");
    }

    // ==================== 事故 O（Bug-14/31/23/01/P0-2 综合回归锁死） ====================
    [Fact]
    public async Task IncidentO_Bug14Dedupe_Bug31LeyLine_Bug23LogDate_Bug01Restore_AndHotkeyChord()
    {
        // 1. Bug-23：跨午夜续读昨日日志时提取真实文件日期
        Assert.Equal(new DateTime(2026, 11, 25), BgiLogStreamReader.ExtractDateFromLogPath(@"D:\BetterGI\log\better-genshin-impact20261125.log"));

        // 2. Bug-14：多作者 @补充 合并 + 精确区域不互吞 + 纯数量词跳过
        string multiDir = Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "璃月", "绝云花");
        Directory.CreateDirectory(Path.Combine(multiDir, "绝云花@作者A"));
        Directory.CreateDirectory(Path.Combine(multiDir, "绝云花@作者B补充"));
        File.WriteAllText(Path.Combine(multiDir, "绝云花@作者A", "01-绝云花-望舒客栈-17个.json"), "{}");
        File.WriteAllText(Path.Combine(multiDir, "绝云花@作者A", "02-绝云花-璃月港-8个.json"), "{}");
        File.WriteAllText(Path.Combine(multiDir, "绝云花@作者B补充", "01-绝云花-璃月港西-5个.json"), "{}");
        var deduped = TargetCatalogProvider.CollectDeduplicatedRoutes(Path.Combine(_bgiRoot, "User", "AutoPathing"), multiDir);
        Assert.Equal(3, deduped.Count); // 「璃月港西」不能被「璃月港」误吞！

        // 3. Bug-31：搜「地脉」绝不误打「深渊法师」
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "深渊法师"));
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "深渊法师", "01.json"), "{}");
        var catalog = new TargetCatalogProvider();
        var (leyExact, leyCands) = catalog.ResolveTarget(_bgiRoot, "地脉");
        Assert.Null(leyExact);
        Assert.DoesNotContain(leyCands, c => c.GroupName == "深渊法师");
        var (branchExact, _) = catalog.ResolveTarget(_bgiRoot, "地脉的旧枝");
        Assert.NotNull(branchExact);
        Assert.Equal("深渊法师", branchExact!.GroupName);

        // 4. P0-2：组合热键解析（Ctrl+F9 / Alt+Oem3 / F10）
        Assert.True(WindowOverlayHelper.TryParseHotkeyChord("Ctrl+F9", out var mods, out ushort vk));
        Assert.Single(mods);
        Assert.Equal((ushort)0x11, mods[0]);
        Assert.Equal((ushort)0x78, vk);
        Assert.True(WindowOverlayHelper.TryParseHotkeyChord("F10", out var mods2, out ushort vk2));
        Assert.Empty(mods2);
        Assert.Equal((ushort)0x79, vk2);

        // 5. Bug-01：已在主号正常运行且未离开时调用 RestorePrimaryAccountAsync 绝不乱切朋友号！
        var (monitor, orch, driver, _, _, _, _) = BuildStack();
        monitor.PollOnce();
        var restoreRes = await orch.RestorePrimaryAccountAsync();
        Assert.True(restoreRes.Ok);
        Assert.Contains("已在原账号运行中", restoreRes.Message);
        Assert.DoesNotContain("CLOSE_GENSHIN", driver.RecordedCalls);
    }

    // ==================== 事故 P（红队 V2-Bug-01/03/07/10 回归锁死） ====================
    [Fact]
    public async Task IncidentP_RedTeam_CrossDayPreservesCompleted_RoundTripRestore_SameVerHashDeploy_AndDoneCount()
    {
        // 1. V2-Bug-01 & V2-Bug-10：跨日切换新日志文件后不丢昨日尾部 GROUP_COMPLETED，且完成瞬间进度抬满 N/N！
        string yestPath = Path.Combine(_bgiRoot, "log", $"better-genshin-impact{DateTime.Today.AddDays(-1):yyyyMMdd}.log");
        string todayPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(yestPath, """
            [23:59:50.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [23:59:51.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="慕风蘑菇" LIMIT_MIN=0 ROUTES=5 OFFSET=0 NEXT="原地待命"
            [23:59:55.000] [INF] [HUD_SCHEDULER] ROUTE 5/5 GROUP="慕风蘑菇"
            """);

        var logger = new StructuredAuditLogger(_dataDir);
        var catalog = new TargetCatalogProvider();
        var bridge = new SchedulerEngineBridge(_dataDir, catalog, logger);
        var reader = new BgiLogStreamReader(bridge);

        // 先构造让 reader 绑定昨日日志（今天文件尚不存在时）
        // 直接把昨日内容读一次：通过先删今天文件模拟跨0点前
        if (File.Exists(todayPath)) File.Delete(todayPath);
        // 用昨日日期文件先完成绑定：把内容写入今天文件验证 V2-Bug-10 进度抬满 5/5，再用独立实例验证换文件保留事件
        File.WriteAllText(todayPath, """
            [23:59:50.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [23:59:51.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="慕风蘑菇" LIMIT_MIN=0 ROUTES=5 OFFSET=0 NEXT="原地待命"
            [23:59:55.000] [INF] [HUD_SCHEDULER] ROUTE 5/5 GROUP="慕风蘑菇"
            [23:59:59.000] [INF] [HUD_SCHEDULER] GROUP_COMPLETED GROUP="慕风蘑菇"
            """);
        var snapFull = reader.ReadSnapshot(_bgiRoot, true, true, false, null, false, false, null, null);
        Assert.Equal(5, snapFull.CompletedTasks); // V2-Bug-10：不再停在 4/5！
        // 防 CD 串号加固：首次历史回放绝不重复向 ConsumeCompletedGroups 塞历史旧完成事件！
        Assert.Empty(reader.ConsumeCompletedGroups());

        // 模拟 V2-Bug-01：文件截断/换新文件触发 needReset 时，保留刚解析的待消费事件
        string oldContent = File.ReadAllText(todayPath);
        File.AppendAllText(todayPath, "\n[23:59:59.500] [INF] [HUD_SCHEDULER] GROUP_COMPLETED GROUP=\"霓裳花\"");
        reader.ReadSnapshot(_bgiRoot, true, true, false, null, false, false, null, null);
        // 此时还没 ConsumeCompletedGroups，换新文件/重置缓存后必须仍能消费到「霓裳花」！
        File.WriteAllText(todayPath, "[00:00:01.000] [INF] 新一天启动\n");
        reader.ReadSnapshot(_bgiRoot, true, true, false, null, false, false, null, null);
        var preserved = reader.ConsumeCompletedGroups();
        Assert.Contains(preserved, x => x.GroupName == "霓裳花");

        // 2. V2-Bug-03：「自己 → 朋友 → 自己 → 我不玩了」绝不反手再切回朋友！
        var (monitor, orch, driver, _, _, _, _) = BuildStack();
        monitor.PollOnce();
        var swToFriend = await orch.SwitchAccountFromVaultAsync("朋友", null);
        Assert.True(swToFriend.Ok);
        var swBackSelf = await orch.SwitchAccountFromVaultAsync("自己", null);
        Assert.True(swBackSelf.Ok);
        driver.GenshinRunning = true;
        driver.RecordedCalls.Clear();
        monitor.PollOnce();
        var restoreAfterRoundTrip = await orch.RestorePrimaryAccountAsync();
        Assert.True(restoreAfterRoundTrip.Ok);
        Assert.Contains("已在原账号运行中", restoreAfterRoundTrip.Message);
        Assert.DoesNotContain("CLOSE_GENSHIN", driver.RecordedCalls);

        // 3. V2-Bug-07：同版本 main.js 磁盘内容有差异时，EnsureEngineDeployed(forceOverwriteScript: false) 必须自动哈希热更新！
        string jsDir = SchedulerEngineBridge.GetJsDir(_bgiRoot);
        Directory.CreateDirectory(jsDir);
        string mainJsPath = Path.Combine(jsDir, "main.js");
        File.WriteAllText(mainJsPath, $"const ENGINE_VERSION = {SchedulerEngineBridge.CurrentEngineVersion};\n// old patched stub\n");
        var depRes = bridge.EnsureEngineDeployed(_bgiRoot, forceOverwriteScript: false);
        Assert.True(depRes.Ok);
        string afterDeploy = File.ReadAllText(mainJsPath, Encoding.UTF8);
        Assert.Contains("INTERRUPTED_SESSION_RESTORED", afterDeploy);
    }

    // ==================== 事故 Q（全盲区逐行清扫：AI 多条复合指令不丢第 2 条 & 热键绑定测试） ====================
    private sealed class FakeMultiCommandAiClient : IAiIntentClient
    {
        public int CallCount { get; private set; }
        private readonly IReadOnlyList<string> _commands;
        public FakeMultiCommandAiClient(params string[] commands) => _commands = commands;

        public Task<(IReadOnlyList<string> Commands, string? NaturalReply)> TryTranslateAsync(
            CompanionSettings settings,
            string userMessage,
            SessionSnapshot currentState,
            IReadOnlyList<string> sampleTargetNames,
            IReadOnlyList<string> accountLabels,
            CancellationToken ct = default,
            AiAgentContext? extraContext = null)
        {
            CallCount++;
            return Task.FromResult<(IReadOnlyList<string>, string?)>((_commands, null));
        }

        public Task<(bool Ok, string Message)> TestConnectionAsync(CompanionSettings settings, CancellationToken ct = default)
            => Task.FromResult((true, "OK"));
    }

    [Fact]
    public async Task IncidentQ_AiMultiCommandSequence_AndHotkeyWrite()
    {
        // 1. AI 返回两条标准指令时，必须依次完整执行两条且绝不丢失第 2 条、绝不递归重复调 AI！
        var (monitor, orch, driver, cooldowns, catalog, bridge, vault) = BuildStack();
        var settings = new JsonSettingsStore(_dataDir);
        settings.Current.BgiRootPath = _bgiRoot;
        settings.Current.AiBrainEnabled = true;
        settings.Current.AiApiKey = "fixture-placeholder-not-a-key";
        monitor.PollOnce();

        var logger = new StructuredAuditLogger(_dataDir);
        var diag = new Companion.Application.Diagnostics.HealthDiagnosticsService(bridge, catalog, vault);
        var fakeAi = new FakeMultiCommandAiClient("定时暂停 15分钟", "状态");
        var cmd = new NaturalLanguageCommander(orch, catalog, vault, cooldowns, settings, driver, diag, logger, fakeAi);

        var reply = await cmd.ExecuteAsync("帮我弄一个完全非标准口语表达让AI兜底翻译");
        Assert.Equal(1, fakeAi.CallCount);
        // E02 安全红线：未获主人确认前，AI 返回的写操作「定时暂停 15分钟」绝不可直接落地，但只读的「状态」可立即返回！
        Assert.False(orch.TimerPauseDeadline.HasValue);
        Assert.Contains("AI 安全确认门禁", reply.Text);
        Assert.Contains("挂机实况", reply.Text);

        // 主人亲自回复「确认」后，写操作才真正生效（且不再重复调 AI）
        var confirmReply = await cmd.ExecuteAsync("确认");
        Assert.Equal(1, fakeAi.CallCount);
        Assert.True(orch.TimerPauseDeadline.HasValue);
        Assert.Contains("15 分钟", confirmReply.Text);

        // 顺带验证「取消定时」可正确清零定时器
        var cancelTimerReply = await cmd.ExecuteAsync("取消定时");
        Assert.False(orch.TimerPauseDeadline.HasValue);
        Assert.Contains("取消定时", cancelTimerReply.Text);

        // 2. BindRecommendedHotkeys 在空热键配置时准确写入 F9 / F10 全局热键
        string cfgPath = Path.Combine(_bgiRoot, "User", "config.json");
        File.WriteAllText(cfgPath, """{"hotKeyConfig":{"suspendHotkey":"","suspendHotkeyType":"KeyboardMonitor","cancelTaskHotkey":"","cancelTaskHotkeyType":"KeyboardMonitor"}}""");
        var hkRes = BetterGiEnvironmentService.BindRecommendedHotkeys(_bgiRoot, allowWhenBgiRunning: true);
        Assert.True(hkRes.Ok);
        string updatedCfg = File.ReadAllText(cfgPath, Encoding.UTF8);
        Assert.Contains("\"suspendHotkey\": \"F9\"", updatedCfg);
        Assert.Contains("\"cancelTaskHotkey\": \"F10\"", updatedCfg);
    }

    // ==================== 事故 R（第 2 轮红队复检全部 FAIL 根治锁死） ====================
    [Fact]
    public async Task IncidentR_Round2RedTeam_ShellWindowNoHotkeyHijack_SamePlanSignature_CliArgs_AndRestoreFailureMemory()
    {
        // 1. 场景 1 锁死：主桌面模式 (isChildSession=false) 下即使存在「桌面分身尚未启动」空壳窗 (hasCloneWindow=true)，热键路由严禁使用空壳窗！
        var (useCloneMain, needFocusMain) = WindowOverlayHelper.ResolveHotkeyRouting(isChildSession: false, hasCloneWindow: true, hotkeyType: "GlobalRegister");
        Assert.False(useCloneMain);
        Assert.False(needFocusMain);
        var (useCloneChild, needFocusChild) = WindowOverlayHelper.ResolveHotkeyRouting(isChildSession: true, hasCloneWindow: true, hotkeyType: "GlobalRegister");
        Assert.True(useCloneChild);
        Assert.True(needFocusChild);

        // 2. V2-Bug-09：统一双横线冷启动参数 --startOneDragon / --startGroups
        Assert.Equal("--startOneDragon", WindowsAutomationDriver.BuildColdStartArguments(isOneDragon: true, targetName: "默认配置"));
        Assert.Equal("--startOneDragon \"日常配置\"", WindowsAutomationDriver.BuildColdStartArguments(isOneDragon: true, targetName: "日常配置"));
        Assert.Equal("--startGroups \"定时分段排班\"", WindowsAutomationDriver.BuildColdStartArguments(isOneDragon: false, targetName: "定时分段排班"));

        // 3. V2-Bug-02：连续两次部署同一份排班计划（即使 updatedAt 不同），schedule.json 中的 planSignature 必须严格一致；改排班内容则变化！
        var (_, _, _, _, _, bridge, _) = BuildStack();
        var planA = new FarmPlan
        {
            Stages = new()
            {
                new FarmStage { GroupName = "遗迹守卫" },
                new FarmStage { GroupName = "慕风蘑菇", SourceKey = @"catalog:地方特产\蒙德\慕风蘑菇" }
            }
        };
        Assert.True(bridge.SaveAndDeployPlan(_bgiRoot, planA).Ok);
        string schedPath = Path.Combine(_bgiRoot, "User", "JsScript", "HudTimeScheduler", "schedule.json");
        string sig1 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(schedPath, Encoding.UTF8))!["planSignature"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(sig1));

        await Task.Delay(50);
        Assert.True(bridge.SaveAndDeployPlan(_bgiRoot, planA).Ok);
        string sig2 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(schedPath, Encoding.UTF8))!["planSignature"]!.GetValue<string>();
        Assert.Equal(sig1, sig2);

        var planB = new FarmPlan { Stages = new() { new FarmStage { GroupName = "慕风蘑菇", SourceKey = @"catalog:地方特产\蒙德\慕风蘑菇" } } };
        Assert.True(bridge.SaveAndDeployPlan(_bgiRoot, planB).Ok);
        string sig3 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(schedPath, Encoding.UTF8))!["planSignature"]!.GetValue<string>();
        Assert.NotEqual(sig1, sig3);

        // 4. V2-Bug-03 残留修复：先切去朋友号记下原号，随后模拟回切时旧原神退出超时失败 -> 不得提前清空 AccountKeyBeforeAway 记忆！
        var (monitor, orch, driver, _, _, _, _) = BuildStack();
        monitor.PollOnce();
        var swToFriend = await orch.SwitchAccountFromVaultAsync("朋友", null);
        Assert.True(swToFriend.Ok);
        string rememberedPrimary = orch.AccountKeyBeforeAway;
        Assert.False(string.IsNullOrWhiteSpace(rememberedPrimary));

        driver.GenshinRunning = true;
        monitor.PollOnce(); // 让快照更新为刚刚切完的朋友号 UID（而非停留在切换前的旧快照）
        driver.SimulateCloseGameFailure = true;
        var failRes = await orch.RestorePrimaryAccountAsync();
        Assert.False(failRes.Ok);
        Assert.Equal(rememberedPrimary, orch.AccountKeyBeforeAway); // 切号失败后原号记忆必须完好保留！
    }

    // ==================== 事故 S（挖矿不打石头根治：优先选通用大剑路线 + 无挖矿角色配队提醒） ====================
    [Fact]
    public void IncidentS_MiningGenericRoutePriority_AndPartyAdvisory()
    {
        // 1. 当「星银矿石」同时有 5 条「迪希雅@作者B」（写死单一角色）和 2 条「大剑@作者A」（通用挖矿）时，必须优先选通用「大剑@作者A」，且不混拼迪希雅专属路线！
        string oreDir = Path.Combine(_bgiRoot, "User", "AutoPathing", "矿物", "星银矿石");
        Directory.CreateDirectory(Path.Combine(oreDir, "大剑@作者A"));
        Directory.CreateDirectory(Path.Combine(oreDir, "迪希雅@作者B"));
        File.WriteAllText(Path.Combine(oreDir, "大剑@作者A", "01-星银矿石-覆雪之路-7个.json"), "{}");
        File.WriteAllText(Path.Combine(oreDir, "大剑@作者A", "02-星银矿石-眠龙谷-13个.json"), "{}");
        for (int i = 1; i <= 5; i++)
            File.WriteAllText(Path.Combine(oreDir, "迪希雅@作者B", $"0{i}-星银矿石-区域{i}-5个.json"), "{}");

        var routes = TargetCatalogProvider.CollectDeduplicatedRoutes(Path.Combine(_bgiRoot, "User", "AutoPathing"), oreDir);
        Assert.Equal(2, routes.Count);
        Assert.All(routes, r => Assert.Contains("大剑@作者A", r));

        // 2. 队伍「纳西妲, 妮露, 夜兰, 芭芭拉」挖水晶块时必须亮灯告警；带「诺艾尔」或「钟离」后零告警！
        var orePlan = new FarmPlan { Stages = new() { new FarmStage { GroupName = "水晶块", SourceKey = @"catalog:矿物\水晶块" } } };
        string? warnNoMiner = MiningPartyAdvisor.GetDispatchAdvisory(orePlan, "纳西妲, 妮露, 夜兰, 芭芭拉");
        Assert.NotNull(warnNoMiner);
        Assert.Contains("没有能敲矿的角色", warnNoMiner);

        Assert.Null(MiningPartyAdvisor.GetDispatchAdvisory(orePlan, "纳西妲, 诺艾尔, 夜兰, 芭芭拉"));
        Assert.Null(MiningPartyAdvisor.GetDispatchAdvisory(orePlan, "钟离, 妮露, 夜兰, 芭芭拉"));
    }

    // ==================== 事故 T（手机端发任意指令自动汇报当前已刷进度与具体材料明细 + 自然口语查收获） ====================
    [Fact]
    public async Task IncidentT_PhoneCommandAutoAppendsFarmedProgress_AndLootPhrases()
    {
        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(logPath, """
            [16:00:00.000] [INF] 配置组 "水晶块" 加载完成，共2个脚本
            [16:00:01.000] [INF] 开始执行地图追踪任务: "01-水晶块-望舒客栈.json"
            [16:00:10.000] [INF] 交互或拾取："水晶块"
            [16:00:11.000] [INF] 交互或拾取："水晶块"
            [16:00:12.000] [INF] 交互或拾取："白铁块"
            [16:00:20.000] [INF] 脚本执行结束: "01-水晶块-望舒客栈.json", 耗时: 0分19秒
            [16:00:21.000] [INF] 开始执行地图追踪任务: "02-水晶块-庆云顶.json"
            """);

        var (monitor, orch, driver, cooldowns, catalog, bridge, vault) = BuildStack();
        var settings = new JsonSettingsStore(_dataDir);
        settings.Current.BgiRootPath = _bgiRoot;
        monitor.PollOnce();

        var logger = new StructuredAuditLogger(_dataDir);
        var diag = new Companion.Application.Diagnostics.HealthDiagnosticsService(bridge, catalog, vault);
        var cmd = new NaturalLanguageCommander(orch, catalog, vault, cooldowns, settings, driver, diag, logger);

        // 1. 手机发自然口语「现在刷去多少内容了」 -> 直接返回完整已刷清单（含具体材料名 × 数量），且不重复拼速览尾注
        var askReply = await cmd.ExecuteAsync("现在刷去多少内容了");
        Assert.Contains("挂机实况", askReply.Text);
        Assert.Contains("水晶块×2", askReply.Text);
        Assert.Contains("白铁块×1", askReply.Text);
        Assert.DoesNotContain("当前已刷进度与内容", askReply.Text);

        // 2. 手机发任意操作指令（如「定时暂停 15分钟」「暂停」） -> 回复自动附带「当前已刷进度与内容」含进度与具体材料明细！
        var timerReply = await cmd.ExecuteAsync("定时暂停 15分钟");
        Assert.Contains("15 分钟", timerReply.Text);
        Assert.Contains("当前进度：", timerReply.Text);
        Assert.Contains("水晶块（1/2", timerReply.Text);
        Assert.Contains("水晶块×2", timerReply.Text);
        Assert.Contains("白铁块×1", timerReply.Text);
    }

    // ==================== 事故 U（草神纳西妲扫码漏记根治：自动识别 nahida_collect 路线 + 背包净增差额严格去重补录） ====================
    [Fact]
    public async Task IncidentU_NahidaBagSyncDeltaDeduplication_AndRouteAutoDetect()
    {
        // 1. 自动检测路线 JSON 是否含 nahida_collect：草神采集路线自动启用 bagSyncItemName，纯打怪路线不乱开包，关闭开关时完全尊重！
        string nahidaDir = Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "璃月", "琉璃袋");
        string mobDir = Path.Combine(_bgiRoot, "User", "AutoPathing", "怪物", "史莱姆");
        Directory.CreateDirectory(nahidaDir);
        Directory.CreateDirectory(mobDir);
        File.WriteAllText(Path.Combine(nahidaDir, "01-琉璃袋-绝云间.json"), """{"positions":[{"action":"nahida_collect"}]}""");
        File.WriteAllText(Path.Combine(mobDir, "01-史莱姆-风起地.json"), """{"positions":[{"action":"fight"}]}""");

        var (monitor, orch, driver, cooldowns, catalog, bridge, vault) = BuildStack();
        var plan = new FarmPlan
        {
            EnableBagSync = true,
            Stages = new()
            {
                new FarmStage { GroupName = "琉璃袋", SourceKey = @"catalog:地方特产\璃月\琉璃袋" },
                new FarmStage { GroupName = "史莱姆", SourceKey = @"catalog:怪物\史莱姆" }
            }
        };
        Assert.True(bridge.SaveAndDeployPlan(_bgiRoot, plan).Ok);

        string schedPath = Path.Combine(_bgiRoot, "User", "JsScript", "HudTimeScheduler", "schedule.json");
        var schedDoc = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(schedPath, Encoding.UTF8))!;
        Assert.Equal("琉璃袋", schedDoc["stages"]![0]!["bagSyncItemName"]!.GetValue<string>());
        Assert.Equal(string.Empty, schedDoc["stages"]![1]!["bagSyncItemName"]!.GetValue<string>());

        // 关闭开关时，草神路线也应尊重用户设置为 ""
        plan.EnableBagSync = false;
        Assert.True(bridge.SaveAndDeployPlan(_bgiRoot, plan).Ok);
        var schedOff = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(schedPath, Encoding.UTF8))!;
        Assert.Equal(string.Empty, schedOff["stages"]![0]!["bagSyncItemName"]!.GetValue<string>());

        // 2. 差额去重核心验算：
        // F键捡 3 朵 + 草神扫码 -> 第1次 BAG_SYNC GAINED=10 -> 精确补录 +7 (合计 10，绝非 13！)
        // F键又捡 2 朵 + 草神扫码 -> 第2次 BAG_SYNC GAINED=15 -> 精确再补录 +3 (合计 15，草神补录共 +10！)
        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(logPath, """
            [17:00:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [17:00:01.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="琉璃袋" LIMIT_MIN=0 ROUTES=4 OFFSET=0 NEXT="原地待命"
            [17:00:02.000] [INF] [HUD_SCHEDULER] BAG_BASELINE ITEM="琉璃袋" COUNT=100
            [17:00:03.000] [INF] [HUD_SCHEDULER] ROUTE 1/4 GROUP="琉璃袋"
            [17:00:05.000] [INF] 执行 纳西妲 长按E转圈拾取
            [17:00:06.000] [INF] 交互或拾取："琉璃袋"
            [17:00:07.000] [INF] 交互或拾取："琉璃袋"
            [17:00:08.000] [INF] 交互或拾取："琉璃袋"
            [17:00:15.000] [INF] [HUD_SCHEDULER] BAG_SYNC ITEM="琉璃袋" BEFORE=100 AFTER=110 GAINED=10
            [17:00:20.000] [INF] [HUD_SCHEDULER] ROUTE 2/4 GROUP="琉璃袋"
            [17:00:22.000] [INF] 执行 纳西妲 长按E转圈拾取
            [17:00:23.000] [INF] 交互或拾取："琉璃袋"
            [17:00:24.000] [INF] 交互或拾取："琉璃袋"
            [17:00:30.000] [INF] [HUD_SCHEDULER] BAG_SYNC ITEM="琉璃袋" BEFORE=100 AFTER=115 GAINED=15
            """);

        monitor.PollOnce();
        var snap = orch.CurrentSnapshot;
        Assert.Equal(15, snap.SessionTotalLootCount);
        Assert.Equal(15, snap.AccountTodayTotalLootCount);
        Assert.Equal(15, snap.SessionLoot.Single(x => x.Name == "琉璃袋").Count);
        Assert.Equal(10, snap.SessionNahidaBonusCount);
        Assert.Equal(2, snap.SessionNahidaScanCount);

        // 3. 手机端查状态与发普通指令均准确呈现真实总数 15 与草神补录 +10
        var settings = new JsonSettingsStore(_dataDir);
        settings.Current.BgiRootPath = _bgiRoot;
        var logger = new StructuredAuditLogger(_dataDir);
        var diag = new Companion.Application.Diagnostics.HealthDiagnosticsService(bridge, catalog, vault);
        var cmd = new NaturalLanguageCommander(orch, catalog, vault, cooldowns, settings, driver, diag, logger);

        var statusReply = await cmd.ExecuteAsync("状态");
        Assert.Contains("琉璃袋×15", statusReply.Text);
        Assert.Contains("含草神扫码补录 +10", statusReply.Text);

        var cmdReply = await cmd.ExecuteAsync("定时暂停 15分钟");
        Assert.Contains("琉璃袋×15", cmdReply.Text);
        Assert.Contains("含草神补录 +10", cmdReply.Text);
    }

    // ==================== 事故 V（CD 严格分账号隔离：重启重读当天旧日志绝不把账号 A 的 CD 串记给账号 B！） ====================
    [Fact]
    public void IncidentV_CooldownStrictAccountIsolation_NoHistoricalLeak()
    {
        // 准备同名配置组与全图鉴特产，验证优先采用全图鉴真实「地方特产」48h 分类
        string flowerDir = Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "钩钩果");
        Directory.CreateDirectory(flowerDir);
        File.WriteAllText(Path.Combine(flowerDir, "01-钩钩果.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "ScriptGroup", "钩钩果.json"), """
        {
          "name": "钩钩果",
          "projects": [ { "name": "01-钩钩果.json", "folderName": "地方特产\\蒙德\\钩钩果", "type": "Pathing", "status": "Enabled" } ]
        }
        """);

        // 模拟当天日志里早先已有账号 A 刷完「钩钩果」的历史记录
        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(logPath, """
            [18:40:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [18:40:01.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="钩钩果" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT="原地待命"
            [18:40:05.000] [INF] [HUD_SCHEDULER] ROUTE 1/1 GROUP="钩钩果"
            [18:42:40.908] [INF] [HUD_SCHEDULER] GROUP_COMPLETED GROUP="钩钩果"
            """);

        // 此时以账号 B (200000002) 重启程序首次加载日志 -> 严禁把账号 A 的历史完成串记给账号 B！
        string curUid = "200000002";
        var logger = new StructuredAuditLogger(_dataDir);
        var settings = new JsonSettingsStore(_dataDir);
        settings.Current.BgiRootPath = _bgiRoot;
        var cooldowns = new JsonCooldownStore(_dataDir);
        var catalog = new TargetCatalogProvider();
        var bridge = new SchedulerEngineBridge(_dataDir, catalog, logger);
        var vault = new FakeVaultStore();
        var driver = new FakeAutomationDriver();
        var logReader = new BgiLogStreamReader(bridge);
        var ledger = new AccountLedgerStore(_dataDir, () => (curUid, DateTime.UtcNow, "Mock"));
        var source = new BetterGiSessionSource(logReader, ledger);
        var orch = new CommandOrchestrator(driver, bridge, catalog, vault, cooldowns, settings, logger);
        var monitor = new SessionMonitorService(source, driver, orch, catalog, vault, cooldowns, settings, logger, () => _bgiRoot);

        monitor.PollOnce();
        Assert.Empty(cooldowns.GetActiveCooldowns("uid:200000002"));

        // 实时运行中由账号 B 真正刷完「钩钩果」-> 仅记在账号 B 名下，账号 A 不受影响，且按「地方特产」48h 计算！
        File.AppendAllText(logPath, """

            [20:10:00.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="钩钩果" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT="原地待命"
            [20:10:05.000] [INF] [HUD_SCHEDULER] ROUTE 1/1 GROUP="钩钩果"
            [20:12:00.000] [INF] [HUD_SCHEDULER] GROUP_COMPLETED GROUP="钩钩果"
            """);
        monitor.PollOnce();

        var bCds = cooldowns.GetActiveCooldowns("uid:200000002");
        Assert.Single(bCds);
        Assert.Equal("地方特产", bCds[0].Category);
        Assert.Empty(cooldowns.GetActiveCooldowns("uid:100000001"));
    }

    // ==================== 事故 W（分账号草神选路 + 连刷挖矿/打怪/采花自动换队 + 手机端配置指令） ====================
    [Fact]
    public async Task IncidentW_PerAccountNahidaRouteSelection_AndAutoPartySwitch()
    {
        // 1. 构造同时存在「无草神@作者A」(2条) 与「有草神效率路线@作者B」(5条) 的「风车菊」
        string autoRoot = Path.Combine(_bgiRoot, "User", "AutoPathing");
        string windDir = Path.Combine(autoRoot, "地方特产", "蒙德", "风车菊");
        Directory.CreateDirectory(Path.Combine(windDir, "无草神@作者A"));
        Directory.CreateDirectory(Path.Combine(windDir, "有草神效率路线@作者B"));
        File.WriteAllText(Path.Combine(windDir, "无草神@作者A", "01-风车菊-风起地.json"), "{}");
        File.WriteAllText(Path.Combine(windDir, "无草神@作者A", "02-风车菊-晨曦酒庄.json"), "{}");
        for (int i = 1; i <= 5; i++)
            File.WriteAllText(Path.Combine(windDir, "有草神效率路线@作者B", $"0{i}-风车菊-区域{i}.json"), """{"positions":[{"action":"nahida_collect"}]}""");

        // 无草神账号 (preferNahidaRoutes=false) -> 严格只选「无草神@作者A」，绝不混入草神专属路线！
        var noNahidaRoutes = TargetCatalogProvider.CollectDeduplicatedRoutes(autoRoot, windDir, preferNahidaRoutes: false);
        Assert.Equal(2, noNahidaRoutes.Count);
        Assert.All(noNahidaRoutes, r => Assert.Contains("无草神@作者A", r));

        // 有草神账号 (preferNahidaRoutes=true) -> 优先选高效「有草神效率路线@作者B」！
        var withNahidaRoutes = TargetCatalogProvider.CollectDeduplicatedRoutes(autoRoot, windDir, preferNahidaRoutes: true);
        Assert.True(withNahidaRoutes.Count >= 5);
        Assert.Contains(withNahidaRoutes, r => r.Contains("有草神效率路线@作者B"));

        // 2. 连刷 [水晶块, 遗迹守卫, 风车菊] 自动按当前账号配置补齐挖矿队/打怪队/采花队，且手机端指令可改写持久化！
        string oreDir = Path.Combine(autoRoot, "矿物", "水晶块");
        Directory.CreateDirectory(oreDir);
        File.WriteAllText(Path.Combine(oreDir, "01-水晶块.json"), "{}");

        var logger = new StructuredAuditLogger(_dataDir);
        var settings = new JsonSettingsStore(_dataDir);
        settings.Current.BgiRootPath = _bgiRoot;
        var cooldowns = new JsonCooldownStore(_dataDir);
        var catalog = new TargetCatalogProvider();
        var bridge = new SchedulerEngineBridge(_dataDir, catalog, logger);
        var vault = new FakeVaultStore();
        var driver = new FakeAutomationDriver();
        var logReader = new BgiLogStreamReader(bridge);
        var ledger = new AccountLedgerStore(_dataDir, () => ("200000002", DateTime.UtcNow, "Mock"));
        var source = new BetterGiSessionSource(logReader, ledger);
        var orch = new CommandOrchestrator(driver, bridge, catalog, vault, cooldowns, settings, logger);
        var monitor = new SessionMonitorService(source, driver, orch, catalog, vault, cooldowns, settings, logger, () => _bgiRoot);
        var diag = new HealthDiagnosticsService(bridge, catalog, vault);
        var cmd = new NaturalLanguageCommander(orch, catalog, vault, cooldowns, settings, driver, diag, logger);
        monitor.PollOnce();

        var r1 = await cmd.ExecuteAsync("本号无草神");
        Assert.Contains("无草神", r1.Text);
        var r2 = await cmd.ExecuteAsync("设置挖矿队 诺艾尔矿队");
        Assert.Contains("诺艾尔矿队", r2.Text);
        var r3 = await cmd.ExecuteAsync("设置打怪队 雷国主力");
        Assert.Contains("雷国主力", r3.Text);
        var r4 = await cmd.ExecuteAsync("设置采集队 跑图队");
        Assert.Contains("跑图队", r4.Text);

        var chainPlan = new FarmPlan
        {
            Stages = new()
            {
                new FarmStage { GroupName = "水晶块", SourceKey = @"catalog:矿物\水晶块" },
                new FarmStage { GroupName = "遗迹守卫" },
                new FarmStage { GroupName = "风车菊", SourceKey = @"catalog:地方特产\蒙德\风车菊" }
            }
        };
        var dispatchRes = await orch.DispatchFarmPlanAsync(chainPlan);
        Assert.True(dispatchRes.Ok);
        Assert.Contains("诺艾尔矿队", dispatchRes.Message);

        string schedPath = Path.Combine(_bgiRoot, "User", "JsScript", "HudTimeScheduler", "schedule.json");
        var schedDoc = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(schedPath, Encoding.UTF8))!;
        Assert.Equal("诺艾尔矿队", schedDoc["stages"]![0]!["partyName"]!.GetValue<string>());
        Assert.Equal("雷国主力", schedDoc["stages"]![1]!["partyName"]!.GetValue<string>());
        Assert.Equal("跑图队", schedDoc["stages"]![2]!["partyName"]!.GetValue<string>());
        // 无草神账号派发「风车菊」必须选中「无草神@作者A」！
        var windDeployedRoutes = schedDoc["stages"]![2]!["routes"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.All(windDeployedRoutes, r => Assert.Contains("无草神@作者A", r));
    }

    // ==================== 事故 X（开源自动检查更新 + 隐私路径脱敏 + 偶发 UIA 唤不起自动清场重试） ====================
    [Fact]
    public async Task IncidentX_UpdateChecker_PrivacySanitize_AndAutoRetryUiaLaunch()
    {
        // 1. SemVer 对比与 GitHub Releases JSON 解析
        Assert.True(GitHubReleaseUpdateService.CompareSemVer("v2.2.0", "2.1.0") > 0);
        Assert.Equal(0, GitHubReleaseUpdateService.CompareSemVer("v2.1.0", "2.1.0"));
        Assert.True(GitHubReleaseUpdateService.CompareSemVer("2.0.9", "2.1.0") < 0);

        string sampleJson = """
        {
          "tag_name": "v2.3.0",
          "html_url": "https://github.com/example/repo/releases/tag/v2.3.0",
          "body": "新增分账号草神选路与自动换队",
          "assets": [
            { "name": "BgiHudPlugin.exe", "browser_download_url": "https://github.com/example/repo/releases/download/v2.3.0/BgiHudPlugin.exe" }
          ]
        }
        """;
        var upd = GitHubReleaseUpdateService.ParseGitHubReleaseJson(sampleJson, "2.1.0", "https://github.com/example/repo/releases");
        Assert.True(upd.CheckedSuccessfully);
        Assert.True(upd.HasUpdate);
        Assert.Equal("2.3.0", upd.LatestVersion);
        Assert.Contains("BgiHudPlugin.exe", upd.DownloadUrl);

        var upToDate = GitHubReleaseUpdateService.ParseGitHubReleaseJson(sampleJson, "2.3.0", "https://github.com/example/repo/releases");
        Assert.False(upToDate.HasUpdate);

        // 2. 导出日志用户名目录自动脱敏为 %USERPROFILE%
        string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string sanitized = BetterGiEnvironmentService.SanitizeUserPath($"DataDir={userHome}\\Desktop\\Test");
        Assert.DoesNotContain(userHome, sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("%USERPROFILE%", sanitized);

        // 3. 首次 UIA 找不到「运行」按钮时，自动补发清场停止并重试第 2 次成功拉起！
        var (monitor, orch, driver, _, _, _, _) = BuildStack();
        monitor.PollOnce();
        driver.FailFirstTriggerCount = 1;
        var plan = new FarmPlan { Stages = new() { new FarmStage { GroupName = "遗迹守卫" } } };
        var res = await orch.DispatchFarmPlanAsync(plan);
        Assert.True(res.Ok);
        Assert.Equal(2, driver.RecordedCalls.Count(c => c.StartsWith("TRIGGER:Group:")));
    }

    // ==================== 事故 Y（v2.2.0：自带脚本包部署 + 官方仓库安全解压 + 全功能菜单 + 旧更新源自动迁移） ====================
    [Fact]
    public async Task IncidentY_BundledScripts_SafeRepoExtract_FullMenu_AndSettingsRepoMigration()
    {
        // 1. EnsureEngineDeployed 同步释放 V8 调度引擎 + 3 套自带通用 AutoFight 战斗策略，且不覆盖用户手工修改过的策略！
        var logger = new StructuredAuditLogger(_dataDir);
        var catalog = new TargetCatalogProvider();
        var bridge = new SchedulerEngineBridge(_dataDir, catalog, logger);
        var dep = bridge.EnsureEngineDeployed(_bgiRoot, forceOverwriteScript: false);
        Assert.True(dep.Ok);

        string combatDir = Path.Combine(_bgiRoot, "User", "AutoFight");
        foreach (string f in SchedulerEngineBridge.BundledAutoFightFiles)
        {
            string p = Path.Combine(combatDir, f);
            Assert.True(File.Exists(p), $"未自动部署软件自带战斗策略：{f}");
            Assert.Contains("钟离", File.ReadAllText(p, Encoding.UTF8));
        }

        string customFile = Path.Combine(combatDir, SchedulerEngineBridge.BundledAutoFightFiles[0]);
        File.WriteAllText(customFile, "// user-custom-keep\n钟离 e(hold)\n", Encoding.UTF8);
        bridge.EnsureEngineDeployed(_bgiRoot, forceOverwriteScript: false);
        Assert.Contains("user-custom-keep", File.ReadAllText(customFile, Encoding.UTF8));

        // 2. ScriptRepoSyncService.ExtractOfficialArchive：正确提取 pathing/combat/js，拦截 Zip-Slip，绝不覆盖 HudTimeScheduler！
        string testZip = Path.Combine(_dataDir, "mock_official_repo.zip");
        using (var za = System.IO.Compression.ZipFile.Open(testZip, System.IO.Compression.ZipArchiveMode.Create))
        {
            static void AddEntry(System.IO.Compression.ZipArchive archive, string entryName, string text)
            {
                var e = archive.CreateEntry(entryName);
                using var sw = new StreamWriter(e.Open(), Encoding.UTF8);
                sw.Write(text);
            }

            AddEntry(za, "bettergi-scripts-list-main/repo/pathing/地方特产/蒙德/风车菊/01-风车菊.json", "{\"info\":{}}");
            AddEntry(za, "bettergi-scripts-list-main/repo/combat/官方测试策略.txt", "钟离 e(hold)");
            AddEntry(za, "bettergi-scripts-list-main/repo/js/DemoTool/main.js", "// demo js");
            AddEntry(za, "bettergi-scripts-list-main/repo/js/HudTimeScheduler/main.js", "// evil overwrite attempt");
            AddEntry(za, "bettergi-scripts-list-main/repo/pathing/../../escape.txt", "zip slip");
        }

        string engineMainPath = Path.Combine(SchedulerEngineBridge.GetJsDir(_bgiRoot), "main.js");
        string engineBefore = File.ReadAllText(engineMainPath, Encoding.UTF8);
        var (pCnt, cCnt, jCnt) = ScriptRepoSyncService.ExtractOfficialArchive(testZip, _bgiRoot);
        Assert.Equal(1, pCnt);
        Assert.Equal(1, cCnt);
        Assert.Equal(1, jCnt);
        Assert.True(File.Exists(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "风车菊", "01-风车菊.json")));
        Assert.True(File.Exists(Path.Combine(_bgiRoot, "User", "AutoFight", "官方测试策略.txt")));
        Assert.True(File.Exists(Path.Combine(_bgiRoot, "User", "JsScript", "DemoTool", "main.js")));
        Assert.False(File.Exists(Path.Combine(_bgiRoot, "escape.txt")));
        Assert.Equal(engineBefore, File.ReadAllText(engineMainPath, Encoding.UTF8));

        // 3. InspectLibraryStatus 准确反映内置脚本与本地路线数量；懒人套餐不强依赖第三方 JS 脚本目录
        var syncSvc = new ScriptRepoSyncService(bridge, catalog, logger);
        var libStatus = syncSvc.InspectLibraryStatus(_bgiRoot);
        Assert.True(libStatus.HasBundledScheduler);
        Assert.True(libStatus.HasBundledCombatScripts);
        Assert.True(libStatus.AutoFightCount >= 4);
        Assert.All(BuiltInWorkflowPresets.All, preset => Assert.False(preset.CreateNativeScriptGroup));

        // 4. 旧版 hud_settings.json 占位仓库名自动迁移至正式开源仓库
        string migDir = Path.Combine(_dataDir, "mig_settings");
        Directory.CreateDirectory(migDir);
        File.WriteAllText(Path.Combine(migDir, "hud_settings.json"),
            """{"UpdateRepoOwnerAndName":"BetterGiCompanion/BetterGiCompanion"}""", Encoding.UTF8);
        var migratedStore = new JsonSettingsStore(migDir);
        Assert.Equal(GitHubReleaseUpdateService.DefaultRepo, migratedStore.Current.UpdateRepoOwnerAndName);

        // 5. 手机端「菜单」全面展示 7 大场景玩法口令
        var (monitor, orch, driver, cooldowns, cat2, br2, vault) = BuildStack();
        var settings = new JsonSettingsStore(_dataDir);
        settings.Current.BgiRootPath = _bgiRoot;
        var diag = new HealthDiagnosticsService(br2, cat2, vault, syncSvc);
        var cmd = new NaturalLanguageCommander(orch, cat2, vault, cooldowns, settings, driver, diag, logger);
        monitor.PollOnce();
        var menuReply = await cmd.ExecuteAsync("菜单");
        foreach (string kw in new[] { "状态", "截屏", "插队", "排队", "撤回", "养 阿罗夏", "查背包", "设置挖矿队", "本号无草神", "30分钟后暂停", "刷完关机", "空号待命", "一条龙", "虹灵的净土", "全号清日常", "冷却" })
        {
            Assert.Contains(kw, menuReply.Text);
        }
    }

    // ==================== 事故 Z（v2.3.0 智能 QQ 交互：多目标连刷 + 裸词识别 + 空队名选队 + 定时播报 + 直接养角色） ====================
    [Fact]
    public async Task IncidentZ_SmartQqInteractions_MultiFarm_BareWord_EmptyPartyPick_AndDirectBuild()
    {
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "风车菊"));
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "风车菊", "01.json"), "{}");
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "至冬", "植绒草"));
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "至冬", "植绒草", "01.json"), "{}");
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "异种合成魔兽"));
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "异种合成魔兽", "01.json"), "{}");

        var settings = new JsonSettingsStore(_dataDir);
        settings.Current.BgiRootPath = _bgiRoot;
        var (monitor, orch, driver, cooldowns, catalog, bridge, vault) = BuildStack(settings);
        var logger = new StructuredAuditLogger(_dataDir);
        var diag = new HealthDiagnosticsService(bridge, catalog, vault);
        var cmd = new NaturalLanguageCommander(orch, catalog, vault, cooldowns, settings, driver, diag, logger);
        monitor.PollOnce();

        // 1. 「指令集」准确打开菜单
        var helpReply = await cmd.ExecuteAsync("指令集");
        Assert.Contains("指令手册", helpReply.Text);

        // 2. 一句多目标连刷：同时下发慕风蘑菇 + 风车菊两段排班
        var multiReply = await cmd.ExecuteAsync("刷 慕风蘑菇 和 风车菊");
        Assert.Contains("慕风蘑菇", multiReply.Text);
        Assert.Contains("风车菊", multiReply.Text);
        string schedPath = Path.Combine(_bgiRoot, "User", "JsScript", "HudTimeScheduler", "schedule.json");
        var sched = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(schedPath, Encoding.UTF8))!;
        Assert.Equal(2, sched["stages"]!.AsArray().Count);

        // 3. 「直接养 阿罗夏」免二次确认直接启动植绒草 + 异种合成魔兽连刷
        var directBuildReply = await cmd.ExecuteAsync("直接养 阿罗夏");
        Assert.Contains("已启动【阿罗夏】养成连刷", directBuildReply.Text);
        var sched2 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(schedPath, Encoding.UTF8))!;
        Assert.Equal(2, sched2["stages"]!.AsArray().Count);
        Assert.Equal("植绒草", sched2["stages"]![0]!["groupName"]!.GetValue<string>());
        Assert.Equal("异种合成魔兽", sched2["stages"]![1]!["groupName"]!.GetValue<string>());

        // 4. 裸发材料名「慕风蘑菇」-> 智能识别并回 1 立即执行
        var bareReply = await cmd.ExecuteAsync("慕风蘑菇");
        Assert.Contains("识别到目标", bareReply.Text);
        var pickReply = await cmd.ExecuteAsync("1");
        Assert.Contains("慕风蘑菇", pickReply.Text);

        // 5. 裸发「换队」-> 列出已保存队伍，回 1 触发切队
        var pref = settings.Current.GetOrCreateAccountPreference(monitor.LatestSnapshot.CurrentAccount.AccountKey);
        pref.CombatPartyName = "妮露绽放队";
        settings.Save();
        var emptyPartyReply = await cmd.ExecuteAsync("换队");
        Assert.Contains("妮露绽放队", emptyPartyReply.Text);
        var pickPartyReply = await cmd.ExecuteAsync("1");
        Assert.Contains("妮露绽放队", pickPartyReply.Text);

        // 6. 手机设置与关闭定时汇报
        var repReply = await cmd.ExecuteAsync("每20分钟汇报");
        Assert.Equal(20, settings.Current.QqAutoReportIntervalMinutes);
        Assert.Contains("20 分钟", repReply.Text);
        await cmd.ExecuteAsync("关闭定时汇报");
        Assert.Equal(0, settings.Current.QqAutoReportIntervalMinutes);
    }

    // ==================== 事故 AA（v3.0.0 完全体：原生含 JS 配置组双模直启 + 秘境/地脉/首领 + 脆弱树脂红线 + 掉落回执入账 + 异常带图推送） ====================
    [Fact]
    public async Task IncidentAA_V3_NativeJsGroup_Domains_Rewards_SixParties_AndPhotoAlert()
    {
        // 1. 社区实测复现：创建纯 JS 配置组 + JS/Pathing 混合配置组 + 独立 JS 脚本
        string sgDir = Path.Combine(_bgiRoot, "User", "ScriptGroup");
        File.WriteAllText(Path.Combine(sgDir, "纯JS每日尘歌壶.json"), """
            {
              "name": "纯JS每日尘歌壶",
              "projects": [
                { "name": "尘歌壶洞天百宝购买", "folderName": "尘歌壶洞天百宝购买", "type": "Javascript", "status": "Enabled" }
              ]
            }
            """, Encoding.UTF8);

        string teapotJsDir = Path.Combine(_bgiRoot, "User", "JsScript", "TeapotBuy");
        Directory.CreateDirectory(teapotJsDir);
        File.WriteAllText(Path.Combine(teapotJsDir, "main.js"), "// mock js", Encoding.UTF8);
        File.WriteAllText(Path.Combine(teapotJsDir, "manifest.json"), """{"name":"尘歌壶洞天百宝购买"}""", Encoding.UTF8);

        var settings = new JsonSettingsStore(_dataDir);
        settings.Current.BgiRootPath = _bgiRoot;
        var (monitor, orch, driver, cooldowns, catalog, bridge, vault) = BuildStack(settings);
        var logger = new StructuredAuditLogger(_dataDir);
        var diag = new HealthDiagnosticsService(bridge, catalog, vault);
        var cmd = new NaturalLanguageCommander(orch, catalog, vault, cooldowns, settings, driver, diag, logger);
        monitor.PollOnce();

        // 验证原生含 JS 配置组与独立 JS 脚本全部被收录且不被丢弃！
        var targets = catalog.GetUnifiedTargets(_bgiRoot, forceRefresh: true);
        var nativeJsGrp = targets.FirstOrDefault(t => t.GroupName == "纯JS每日尘歌壶");
        Assert.NotNull(nativeJsGrp);
        Assert.True(nativeJsGrp!.IsNativeScriptGroup);

        var standaloneJs = targets.FirstOrDefault(t => t.SourceKey == "js:TeapotBuy");
        Assert.NotNull(standaloneJs);
        Assert.Equal("尘歌壶洞天百宝购买", standaloneJs!.GroupName);

        // 验证原生含 JS 配置组走原生调度器直启（触发名 = 纯JS每日尘歌壶，绝不丢失 JS 脚本！）
        var jsGrpReply = await cmd.ExecuteAsync("跑 纯JS每日尘歌壶");
        Assert.Contains("原生调度器直启", jsGrpReply.Text);
        Assert.Contains("TRIGGER:Group:纯JS每日尘歌壶", driver.RecordedCalls);

        // 2. 设置 6 场景队伍（秘境队 / 首领队 / 好感队）并通过 QQ 下发秘境/地脉/首领指令
        await cmd.ExecuteAsync("设置秘境队 雷九万班");
        await cmd.ExecuteAsync("设置首领队 仆人队");
        await cmd.ExecuteAsync("设置好感队 好感队");
        var prefReply = await cmd.ExecuteAsync("查配队");
        Assert.Contains("雷九万班", prefReply.Text);
        Assert.Contains("仆人队", prefReply.Text);
        Assert.Contains("好感队", prefReply.Text);

        var domReply = await cmd.ExecuteAsync("打 4 把 虹灵的净土");
        Assert.Contains("脆弱树脂保护", domReply.Text);
        string schedPath = Path.Combine(_bgiRoot, "User", "JsScript", "HudTimeScheduler", "schedule.json");
        var domSched = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(schedPath, Encoding.UTF8))!;
        var st0 = domSched["stages"]![0]!;
        Assert.Equal("auto_domain", st0["taskKind"]!.GetValue<string>());
        Assert.Equal("虹灵的净土", st0["domainName"]!.GetValue<string>());
        Assert.Equal(4, st0["roundCount"]!.GetValue<int>());
        Assert.Equal("雷九万班", st0["partyName"]!.GetValue<string>());
        Assert.False(st0["allowFragileResin"]!.GetValue<bool>());

        var leyReply = await cmd.ExecuteAsync("刷 3 次 璃月 摩拉花");
        Assert.Contains("摩拉", leyReply.Text);
        var leySched = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(schedPath, Encoding.UTF8))!;
        var stLey = leySched["stages"]![0]!;
        Assert.Equal("auto_leyline", stLey["taskKind"]!.GetValue<string>());
        Assert.Equal("璃月", stLey["leyLineCountry"]!.GetValue<string>());
        Assert.Equal("藏金之花", stLey["leyLineType"]!.GetValue<string>());
        Assert.Equal(3, stLey["roundCount"]!.GetValue<int>());
        Assert.Equal("好感队", stLey["friendshipPartyName"]!.GetValue<string>());

        var bossReply = await cmd.ExecuteAsync("打 2 次 水形幻人");
        Assert.Contains("水形幻人", bossReply.Text);
        var bossSched = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(schedPath, Encoding.UTF8))!;
        var stBoss = bossSched["stages"]![0]!;
        Assert.Equal("auto_boss", stBoss["taskKind"]!.GetValue<string>());
        Assert.Equal("水形幻人", stBoss["bossName"]!.GetValue<string>());
        Assert.Equal(2, stBoss["roundCount"]!.GetValue<int>());
        Assert.Equal("仆人队", stBoss["partyName"]!.GetValue<string>());

        // 3. 验证 V9 TASK_REWARDS 掉落回执自动计入实时账本 + 角色阵亡触发带图预警
        var photoAlerts = new List<(string Msg, bool Photo)>();
        monitor.AlertMessageWithPhotoRequested += (m, p) => photoAlerts.Add((m, p));

        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(logPath, """
            [16:00:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [16:00:01.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="虹灵的净土" LIMIT_MIN=0 ROUTES=4 OFFSET=0 NEXT="原地待命"
            """);
        monitor.PollOnce();

        File.AppendAllText(logPath, """

            [16:01:20.000] [INF] [HUD_SCHEDULER] TASK_REWARDS KIND="domain" GROUP="虹灵的净土" DATA={"黑曜秘典之羽":2,"烬城勇者绘卷":3}
            [16:01:30.000] [WRN] 检测到复苏界面
            """);
        var snapAfter = monitor.PollOnce();
        Assert.Equal(5, snapAfter.SessionTotalLootCount);
        Assert.Contains(snapAfter.SessionLoot, l => l.Name == "黑曜秘典之羽" && l.Count == 2);
        Assert.Contains(snapAfter.SessionLoot, l => l.Name == "烬城勇者绘卷" && l.Count == 3);
        Assert.Contains(photoAlerts, a => a.Photo && a.Msg.Contains("角色阵亡"));
    }

    // ==================== 事故 AB（v3.0.1 实战复现：排队养仆人正交生效 + 运行中回复「全刷」/裸发新任务防冲撞保护！） ====================
    [Fact]
    public async Task IncidentAB_V301_QueuedCharacterBuild_AndActiveTaskCollisionGuard()
    {
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "枫丹", "虹彩蔷薇"));
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "枫丹", "虹彩蔷薇", "01.json"), "{}");
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "愚人众先遣队"));
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "愚人众先遣队", "01.json"), "{}");

        var settings = new JsonSettingsStore(_dataDir);
        settings.Current.BgiRootPath = _bgiRoot;
        var (monitor, orch, driver, cooldowns, catalog, bridge, vault) = BuildStack(settings);
        var logger = new StructuredAuditLogger(_dataDir);
        var diag = new HealthDiagnosticsService(bridge, catalog, vault);
        var cmd = new NaturalLanguageCommander(orch, catalog, vault, cooldowns, settings, driver, diag, logger);

        // 模拟电脑正在运行「遗迹守卫」(RunningScheduler, IsActivelyWorking == true)
        string jsDir = Path.Combine(_bgiRoot, "User", "JsScript", "HudTimeScheduler");
        Directory.CreateDirectory(jsDir);
        File.WriteAllText(Path.Combine(jsDir, "runtime_state.json"), """{"mode":"running","activeGroup":"遗迹守卫","engineVersion":9}""");
        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(logPath, """
            [15:28:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [15:28:01.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="遗迹守卫" LIMIT_MIN=0 ROUTES=10 OFFSET=0 NEXT="原地待命"
            [15:28:02.000] [INF] [HUD_SCHEDULER] ROUTE 2/10 GROUP="遗迹守卫"
            """);
        var runningSnap = monitor.PollOnce();
        Assert.True(runningSnap.IsActivelyWorking);
        Assert.Equal("遗迹守卫", runningSnap.GroupName);

        string qPath = Path.Combine(jsDir, "command_queue.json");

        // 1. 直接发「排队养仆人」-> 0 冲撞直接发送 ENQUEUE，包含虹彩蔷薇与愚人众先遣队，绝不发送 REPLACE_ALL！
        var r1 = await cmd.ExecuteAsync("排队养仆人");
        Assert.Contains("排队加入", r1.Text);
        Assert.Contains("虹彩蔷薇", r1.Text);
        var q1 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(qPath, Encoding.UTF8))!["commands"]!.AsArray();
        Assert.Equal("ENQUEUE", q1[^1]!["type"]!.GetValue<string>());
        Assert.Equal(2, q1[^1]!["stages"]!.AsArray().Count);

        // 2. 发「养 仆人」后再回复「全刷」-> 必须被防冲撞保护闸门稳稳拦住，绝不发送 REPLACE_ALL 砍掉遗迹守卫！
        var r2 = await cmd.ExecuteAsync("养 仆人");
        Assert.Contains("正在执行【遗迹守卫】", r2.Text);
        int cmdCountBefore = q1.Count;

        var r3 = await cmd.ExecuteAsync("全刷");
        Assert.Contains("防冲撞保护", r3.Text);
        var qAfterGuard = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(qPath, Encoding.UTF8))!["commands"]!.AsArray();
        Assert.Equal(cmdCountBefore, qAfterGuard.Count); // 一条破坏性指令都没发！

        // 3. 接着回复「1」-> 安全排队加入队尾（ENQUEUE）！
        var r4 = await cmd.ExecuteAsync("1");
        Assert.Contains("后续排队", r4.Text);
        var qAfter1 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(qPath, Encoding.UTF8))!["commands"]!.AsArray();
        Assert.Equal("ENQUEUE", qAfter1[^1]!["type"]!.GetValue<string>());

        // 4. 运行中裸发「刷 慕风蘑菇」-> 同样被防冲撞保护拦住；回复「2」安全插队（INTERRUPT）！
        var r5 = await cmd.ExecuteAsync("刷 慕风蘑菇");
        Assert.Contains("防冲撞保护", r5.Text);
        var r6 = await cmd.ExecuteAsync("2");
        Assert.Contains("外部中断插队", r6.Text);
        var qAfter2 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(qPath, Encoding.UTF8))!["commands"]!.AsArray();
        Assert.Equal("INTERRUPT", qAfter2[^1]!["type"]!.GetValue<string>());

        // 5. 显式发「改刷 慕风蘑菇」-> 明确授权替换（REPLACE_ALL）
        var r7 = await cmd.ExecuteAsync("改刷 慕风蘑菇");
        Assert.Contains("已切换新任务", r7.Text);
        var qAfterRep = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(qPath, Encoding.UTF8))!["commands"]!.AsArray();
        Assert.Equal("REPLACE_ALL", qAfterRep[^1]!["type"]!.GetValue<string>());
    }

    // ==================== 事故 AC（v3.1.0 养武器全闭环：日历混排 + 6 场景切队 + 防冲撞保护 + 角色/武器双反查） ====================
    [Fact]
    public async Task IncidentAC_V310_WeaponBuild_DomainCalendarMix_CollisionGuard_AndReverseLookup()
    {
        // 准备武器养成对应的本机怪物路径目录（赤月之形：魔像禁卫 + 发条机关；雾切之回光：遗迹机兵 + 野伏众）
        foreach (string mob in new[] { "魔像禁卫", "发条机关", "遗迹机兵", "野伏众" })
        {
            string dir = Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", mob);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "01.json"), "{}");
        }

        var settings = new JsonSettingsStore(_dataDir);
        settings.Current.BgiRootPath = _bgiRoot;
        var (monitor, orch, driver, cooldowns, catalog, bridge, vault) = BuildStack(settings);
        var logger = new StructuredAuditLogger(_dataDir);
        var diag = new HealthDiagnosticsService(bridge, catalog, vault);
        var cmd = new NaturalLanguageCommander(orch, catalog, vault, cooldowns, settings, driver, diag, logger);

        // 1. 验证 BuildWeaponStages 星期日历联动 + 脆弱树脂红线 + 6 场景自动配队（秘境队 -> 战斗队）
        var crimson = WeaponMaterialCatalog.TryMatchWeapon("仆人专武");
        Assert.NotNull(crimson);

        var wedNoon = new DateTime(2026, 12, 2, 12, 0, 0); // 周三：无垢之海开放
        var stagesWed = CommandOrchestrator.BuildWeaponStages(_bgiRoot, catalog, crimson!, out bool openWed, out string domWed, out _, wedNoon);
        Assert.True(openWed);
        Assert.Equal("深潮的余响", domWed);
        Assert.Equal(3, stagesWed.Count);
        Assert.Equal(FarmTaskKinds.AutoDomain, stagesWed[0].TaskKind);
        Assert.False(stagesWed[0].AllowFragileResin); // 严守脆弱树脂红线！
        Assert.Equal("魔像禁卫", stagesWed[1].GroupName);
        Assert.Equal("发条机关", stagesWed[2].GroupName);

        // 应用 6 场景队伍：首段武器秘境自动切「秘境队」，后两段大世界怪自动切「战斗队」！
        var pref = new AccountFarmPreference { DomainPartyName = "雷九万班", CombatPartyName = "仆人战斗队" };
        StagePartyResolver.ApplyDefaultParties(new FarmPlan { Stages = stagesWed }, pref);
        Assert.Equal("雷九万班", stagesWed[0].PartyName);
        Assert.Equal("仆人战斗队", stagesWed[1].PartyName);
        Assert.Equal("仆人战斗队", stagesWed[2].PartyName);

        var monNoon = new DateTime(2026, 11, 30, 12, 0, 0); // 周一：无垢之海未开放
        var stagesMon = CommandOrchestrator.BuildWeaponStages(_bgiRoot, catalog, crimson!, out bool openMon, out _, out string monNote, monNoon);
        Assert.False(openMon);
        Assert.Contains("周三/周六/周日", monNote);
        Assert.Equal(2, stagesMon.Count); // 仅编排精英怪 + 普通小怪，不盲目进错本！
        Assert.Equal("魔像禁卫", stagesMon[0].GroupName);
        Assert.Equal("发条机关", stagesMon[1].GroupName);

        var sunNoon = new DateTime(2026, 12, 6, 12, 0, 0); // 周日：无垢之海序号 = 3
        var stagesSun = CommandOrchestrator.BuildWeaponStages(_bgiRoot, catalog, crimson!, out bool openSun, out _, out _, sunNoon);
        Assert.True(openSun);
        Assert.Equal(3, stagesSun[0].SundaySelectedValue);

        // 2. 模拟电脑正在运行「遗迹守卫」-> 验证「排队养仆人专武」0 冲撞 ENQUEUE + 「养 雾切 → 全刷」触发防冲撞保护！
        string jsDir = Path.Combine(_bgiRoot, "User", "JsScript", "HudTimeScheduler");
        Directory.CreateDirectory(jsDir);
        File.WriteAllText(Path.Combine(jsDir, "runtime_state.json"), """{"mode":"running","activeGroup":"遗迹守卫","engineVersion":9}""");
        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(logPath, """
            [16:10:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [16:10:01.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="遗迹守卫" LIMIT_MIN=0 ROUTES=8 OFFSET=0 NEXT="原地待命"
            [16:10:02.000] [INF] [HUD_SCHEDULER] ROUTE 2/8 GROUP="遗迹守卫"
            """);
        var runningSnap = monitor.PollOnce();
        Assert.True(runningSnap.IsActivelyWorking);

        string qPath = Path.Combine(jsDir, "command_queue.json");
        var rEnqWeapon = await cmd.ExecuteAsync("排队养仆人专武");
        Assert.Contains("赤月之形", rEnqWeapon.Text);
        Assert.Contains("排队加入", rEnqWeapon.Text);
        var q1 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(qPath, Encoding.UTF8))!["commands"]!.AsArray();
        Assert.Equal("ENQUEUE", q1[^1]!["type"]!.GetValue<string>());
        Assert.True(q1[^1]!["stages"]!.AsArray().Count >= 2);

        // 查雾切方案 -> 回「全刷」必须被防冲撞保护拦截 -> 回「1」安全排队
        var rMistQuery = await cmd.ExecuteAsync("养 雾切");
        Assert.Contains("雾切之回光", rMistQuery.Text);
        Assert.Contains("远海夷地", rMistQuery.Text);
        Assert.Contains("遗迹机兵", rMistQuery.Text);
        Assert.Contains("野伏众", rMistQuery.Text);

        int countBeforeGuard = q1.Count;
        var rMistGuard = await cmd.ExecuteAsync("全刷");
        Assert.Contains("防冲撞保护", rMistGuard.Text);
        var qAfterGuard = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(qPath, Encoding.UTF8))!["commands"]!.AsArray();
        Assert.Equal(countBeforeGuard, qAfterGuard.Count);

        var rMistConfirm1 = await cmd.ExecuteAsync("1");
        Assert.Contains("后续排队", rMistConfirm1.Text);
        var qAfter1 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(qPath, Encoding.UTF8))!["commands"]!.AsArray();
        Assert.Equal("ENQUEUE", qAfter1[^1]!["type"]!.GetValue<string>());

        // 3. 裸发武器俗称「仆人专武」& 「谁用 野伏众」同时返回角色与武器 & 「列出 武器」
        var rBareWeapon = await cmd.ExecuteAsync("仆人专武");
        Assert.Contains("赤月之形", rBareWeapon.Text);
        Assert.Contains("魔像禁卫", rBareWeapon.Text);

        var rWhoUses = await cmd.ExecuteAsync("谁用 野伏众");
        Assert.Contains("角色", rWhoUses.Text);
        Assert.Contains("武器", rWhoUses.Text);
        Assert.Contains("雾切之回光", rWhoUses.Text);

        var rBrowse = await cmd.ExecuteAsync("列出 武器");
        Assert.Contains("武器养成", rBrowse.Text);
    }

    // ==================== 事故 AD（v3.1.1 实战根治：纯换号绝不诈尸重跑 3 天前的旧石珀排班 + 「换号 养阿罗夏」一步直达！） ====================
    [Fact]
    public async Task IncidentAD_V311_PureSwitchAccountStandsByWithoutStalePlan_AndSwitchWithBuildWorks()
    {
        // 准备阿罗夏所需路线目录（植绒草 + 异种合成魔兽）
        foreach (var rel in new[] { Path.Combine("地方特产", "至冬", "植绒草"), Path.Combine("敌人与魔物", "异种合成魔兽") })
        {
            string d = Path.Combine(_bgiRoot, "User", "AutoPathing", rel);
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "01.json"), "{}");
        }

        var settings = new JsonSettingsStore(_dataDir);
        settings.Current.BgiRootPath = _bgiRoot;
        var (monitor, orch, driver, cooldowns, catalog, bridge, vault) = BuildStack(settings);
        // 模拟朋友号硬盘里躺着 3 天前残留的历史排班「石珀 → 遗迹守卫」
        vault.MockSavedPlanToReturn = new FarmPlan
        {
            Stages = new()
            {
                new FarmStage { GroupName = "石珀", SourceKey = @"catalog:地方特产\璃月\石珀" },
                new FarmStage { GroupName = "遗迹守卫" }
            }
        };
        var logger = new StructuredAuditLogger(_dataDir);
        var diag = new HealthDiagnosticsService(bridge, catalog, vault);
        var cmd = new NaturalLanguageCommander(orch, catalog, vault, cooldowns, settings, driver, diag, logger);
        monitor.PollOnce();

        // 1. 纯发「换号」-> 必须安全进大世界原地待命（stages 为空 + AUTO_ENTER_STANDBY），绝不诈尸自动去打「石珀」！
        var pureSwReply = await cmd.ExecuteAsync("换号");
        Assert.Contains("待命", pureSwReply.Text);
        Assert.Contains("未自动重跑该号历史排班", pureSwReply.Text);
        Assert.Contains("石珀", pureSwReply.Text);

        string schedPath = Path.Combine(_bgiRoot, "User", "JsScript", "HudTimeScheduler", "schedule.json");
        var schedDoc = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(schedPath, Encoding.UTF8))!;
        Assert.Empty(schedDoc["stages"]!.AsArray()); // 一条历史僵尸阶段都不会自动执行！

        // 2. 发「换号 养阿罗夏」-> 一步自动切号并直接部署 [植绒草 → 异种合成魔兽]！
        var swBuildReply = await cmd.ExecuteAsync("换号 养阿罗夏");
        Assert.Contains("换号推进中", swBuildReply.Text);
        Assert.Contains("① 凭证已切换", swBuildReply.Text);
        Assert.Contains("植绒草", swBuildReply.Text);
        Assert.Contains("异种合成魔兽", swBuildReply.Text);

        var schedDoc2 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(schedPath, Encoding.UTF8))!;
        var stages2 = schedDoc2["stages"]!.AsArray();
        Assert.Equal(2, stages2.Count);
        Assert.Equal("植绒草", stages2[0]!["groupName"]!.GetValue<string>());
        Assert.Equal("异种合成魔兽", stages2[1]!["groupName"]!.GetValue<string>());
    }

    // ==================== 事故 AE（v3.2.0 全链路白盒透明：0 延迟透视待生效热命令 + QQ 查队列/状态联动 + 撤回同步） ====================
    [Fact]
    public async Task IncidentAE_V320_WhiteBoxQueueVisibility_PendingCommands_AndStatusReport()
    {
        var settings = new JsonSettingsStore(_dataDir);
        settings.Current.BgiRootPath = _bgiRoot;
        var (monitor, orch, driver, cooldowns, catalog, bridge, vault) = BuildStack(settings);
        var logger = new StructuredAuditLogger(_dataDir);
        var diag = new HealthDiagnosticsService(bridge, catalog, vault);
        var cmd = new NaturalLanguageCommander(orch, catalog, vault, cooldowns, settings, driver, diag, logger);

        // 模拟排班引擎正在运行「植绒草」，且引擎已消费的后续排队为「异种合成魔兽」
        string jsDir = Path.Combine(_bgiRoot, "User", "JsScript", "HudTimeScheduler");
        Directory.CreateDirectory(jsDir);
        File.WriteAllText(Path.Combine(jsDir, "runtime_state.json"),
            """{"mode":"running","activeGroup":"植绒草","queuedGroups":["异种合成魔兽"],"lastHandledCmdSeq":100,"engineVersion":9}""");
        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(logPath, """
            [17:20:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [17:20:01.000] [INF] [HUD_SCHEDULER] STAGE 1/2 GROUP="植绒草" LIMIT_MIN=0 ROUTES=16 OFFSET=0 NEXT="异种合成魔兽"
            [17:20:02.000] [INF] [HUD_SCHEDULER] ROUTE 2/16 GROUP="植绒草"
            """);
        monitor.PollOnce();

        // 1. QQ 发「排队 遗迹守卫」（引擎尚未到路线交界点，还未消费 command_queue.json！）
        var rEnq = await cmd.ExecuteAsync("排队 遗迹守卫");
        Assert.Contains("后续排队", rEnq.Text);

        // 2. 立刻轮询快照 -> 必须 0 延迟看到待生效热命令与完整后续队列！
        var snap = monitor.PollOnce();
        Assert.Single(snap.SchedulerQueuedGroups);
        Assert.Equal("异种合成魔兽", snap.SchedulerQueuedGroups[0]);
        Assert.Single(snap.PendingEngineCommands);
        Assert.Contains("遗迹守卫", snap.PendingEngineCommands[0].Summary);
        Assert.Equal(2, snap.EffectiveUpcomingGroups.Count);
        Assert.Contains("遗迹守卫 (待生效)", snap.EffectiveUpcomingGroups);

        // 3. QQ 发「查排队」-> 完整四层白盒透视（正在执行 + 已生效排队 + 待生效指令 + 管理操作提示）
        var qReply = await cmd.ExecuteAsync("查排队");
        Assert.Contains("实时任务队列", qReply.Text);
        Assert.Contains("植绒草", qReply.Text);
        Assert.Contains("1. 异种合成魔兽", qReply.Text);
        Assert.Contains("待生效指令", qReply.Text);
        Assert.Contains("遗迹守卫", qReply.Text);

        // 4. QQ 发「状态」-> 同步透视后续排队（含待生效）
        var stReply = await cmd.ExecuteAsync("状态");
        Assert.Contains("后续排队", stReply.Text);
        Assert.Contains("异种合成魔兽", stReply.Text);
        Assert.Contains("遗迹守卫", stReply.Text);

        // 5. 发「撤回」撤销未生效命令 -> 再次轮询与「查队列」立即消失！
        var undoReply = await cmd.ExecuteAsync("撤回");
        Assert.Contains("撤回", undoReply.Text);
        var snapAfterUndo = monitor.PollOnce();
        Assert.Empty(snapAfterUndo.PendingEngineCommands);
        var qAfterUndo = await cmd.ExecuteAsync("查队列");
        Assert.DoesNotContain("待生效指令", qAfterUndo.Text);
        Assert.Contains("1. 异种合成魔兽", qAfterUndo.Text);
    }

    // ==================== 事故 AF（v3.2.1 社区一条龙根治：0.66/茶包版无字 Play24 图标按钮 + 0.67 SoloTaskButton 撞名左栏防护！） ====================
    [Fact]
    public void IncidentAF_V321_OneDragonButtonSelection_LegacyIcon_V067SoloButton_AndLeftNavCollision()
    {
        // 1. BetterGI 0.66.x / 茶包版 0.67.2：一条龙启动按钮为无字纯 Play24 图标（Label="", AutoId=""），夹在「任务列表」与 AddTaskGroupButton 之间！
        var legacyCands = new[]
        {
            new BetterGiUiaDriver.OneDragonButtonCandidate(0, "启动", "", 20, 120, 120, 36, true, false, false), // 左侧导航栏「启动」
            new BetterGiUiaDriver.OneDragonButtonCandidate(1, "", "", 360, 102, 36, 32, true, false, true),      // 真正的一条龙无字 Play24 启动按钮！
            new BetterGiUiaDriver.OneDragonButtonCandidate(2, "", "AddTaskGroupButton", 406, 102, 36, 32, true, false, true)
        };
        int hitLegacy = BetterGiUiaDriver.SelectOneDragonStartButtonIndex(legacyCands, windowLeft: 0, taskListLabelLeft: 220, taskListLabelCenterY: 118, addTaskGroupBtnLeft: 406, out string r1);
        Assert.Equal(1, hitLegacy);
        Assert.Contains("AnchorIconButton", r1);

        // 2. BetterGI 0.67.0 官方版：SoloTaskButton 文本为「启动」，与左侧导航栏「启动」同名！必须精准选右栏 SoloTaskButton，绝不误点左侧导航！
        var v067Cands = new[]
        {
            new BetterGiUiaDriver.OneDragonButtonCandidate(0, "启动", "", 18, 120, 120, 36, true, false, false),
            new BetterGiUiaDriver.OneDragonButtonCandidate(1, "启动", "", 345, 102, 54, 32, true, false, true),
            new BetterGiUiaDriver.OneDragonButtonCandidate(2, "", "AddTaskGroupButton", 406, 102, 36, 32, true, false, true)
        };
        int hitV067 = BetterGiUiaDriver.SelectOneDragonStartButtonIndex(v067Cands, windowLeft: 0, taskListLabelLeft: 220, taskListLabelCenterY: 118, addTaskGroupBtnLeft: 406, out string r2);
        Assert.Equal(1, hitV067);
        Assert.Contains("AnchorButton", r2);

        // 3. 改版 UI 样式包裹导致父级不同（IsSameParentAsTaskList=false），仍可通过同水平行坐标夹逼精准锁定无字 Play24 启动按钮！
        var wrappedCands = new[]
        {
            new BetterGiUiaDriver.OneDragonButtonCandidate(0, "", "", 980, 10, 32, 32, true, false, false), // 顶部标题栏无字按钮
            new BetterGiUiaDriver.OneDragonButtonCandidate(1, "", "", 352, 104, 34, 30, true, false, false), // 同行右侧启动按钮
            new BetterGiUiaDriver.OneDragonButtonCandidate(2, "", "AddTaskGroupButton", 405, 104, 34, 30, true, false, false)
        };
        int hitWrapped = BetterGiUiaDriver.SelectOneDragonStartButtonIndex(wrappedCands, windowLeft: 0, taskListLabelLeft: 220, taskListLabelCenterY: 118, addTaskGroupBtnLeft: 405, out _);
        Assert.Equal(1, hitWrapped);

        // 4. L2 语义降级模式（无锚点时）依然严格跳过左侧导航栏 195px 内的「启动」，命中右侧「开始一条龙」！
        var semanticCands = new[]
        {
            new BetterGiUiaDriver.OneDragonButtonCandidate(0, "启动", "", 24, 120, 120, 36, true, false, false),
            new BetterGiUiaDriver.OneDragonButtonCandidate(1, "开始一条龙", "", 340, 104, 96, 34, true, false, false)
        };
        int hitSem = BetterGiUiaDriver.SelectOneDragonStartButtonIndex(semanticCands, windowLeft: 10, taskListLabelLeft: null, taskListLabelCenterY: null, addTaskGroupBtnLeft: null, out string r4);
        Assert.Equal(1, hitSem);
        Assert.Contains("Semantic", r4);
    }
}
