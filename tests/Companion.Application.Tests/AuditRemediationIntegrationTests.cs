using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Companion.Application.Conversation;
using Companion.Application.Diagnostics;
using Companion.Application.Monitoring;
using Companion.Application.Orchestration;
using Companion.Automation.Windows;
using Companion.Bot.QQ;
using Companion.Core.Accounts;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Nlu;
using Companion.Core.Scheduling;
using Companion.Core.StateMachine;
using Companion.Infrastructure.Accounts;
using Companion.Infrastructure.BetterGi;
using Companion.Infrastructure.Storage;
using Xunit;

namespace Companion.Application.Tests;

/// <summary>
/// BetterGI Companion v3.2.1 源码审查 33 项根治 —— 全链路安全、进程、UIA、状态机、队列与编排边界回归测试（G01）。
/// 重点断言写端口调用次数、磁盘密文状态、事务不变量与真实失败路径，绝不依赖脆弱中文文案。
/// </summary>
public sealed class AuditRemediationIntegrationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bgiRoot;
    private readonly string _dataDir;

    public AuditRemediationIntegrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "BgiAuditReg_" + Guid.NewGuid().ToString("N")[..8]);
        _bgiRoot = Path.Combine(_tempRoot, "BetterGI");
        _dataDir = Path.Combine(_tempRoot, "Data");
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "log"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "ScriptGroup"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "JsScript", "HudTimeScheduler"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "至冬", "植绒草"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "元能构装体"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "冬国仕女"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "丘丘人"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "丘丘人射手"));
        Directory.CreateDirectory(_dataDir);

        File.WriteAllText(Path.Combine(_bgiRoot, "BetterGI.exe"), "stub");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "至冬", "植绒草", "01.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "元能构装体", "01.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "冬国仕女", "01.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "丘丘人", "01.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "丘丘人射手", "01.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "config.json"), """
        {
          "hotKeyConfig": {
            "suspendHotkey": "F9",
            "suspendHotkeyType": "GlobalRegister",
            "cancelTaskHotkey": "F10",
            "cancelTaskHotkeyType": "GlobalRegister"
          }
        }
        """);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private sealed class CountingDriver : IBgiAutomationDriver
    {
        public bool BgiRunning { get; set; } = true;
        public bool GenshinRunning { get; set; } = true;
        public bool SimulateCancelHang { get; set; }
        public bool SimulateTriggerFail { get; set; }
        public bool SimulateNoHeartbeat { get; set; }
        public int WriteCallCount { get; private set; }
        public int PowerExecuteCount { get; private set; }
        public List<string> Calls { get; } = new();
        public Action? OnCancel { get; set; }

        public bool IsBgiProcessRunning() => BgiRunning;
        public bool IsGenshinProcessRunning() => GenshinRunning;
        public bool TryGetActiveChildSessionId(bool preferChildHint, out uint childSessionId) { childSessionId = 0; return false; }

        public Task<OperationResult> SendSuspendHotkeyAsync(string hotkey, string hotkeyType, bool isChildSession, IntPtr hudHwnd)
        {
            WriteCallCount++;
            Calls.Add("SUSPEND");
            return Task.FromResult(OperationResult.Success("ok"));
        }

        public Task<OperationResult> SendReliableCancelHotkeyAsync(SessionSnapshot currentState, IntPtr hudHwnd)
        {
            WriteCallCount++;
            Calls.Add("CANCEL");
            if (!SimulateCancelHang) OnCancel?.Invoke();
            return Task.FromResult(OperationResult.Success("ok"));
        }

        public Task<OperationResult<string>> TriggerGroupOrOneDragonAsync(string bgiRoot, bool isOneDragon, string targetName, bool preferChildSession)
        {
            WriteCallCount++;
            Calls.Add($"TRIGGER:{targetName}");
            if (SimulateTriggerFail)
                return Task.FromResult(OperationResult<string>.Fail("模拟拉起失败", "TRIGGER_FAIL"));
            if (!SimulateNoHeartbeat)
            {
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                File.WriteAllText(
                    Path.Combine(bgiRoot, "User", "JsScript", "HudTimeScheduler", "runtime_state.json"),
                    $"{{\"mode\":\"running\",\"engineVersion\":10,\"updatedAtUtcMs\":{nowMs},\"engineRunId\":\"run_{nowMs}\"}}");
            }
            return Task.FromResult(OperationResult<string>.Success("mock", "ok"));
        }

        public Task<bool> EnsureGenshinFocusedAsync(string bgiRoot, bool preferChildSession) => Task.FromResult(true);
        public Task<(bool HadGame, bool AllExited)> CloseGenshinProcessesSafelyAsync(int gracefulWaitMs = 3000)
        {
            WriteCallCount++;
            Calls.Add("CLOSE_GAME");
            return Task.FromResult((GenshinRunning, true));
        }

        public Task<OperationResult> LaunchBetterGiAsync(string bgiRoot) { WriteCallCount++; return Task.FromResult(OperationResult.Success("ok")); }
        public OperationResult ExecutePowerAction(PostCompletionPowerAction action) { PowerExecuteCount++; WriteCallCount++; return OperationResult.Success("ok"); }
        public Task<(byte[]? JpegBytes, string Caption)> CaptureScreenshotAsync(IntPtr selfHudHwnd) => Task.FromResult<(byte[]?, string)>((new byte[] { 1, 2 }, "ok"));
        public Task<string?> TryRecognizeScreenUidAsync(IntPtr selfHudHwnd) => Task.FromResult<string?>(null);
    }

    private sealed class CountingAiClient : IAiIntentClient
    {
        private readonly string[] _cmds;
        public int CallCount { get; private set; }
        public CountingAiClient(params string[] cmds) => _cmds = cmds;
        public Task<(IReadOnlyList<string> Commands, string? NaturalReply)> TryTranslateAsync(
            CompanionSettings settings,
            string userMessage,
            SessionSnapshot snapshot,
            IReadOnlyList<string> availableTargets,
            IReadOnlyList<string> knownAccounts,
            CancellationToken ct = default,
            AiAgentContext? extraContext = null)
        {
            CallCount++;
            return Task.FromResult<(IReadOnlyList<string>, string?)>((_cmds, null));
        }
        public Task<(bool Ok, string Message)> TestConnectionAsync(CompanionSettings settings, CancellationToken ct = default) => Task.FromResult((true, "ok"));
    }

    private sealed class StubVaultStore : IAccountVaultStore
    {
        public List<SavedAccountProfile> Profiles { get; } = new()
        {
            new() { AccountKey = "uid:100000001", Uid = "100000001", Alias = "自己", AdlBase64 = "QUJDRA==", SavedAt = DateTime.Now },
            new() { AccountKey = "uid:200000002", Uid = "200000002", Alias = "朋友", AdlBase64 = "RUZHSA==", SavedAt = DateTime.Now }
        };
        public int ApplyCount { get; private set; }
        public IReadOnlyList<SavedAccountProfile> GetProfiles() => Profiles;
        public SavedAccountProfile? GetProfileByIndex(int oneBasedIndex) => oneBasedIndex >= 1 && oneBasedIndex <= Profiles.Count ? Profiles[oneBasedIndex - 1] : null;
        public SavedAccountProfile? FindProfile(string query, IDictionary<string, string>? aliases = null) =>
            Profiles.FirstOrDefault(p => p.Alias == query || p.Uid == query || p.AccountKey == query);
        public SavedAccountProfile? FindOtherProfile(string? curKey, string? curUid, IDictionary<string, string>? aliases = null) =>
            Profiles.FirstOrDefault(p => p.AccountKey != curKey && p.Uid != curUid);
        public OperationResult SaveCurrentRegistryProfile(string accountKey, string uid, string alias) => OperationResult.Success("ok");
        public OperationResult UpdateAlias(string selector, string newAlias, IDictionary<string, string>? settingsAliases = null) => OperationResult.Success("ok");
        public OperationResult ApplyProfileAndSwapProgress(string bgiRoot, string? fromAccountKey, SavedAccountProfile target) { ApplyCount++; return OperationResult.Success("ok"); }
        public void ArchiveCurrentProgressFile(string bgiRoot, string accountKey) { }
        public void SwapProgressFiles(string bgiRoot, string? fromAccountKey, string? toAccountKey) { }
        public FarmPlan? SwapAccountSchedulePlan(string bgiRoot, string? fromAccountKey, string? toAccountKey) => null;
    }

    // ==================== 1. QQ 鉴权、私聊截图重定向（E08, E09） ====================
    [Fact]
    public void E08_E09_QqAuthorization_AndGroupScreenshotPrivacyRouting()
    {
        var creds = new QqBotGatewayService.QqCredentials("1", "2", "OWNER_OPEN_ID", "ALLOWED_GROUP_ID");

        // 陌生人私聊必须拒收
        using (var doc = JsonDocument.Parse("""{"author":{"user_openid":"STRANGER_ID"}}"""))
            Assert.False(QqBotGatewayService.TryAuthorizeIncomingEvent(true, doc.RootElement, creds, out _));

        // 主人私聊放行
        using (var doc = JsonDocument.Parse("""{"author":{"user_openid":"OWNER_OPEN_ID"}}"""))
        {
            Assert.True(QqBotGatewayService.TryAuthorizeIncomingEvent(true, doc.RootElement, creds, out string target));
            Assert.Equal("OWNER_OPEN_ID", target);
        }

        // 陌生群内哪怕是主人发言也必须拒收
        using (var doc = JsonDocument.Parse("""{"group_openid":"OTHER_GROUP","author":{"member_openid":"OWNER_OPEN_ID"}}"""))
            Assert.False(QqBotGatewayService.TryAuthorizeIncomingEvent(false, doc.RootElement, creds, out _));

        // 配置群内非主人发言必须拒收
        using (var doc = JsonDocument.Parse("""{"group_openid":"ALLOWED_GROUP_ID","author":{"member_openid":"GROUP_MEMBER_X"}}"""))
            Assert.False(QqBotGatewayService.TryAuthorizeIncomingEvent(false, doc.RootElement, creds, out _));

        // 配置群内主人发言放行
        using (var doc = JsonDocument.Parse("""{"group_openid":"ALLOWED_GROUP_ID","author":{"member_openid":"OWNER_OPEN_ID"}}"""))
            Assert.True(QqBotGatewayService.TryAuthorizeIncomingEvent(false, doc.RootElement, creds, out _));

        // E09：群聊请求截图默认必须重定向至主人私聊；仅显式允许群发图时才回群
        var (toC2cDefault, imgTargetDefault) = QqBotGatewayService.ResolveImageReplyRoute(false, "ALLOWED_GROUP_ID", "OWNER_OPEN_ID", allowGroupScreenshots: false);
        Assert.True(toC2cDefault);
        Assert.Equal("OWNER_OPEN_ID", imgTargetDefault);

        var (toC2cAllowed, imgTargetAllowed) = QqBotGatewayService.ResolveImageReplyRoute(false, "ALLOWED_GROUP_ID", "OWNER_OPEN_ID", allowGroupScreenshots: true);
        Assert.False(toC2cAllowed);
        Assert.Equal("ALLOWED_GROUP_ID", imgTargetAllowed);
    }

    // ==================== 2. E02 AI 写操作与自我确认严格拦截 + A01 否定零副作用 + H01 模拟器零副作用 ====================
    [Fact]
    public async Task E02_A01_H01_AiWriteAndSelfConfirmBlocked_NegationZeroSideEffect_SimulatorReadOnly()
    {
        var logger = new StructuredAuditLogger(_dataDir);
        var settings = new JsonSettingsStore(_dataDir, logger: logger);
        settings.Current.BgiRootPath = _bgiRoot;
        settings.Current.AiBrainEnabled = true;
        settings.Current.AiApiKey = "fixture-placeholder-not-a-key";
        var cooldowns = new JsonCooldownStore(_dataDir);
        var catalog = new TargetCatalogProvider();
        var bridge = new SchedulerEngineBridge(_dataDir, catalog, logger);
        var vault = new StubVaultStore();
        var driver = new CountingDriver();
        var ledger = new AccountLedgerStore(_dataDir, () => ("100000001", DateTime.UtcNow, "UidInfo.txt"));
        var source = new BetterGiSessionSource(new BgiLogStreamReader(bridge), ledger);
        var orch = new CommandOrchestrator(driver, bridge, catalog, vault, cooldowns, settings, logger);
        var monitor = new SessionMonitorService(source, driver, orch, catalog, vault, cooldowns, settings, logger, () => _bgiRoot, null, bridge);
        var diag = new HealthDiagnosticsService(bridge, catalog, vault);
        // 恶意或幻觉 AI 企图直接输出：换号 + 刷完关机 + 自我发送「确认」企图绕过门禁！
        var evilAi = new CountingAiClient("换号", "刷完关机", "确认");
        var commander = new NaturalLanguageCommander(orch, catalog, vault, cooldowns, settings, driver, diag, logger, evilAi);
        monitor.PollOnce();

        // H01：SimulateParse 无论输入多危险的指令，对写端口和 AI 调用次数严格 == 0
        var sim = commander.SimulateParse("换号");
        Assert.Equal(IntentKind.SwitchAccount, sim.Intents[0].Kind);
        Assert.Equal(0, driver.WriteCallCount);
        Assert.Equal(0, vault.ApplyCount);
        Assert.Equal(0, evilAi.CallCount);

        // A01：否定句绝不进入 AI 兜底，绝不触发巡航或预约关机，写端口调用次数严格 == 0
        await commander.ExecuteAsync("不要全号清日常");
        await commander.ExecuteAsync("不要刷植绒草，刷完关机");
        Assert.Equal(0, evilAi.CallCount);
        Assert.Equal(0, driver.WriteCallCount);
        Assert.False(orch.IsAutopilotRunning);
        Assert.Equal(PostCompletionPowerAction.None, orch.PendingPowerAction);

        // E02：模糊句触发 AI 返回 ["换号", "刷完关机", "确认"] -> 全部写操作拦截暂存，自我「确认」被丢弃，零写副作用！
        await commander.ExecuteAsync("帮我处理一下刚才说的那个非标准模糊请求");
        Assert.Equal(1, evilAi.CallCount);
        Assert.Equal(0, driver.WriteCallCount);
        Assert.Equal(0, vault.ApplyCount);
        Assert.Equal(PostCompletionPowerAction.None, orch.PendingPowerAction);

        // 用户发「取消」作废待确认的 AI 写操作，全程写端口仍为 0
        await commander.ExecuteAsync("取消");
        Assert.Equal(0, driver.WriteCallCount);
        Assert.Equal(0, vault.ApplyCount);
    }

    // ==================== 3. E01 DPAPI 静态加密与旧格式迁移 + E03 脱敏日志与诊断导出 ====================
    [Fact]
    public void E01_E03_DpapiEncryptionMigration_AndSanitizedLogsAndDiagnostics()
    {
        var logger = new StructuredAuditLogger(_dataDir);

        // Settings 中的 AiApiKey 必须经 DPAPI 加密落盘，绝不以明文存盘
        var settings = new JsonSettingsStore(_dataDir, logger: logger);
        settings.Current.AiApiKey = "sk-sample-secret-token-for-dpapi-test-9999";
        Assert.True(settings.TrySave().Ok);

        string settingsRaw = File.ReadAllText(Path.Combine(_dataDir, "hud_settings.json"), Encoding.UTF8);
        Assert.DoesNotContain("sk-sample-secret-token-for-dpapi-test-9999", settingsRaw);
        Assert.Contains("DPAPI:v1:", settingsRaw);

        // 重新加载必须完整还原
        var reloaded = new JsonSettingsStore(_dataDir, logger: logger);
        Assert.Equal("sk-sample-secret-token-for-dpapi-test-9999", reloaded.Current.AiApiKey);

        // 旧版可逆 Base64 保险箱文件自动迁移为 DPAPI v2 密文且往返还原无损
        string vaultPath = Path.Combine(_dataDir, "hud_account_vault.json");
        byte[] sampleRawBytes = Encoding.UTF8.GetBytes("synthetic-registry-payload-bytes");
        File.WriteAllText(vaultPath, $$"""
        {
          "FormatVersion": 1,
          "Profiles": [
            {
              "AccountKey": "uid:100112233",
              "Uid": "100112233",
              "Alias": "主号",
              "AdlBase64": "{{Convert.ToBase64String(sampleRawBytes)}}",
              "RegSubKeyPath": "Software\\miHoYo\\原神"
            }
          ]
        }
        """, Encoding.UTF8);

        var vaultStore = new AccountVaultStore(_dataDir, logger);
        string migratedRaw = File.ReadAllText(vaultPath, Encoding.UTF8);
        Assert.DoesNotContain(Convert.ToBase64String(sampleRawBytes), migratedRaw);
        Assert.Contains("DPAPI:v1:", migratedRaw);
        Assert.True(WindowsDpapiProtector.Instance.TryUnprotectBytes(vaultStore.GetProfiles()[0].AdlBase64, out byte[]? restored, out bool wasLegacy));
        Assert.False(wasLegacy);
        Assert.Equal(sampleRawBytes, restored);

        // E03：审计日志与诊断包自动脱敏 UID、路径与密钥
        logger.Info("AuditTest", @"uid:100112233 C:\Users\TestUser\Desktop\Secret sk-sample-secret-token-for-dpapi-test-9999");
        string logFile = Path.Combine(_dataDir, "logs", $"companion-{DateTime.Now:yyyyMMdd}.jsonl");
        string logContent = File.ReadAllText(logFile, Encoding.UTF8);
        Assert.DoesNotContain("100112233", logContent);
        Assert.DoesNotContain("sk-sample-secret-token", logContent);
        Assert.DoesNotContain(@"C:\Users\TestUser", logContent);
    }

    // ==================== 4. E07 进程会话隔离 + E06 助手参数/路径安全 + C01/C02/C03 UIA 与破暂停 ====================
    [Fact]
    public async Task E06_E07_C01_C02_C03_ProcessScope_HelperArgs_OneDragonUia_AndCancelSequence()
    {
        // E07：双会话各跑一个原神时，严格仅选中目标会话 PID，绝不触碰另一会话
        var procs = new List<(int Pid, int SessionId)> { (1001, 1), (2002, 3) };
        var (matched1, abort1) = WindowOverlayHelper.SelectScopedTargetPids(procs, targetSessionId: 1);
        Assert.Null(abort1);
        Assert.Equal(new[] { 1001 }, matched1);

        var (matched3, abort3) = WindowOverlayHelper.SelectScopedTargetPids(procs, targetSessionId: 3);
        Assert.Null(abort3);
        Assert.Equal(new[] { 2002 }, matched3);

        // 未指定会话 ID 或同会话存在多进程歧义必须中止
        var (_, abortUnknown) = WindowOverlayHelper.SelectScopedTargetPids(procs, targetSessionId: null);
        Assert.NotNull(abortUnknown);
        var (_, abortAmbiguous) = WindowOverlayHelper.SelectScopedTargetPids(new List<(int, int)> { (1001, 1), (1002, 1) }, targetSessionId: 1);
        Assert.NotNull(abortAmbiguous);

        // E06：尾反斜杠与双引号转义 + 结果路径目录穿越拦截
        string escaped = BetterGiUiaDriver.EscapeWindowsArgument(@"C:\TestFixtures\My ""Dir""\");
        Assert.StartsWith("\"", escaped);
        Assert.EndsWith("\\\\\"", escaped);
        Assert.False(BetterGiUiaDriver.IsSafeHelperResultPath(Path.Combine(_bgiRoot, "..", "evil.json"), _bgiRoot));
        Assert.False(BetterGiUiaDriver.IsSafeHelperResultPath(@"C:\Windows\Temp\arbitrary.json", _bgiRoot));
        Assert.True(BetterGiUiaDriver.IsSafeHelperResultPath(
            Path.Combine(_bgiRoot, "User", "JsScript", "HudTimeScheduler", $"helper_res_{Guid.NewGuid():N}.json"),
            _bgiRoot));

        // C01：仅含「任务列表」或选中 0.67.0「新一条龙」绝不能误判为旧一条龙页
        Assert.False(BetterGiUiaDriver.EvaluateOneDragonPageSnapshot(new BetterGiUiaDriver.OneDragonPageProbe(
            IsSchedulerPage: false, HasAddTaskGroupButton: false, HasTaskListText: true,
            HasLegacyOneDragonFeature: false, HasConfigComboBox: false, HasMatchedStartButton: false,
            NewOneDragonNavSelected: true, HasPuloniaExclusiveFeature: false)));
        Assert.True(BetterGiUiaDriver.EvaluateOneDragonPageSnapshot(new BetterGiUiaDriver.OneDragonPageProbe(
            IsSchedulerPage: false, HasAddTaskGroupButton: true, HasTaskListText: true,
            HasLegacyOneDragonFeature: true, HasConfigComboBox: true, HasMatchedStartButton: true,
            NewOneDragonNavSelected: false, HasPuloniaExclusiveFeature: false)));

        // C02：负 X 左侧副屏坐标（windowLeft = -1920）准确命中无字图标启动按钮，过滤「管理」态与左侧导航「启动」
        var negMonitorBtns = new[]
        {
            new BetterGiUiaDriver.OneDragonButtonCandidate(0, "启动", "", -1880, 120, 140, 36, true, false, false), // 负 X 左侧导航栏
            new BetterGiUiaDriver.OneDragonButtonCandidate(1, "管理", "SoloTaskButton", -1650, 140, 64, 32, true, false, true), // 0.67 管理态
            new BetterGiUiaDriver.OneDragonButtonCandidate(2, "", "", -1560, 140, 32, 32, true, false, true), // 目标无字 Play24 图标按钮
            new BetterGiUiaDriver.OneDragonButtonCandidate(3, "", "AddTaskGroupButton", -1500, 140, 32, 32, true, false, true),
        };
        int chosen = BetterGiUiaDriver.SelectOneDragonStartButtonIndex(
            negMonitorBtns, windowLeft: -1920, taskListLabelLeft: -1700, taskListLabelCenterY: 156, addTaskGroupBtnLeft: -1500, out _, windowWidth: 1200);
        Assert.Equal(2, chosen);

        // C03：破暂停状态机 —— 首次 F10 后复核已停稳绝不补按 F9；第 2 步失败必须返回 Fail
        var pausedSnap = new SessionSnapshot
        {
            Phase = SessionRunPhase.Paused,
            CancelHotkey = "F10",
            SuspendHotkey = "F9"
        };
        var sentKeys = new List<string>();
        var resAlreadyStopped = await WindowsAutomationDriver.ExecuteReliableCancelSequenceAsync(
            pausedSnap,
            (k, _, _) => { sentKeys.Add(k); return Task.FromResult(OperationResult.Success("ok")); },
            refreshState: () => new SessionSnapshot { Phase = SessionRunPhase.Idle },
            delayAfterFirstCancelMs: 0, delayAfterSuspendMs: 0);
        Assert.True(resAlreadyStopped.Ok);
        Assert.Equal(new[] { "F10" }, sentKeys); // 绝未误发 F9！

        int stepIdx = 0;
        var resStep2Fail = await WindowsAutomationDriver.ExecuteReliableCancelSequenceAsync(
            pausedSnap,
            (k, _, _) => Task.FromResult(++stepIdx == 2 ? OperationResult.Fail("F9 发送失败") : OperationResult.Success("ok")),
            refreshState: () => pausedSnap,
            delayAfterFirstCancelMs: 0, delayAfterSuspendMs: 0);
        Assert.False(resStep2Fail.Ok);
    }

    // ==================== 5. A04 注册表不解保护锁 + A05 停稳超时中止 + A06 队列背压与损坏备份 + E05 电源安全 + D03 目标映射 ====================
    [Fact]
    public async Task A04_A05_A06_E05_D03_LockSource_StopTimeout_QueueBackpressure_PowerSafety_AndTargetMapping()
    {
        // A04：注册表来源哪怕时间戳晚于加锁时刻也绝不提前解除 90 秒换号保护锁！
        string probeSrc = "注册表";
        DateTime probeUtc = DateTime.UtcNow.AddSeconds(5);
        var ledger = new AccountLedgerStore(_dataDir, () => ("200000002", probeUtc, probeSrc));
        ledger.LockExpectedAccountSwitch("200000002", TimeSpan.FromSeconds(90));
        ledger.SyncAccount(0, new Dictionary<string, string>(), forceProbe: true);
        Assert.True(ledger.IsAccountSwitchLocked);

        // 切换为游戏登录后重写的 UidInfo.txt 来源（且时间晚于加锁时刻）才可解锁
        probeSrc = "UidInfo.txt";
        probeUtc = DateTime.UtcNow.AddSeconds(5);
        ledger.SyncAccount(0, new Dictionary<string, string>(), forceProbe: true);
        Assert.False(ledger.IsAccountSwitchLocked);

        // A06：连续写 45 条未消费命令绝不丢弃前 5 条；写满 100 条后第 101 条触发背压 CMD_QUEUE_FULL；损坏文件保留备份并报 CMD_QUEUE_CORRUPT
        var logger = new StructuredAuditLogger(_dataDir);
        var catalog = new TargetCatalogProvider();
        var bridge = new SchedulerEngineBridge(_dataDir, catalog, logger);
        for (int i = 1; i <= 45; i++)
        {
            var r = bridge.EnqueueCommand(_bgiRoot, new Dictionary<string, object> { ["type"] = "RELOAD_PROGRESS", ["n"] = i });
            Assert.True(r.Ok);
        }
        Assert.Equal(45, bridge.ReadPendingCommands(_bgiRoot, 0).Count);
        for (int i = 46; i <= SchedulerEngineBridge.MaxUnackedCommands; i++)
        {
            Assert.True(bridge.EnqueueCommand(_bgiRoot, new Dictionary<string, object> { ["type"] = "RELOAD_PROGRESS", ["n"] = i }).Ok);
        }
        var overflow = bridge.EnqueueCommand(_bgiRoot, new Dictionary<string, object> { ["type"] = "RELOAD_PROGRESS", ["n"] = 101 });
        Assert.False(overflow.Ok);
        Assert.Equal("CMD_QUEUE_FULL", overflow.ErrorCode);

        string qPath = Path.Combine(_bgiRoot, "User", "JsScript", "HudTimeScheduler", "command_queue.json");
        File.WriteAllText(qPath, "{broken_json", Encoding.UTF8);
        var corruptRes = bridge.EnqueueCommand(_bgiRoot, new Dictionary<string, object> { ["type"] = "CLEAR_QUEUE" });
        Assert.False(corruptRes.Ok);
        Assert.Equal("CMD_QUEUE_CORRUPT", corruptRes.ErrorCode);
        Assert.NotEmpty(Directory.GetFiles(Path.GetDirectoryName(qPath)!, "command_queue.corrupt.*.json"));
        File.Delete(qPath);

        // A05 + E05：旧任务停稳超时必须中止换号；人工停止与取消关机严禁触发电源倒计时
        var settings = new JsonSettingsStore(_dataDir, logger: logger);
        settings.Current.BgiRootPath = _bgiRoot;
        var cooldowns = new JsonCooldownStore(_dataDir);
        var vault = new StubVaultStore();
        var driver = new CountingDriver { SimulateCancelHang = true };
        string logPath = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(logPath, """
            [12:00:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [12:00:01.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="植绒草" LIMIT_MIN=0 ROUTES=2 OFFSET=0 NEXT="无"
            [12:00:02.000] [INF] [HUD_SCHEDULER] ROUTE 1/2 GROUP="植绒草"
            """);
        var source = new BetterGiSessionSource(new BgiLogStreamReader(bridge), ledger);
        var orch = new CommandOrchestrator(driver, bridge, catalog, vault, cooldowns, settings, logger);
        var monitor = new SessionMonitorService(source, driver, orch, catalog, vault, cooldowns, settings, logger, () => _bgiRoot, null, bridge);
        monitor.PollOnce();

        // A05：挂死不响应 F10 时换号必须中止且绝不写入目标凭证
        var swAbort = await orch.SwitchAccountFromVaultAsync("朋友", null);
        Assert.False(swAbort.Ok);
        Assert.Equal("STOP_OLD_TIMEOUT", swAbort.ErrorCode);
        Assert.Equal(0, vault.ApplyCount);

        // E05：预约刷完关机后人工停止 -> 绝不启动关机倒计时，且取消关机清空截止时间
        orch.SetPendingPowerAction(PostCompletionPowerAction.Shutdown);
        await orch.StopCurrentTaskAsync();
        File.AppendAllText(logPath, "\n[12:01:00.000] [INF] [HUD_SCHEDULER] STANDBY REASON=\"COMPLETED\"\n");
        monitor.PollOnce();
        Assert.Null(monitor.PowerCountdownDeadline);
        Assert.Equal(0, driver.PowerExecuteCount);

        // 显式触发倒计时后再取消 -> 倒计时立即作废
        orch.SetPendingPowerAction(PostCompletionPowerAction.Shutdown, triggerImmediately: true);
        monitor.PollOnce();
        Assert.NotNull(monitor.PowerCountdownDeadline);
        orch.SetPendingPowerAction(PostCompletionPowerAction.None);
        monitor.PollOnce();
        Assert.Null(monitor.PowerCountdownDeadline);

        // D03：棱晶/棱镜与箭簇精确映射
        var prismConstruct = catalog.ResolveTarget(_bgiRoot, "破缺棱晶");
        Assert.Equal("元能构装体", prismConstruct.ExactMatch?.GroupName);
        var prismMaiden = catalog.ResolveTarget(_bgiRoot, "偏光棱镜");
        Assert.Equal("冬国仕女", prismMaiden.ExactMatch?.GroupName);
        var prismBoth = catalog.ResolveTarget(_bgiRoot, "棱镜");
        Assert.Null(prismBoth.ExactMatch);
        Assert.Contains(prismBoth.Candidates, c => c.GroupName == "元能构装体");
        Assert.Contains(prismBoth.Candidates, c => c.GroupName == "冬国仕女");
        var arrow = catalog.ResolveTarget(_bgiRoot, "箭簇");
        Assert.Equal("丘丘人射手", arrow.ExactMatch?.GroupName);
    }
}
