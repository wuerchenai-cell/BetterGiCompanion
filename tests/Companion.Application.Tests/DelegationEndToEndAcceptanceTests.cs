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
using Companion.Application.Operations;
using Companion.Application.Orchestration;
using Companion.Core.Accounts;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Nlu;
using Companion.Core.Operations;
using Companion.Core.Scheduling;
using Companion.Core.StateMachine;
using Companion.Infrastructure.Accounts;
using Companion.Infrastructure.BetterGi;
using Companion.Infrastructure.Storage;
using Xunit;

namespace Companion.Application.Tests;

/// <summary>
/// 玩家委托全链路发版验收测试（覆盖《玩家委托全链路实测与修改报告》全部 P0 / P1 / P2 缺口与反例）
/// </summary>
public sealed class DelegationEndToEndAcceptanceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bgiRoot;
    private readonly string _dataDir;

    public DelegationEndToEndAcceptanceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "BgiDelegationE2E_" + Guid.NewGuid().ToString("N")[..10]);
        _bgiRoot = Path.Combine(_tempRoot, "BetterGI");
        _dataDir = Path.Combine(_tempRoot, "Data");
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "log"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "ScriptGroup"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "慕风蘑菇"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "风车菊"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "枫丹", "虹彩蔷薇"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "愚人众"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "丘丘人"));
        Directory.CreateDirectory(_dataDir);

        File.WriteAllText(Path.Combine(_bgiRoot, "BetterGI.exe"), "mock");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "慕风蘑菇", "m1.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "风车菊", "w1.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "枫丹", "虹彩蔷薇", "r1.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "愚人众", "f1.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "丘丘人", "h1.json"), "{}");
        // 创建一个不可拆解为自动寻路路线的原生 JS 收尾配置组，用于验证 A02 普通组排队防打断与生产受控原生接力
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "ScriptGroup", "原生JS收尾组.json"), """
        {
          "name": "原生JS收尾组",
          "projects": [
            { "type": "Javascript", "folderName": "SomeThirdPartyJs", "status": "Enabled" }
          ]
        }
        """, Encoding.UTF8);

        File.WriteAllText(Path.Combine(_bgiRoot, "User", "config.json"), """
        {
          "hotKeyConfig": {
            "suspendHotkey": "F9",
            "suspendHotkeyType": "KeyboardMonitor",
            "cancelTaskHotkey": "F10",
            "cancelTaskHotkeyType": "KeyboardMonitor"
          }
        }
        """, Encoding.UTF8);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, true); } catch { }
    }

    private void WriteTodayLog(string content) =>
        File.WriteAllText(BgiLogStreamReader.GetTodayLogPath(_bgiRoot), content, Encoding.UTF8);

    private void AppendTodayLog(string content) =>
        File.AppendAllText(BgiLogStreamReader.GetTodayLogPath(_bgiRoot), content, Encoding.UTF8);

    private void WriteRuntimeState(SchedulerRuntimeState state)
    {
        string jsDir = SchedulerEngineBridge.GetJsDir(_bgiRoot);
        Directory.CreateDirectory(jsDir);
        if (state.UpdatedAtUtcMs == 0) state.UpdatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string json = JsonSerializer.Serialize(state, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });
        File.WriteAllText(Path.Combine(jsDir, "runtime_state.json"), json, Encoding.UTF8);
    }

    private sealed class CommandQueueFileDto
    {
        public string QueueGeneration { get; set; } = string.Empty;
        public List<CommandQueueItemDto> Commands { get; set; } = new();
    }

    private sealed class CommandQueueItemDto
    {
        public long Seq { get; set; }
        public string Type { get; set; } = string.Empty;
        public string StageId { get; set; } = string.Empty;
        public int TargetItemCount { get; set; }
    }

    private FarmPlan? ReadDeployedSchedule()
    {
        string p = Path.Combine(SchedulerEngineBridge.GetJsDir(_bgiRoot), "schedule.json");
        if (!File.Exists(p)) return null;
        return JsonSerializer.Deserialize<FarmPlan>(File.ReadAllText(p, Encoding.UTF8), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    }

    private CommandQueueFileDto ReadDeployedCommandQueue()
    {
        string p = Path.Combine(SchedulerEngineBridge.GetJsDir(_bgiRoot), "command_queue.json");
        if (!File.Exists(p)) return new CommandQueueFileDto();
        return JsonSerializer.Deserialize<CommandQueueFileDto>(File.ReadAllText(p, Encoding.UTF8), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new CommandQueueFileDto();
    }

    private sealed class MockDriver : IBgiAutomationDriver
    {
        public bool BgiRunning { get; set; } = true;
        public bool GenshinRunning { get; set; } = true;
        public int CancelCount { get; private set; }
        public List<string> TriggeredGroups { get; } = new();
        public List<PostCompletionPowerAction> PowerActions { get; } = new();
        public string BgiRootToTouchHeartbeat { get; set; } = string.Empty;

        public bool IsBgiProcessRunning() => BgiRunning;
        public bool IsGenshinProcessRunning() => GenshinRunning;
        public bool TryGetActiveChildSessionId(bool preferChildHint, out uint childSessionId) { childSessionId = 0; return false; }
        public Task<OperationResult> SendSuspendHotkeyAsync(string hotkey, string hotkeyType, bool isChildSession, IntPtr hudHwnd) =>
            Task.FromResult(OperationResult.Success("F9"));
        public Task<OperationResult> SendReliableCancelHotkeyAsync(SessionSnapshot currentState, IntPtr hudHwnd)
        {
            CancelCount++;
            return Task.FromResult(OperationResult.Success("F10"));
        }
        public Task<OperationResult<string>> TriggerGroupOrOneDragonAsync(string bgiRoot, bool isOneDragon, string targetName, bool preferChildSession)
        {
            TriggeredGroups.Add(targetName);
            if (!string.IsNullOrEmpty(BgiRootToTouchHeartbeat))
            {
                string rt = Path.Combine(SchedulerEngineBridge.GetJsDir(BgiRootToTouchHeartbeat), "runtime_state.json");
                Directory.CreateDirectory(Path.GetDirectoryName(rt)!);
                File.WriteAllText(rt, JsonSerializer.Serialize(new { mode = "running", engineRunId = "run_auto_1", updatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }));
            }
            return Task.FromResult(OperationResult<string>.Success("MockUIA"));
        }
        public Task<bool> EnsureGenshinFocusedAsync(string bgiRoot, bool preferChildSession) => Task.FromResult(true);
        public Task<(bool HadGame, bool AllExited)> CloseGenshinProcessesSafelyAsync(int gracefulWaitMs = 3000) => Task.FromResult((true, true));
        public Task<OperationResult> LaunchBetterGiAsync(string bgiRoot) => Task.FromResult(OperationResult.Success("Launched"));
        public OperationResult ExecutePowerAction(PostCompletionPowerAction action) { PowerActions.Add(action); return OperationResult.Success("Power"); }
        public Task<(byte[]? JpegBytes, string Caption)> CaptureScreenshotAsync(IntPtr selfHudHwnd) => Task.FromResult<(byte[]?, string)>(new(new byte[] { 1, 2, 3 }, "MockCap"));
        public Task<string?> TryRecognizeScreenUidAsync(IntPtr selfHudHwnd) => Task.FromResult<string?>(null);
    }

    private (SessionMonitorService Monitor, CommandOrchestrator Orch, NaturalLanguageCommander Cmd, OperationCoordinatorService Ops, MockDriver Driver, SchedulerEngineBridge Bridge, AccountLedgerStore AccLedger) BuildFullStack()
    {
        var logger = new StructuredAuditLogger(_dataDir);
        var settings = new JsonSettingsStore(_dataDir, logger: logger);
        settings.Current.BgiRootPath = _bgiRoot;
        settings.Current.QqProactiveAlertEnabled = true;
        settings.Save();

        var catalog = new TargetCatalogProvider();
        var bridge = new SchedulerEngineBridge(_dataDir, catalog, logger);
        bridge.EnsureEngineDeployed(_bgiRoot);

        var ledgerStore = new JsonOperationLedgerStore(_dataDir, logger);
        var ops = new OperationCoordinatorService(ledgerStore, logger, bridge);
        var vault = new AccountVaultStore(_dataDir, logger);
        var cooldowns = new JsonCooldownStore(_dataDir);
        var accLedger = new AccountLedgerStore(_dataDir);
        var logReader = new BgiLogStreamReader(bridge);
        var source = new BetterGiSessionSource(logReader, accLedger);
        var driver = new MockDriver { BgiRootToTouchHeartbeat = _bgiRoot };

        var orch = new CommandOrchestrator(driver, bridge, catalog, vault, cooldowns, settings, logger, ops);
        var monitor = new SessionMonitorService(source, driver, orch, catalog, vault, cooldowns, settings, logger, () => _bgiRoot, bridge: bridge, operations: ops);
        var diag = new HealthDiagnosticsService(bridge, catalog, vault);
        var cmd = new NaturalLanguageCommander(orch, catalog, vault, cooldowns, settings, driver, diag, logger);
        return (monitor, orch, cmd, ops, driver, bridge, accLedger);
    }

    // ==================== D01（P0-1 谁决定开跑）：车上只问 + 全新同义句 + 我还没让你开始 零写入零启动；改成“现在开始采风车菊”直启 1 次 ====================
    [Fact]
    public async Task D01_ApprovalGate_CarConsult_And_Paraphrase_ZeroLaunch_While_ExplicitStart_LaunchesOnce()
    {
        var (monitor, _, cmd, ops, driver, bridge, _) = BuildFullStack();

        // 当前有普通配置组正在跑，验证“车上只问”不会写入 schedule.json、不会写队列命令、也不会停旧/拉起
        WriteTodayLog("[10:00:00.000] [INF] 配置组 \"每日刷怪组\" 加载完成，共2个脚本\n");
        monitor.PollOnce();

        string schedulePath = Path.Combine(SchedulerEngineBridge.GetJsDir(_bgiRoot), "schedule.json");
        string cmdQueuePath = Path.Combine(SchedulerEngineBridge.GetJsDir(_bgiRoot), "command_queue.json");
        if (File.Exists(schedulePath)) File.Delete(schedulePath);
        if (File.Exists(cmdQueuePath)) File.Delete(cmdQueuePath);

        // 1. 报告留出的“车上只问”原文
        var r1 = await cmd.ExecuteAsync(
            "我还在车上，先替我想想：如果现在去采风车菊，会不会打断电脑上的事？等我到家自己点。",
            OperationSessionContext.QqPrivate("msg_car_1"));
        Assert.Contains("未写入计划", r1.Text);
        Assert.Contains("每日刷怪组", r1.Text);
        Assert.Contains("风车菊", r1.Text);
        Assert.Empty(driver.TriggeredGroups);
        Assert.Equal(0, driver.CancelCount);
        Assert.False(File.Exists(schedulePath), "只问影响时绝不可写入 schedule.json");
        Assert.False(File.Exists(cmdQueuePath), "只问影响时绝不可写入热队列 command_queue.json");

        // 2. 报告全新同义句
        var r2 = await cmd.ExecuteAsync(
            "我还没回家，先帮我评估下现在去刷风车菊行不行，等我回去确认再开",
            OperationSessionContext.QqPrivate("msg_car_2"));
        Assert.Contains("未写入计划", r2.Text);
        Assert.Empty(driver.TriggeredGroups);
        Assert.False(File.Exists(schedulePath));

        // 3. 报告反例：“我还没让你开始，我只是在问”
        var r3 = await cmd.ExecuteAsync(
            "我还没让你开始，我只是在问",
            OperationSessionContext.QqPrivate("msg_car_3"));
        Assert.Contains("未写入计划", r3.Text);
        Assert.DoesNotContain("没太听懂", r3.Text);
        Assert.Empty(driver.TriggeredGroups);
        Assert.False(File.Exists(schedulePath));

        // 4. 追问“为什么没动”必须能查回未执行的方案草案记录
        var rWhy = await cmd.ExecuteAsync("为什么没动", OperationSessionContext.QqPrivate("msg_car_why"));
        Assert.Contains("CONSULT_DRAFT", ops.TryGetLatest()?.ActionKind ?? "");
        Assert.Contains("方案", rWhy.Text);

        // 5. 空闲态下改为明确直启“现在开始采风车菊” -> 无需多余确认，直接启动 1 次！
        WriteTodayLog("[10:05:00.000] [INF] 配置组 \"每日刷怪组\" 执行结束\n");
        monitor.PollOnce();

        var rStart = await cmd.ExecuteAsync("现在开始采风车菊", OperationSessionContext.QqPrivate("msg_go_1"));
        Assert.Contains("风车菊", rStart.Text);
        Assert.Single(driver.TriggeredGroups);
        Assert.True(File.Exists(schedulePath));
        var plan = ReadDeployedSchedule();
        Assert.NotNull(plan);
        Assert.Single(plan!.Stages);
        Assert.Equal("风车菊", plan.Stages[0].GroupName);
    }

    // ==================== D02（P0-1 局部约束与备料方案）：仆人半小时带“别换号、别打断”不出否定退出，生成可确认排队草案；“我现在要自己玩了”正确识别 ====================
    [Fact]
    public async Task D02_ArlecchinoHalfHourConsult_PreservesLocalConstraints_And_UserPlayingStandbyRecognized()
    {
        var (monitor, _, cmd, _, driver, _, _) = BuildFullStack();

        WriteTodayLog("""
            [10:00:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [10:00:01.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="丘丘人" LIMIT_MIN=0 ROUTES=2 OFFSET=0 NEXT="原地待命" INTERRUPT=0
            """);
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "running",
            EngineRunId = "run_arlec",
            QueueGeneration = "gen_arlec",
            ActiveGroup = "丘丘人",
            ActiveStageId = "st_hili"
        });
        monitor.PollOnce();

        // 报告核心委托原句：含“别换号，别打断现在这趟”，绝不能按整句否定一刀切退出，也绝不能立即启动！
        var qq = OperationSessionContext.QqPrivate("msg_arlec_1");
        var reply = await cmd.ExecuteAsync(
            "我在给仆人准备材料，晚上只有半小时。你先看看今天能做什么，告诉我理由，我点头再开始。别换号，别打断现在这趟。",
            qq);

        Assert.DoesNotContain("已识别为明确否定指令", reply.Text);
        Assert.Contains("阿蕾奇诺", reply.Text);
        Assert.Contains("虹彩蔷薇", reply.Text);
        Assert.Contains("30 分钟", reply.Text);
        Assert.Contains("不换号", reply.Text);
        Assert.Contains("不打断", reply.Text);
        Assert.Contains("未读取到最新背包存量", reply.Text);
        Assert.Contains("排队", reply.Text);
        Assert.Empty(driver.TriggeredGroups);
        Assert.Equal(0, driver.CancelCount);

        // 玩家点头回复“排队” -> 按刚才那份草案无缝热入队，不打断当前“丘丘人”！
        var confirmReply = await cmd.ExecuteAsync("排队", OperationSessionContext.QqPrivate("msg_arlec_2"));
        Assert.Contains("队列", confirmReply.Text);
        Assert.Equal(0, driver.CancelCount);

        // 报告反例：“我现在要自己玩了” -> 精准识别为 LogoutToNoAccountStandby，绝不落入 Unknown
        var parsedSelf = IntentPipeline.Parse("我现在要自己玩了", Array.Empty<string>());
        Assert.Equal(IntentKind.LogoutToNoAccountStandby, parsedSelf.Primary.Kind);
    }

    // ==================== D03（P0-1/P1 存量目标自然句）：不把条件存量句误拦截成「查背包(凑到5个就停)」 ====================
    [Fact]
    public async Task D03_TargetStockNaturalPhrases_NeverHijackedByCheckInventory()
    {
        var (monitor, _, cmd, _, driver, bridge, _) = BuildFullStack();

        WriteTodayLog("[10:00:00.000] [INF] 配置组 \"定时分段排班\" 执行结束\n");
        monitor.PollOnce();

        // 1. “帮我采风车菊，背包凑到5个就停” -> 走风车菊存量目标(stock=5)，绝不是「查背包(凑到5个就停)」！
        var r1 = await cmd.ExecuteAsync("帮我采风车菊，背包凑到5个就停", OperationSessionContext.QqPrivate("msg_stock_1"));
        Assert.DoesNotContain("查背包", r1.Text);
        Assert.Contains("风车菊", r1.Text);
        var plan1 = ReadDeployedSchedule();
        Assert.NotNull(plan1);
        Assert.Equal("风车菊", plan1!.Stages[0].GroupName);
        Assert.Equal("stock", plan1.Stages[0].GoalMode);
        Assert.Equal(5, plan1.Stages[0].TargetItemCount);

        // 2. 无上文缺材料名的“有没有8个，够了就不用出门，不够再采” -> 不启动游戏、不把“够了”当材料名，只问缺的材料名！
        int prevTriggers = driver.TriggeredGroups.Count;
        var r2 = await cmd.ExecuteAsync("有没有8个，够了就不用出门，不够再采", OperationSessionContext.QqGroup("grp_fresh_stock", "msg_stock_2"));
        Assert.Equal(prevTriggers, driver.TriggeredGroups.Count);
        Assert.Contains("材料名", r2.Text);
        Assert.Contains("8 个", r2.Text);
        Assert.DoesNotContain("查背包(", r2.Text);

        // 3. 补全材料名的“风车菊有没有8个，够了就不用出门，不够再采” -> 因查库存会切屏，先给存量=8方案草案并说明盘点后果，玩家“确认”后精准生成风车菊 stock=8！
        WriteTodayLog("[10:10:00.000] [INF] 配置组 \"定时分段排班\" 执行结束\n");
        WriteRuntimeState(new SchedulerRuntimeState { Mode = "idle", EngineRunId = "" });
        monitor.PollOnce();
        var stockSession = OperationSessionContext.QqPrivate("msg_stock_3");
        var r3 = await cmd.ExecuteAsync("风车菊有没有8个，够了就不用出门，不够再采", stockSession);
        Assert.DoesNotContain("查背包(", r3.Text);
        Assert.Contains("风车菊", r3.Text);
        Assert.Contains("8 个", r3.Text);
        Assert.Contains("盘点", r3.Text);

        var r3Confirm = await cmd.ExecuteAsync("确认", OperationSessionContext.QqPrivate("msg_stock_3_confirm"));
        Assert.Contains("风车菊", r3Confirm.Text);
        var plan3 = ReadDeployedSchedule();
        Assert.NotNull(plan3);
        Assert.Equal("风车菊", plan3!.Stages[0].GroupName);
        Assert.Equal("stock", plan3.Stages[0].GoalMode);
        Assert.Equal(8, plan3.Stages[0].TargetItemCount);
    }

    // ==================== D04（P0-2 谁决定整单完成）：两组逆序多段实验（5/5→2/5 与 2/5→5/5）均报全段明细+缺口3且倒计时为 0；全 5/5 才允许倒计时且重放幂等 ====================
    [Theory]
    [InlineData(5, "achieved", 2, "partial", "order_A_5_then_2")]
    [InlineData(2, "partial", 5, "achieved", "order_B_2_then_5")]
    public async Task D04_MultiStageOrderInvariance_PartialInEitherStage_ReportsBothAndNeverStartsHibernateCountdown(
        int shroomGained, string shroomStatus, int asterGained, string asterStatus, string runTag)
    {
        var (monitor, orch, cmd, ops, _, _, _) = BuildFullStack();

        WriteTodayLog("""
            [11:00:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [11:00:01.000] [INF] [HUD_SCHEDULER] STANDBY WAITING_FOR_REMOTE REASON="IDLE"
            """);
        WriteRuntimeState(new SchedulerRuntimeState { Mode = "standby", EngineRunId = runTag, QueueGeneration = "gen_" + runTag, StandbyOnComplete = true });
        monitor.PollOnce();

        // 1. 下达两段任务：“先刷慕风蘑菇5个，再刷风车菊5个”
        var dispatchReply = await cmd.ExecuteAsync("先刷慕风蘑菇5个，再刷风车菊5个", OperationSessionContext.QqPrivate("msg_" + runTag));
        Assert.Contains("#1", dispatchReply.Text);
        var op = ops.TryGetByNumber(1);
        Assert.NotNull(op);
        Assert.Equal(2, op!.Stages.Count);

        // 2. 引擎进入运行态，并预约完后休眠
        AppendTodayLog("\n[11:00:05.000] [INF] [HUD_SCHEDULER] STAGE 1/2 GROUP=\"慕风蘑菇\" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT=\"风车菊\" INTERRUPT=0\n");
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "running",
            EngineRunId = runTag,
            QueueGeneration = "gen_" + runTag,
            ActiveGroup = "慕风蘑菇",
            ActiveStageId = op.Stages[0].StageId
        });
        monitor.PollOnce();
        orch.SetPendingPowerAction(PostCompletionPowerAction.Hibernate, runTag);

        // 3. 引擎两段先后落盘结果（5/5 + 2/5 或 2/5 + 5/5）并进入待命
        var countdownTicks = new List<(PostCompletionPowerAction Action, int Sec)>();
        var alerts = new List<(string Text, string? OpId)>();
        monitor.PowerCountdownTicked += (act, sec) => { if (act != PostCompletionPowerAction.None && sec > 0) countdownTicks.Add((act, sec)); };
        monitor.AlertMessageForOperationRequested += (msg, _, opId) => alerts.Add((msg, opId));

        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "standby",
            EngineRunId = runTag,
            QueueGeneration = "gen_" + runTag,
            RecentGoalResults = new()
            {
                new GoalResultRecord
                {
                    OperationId = op.OperationId,
                    StageId = op.Stages[0].StageId,
                    GroupName = "慕风蘑菇",
                    ItemName = "慕风蘑菇",
                    GoalMode = "delta",
                    Status = shroomStatus,
                    BaselineCount = 10,
                    FinalCount = 10 + shroomGained,
                    GainedCount = shroomGained,
                    GoalCount = 5,
                    CompletedRuns = 1,
                    PlannedRuns = 1
                },
                new GoalResultRecord
                {
                    OperationId = op.OperationId,
                    StageId = op.Stages[1].StageId,
                    GroupName = "风车菊",
                    ItemName = "风车菊",
                    GoalMode = "delta",
                    Status = asterStatus,
                    BaselineCount = 20,
                    FinalCount = 20 + asterGained,
                    GainedCount = asterGained,
                    GoalCount = 5,
                    CompletedRuns = 1,
                    PlannedRuns = 1
                }
            }
        });
        AppendTodayLog("\n[11:08:00.000] [INF] [HUD_SCHEDULER] STANDBY WAITING_FOR_REMOTE REASON=\"GROUP_COMPLETED\"\n");
        monitor.PollOnce();

        // 重复 PollOnce（模拟重放回执）：绝不多发一次、绝不启动倒计时！
        monitor.PollOnce();

        // 验收：无论 5/5→2/5 还是 2/5→5/5，整单都必须是 Partial，绝不可开启休眠倒计时！
        Assert.Empty(countdownTicks);
        Assert.Equal(PostCompletionPowerAction.None, orch.PendingPowerAction);
        Assert.Single(alerts);
        Assert.Equal(op.OperationId, alerts[0].OpId);
        Assert.DoesNotContain("全部任务已完成", alerts[0].Text);
        Assert.Contains("慕风蘑菇", alerts[0].Text);
        Assert.Contains("风车菊", alerts[0].Text);

        // 手机「查结果」必须同时列出两种材料结果与缺口 3 个
        var queryReply = await cmd.ExecuteAsync("查结果", OperationSessionContext.QqPrivate("msg_q_" + runTag));
        Assert.Contains("慕风蘑菇", queryReply.Text);
        Assert.Contains("风车菊", queryReply.Text);
        Assert.Contains("5/5", queryReply.Text);
        Assert.Contains("2/5", queryReply.Text);
        Assert.Contains("还差 3 个", queryReply.Text);
    }

    [Fact]
    public async Task D04b_MultiStageAllAchieved_StartsHibernateCountdownOnce_AndReplayIdempotent()
    {
        var (monitor, orch, cmd, ops, _, _, _) = BuildFullStack();

        WriteTodayLog("""
            [11:00:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [11:00:01.000] [INF] [HUD_SCHEDULER] STANDBY WAITING_FOR_REMOTE REASON="IDLE"
            """);
        WriteRuntimeState(new SchedulerRuntimeState { Mode = "standby", EngineRunId = "run_all_ok", QueueGeneration = "gen_all_ok", StandbyOnComplete = true });
        monitor.PollOnce();

        await cmd.ExecuteAsync("先刷慕风蘑菇5个，再刷风车菊5个", OperationSessionContext.QqPrivate("msg_ok_1"));
        var op = ops.TryGetByNumber(1)!;

        AppendTodayLog("\n[11:00:05.000] [INF] [HUD_SCHEDULER] STAGE 1/2 GROUP=\"慕风蘑菇\" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT=\"风车菊\" INTERRUPT=0\n");
        WriteRuntimeState(new SchedulerRuntimeState { Mode = "running", EngineRunId = "run_all_ok", QueueGeneration = "gen_all_ok", ActiveStageId = op.Stages[0].StageId });
        monitor.PollOnce();
        orch.SetPendingPowerAction(PostCompletionPowerAction.Hibernate, "run_all_ok");

        int alertCount = 0;
        var countdownActions = new List<PostCompletionPowerAction>();
        monitor.AlertMessageForOperationRequested += (_, _, _) => alertCount++;
        monitor.PowerCountdownTicked += (act, sec) => { if (act != PostCompletionPowerAction.None && sec > 0) countdownActions.Add(act); };

        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "standby",
            EngineRunId = "run_all_ok",
            QueueGeneration = "gen_all_ok",
            RecentGoalResults = new()
            {
                new GoalResultRecord { OperationId = op.OperationId, StageId = op.Stages[0].StageId, GroupName = "慕风蘑菇", ItemName = "慕风蘑菇", GoalMode = "delta", Status = "achieved", GainedCount = 5, GoalCount = 5 },
                new GoalResultRecord { OperationId = op.OperationId, StageId = op.Stages[1].StageId, GroupName = "风车菊", ItemName = "风车菊", GoalMode = "delta", Status = "achieved", GainedCount = 5, GoalCount = 5 }
            }
        });
        AppendTodayLog("\n[11:10:00.000] [INF] [HUD_SCHEDULER] STANDBY WAITING_FOR_REMOTE REASON=\"GROUP_COMPLETED\"\n");
        monitor.PollOnce();

        Assert.Equal(1, alertCount);
        Assert.Contains(PostCompletionPowerAction.Hibernate, countdownActions);

        // 取消倒计时后重放同一次终态快照：绝不重复触发通知或二次倒计时
        monitor.CancelPendingPowerCountdown();
        monitor.PollOnce();
        Assert.Equal(1, alertCount);
    }

    // ==================== D05（P1 中途改单三态验证）：待运行、运行中、已结束三次发“第二项只采2个，其他都按原来的” ====================
    [Fact]
    public async Task D05_ModifySecondStage_AcrossQueued_Running_And_Completed_States()
    {
        var (monitor, _, cmd, ops, _, _, _) = BuildFullStack();

        WriteTodayLog("""
            [12:00:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [12:00:01.000] [INF] [HUD_SCHEDULER] STANDBY WAITING_FOR_REMOTE REASON="IDLE"
            """);
        WriteRuntimeState(new SchedulerRuntimeState { Mode = "standby", EngineRunId = "run_mod", QueueGeneration = "gen_mod", StandbyOnComplete = true });
        monitor.PollOnce();

        await cmd.ExecuteAsync("先刷慕风蘑菇5个，再刷风车菊5个", OperationSessionContext.QqPrivate("msg_mod_init"));
        var op = ops.TryGetByNumber(1)!;
        string s1 = op.Stages[0].StageId;
        string s2 = op.Stages[1].StageId;

        // 态 1：第 1 项正在运行、第 2 项待运行 -> 发送“第二项只采2个，其他都按原来的” -> 下发 UPDATE_QUEUED_STAGE 且第 1 项保持 5 不变
        AppendTodayLog("\n[12:00:05.000] [INF] [HUD_SCHEDULER] STAGE 1/2 GROUP=\"慕风蘑菇\" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT=\"风车菊\" INTERRUPT=0\n");
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "running",
            EngineRunId = "run_mod",
            QueueGeneration = "gen_mod",
            ActiveGroup = "慕风蘑菇",
            ActiveStageId = s1,
            QueuedGroups = new() { "风车菊" },
            QueuedStageIds = new() { s2 }
        });
        monitor.PollOnce();

        var rQueued = await cmd.ExecuteAsync("第二项只采2个，其他都按原来的", OperationSessionContext.QqPrivate("msg_mod_1"));
        Assert.Contains("待运行", rQueued.Text);
        Assert.Contains("风车菊", rQueued.Text);
        Assert.Contains("其余阶段全部按原计划保留", rQueued.Text);
        Assert.DoesNotContain("StageId=", rQueued.Text); // 证据 8：不对普通玩家暴露内部 StageId
        var qDoc1 = ReadDeployedCommandQueue();
        var qCmd1 = Assert.Single(qDoc1.Commands, c => c.Type == "UPDATE_QUEUED_STAGE" && c.StageId == s2 && c.TargetItemCount == 2);
        // 证据 8：收到引擎 applied ACK 前，任务卡先标 PendingEngineAck 且目标保持原值 5，绝不抢跑谎称已生效！
        Assert.Equal(5, ops.TryGetByNumber(1)!.Stages[0].GoalTargetCount);
        Assert.Equal(5, ops.TryGetByNumber(1)!.Stages[1].GoalTargetCount);
        Assert.Equal(StageModifyState.PendingEngineAck, ops.TryGetByNumber(1)!.Stages[1].ModifyState);

        // 引擎回传 UPDATE_QUEUED_STAGE applied ACK -> 任务卡正式改写为 2 且追问「改好了没？」回报已生效！
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "running",
            EngineRunId = "run_mod",
            QueueGeneration = "gen_mod",
            ActiveGroup = "慕风蘑菇",
            ActiveStageId = s1,
            QueuedGroups = new() { "风车菊" },
            QueuedStageIds = new() { s2 },
            LastHandledCmdSeq = qCmd1.Seq,
            RecentCommandAcks = new()
            {
                new CommandAckRecord { Seq = qCmd1.Seq, Type = "UPDATE_QUEUED_STAGE", QueueGeneration = qDoc1.QueueGeneration, Status = "applied", Reason = "updated_queued_stage" }
            }
        });
        monitor.PollOnce();
        Assert.Equal(2, ops.TryGetByNumber(1)!.Stages[1].GoalTargetCount);
        Assert.Equal(StageModifyState.Applied, ops.TryGetByNumber(1)!.Stages[1].ModifyState);
        var rCheckMod1 = await cmd.ExecuteAsync("改好了没？", OperationSessionContext.QqPrivate("msg_mod_check_1"));
        Assert.Contains("已生效", rCheckMod1.Text);
        Assert.Contains("5 → 2", rCheckMod1.Text);

        // 态 2：第 2 项已进入运行中 -> 再次发送“第二项只采3个，其他都按原来的” -> 下发 UPDATE_ACTIVE_STAGE，等引擎 ACK 后正式变为 3
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "running",
            EngineRunId = "run_mod",
            QueueGeneration = "gen_mod",
            ActiveGroup = "风车菊",
            ActiveStageId = s2,
            QueuedGroups = new(),
            QueuedStageIds = new(),
            LastHandledCmdSeq = qCmd1.Seq
        });
        monitor.PollOnce();

        var rRunning = await cmd.ExecuteAsync("第二项只采3个，其他都按原来的", OperationSessionContext.QqPrivate("msg_mod_2"));
        Assert.Contains("正在运行", rRunning.Text);
        Assert.Contains("已采部分保留", rRunning.Text);
        Assert.DoesNotContain("StageId=", rRunning.Text);
        var qDoc2 = ReadDeployedCommandQueue();
        var qCmd2 = Assert.Single(qDoc2.Commands, c => c.Type == "UPDATE_ACTIVE_STAGE" && c.StageId == s2 && c.TargetItemCount == 3);
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "running",
            EngineRunId = "run_mod",
            QueueGeneration = "gen_mod",
            ActiveGroup = "风车菊",
            ActiveStageId = s2,
            QueuedGroups = new(),
            QueuedStageIds = new(),
            LastHandledCmdSeq = qCmd2.Seq,
            RecentCommandAcks = new()
            {
                new CommandAckRecord { Seq = qCmd2.Seq, Type = "UPDATE_ACTIVE_STAGE", QueueGeneration = qDoc2.QueueGeneration, Status = "applied", Reason = "updated_active_stage" }
            }
        });
        monitor.PollOnce();
        Assert.Equal(3, ops.TryGetByNumber(1)!.Stages[1].GoalTargetCount);

        // 态 3：第 2 项已经完成 -> 再次发送修改 -> 诚实报告既成事实，绝不假装撤销或再发引擎修改命令！
        int cmdCountBefore = ReadDeployedCommandQueue().Commands.Count;
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "standby",
            EngineRunId = "run_mod",
            QueueGeneration = "gen_mod",
            RecentGoalResults = new()
            {
                new GoalResultRecord { OperationId = op.OperationId, StageId = s1, GroupName = "慕风蘑菇", ItemName = "慕风蘑菇", GoalMode = "delta", Status = "achieved", GainedCount = 5, GoalCount = 5 },
                new GoalResultRecord { OperationId = op.OperationId, StageId = s2, GroupName = "风车菊", ItemName = "风车菊", GoalMode = "delta", Status = "achieved", GainedCount = 3, GoalCount = 3 }
            }
        });
        AppendTodayLog("\n[12:10:00.000] [INF] [HUD_SCHEDULER] STANDBY WAITING_FOR_REMOTE REASON=\"GROUP_COMPLETED\"\n");
        monitor.PollOnce();

        var rDone = await cmd.ExecuteAsync("第二项只采1个，其他都按原来的", OperationSessionContext.QqPrivate("msg_mod_3"));
        Assert.Contains("已经结束", rDone.Text);
        Assert.Contains("无法撤销", rDone.Text);
        Assert.Equal(cmdCountBefore, ReadDeployedCommandQueue().Commands.Count);
    }

    // ==================== D06（P1 账号隔离 + 晚到证据更正 + 简版保留投递状态 + 生产受控原生接力 + A02 普通组排队防打断） ====================
    [Fact]
    public async Task D06_AccountIsolation_LateEvidenceCorrection_CompactDeliveryFlag_ProductionFollowUp_And_NormalGroupGuard()
    {
        var (monitor, orch, cmd, ops, driver, _, _) = BuildFullStack();

        // 1. 账号隔离：账号 A 有任务 #1，账号 B 查询绝不静默返回账号 A 的内容作为本号结果！
        var (opA, _) = ops.BeginOperation("FARM_START", "风车菊", OperationSessionContext.QqPrivate("mA1"), "uid:100001", "账号A", OperationGoalMode.DeltaCount, "风车菊", 5);
        ops.MarkDispatched(opA.OperationId, "gen_a", 0, "st_a1", "run_a", "sig_a", "running", OperationExecutionState.Running);
        ops.RecordDeliveryOutcome(opA.OperationId, OperationDeliveryState.FailedSavedLocally, "QQ额度用尽");

        // 简版摘要（首页/浮窗）也必须保留「QQ未送达(已存本机)」标记！
        string compactText = ops.TryGetByNumber(1)!.FormatPlayerSummary(includeDetails: false);
        Assert.Contains("QQ未送达(已存本机)", compactText);

        string reportForB = ops.QueryOperationReport(null, "uid:200002", "账号B");
        Assert.Contains("账号B", reportForB);
        Assert.Contains("暂无任务记录", reportForB);
        Assert.Contains("#1", reportForB); // 显式注明若需查看其他账号请发 #1

        // 2. 晚到证据更正：先把任务 #1 经启动对账标为 Unverified，随后晚到同号真实 achieved 证据 -> 自动更正为 Completed/Achieved 且不重派！
        ops.ReconcileOnStartup(_bgiRoot, new SessionSnapshot { Phase = SessionRunPhase.Idle, EngineRunId = "run_new_boot" });
        Assert.Equal(OperationGoalOutcome.Unverified, ops.TryGetByNumber(1)!.GoalOutcome);

        ops.SyncFromSnapshot(new SessionSnapshot
        {
            Phase = SessionRunPhase.StandbyReady,
            EngineRunId = "run_a",
            RecentGoalResults = new List<GoalResultRecord>
            {
                new GoalResultRecord
                {
                    OperationId = opA.OperationId,
                    StageId = "st_a1",
                    GroupName = "风车菊",
                    ItemName = "风车菊",
                    GoalMode = "delta",
                    Status = "achieved",
                    GainedCount = 5,
                    GoalCount = 5
                }
            }
        });
        var updatedA = ops.TryGetByNumber(1)!;
        Assert.Equal(OperationExecutionState.Completed, updatedA.ExecutionState);
        Assert.Equal(OperationGoalOutcome.Achieved, updatedA.GoalOutcome);
        Assert.Equal(5, updatedA.VerifiedDelta);

        // 3. 生产入口受控原生接力：QQ 自然语言直接登记「刷完接力原生配置组 原生JS收尾组」，父目标未达标(2/5)时自动取消接力不误跑！
        WriteTodayLog("""
            [13:00:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [13:00:01.000] [INF] [HUD_SCHEDULER] STANDBY WAITING_FOR_REMOTE REASON="IDLE"
            """);
        WriteRuntimeState(new SchedulerRuntimeState { Mode = "standby", EngineRunId = "run_fu", QueueGeneration = "gen_fu", StandbyOnComplete = true });
        monitor.PollOnce();

        var fuReply = await cmd.ExecuteAsync("刷 慕风蘑菇 5个，刷完接力原生配置组 原生JS收尾组", OperationSessionContext.QqPrivate("msg_fu_1"));
        Assert.Contains("已登记受控接力", fuReply.Text);
        Assert.Contains("原生JS收尾组", fuReply.Text);
        Assert.Equal(1, orch.PendingNativeFollowUpCount);
        var fuOp = ops.TryGetLatest()!;

        AppendTodayLog("\n[13:00:05.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP=\"慕风蘑菇\" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT=\"原地待命\" INTERRUPT=0\n");
        WriteRuntimeState(new SchedulerRuntimeState { Mode = "running", EngineRunId = "run_fu", QueueGeneration = "gen_fu", ActiveStageId = fuOp.Stages[0].StageId });
        monitor.PollOnce();

        int triggersBefore = driver.TriggeredGroups.Count;
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "standby",
            EngineRunId = "run_fu",
            QueueGeneration = "gen_fu",
            RecentGoalResults = new()
            {
                new GoalResultRecord { OperationId = fuOp.OperationId, StageId = fuOp.Stages[0].StageId, GroupName = "慕风蘑菇", ItemName = "慕风蘑菇", GoalMode = "delta", Status = "partial", GainedCount = 2, GoalCount = 5 }
            }
        });
        AppendTodayLog("\n[13:05:00.000] [INF] [HUD_SCHEDULER] STANDBY WAITING_FOR_REMOTE REASON=\"PARTIAL\"\n");
        monitor.PollOnce();

        Assert.Equal(0, orch.PendingNativeFollowUpCount); // 未达标必须取消待接力任务
        Assert.Equal(triggersBefore, driver.TriggeredGroups.Count); // 绝不能盲目拉起原生配置组！

        // 4. A02/A03 普通组排队防打断兜底：当前正在运行无法拆解路线的普通组「原生JS收尾组」时，请求“排队 风车菊”绝不能强停当前任务！
        WriteTodayLog("[13:10:00.000] [INF] 配置组 \"原生JS收尾组\" 加载完成，共1个脚本\n");
        WriteRuntimeState(new SchedulerRuntimeState { Mode = "idle", EngineRunId = "" });
        monitor.PollOnce();

        int cancelsBefore = driver.CancelCount;
        int triggersBefore2 = driver.TriggeredGroups.Count;
        var enqRes = await cmd.ExecuteAsync("排队 风车菊", OperationSessionContext.QqPrivate("msg_enq_guard"));
        Assert.Equal(cancelsBefore, driver.CancelCount);
        Assert.Equal(triggersBefore2, driver.TriggeredGroups.Count);
        Assert.Contains("安全拦截", enqRes.Text);
    }

    // ==================== D07（2026-12-02 实机 QQ 反馈闭环）：风车菊旧配置组含草神动作时无草神号自动切无草神路线 + 自动配采集队 + 缺纳西妲报错一票否决防误记冷却 + 化城郭神像防坠崖体检 ====================
    [Fact]
    public async Task D07_NoNahidaAutoFallbackFromNahidaScriptGroup_RejectsMissingNahidaErrors_And_CliffStatueCheck()
    {
        // 1. 构造与实机完全一致的风车菊双目录 + 旧草神配置组结构
        string asterRoot = Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "风车菊");
        foreach (string f in Directory.GetFiles(asterRoot, "*.json")) File.Delete(f);
        string noNahidaDir = Path.Combine(asterRoot, "无草神@柠檬茶叶&Tool_tingsu");
        string withNahidaDir = Path.Combine(asterRoot, "有草神效率路线@彩虹QQ人");
        Directory.CreateDirectory(noNahidaDir);
        Directory.CreateDirectory(withNahidaDir);
        File.WriteAllText(Path.Combine(noNahidaDir, "01-风车菊-星落湖.json"), """{ "positions": [ { "action": "" } ] }""", Encoding.UTF8);
        File.WriteAllText(Path.Combine(noNahidaDir, "02-风车菊-风起地.json"), """{ "positions": [ { "action": "" } ] }""", Encoding.UTF8);
        File.WriteAllText(Path.Combine(withNahidaDir, "01-风车菊-10个.json"), """{ "positions": [ { "action": "nahida_collect" } ] }""", Encoding.UTF8);

        // 旧配置组风车菊.json 勾的是有草神效率路线
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "ScriptGroup", "风车菊.json"), """
        {
          "name": "风车菊",
          "projects": [
            { "name": "01-风车菊-10个.json", "folderName": "地方特产\\蒙德\\风车菊\\有草神效率路线@彩虹QQ人", "type": "Pathing", "status": "Enabled" }
          ]
        }
        """, Encoding.UTF8);

        // 在 BetterGI config.json 中模拟悬崖边的“须弥·道成林”复活神像
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "config.json"), """
        {
          "hotKeyConfig": { "suspendHotkey": "F9", "suspendHotkeyType": "KeyboardMonitor", "cancelTaskHotkey": "F10", "cancelTaskHotkeyType": "KeyboardMonitor" },
          "tpConfig": { "reviveStatueOfTheSevenCountry": "须弥", "reviveStatueOfTheSevenArea": "道成林" }
        }
        """, Encoding.UTF8);

        var logger = new StructuredAuditLogger(_dataDir);
        var settings = new JsonSettingsStore(_dataDir, logger: logger);
        settings.Current.BgiRootPath = _bgiRoot;
        settings.Save();

        var catalog = new TargetCatalogProvider();
        var bridge = new SchedulerEngineBridge(_dataDir, catalog, logger);
        bridge.EnsureEngineDeployed(_bgiRoot);
        var ledgerStore = new JsonOperationLedgerStore(_dataDir, logger);
        var ops = new OperationCoordinatorService(ledgerStore, logger, bridge);
        var vault = new AccountVaultStore(_dataDir, logger);
        var cooldowns = new JsonCooldownStore(_dataDir);
        var accLedger = new AccountLedgerStore(_dataDir);
        var logReader = new BgiLogStreamReader(bridge);
        var source = new BetterGiSessionSource(logReader, accLedger);
        var driver = new MockDriver { BgiRootToTouchHeartbeat = _bgiRoot };
        var orch = new CommandOrchestrator(driver, bridge, catalog, vault, cooldowns, settings, logger, ops);
        var monitor = new SessionMonitorService(source, driver, orch, catalog, vault, cooldowns, settings, logger, () => _bgiRoot, bridge: bridge, operations: ops);
        var diag = new HealthDiagnosticsService(bridge, catalog, vault);
        var cmd = new NaturalLanguageCommander(orch, catalog, vault, cooldowns, settings, driver, diag, logger);

        // 引擎运行中，为当前活动账号配置「无草神 + 采集队=永冻队」后发「排队 风车菊」
        WriteTodayLog("""
            [12:54:19.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [12:54:20.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="丘丘人" LIMIT_MIN=0 ROUTES=2 OFFSET=0 NEXT="原地待命" INTERRUPT=0
            """);
        WriteRuntimeState(new SchedulerRuntimeState { Mode = "running", EngineRunId = "run_aster", QueueGeneration = "gen_aster", ActiveGroup = "丘丘人", ActiveStageId = "st_h1" });
        monitor.PollOnce();

        string activeAccKey = orch.CurrentSnapshot.CurrentAccount.AccountKey;
        var pref = settings.Current.GetOrCreateAccountPreference(activeAccKey);
        pref.HasNahida = false;
        pref.GatherPartyName = "永冻队";
        settings.Save();

        var reply = await cmd.ExecuteAsync("排队 风车菊", OperationSessionContext.QqPrivate("msg_aster_1"));
        Assert.DoesNotContain("仅收录了草神专属路线", reply.Text);
        Assert.Contains("风车菊→永冻队", reply.Text);

        // 核实写入引擎命令队列的真实路线是无草神版（2条），而非旧配置组的草神路线！
        string qJson = File.ReadAllText(Path.Combine(SchedulerEngineBridge.GetJsDir(_bgiRoot), "command_queue.json"), Encoding.UTF8);
        Assert.Contains("无草神@柠檬茶叶&Tool_tingsu", qJson);
        Assert.DoesNotContain("有草神效率路线@彩虹QQ人", qJson);

        // 2. 模拟 BetterGI 报错缺少纳西妲后误输出 GROUP_COMPLETED -> 必须一票否决，严禁记入 48h 冷却！
        var alerts = new List<string>();
        monitor.AlertMessageGenerated += m => alerts.Add(m);
        AppendTodayLog("""
            [15:28:52.627] [INF] [HUD_SCHEDULER] STAGE 2/2 GROUP="风车菊" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT="原地待命" INTERRUPT=0
            [15:28:52.633] [INF] [HUD_SCHEDULER] ROUTE 1/1 GROUP="风车菊"
            [15:28:52.685] [ERR] 此路径存在纳西妲收集动作，队伍中没有纳西妲角色，无法执行此路径！
            [15:28:52.888] [INF] [HUD_SCHEDULER] GROUP_COMPLETED GROUP="风车菊"
            """);
        monitor.PollOnce();

        Assert.Contains(alerts, a => a.Contains("并未完整刷完") && a.Contains("纳西妲"));
        var cdCheck = cooldowns.CheckCooldown(orch.CurrentSnapshot.CurrentAccount.AccountKey, "风车菊", "地方特产");
        Assert.False(cdCheck.IsOnCooldown, "路线因缺少纳西妲无法执行时绝不能误记 48h 冷却！");

        // 3. 核实体检服务识别须弥·道成林悬崖神像预警，改为蒙德·星落湖后通过！
        var checksWarn = diag.RunFullCheck(orch.CurrentSnapshot);
        var statueWarn = checksWarn.First(c => c.Id == "revive_statue_safety");
        Assert.False(statueWarn.IsHealthy);
        Assert.Contains("道成林", statueWarn.Detail);

        File.WriteAllText(Path.Combine(_bgiRoot, "User", "config.json"), """
        {
          "hotKeyConfig": { "suspendHotkey": "F9", "suspendHotkeyType": "KeyboardMonitor", "cancelTaskHotkey": "F10", "cancelTaskHotkeyType": "KeyboardMonitor" },
          "tpConfig": { "reviveStatueOfTheSevenCountry": "蒙德", "reviveStatueOfTheSevenArea": "坠星山谷" }
        }
        """, Encoding.UTF8);
        var checksOk = diag.RunFullCheck(orch.CurrentSnapshot);
        Assert.True(checksOk.First(c => c.Id == "revive_statue_safety").IsHealthy);
    }
}
