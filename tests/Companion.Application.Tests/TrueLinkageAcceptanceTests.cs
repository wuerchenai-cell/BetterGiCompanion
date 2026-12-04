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
using Companion.Bot.QQ;
using Companion.Core.Accounts;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Knowledge;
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
/// 最终版“真正跨端联动 + 五组离线实验 + 实机 7 大 Bug”端到端发版验收测试集
/// </summary>
public sealed class TrueLinkageAcceptanceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bgiRoot;
    private readonly string _dataDir;

    public TrueLinkageAcceptanceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "BgiTrueLinkage_" + Guid.NewGuid().ToString("N")[..10]);
        _bgiRoot = Path.Combine(_tempRoot, "BetterGI");
        _dataDir = Path.Combine(_tempRoot, "Data");
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "log"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "ScriptGroup"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "慕风蘑菇"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "风车菊"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "丘丘人"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "遗迹机兵"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "野伏众"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "矿物", "石珀"));
        Directory.CreateDirectory(_dataDir);

        File.WriteAllText(Path.Combine(_bgiRoot, "BetterGI.exe"), "mock");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "慕风蘑菇", "m1.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "风车菊", "w1.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "丘丘人", "h1.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "遗迹机兵", "r1.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "野伏众", "y1.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "矿物", "石珀", "c1.json"), "{}");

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

    private void WriteTodayLog(string content)
    {
        string p = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.WriteAllText(p, content, Encoding.UTF8);
    }

    private void AppendTodayLog(string content)
    {
        string p = BgiLogStreamReader.GetTodayLogPath(_bgiRoot);
        File.AppendAllText(p, content, Encoding.UTF8);
    }

    private void WriteRuntimeState(SchedulerRuntimeState state)
    {
        string jsDir = SchedulerEngineBridge.GetJsDir(_bgiRoot);
        Directory.CreateDirectory(jsDir);
        if (state.UpdatedAtUtcMs == 0) state.UpdatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string json = JsonSerializer.Serialize(state, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });
        File.WriteAllText(Path.Combine(jsDir, "runtime_state.json"), json, Encoding.UTF8);
    }

    private sealed class MockDriver : IBgiAutomationDriver
    {
        public bool BgiRunning { get; set; } = true;
        public bool GenshinRunning { get; set; } = true;
        public int SuspendCount { get; private set; }
        public int CancelCount { get; private set; }
        public List<string> TriggeredGroups { get; } = new();
        public List<PostCompletionPowerAction> PowerActions { get; } = new();
        public string BgiRootToTouchHeartbeat { get; set; } = string.Empty;

        public bool IsBgiProcessRunning() => BgiRunning;
        public bool IsGenshinProcessRunning() => GenshinRunning;
        public bool TryGetActiveChildSessionId(bool preferChildHint, out uint childSessionId) { childSessionId = 0; return false; }

        public Task<OperationResult> SendSuspendHotkeyAsync(string hotkey, string hotkeyType, bool isChildSession, IntPtr hudHwnd)
        {
            SuspendCount++;
            return Task.FromResult(OperationResult.Success("F9 sent"));
        }

        public Task<OperationResult> SendReliableCancelHotkeyAsync(SessionSnapshot currentState, IntPtr hudHwnd)
        {
            CancelCount++;
            return Task.FromResult(OperationResult.Success("F10 sent"));
        }

        public Task<OperationResult<string>> TriggerGroupOrOneDragonAsync(string bgiRoot, bool isOneDragon, string targetName, bool preferChildSession)
        {
            TriggeredGroups.Add(targetName);
            if (!string.IsNullOrEmpty(BgiRootToTouchHeartbeat))
            {
                string rt = Path.Combine(SchedulerEngineBridge.GetJsDir(BgiRootToTouchHeartbeat), "runtime_state.json");
                Directory.CreateDirectory(Path.GetDirectoryName(rt)!);
                File.WriteAllText(rt, JsonSerializer.Serialize(new { mode = "running", engineRunId = "run_live_1", updatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }));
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

    private (SessionMonitorService Monitor, CommandOrchestrator Orch, NaturalLanguageCommander Cmd, OperationCoordinatorService Ops, MockDriver Driver, JsonSettingsStore Settings, SchedulerEngineBridge Bridge, TargetCatalogProvider Catalog) BuildFullStack()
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
        return (monitor, orch, cmd, ops, driver, settings, bridge, catalog);
    }

    // ==================== 验收 1：跨端完整产品闭环（QQ发“再采5个”得短号 -> 双端并发幂等暂停 -> 引擎报2/5部分完成 -> QQ未送达存本机 -> 手机查“刚才那条”） ====================
    [Fact]
    public async Task T01_EndToEnd_CollectDeltaGoal_IdempotentPause_PartialResult_AndOfflineQueryBack()
    {
        var (monitor, orch, cmd, ops, driver, _, _, _) = BuildFullStack();

        // 引擎处于原地待命
        WriteTodayLog("""
            [10:00:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [10:00:01.000] [INF] [HUD_SCHEDULER] STANDBY WAITING_FOR_REMOTE REASON="IDLE"
            """);
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "standby",
            EngineRunId = "run_01",
            QueueGeneration = "gen_01",
            StandbyOnComplete = true
        });
        monitor.PollOnce();

        // 1. 玩家在 QQ 私聊发「帮我再采 5 个 慕风蘑菇」
        var qqSession = OperationSessionContext.QqPrivate("msg_c2c_1001");
        var reply = await cmd.ExecuteAsync("帮我再采 5 个 慕风蘑菇", qqSession);
        Assert.Contains("#1", reply.Text);
        Assert.Contains("慕风蘑菇", reply.Text);

        var op = ops.TryGetByNumber(1);
        Assert.NotNull(op);
        Assert.Equal(OperationGoalMode.DeltaCount, op!.GoalMode);
        Assert.Equal(5, op.GoalTargetCount);

        // 同一 msg_id 重投必须幂等拦截，绝不二次下发！
        var dupReply = await cmd.ExecuteAsync("帮我再采 5 个 慕风蘑菇", qqSession);
        Assert.Contains("已登记为任务 #1", dupReply.Text);

        // 2. 引擎进入运行态后，QQ 与浮窗同时/连发两次暂停 -> 必须至多发送 1 次 F9（跨端 02 幂等 + 去抖）！
        AppendTodayLog("\n[10:00:10.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP=\"慕风蘑菇\" LIMIT_MIN=0 ROUTES=2 OFFSET=0 NEXT=\"原地待命\" INTERRUPT=0\n");
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "running",
            EngineRunId = "run_01",
            QueueGeneration = "gen_01",
            ActiveGroup = "慕风蘑菇",
            ActiveStageId = op.StageId
        });
        monitor.PollOnce();

        var p1 = await orch.SetPauseStateAsync(true, "QQ私聊");
        var p2 = await orch.SetPauseStateAsync(true, "游戏浮窗");
        Assert.True(p1.Ok);
        Assert.True(p2.Ok);
        Assert.Equal(1, driver.SuspendCount);

        // 3. 引擎跑完全部路线但实际只净增 2/5 -> 写入 partial GoalResult，同时模拟 QQ 推送失败仅存本机
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "standby",
            EngineRunId = "run_01",
            QueueGeneration = "gen_01",
            RecentGoalResults = new()
            {
                new GoalResultRecord
                {
                    OperationId = op.OperationId,
                    StageId = op.StageId,
                    GroupName = "慕风蘑菇",
                    ItemName = "慕风蘑菇",
                    GoalMode = "delta",
                    Status = "partial",
                    BaselineCount = 10,
                    FinalCount = 12,
                    GainedCount = 2,
                    GoalCount = 5,
                    CompletedRuns = 2,
                    PlannedRuns = 2,
                    Reason = "routes_exhausted_short_of_goal"
                }
            }
        });
        AppendTodayLog("[10:05:00.000] [INF] [HUD_SCHEDULER] STANDBY WAITING_FOR_REMOTE REASON=\"PARTIAL\"\n");

        var emittedAlerts = new List<string>();
        monitor.AlertMessageGenerated += m => emittedAlerts.Add(m);
        monitor.PollOnce();

        // 推送记录为平台失败存本机
        ops.RecordDeliveryOutcome(op.OperationId, OperationDeliveryState.FailedSavedLocally, "QQ 主动推送额度受限，结果已保存本机");

        // 4. 主人回到手机发「刚才那条」与「#1」-> 精准回答四问！
        var queryReply = await cmd.ExecuteAsync("刚才那条", OperationSessionContext.QqPrivate("msg_c2c_1002"));
        Assert.Contains("#1", queryReply.Text);
        Assert.Contains("2/5", queryReply.Text);
        Assert.Contains("还差 3 个", queryReply.Text);
        Assert.Contains("QQ未送达(已存本机)", queryReply.Text);

        var byNumReply = await cmd.ExecuteAsync("#1", OperationSessionContext.QqPrivate("msg_c2c_1003"));
        Assert.Contains("2/5", byNumReply.Text);
        Assert.Contains("还差 3 个", byNumReply.Text);

        // 监控器播报绝不能谎报“任务已完成”，必须写“部分完成”与差额！
        Assert.Contains(emittedAlerts, a => a.Contains("部分完成") || a.Contains("部分达成"));
    }

    // ==================== 验收 2：实验③④⑤ C# 协调层闭环（无法核实 / 秘境拦截防烧树脂 / 换队失败绝不写 applied + 跳过误关机） ====================
    [Fact]
    public void T02_Experiments345_Unverified_DomainGuard_SwitchPartyFail_NeverAutoShutdown()
    {
        var (monitor, orch, _, ops, _, _, _, _) = BuildFullStack();

        WriteTodayLog("""
            [11:00:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [11:00:01.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="石珀" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT="原地待命" INTERRUPT=0
            """);
        WriteRuntimeState(new SchedulerRuntimeState { Mode = "running", EngineRunId = "run_e", QueueGeneration = "gen_e" });
        monitor.PollOnce();

        // 预约了完后关机，但随后任务以 unverified 结束 -> 严禁启动 30 秒关机倒计时！
        orch.SetPendingPowerAction(PostCompletionPowerAction.Shutdown, "run_e");

        var (opUnv, _) = ops.BeginOperation("FARM_START", "石珀", OperationSessionContext.QqPrivate(), "uid:1001", "主号", OperationGoalMode.DeltaCount, "石珀", 5);
        ops.MarkDispatched(opUnv.OperationId, "gen_e", 0, "st_unv", "run_e", "sig", "running", OperationExecutionState.Running);

        var (opDom, _) = ops.BeginOperation("FARM_START", "塞西莉亚苗圃", OperationSessionContext.QqPrivate(), "uid:1001", "主号", OperationGoalMode.RunCount, "塞西莉亚苗圃", 4, 4);
        ops.MarkDispatched(opDom.OperationId, "gen_e", 0, "st_dom", "run_e", "sig2", "running", OperationExecutionState.Running);

        var (opSw, _) = ops.BeginOperation("SWITCH_PARTY", "切换队伍【错队】", OperationSessionContext.QqPrivate(), "uid:1001", "主号");
        ops.MarkDispatched(opSw.OperationId, "gen_e", 7, "", "run_e", "sw", "queued");

        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "standby",
            EngineRunId = "run_e",
            QueueGeneration = "gen_e",
            LastHandledCmdSeq = 7,
            RecentCommandAcks = new()
            {
                new CommandAckRecord { QueueGeneration = "gen_e", Seq = 7, Type = "SWITCH_PARTY", Status = "failed", Reason = "party_not_found" }
            },
            RecentGoalResults = new()
            {
                new GoalResultRecord { OperationId = opUnv.OperationId, StageId = "st_unv", GroupName = "石珀", ItemName = "石珀", GoalMode = "delta", Status = "unverified", GoalCount = 5, Reason = "INVENTORY_UNAVAILABLE" },
                new GoalResultRecord { OperationId = opDom.OperationId, StageId = "st_dom", GroupName = "塞西莉亚苗圃", GoalMode = "runs", Status = "failed", GoalCount = 4, Reason = "HOST_LACKS_PARAM_DOMAIN" }
            }
        });
        AppendTodayLog("[11:05:00.000] [INF] [HUD_SCHEDULER] STANDBY WAITING_FOR_REMOTE REASON=\"UNVERIFIED\"\n");
        monitor.PollOnce();

        Assert.Null(monitor.PowerCountdownDeadline); // 未核实/失败绝不关机！
        Assert.Equal(OperationGoalOutcome.Unverified, ops.TryGetByNumber(opUnv.ShortNumber)!.GoalOutcome);
        Assert.Equal(OperationGoalOutcome.Failed, ops.TryGetByNumber(opDom.ShortNumber)!.GoalOutcome);
        Assert.Contains("保护树脂", ops.TryGetByNumber(opDom.ShortNumber)!.FailureReason);
        Assert.Equal(OperationExecutionState.Failed, ops.TryGetByNumber(opSw.ShortNumber)!.ExecutionState);
    }

    // ==================== 验收 3：跨端 03 队列快照绑定防误删（队首前移后删旧序号 2 精准删 B，绝不误删 C） ====================
    [Fact]
    public async Task T03_QueuePresentationBinding_PreventsWrongRemovalAfterQueueAdvances()
    {
        var (monitor, _, cmd, _, _, _, bridge, _) = BuildFullStack();

        WriteTodayLog("""
            [12:00:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [12:00:01.000] [INF] [HUD_SCHEDULER] STAGE 1/4 GROUP="正在跑" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT="A" INTERRUPT=0
            """);
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "running",
            EngineRunId = "run_q",
            QueueGeneration = "gen_q",
            ActiveGroup = "正在跑",
            ActiveStageId = "st_run",
            QueuedGroups = new() { "任务A", "任务B", "任务C" },
            QueuedStageIds = new() { "st_a", "st_b", "st_c" }
        });
        monitor.PollOnce();

        var session = OperationSessionContext.QqPrivate("msg_q1");
        var listReply = await cmd.ExecuteAsync("查队列", session);
        Assert.Contains("1. 任务A", listReply.Text);
        Assert.Contains("2. 任务B", listReply.Text);
        Assert.Contains("3. 任务C", listReply.Text);

        // 此时任务A 已出队开始执行，队列前移为 [1:任务B(st_b), 2:任务C(st_c)]
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "running",
            EngineRunId = "run_q",
            QueueGeneration = "gen_q",
            ActiveGroup = "任务A",
            ActiveStageId = "st_a",
            QueuedGroups = new() { "任务B", "任务C" },
            QueuedStageIds = new() { "st_b", "st_c" }
        });
        monitor.PollOnce();

        // 玩家看旧消息发「删排队 2」（本意是删 任务B）-> 必须精准锁定 st_b，绝不误删 任务C！
        var rmReply = await cmd.ExecuteAsync("删排队 2", OperationSessionContext.QqPrivate("msg_q2"));
        Assert.Contains("任务B", rmReply.Text);
        Assert.Contains("st_b", rmReply.Text);

        var pending = bridge.ReadPendingCommands(_bgiRoot, 0);
        Assert.Single(pending);
        Assert.Equal("REMOVE_QUEUE_AT", pending[0].Type);

        // 现在任务B 也离队只剩任务C，再次按旧消息发「删排队 2」-> 必须被拦截并提示刷新，绝不误删任务C！
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "running",
            EngineRunId = "run_q",
            QueueGeneration = "gen_q",
            ActiveGroup = "任务B",
            ActiveStageId = "st_b",
            QueuedGroups = new() { "任务C" },
            QueuedStageIds = new() { "st_c" }
        });
        monitor.PollOnce();

        var staleRm = await cmd.ExecuteAsync("删排队 2", OperationSessionContext.QqPrivate("msg_q3"));
        Assert.Contains("任务B", staleRm.Text);
        Assert.Contains("已拦截", staleRm.Text);
    }

    // ==================== 验收 4：跨端 04 三会话待确认草案完全隔离 + 切号后旧草案自动作废 ====================
    [Fact]
    public async Task T04_SessionIsolatedPendingDrafts_NeverCrossConfirmAcrossChannelsOrAccounts()
    {
        var (monitor, _, cmd, _, _, _, bridge, _) = BuildFullStack();

        WriteTodayLog("""
            [13:00:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [13:00:01.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="丘丘人" LIMIT_MIN=0 ROUTES=2 OFFSET=0 NEXT="原地待命" INTERRUPT=0
            """);
        WriteRuntimeState(new SchedulerRuntimeState { Mode = "running", EngineRunId = "run_iso", QueueGeneration = "gen_iso", ActiveGroup = "丘丘人" });
        monitor.PollOnce();

        // 1. QQ 私聊发「刷 慕风蘑菇」-> 触发防冲撞待确认（保存在 qq:c2c 会话内）
        var c2cDraft = await cmd.ExecuteAsync("刷 慕风蘑菇", OperationSessionContext.QqPrivate("m1"));
        Assert.Contains("防冲撞保护", c2cDraft.Text);

        // 2. 在 QQ 群聊发「1」-> 群聊没有待确认草案，绝不能误确认私聊的草案，且队列保持为空！
        var grpReply = await cmd.ExecuteAsync("1", OperationSessionContext.QqGroup("grp_999", "m2"));
        Assert.Contains("未识别该指令", grpReply.Text);
        Assert.Empty(bridge.ReadPendingCommands(_bgiRoot, 0));

        // 3. 在主控台发「确认」-> 主控台也没有待确认草案，绝不能误确认私聊的草案，且队列保持为空！
        var deskReply = await cmd.ExecuteAsync("确认", OperationSessionContext.DesktopStudio);
        Assert.Empty(bridge.ReadPendingCommands(_bgiRoot, 0));

        // 4. 回到 QQ 私聊发「1」-> 正常只确认私聊自己的草案并真实入队！
        var c2cConfirm = await cmd.ExecuteAsync("1", OperationSessionContext.QqPrivate("m3"));
        Assert.Contains("慕风蘑菇", c2cConfirm.Text);
        Assert.Contains("后续排队", c2cConfirm.Text);
        Assert.Single(bridge.ReadPendingCommands(_bgiRoot, 0));
    }

    // ==================== 验收 5：跨端 06 队列换代跨代比较 + 实机 Bug #1a 冷部署清空旧队列防串切 ====================
    [Fact]
    public void T05_QueueGenerationWatermark_AndColdDeployClearsStaleCommands()
    {
        var (_, _, _, _, _, _, bridge, _) = BuildFullStack();

        // 旧代 gen_old 水位 90，新代 gen_new 命令 seq=1 -> 必须仍判定为待消费！
        Assert.True(QueueWatermarkComparer.IsCommandPending("gen_new", 1, "gen_old", 90));
        // 同代 gen_new 水位 1 -> 已消费
        Assert.False(QueueWatermarkComparer.IsCommandPending("gen_new", 1, "gen_new", 1));

        // 实机 Bug #1a：先往旧队列写一条遗留的 SWITCH_PARTY 挖矿队
        var enq = bridge.EnqueueCommandDetailed(_bgiRoot, new Dictionary<string, object> { ["type"] = "SWITCH_PARTY", ["partyName"] = "挖矿队" });
        Assert.True(enq.Ok);
        string oldGen = enq.Data.QueueGeneration;
        Assert.Single(bridge.ReadPendingCommands(_bgiRoot, 0, oldGen));

        // 新冷部署一个「丘丘人」计划 -> 自动推进 queueGeneration 并清空残余旧命令，绝不会开丘丘人时诈尸切挖矿队！
        var dep = bridge.SaveAndDeployPlan(_bgiRoot, new FarmPlan
        {
            Stages = new() { new FarmStage { GroupName = "丘丘人", SourceKey = "catalog:敌人与魔物\\丘丘人", TaskKind = FarmTaskKinds.Pathing } }
        });
        Assert.True(dep.Ok);
        Assert.Empty(bridge.ReadPendingCommands(_bgiRoot, 0));

        // 在新代下发 seq=1，即使旧镜像 runtimeQueueGeneration 还停在 oldGen 且 lastHandledSeq=90，仍能看见并撤回！
        var enqNew = bridge.EnqueueCommandDetailed(_bgiRoot, new Dictionary<string, object> { ["type"] = "CLEAR_QUEUE" });
        Assert.True(enqNew.Ok);
        Assert.NotEqual(oldGen, enqNew.Data.QueueGeneration);
        Assert.Single(bridge.ReadPendingCommands(_bgiRoot, 90, oldGen));
    }

    // ==================== 验收 6：跨端 07 跨服目标账号统一武器计划 + 跨端 09 图文四格独立回执 ====================
    [Fact]
    public void T06_CrossRegionWeaponPlanConsistency_AndImageDeliveryMatrix()
    {
        var (_, _, _, _, _, settings, _, catalog) = BuildFullStack();

        settings.Current.GetOrCreateAccountPreference("uid:cn_1").ServerRegion = "CN";
        settings.Current.GetOrCreateAccountPreference("uid:us_1").ServerRegion = "America";

        // 选一个 UTC 时刻：2026-12-01 21:00 UTC -> CN(UTC+8) = 周三 05:00（已过 4:00 换日 = 周三），America(UTC-5) = 周二 16:00（= 周二）
        var utcMoment = new DateTime(2026, 12, 1, 21, 0, 0, DateTimeKind.Utc);

        var tuesdayWp = WeaponMaterialCatalog.All.First(w =>
        {
            var (_, _, openUs, _) = GenshinKnowledgeGraph.ResolveDomain(w.DomainBook, utcMoment, "America", false);
            var (_, _, openCn, _) = GenshinKnowledgeGraph.ResolveDomain(w.DomainBook, utcMoment, "CN", false);
            return openUs != openCn;
        });

        var stagesCn = CommandOrchestrator.BuildWeaponStagesForAccount(_bgiRoot, catalog, tuesdayWp, settings.Current, "uid:cn_1", out bool openCn1, out _, out _, nowOverride: utcMoment);
        var stagesUs = CommandOrchestrator.BuildWeaponStagesForAccount(_bgiRoot, catalog, tuesdayWp, settings.Current, "uid:us_1", out bool openUs1, out _, out _, nowOverride: utcMoment);
        Assert.NotEqual(openCn1, openUs1);
        Assert.Equal(openCn1, stagesCn.Any(s => s.TaskKind == FarmTaskKinds.AutoDomain));
        Assert.Equal(openUs1, stagesUs.Any(s => s.TaskKind == FarmTaskKinds.AutoDomain));

        // 跨端 09：图文四格独立回执（图片失败时绝不能谎报“实时截图已提交”！）
        string ackBothOk = QqBotGatewayService.BuildGroupScreenshotRedirectAck(true, true);
        string ackImgFail = QqBotGatewayService.BuildGroupScreenshotRedirectAck(true, false);
        string ackTxtFailImgOk = QqBotGatewayService.BuildGroupScreenshotRedirectAck(false, true);
        string ackBothFail = QqBotGatewayService.BuildGroupScreenshotRedirectAck(false, false);

        Assert.Contains("实时截图与说明已提交", ackBothOk);
        Assert.Contains("截图本身提交失败", ackImgFail);
        Assert.DoesNotContain("实时截图已私聊发送", ackImgFail);
        Assert.Contains("实时截图已提交", ackTxtFailImgOk);
        Assert.Contains("未能送达", ackBothFail);
    }

    // ==================== 验收 7：实机 7 大 Bug 全套回归（换队清旧阵容/永动队纠偏/人工停止不报完成/阵亡30秒去重与退避/长句吐槽拦截/禁止自我插队/重启对账/跨端11受控接力） ====================
    [Fact]
    public async Task T07_FieldSevenBugs_StartupReconcile_AndGuardedNativeFollowUp()
    {
        var (monitor, orch, cmd, ops, _, settings, _, _) = BuildFullStack();

        // 配置已知队伍「永冻队」供同音纠偏
        settings.Current.GetOrCreateAccountPreference("default").CombatPartyName = "永冻队";
        settings.Save();

        // 1. 实机 Bug #2：换队成功后立即清空旧阵容 _detectedPartyMembers，绝不拿旧阵容误报“没有诺艾尔”！
        WriteTodayLog("""
            [17:32:00.000] [INF] 配置组 "定时分段排班" 加载完成，共1个脚本
            [17:32:01.000] [INF] [HUD_SCHEDULER] STAGE 1/1 GROUP="丘丘人" LIMIT_MIN=0 ROUTES=5 OFFSET=0 NEXT="原地待命" INTERRUPT=0
            [17:32:09.000] [INF] 识别到的队伍角色: "砂糖,莱欧斯利,芭芭拉,行秋"
            [18:21:45.000] [INF] [HUD_SCHEDULER] PARTY_SWITCHED NAME="挖矿队" OK=1
            """);
        WriteRuntimeState(new SchedulerRuntimeState { Mode = "running", EngineRunId = "run_f", QueueGeneration = "gen_f", ActiveGroup = "丘丘人" });
        var snapAfterSw = monitor.PollOnce();
        Assert.Equal(string.Empty, snapAfterSw.DetectedPartyMembers);

        // 2. 实机 Bug #3b：发「换队 永动队」自动纠偏为「永冻队」！
        var swReply = await cmd.ExecuteAsync("换队 永动队", OperationSessionContext.QqPrivate("m_sw_typo"));
        Assert.Contains("永冻队", swReply.Text);
        Assert.Contains("已自动纠偏", swReply.Text);

        // 3. 实机 Bug #7a：长段吐槽反馈绝不误判为 FarmStart！
        var noteReply = await cmd.ExecuteAsync("第一个bug 第一次执行的时候不换队，明明配了挖矿队但是没识别诺艾尔，然后我又试了一下还是有问题", OperationSessionContext.QqPrivate("m_note"));
        Assert.Contains("非控制文本", noteReply.Text);
        Assert.NotEqual(IntentKind.FarmStart, noteReply.NluReport?.Primary.Kind);

        // 4. 实机 Bug #7b：正在刷「丘丘人」时发「插队 丘丘人」被拦截，不自己冻结自己！
        var selfInt = await cmd.ExecuteAsync("插队 丘丘人", OperationSessionContext.QqPrivate("m_self_int"));
        Assert.Contains("避免自己冻结自己", selfInt.Text);

        // 5. 实机 Bug #6：15 秒内连续 2 次「检测到复苏界面」去重为 1 次；且提醒文案含真实阶段名而非 [JS] 定时分段排班！
        var alerts = new List<string>();
        monitor.AlertMessageGenerated += m => alerts.Add(m);
        AppendTodayLog("""
            [18:25:00.000] [WRN] 检测到复苏界面
            [18:25:14.000] [WRN] 检测到复苏界面
            """);
        var snapDeath = monitor.PollOnce();
        Assert.Equal(1, snapDeath.SessionDeathCount);
        Assert.Contains(alerts, a => a.Contains("丘丘人") && a.Contains("角色阵亡提醒"));

        // 6. 实机 Bug #4：人工停止 / [HUD_SCHEDULER] CANCELLED 后绝不推送“任务已完成｜当前已进入待命状态”！
        alerts.Clear();
        AppendTodayLog("[18:26:00.000] [INF] [HUD_SCHEDULER] CANCELLED GROUP=\"丘丘人\"\n");
        WriteRuntimeState(new SchedulerRuntimeState { Mode = "cancelled", EngineRunId = "run_f", QueueGeneration = "gen_f" });
        var snapCancel = monitor.PollOnce();
        Assert.True(snapCancel.LastRunWasCancelled);
        Assert.DoesNotContain(alerts, a => a.Contains("任务已完成"));

        // 7. 启动对账 ReconcileOnStartup：未闭环任务重启后标记为 Unverified（不重跑副作用）
        var (orphanOp, _) = ops.BeginOperation("FARM_START", "遗留任务", OperationSessionContext.QqPrivate("m_old"), "default", "默认账号");
        ops.MarkDispatched(orphanOp.OperationId, "gen_dead", 9, "st_dead", "run_dead", "sig_dead", "dispatched", OperationExecutionState.Running);
        int reconciled = ops.ReconcileOnStartup(_bgiRoot, snapCancel);
        Assert.True(reconciled >= 1);
        Assert.Equal(OperationExecutionState.Unverified, ops.TryGetByNumber(orphanOp.ShortNumber)!.ExecutionState);

        // 8. 跨端 11 受控原生接力：父任务 partial 时必须取消后续原生接力，仅 achieved 才放行！
        var (pFail, _) = ops.BeginOperation("FARM_START", "前置采集", OperationSessionContext.DesktopStudio, "default", "默认账号");
        orch.RegisterNativeFollowUp(pFail.OperationId, "原生JS收尾组", false, "default");
        ops.MarkExecutionOutcome(pFail.OperationId, OperationExecutionState.Completed, OperationGoalOutcome.Partial, "只采了 2/5");
        var readyFail = orch.ConsumeReadyOrAbortedFollowUps(new[] { ops.TryGetByNumber(pFail.ShortNumber)! }, out var abortedFail);
        Assert.Empty(readyFail);
        Assert.Single(abortedFail);

        var (pOk, _) = ops.BeginOperation("FARM_START", "前置达标", OperationSessionContext.DesktopStudio, "default", "默认账号");
        orch.RegisterNativeFollowUp(pOk.OperationId, "原生JS收尾组", false, "default");
        ops.MarkExecutionOutcome(pOk.OperationId, OperationExecutionState.Completed, OperationGoalOutcome.Achieved, "5/5 达成");
        var readyOk = orch.ConsumeReadyOrAbortedFollowUps(new[] { ops.TryGetByNumber(pOk.ShortNumber)! }, out var abortedOk);
        Assert.Single(readyOk);
        Assert.Empty(abortedOk);
    }
}
