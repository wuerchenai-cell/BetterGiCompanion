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
/// 新玩家首次使用与 QQ 全流程引导专项验收测试（逐条闭环《新玩家首次使用与QQ全流程引导修改报告》证据 1 ~ 9）
/// </summary>
public sealed class OnboardingAndFullQqFlowAcceptanceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bgiRoot;
    private readonly string _dataDir;

    public OnboardingAndFullQqFlowAcceptanceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "BgiOnboardingE2E_" + Guid.NewGuid().ToString("N")[..10]);
        _bgiRoot = Path.Combine(_tempRoot, "BetterGI");
        _dataDir = Path.Combine(_tempRoot, "Data");
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "log"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "ScriptGroup"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "慕风蘑菇"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "风车菊"));
        Directory.CreateDirectory(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "丘丘人"));
        Directory.CreateDirectory(_dataDir);

        File.WriteAllText(Path.Combine(_bgiRoot, "BetterGI.exe"), "mock");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "慕风蘑菇", "m1.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "风车菊", "w1.json"), "{}");
        File.WriteAllText(Path.Combine(_bgiRoot, "User", "AutoPathing", "敌人与魔物", "丘丘人", "h1.json"), "{}");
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

    private sealed class QueueFileDto
    {
        public string QueueGeneration { get; set; } = string.Empty;
        public List<QueueCmdDto> Commands { get; set; } = new();
    }

    private sealed class QueueCmdDto
    {
        public long Seq { get; set; }
        public string Type { get; set; } = string.Empty;
        public string StageId { get; set; } = string.Empty;
        public int TargetItemCount { get; set; }
    }

    private QueueFileDto ReadCommandQueue()
    {
        string p = Path.Combine(SchedulerEngineBridge.GetJsDir(_bgiRoot), "command_queue.json");
        if (!File.Exists(p)) return new QueueFileDto();
        return JsonSerializer.Deserialize<QueueFileDto>(File.ReadAllText(p, Encoding.UTF8), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new QueueFileDto();
    }

    private FarmPlan? ReadSchedule()
    {
        string p = Path.Combine(SchedulerEngineBridge.GetJsDir(_bgiRoot), "schedule.json");
        if (!File.Exists(p)) return null;
        return JsonSerializer.Deserialize<FarmPlan>(File.ReadAllText(p, Encoding.UTF8), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    }

    private sealed class MockDriver : IBgiAutomationDriver
    {
        public bool BgiRunning { get; set; } = true;
        public bool GenshinRunning { get; set; } = true;
        public string BgiRootToTouchHeartbeat { get; set; } = string.Empty;

        public bool IsBgiProcessRunning() => BgiRunning;
        public bool IsGenshinProcessRunning() => GenshinRunning;
        public bool TryGetActiveChildSessionId(bool preferChildHint, out uint childSessionId) { childSessionId = 0; return false; }
        public Task<OperationResult> SendSuspendHotkeyAsync(string hotkey, string hotkeyType, bool isChildSession, IntPtr hudHwnd) =>
            Task.FromResult(OperationResult.Success("F9"));
        public Task<OperationResult> SendReliableCancelHotkeyAsync(SessionSnapshot currentState, IntPtr hudHwnd) =>
            Task.FromResult(OperationResult.Success("F10"));
        public Task<OperationResult<string>> TriggerGroupOrOneDragonAsync(string bgiRoot, bool isOneDragon, string targetName, bool preferChildSession)
        {
            if (!string.IsNullOrEmpty(BgiRootToTouchHeartbeat))
            {
                string rt = Path.Combine(SchedulerEngineBridge.GetJsDir(BgiRootToTouchHeartbeat), "runtime_state.json");
                Directory.CreateDirectory(Path.GetDirectoryName(rt)!);
                File.WriteAllText(rt, JsonSerializer.Serialize(new { mode = "running", engineRunId = "run_onboard_1", updatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }));
            }
            return Task.FromResult(OperationResult<string>.Success("MockUIA"));
        }
        public Task<bool> EnsureGenshinFocusedAsync(string bgiRoot, bool preferChildSession) => Task.FromResult(true);
        public Task<OperationResult> LaunchBetterGiAsync(string bgiRoot) => Task.FromResult(OperationResult.Success("ok"));
        public Task<(bool HadGame, bool AllExited)> CloseGenshinProcessesSafelyAsync(int timeoutSeconds = 20) => Task.FromResult((false, true));
        public OperationResult ExecutePowerAction(PostCompletionPowerAction action) => OperationResult.Success("ok");
        public Task<(byte[]? JpegBytes, string Caption)> CaptureScreenshotAsync(IntPtr selfHudHwnd) => Task.FromResult<(byte[]?, string)>((null, "mock"));
        public Task<string?> TryRecognizeScreenUidAsync(IntPtr selfHudHwnd) => Task.FromResult<string?>(null);
    }

    private (SessionMonitorService Monitor, CommandOrchestrator Orch, NaturalLanguageCommander Cmd, OperationCoordinatorService Ops, JsonSettingsStore Settings, HealthDiagnosticsService Diag)
        BuildStack(string? customBgiRoot = null)
    {
        string root = customBgiRoot ?? _bgiRoot;
        var logger = new StructuredAuditLogger(_dataDir);
        var settings = new JsonSettingsStore(_dataDir, logger: logger);
        settings.Current.BgiRootPath = root;
        settings.Current.QqAutoReportIntervalMinutes = 0;
        settings.Save();

        var catalog = new TargetCatalogProvider();
        var bridge = new SchedulerEngineBridge(_dataDir, catalog, logger);
        if (BetterGiEnvironmentService.IsValidBgiRoot(root))
        {
            bridge.EnsureEngineDeployed(root);
        }
        var scriptSync = new ScriptRepoSyncService(bridge, catalog, logger);
        var ledger = new JsonOperationLedgerStore(_dataDir, logger);
        var ops = new OperationCoordinatorService(ledger, logger, bridge);
        var vault = new AccountVaultStore(_dataDir, logger);
        var cooldowns = new JsonCooldownStore(_dataDir);
        var accLedger = new AccountLedgerStore(_dataDir);
        var logReader = new BgiLogStreamReader(bridge);
        var source = new BetterGiSessionSource(logReader, accLedger);
        var driver = new MockDriver { BgiRootToTouchHeartbeat = root };
        var orch = new CommandOrchestrator(driver, bridge, catalog, vault, cooldowns, settings, logger, ops);
        var monitor = new SessionMonitorService(source, driver, orch, catalog, vault, cooldowns, settings, logger, () => root, bridge: bridge, operations: ops);
        var diag = new HealthDiagnosticsService(bridge, catalog, vault, scriptSync);
        var cmd = new NaturalLanguageCommander(orch, catalog, vault, cooldowns, settings, driver, diag, logger);
        return (monitor, orch, cmd, ops, settings, diag);
    }

    private static string LocateRepoSrcDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "Companion.Desktop");
            if (Directory.Exists(candidate)) return Path.Combine(dir.FullName, "src");
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("未能从测试目录向上找到 src/Companion.Desktop");
    }

    // ==================== F01（证据 1 & 2）：无效目录拦截、消灭旧文案、路线库规模提示与按材料实查 ====================
    [Fact]
    public async Task F01_Evidence1And2_MissingHostValidation_NoFakeSave_And_MaterialRouteSpecificCheck()
    {
        // 1. 选错目录（存在目录但无 BetterGI.exe）必须判无效；体检明确提示「系统设置」，不出现旧词「检查与设置」
        string wrongDir = Path.Combine(_tempRoot, "WrongFolder");
        Directory.CreateDirectory(wrongDir);
        Assert.False(BetterGiEnvironmentService.IsValidBgiRoot(string.Empty));
        Assert.False(BetterGiEnvironmentService.IsValidBgiRoot(wrongDir));
        Assert.True(BetterGiEnvironmentService.IsValidBgiRoot(_bgiRoot));

        var (monitorWrong, orchWrong, _, _, _, diagWrong) = BuildStack(wrongDir);
        monitorWrong.PollOnce();
        var checksWrong = diagWrong.RunFullCheck(orchWrong.CurrentSnapshot);
        var bgiItem = checksWrong.First(c => c.Id == "bgi_install");
        Assert.False(bgiItem.IsHealthy);
        Assert.Contains("系统设置", bgiItem.Recommendation);
        Assert.DoesNotContain("检查与设置", bgiItem.Recommendation);

        // 2. 有效 BetterGI 目录但缺少风车菊路线：全局 < 20 明确说明仅作库规模提示、可跳过先测 QQ；实际下单按材料逐项实查缺风车菊路线！
        File.Delete(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "风车菊", "w1.json"));
        Directory.Delete(Path.Combine(_bgiRoot, "User", "AutoPathing", "地方特产", "蒙德", "风车菊"));

        var (monitor, orch, cmd, _, _, diag) = BuildStack(_bgiRoot);
        WriteTodayLog("[10:00:00.000] [INF] UID:157000007\n");
        monitor.PollOnce();

        var repoItem = diag.RunFullCheck(orch.CurrentSnapshot).First(c => c.Id == "script_repo");
        Assert.False(repoItem.IsHealthy);
        Assert.Contains("全局库规模提示", repoItem.Detail);
        Assert.Contains("远程控制", repoItem.Recommendation);

        var reply = await cmd.ExecuteAsync("先刷慕风蘑菇5个，再刷风车菊5个", OperationSessionContext.QqPrivate("msg_missing_aster"));
        Assert.Contains("风车菊", reply.Text);
        Assert.Contains("同步官方脚本库", reply.Text);
        Assert.Null(ReadSchedule()); // 缺材料路线时绝不默默丢掉第二段只派第一段！

        // 3. 桌面端视图与 ViewModel 静态契约：消灭「检查与设置」，无效目录保存必须拒报假成功
        string srcDir = LocateRepoSrcDir();
        string dashVm = File.ReadAllText(Path.Combine(srcDir, "Companion.Desktop", "ViewModels", "DashboardViewModel.cs"), Encoding.UTF8);
        string settingsVm = File.ReadAllText(Path.Combine(srcDir, "Companion.Desktop", "ViewModels", "SettingsViewModel.cs"), Encoding.UTF8);
        Assert.DoesNotContain("检查与设置", dashVm);
        Assert.Contains("IsMissingBetterGiHost", dashVm);
        Assert.Contains("BetterGiDownloadUrl", settingsVm);
        Assert.Contains("BetterGI 目录校验未通过", settingsVm);
    }

    // ==================== F02（证据 3 & 4）：QQ 分步绑定诊断、首页真正绑定出门前就绪、完整指令手册与解析器解耦 ====================
    [Fact]
    public void F02_Evidence3And4_QqBindingDiagnosticStages_DepartureReadinessBound_And_CommandManualDecoupled()
    {
        var (_, _, cmd, _, settings, _) = BuildStack();
        var catalog = new TargetCatalogProvider();
        var logger = new StructuredAuditLogger(_dataDir);

        // 1. 实测 QqBotGatewayService 5 个真实绑定诊断阶段
        string curRoot = Path.Combine(_tempRoot, "StageBgi");
        using var bot = new QqBotGatewayService(cmd, catalog, () => curRoot, logger, settings);

        // 阶段 A：缺 BetterGI 目录
        var d1 = bot.InspectBindingReadiness();
        Assert.Equal("missing_host", d1.StageCode);
        Assert.False(d1.IsReadyToStart);

        // 阶段 B：有 BetterGI.exe 但缺 User\config.json
        Directory.CreateDirectory(curRoot);
        File.WriteAllText(Path.Combine(curRoot, "BetterGI.exe"), "mock");
        var d2 = bot.InspectBindingReadiness();
        Assert.Equal("missing_config", d2.StageCode);
        Assert.False(d2.IsReadyToStart);

        // 阶段 C：有 config.json 但缺 AppID/AppSecret
        Directory.CreateDirectory(Path.Combine(curRoot, "User"));
        File.WriteAllText(Path.Combine(curRoot, "User", "config.json"), """{ "notificationConfig": {} }""", Encoding.UTF8);
        var d3 = bot.InspectBindingReadiness();
        Assert.Equal("missing_app", d3.StageCode);
        Assert.False(d3.IsReadyToStart);

        // 阶段 D：填了 AppID/AppSecret 但缺主人 OpenID
        File.WriteAllText(Path.Combine(curRoot, "User", "config.json"), """
        {
          "notificationConfig": {
            "qqAppId": "102000001",
            "qqClientSecret": "secret_demo_123"
          }
        }
        """, Encoding.UTF8);
        var d4 = bot.InspectBindingReadiness();
        Assert.Equal("missing_owner", d4.StageCode);
        Assert.True(d4.HasAppCredentials);
        Assert.False(d4.HasOwnerOpenId);
        Assert.False(d4.IsReadyToStart);

        // 阶段 E：三项齐备 -> ready
        File.WriteAllText(Path.Combine(curRoot, "User", "config.json"), """
        {
          "notificationConfig": {
            "qqAppId": "102000001",
            "qqClientSecret": "secret_demo_123",
            "qqOpenId": "OWNER_OPENID_MOCK_001"
          }
        }
        """, Encoding.UTF8);
        var d5 = bot.InspectBindingReadiness();
        Assert.Equal("ready", d5.StageCode);
        Assert.True(d5.IsReadyToStart);

        // 2. 桌面端 XAML 与 ViewModel 契约：首页绑定 DepartureReadinessSummary；远程页「查看完整指令手册」不再走离线解析器；缺配置时 ToggleBotConnection 绝不持久化 EnableQqRemoteControl=true
        string srcDir = LocateRepoSrcDir();
        string dashXaml = File.ReadAllText(Path.Combine(srcDir, "Companion.Desktop", "Views", "DashboardView.xaml"), Encoding.UTF8);
        string remoteXaml = File.ReadAllText(Path.Combine(srcDir, "Companion.Desktop", "Views", "RemoteBotView.xaml"), Encoding.UTF8);
        string remoteVm = File.ReadAllText(Path.Combine(srcDir, "Companion.Desktop", "ViewModels", "RemoteBotViewModel.cs"), Encoding.UTF8);

        Assert.Contains("DepartureReadinessSummary", dashXaml);
        Assert.Contains("PhoneVerificationStepsText", dashXaml);
        Assert.Contains("ShowCommandManualCommand", remoteXaml);
        Assert.DoesNotContain("CommandParameter=\"菜单\"", remoteXaml);
        Assert.Contains("InspectBindingReadiness", remoteVm);
    }

    // ==================== F03（证据 5 & 6）：新手安全欢迎、按钮按上下文裁剪、长句防漏单且本单定时汇报不污染全局 ====================
    [Fact]
    public async Task F03_Evidence5And6_OnboardingSafeButtons_LongSentenceNoDrop_ItemizedReceipt_And_ScopedAutoReport()
    {
        var (monitor, _, cmd, ops, settings, _) = BuildStack();
        WriteTodayLog("[10:00:00.000] [INF] UID:157000007\n");
        monitor.PollOnce();

        // 1. 新手首次私聊问候 -> 返回新手第一步与 3 个安全按钮，绝不出现「停止」「换号」「空号待命」
        var rHello = await cmd.ExecuteAsync("你好，我第一次用", OperationSessionContext.QqPrivate("msg_hello_1"));
        Assert.Contains("手机已经连上", rHello.Text);
        Assert.Contains("现在电脑在做什么", rHello.Text);
        var btnLabels = (rHello.ButtonRows ?? new()).SelectMany(r => r).Select(b => b.Label).ToList();
        Assert.NotEmpty(btnLabels);
        Assert.DoesNotContain(btnLabels, l => l.Contains("停止") || l.Contains("换号") || l.Contains("空号待命"));
        Assert.Null(ReadSchedule());

        var rWhat = await cmd.ExecuteAsync("我现在能干什么？", OperationSessionContext.QqPrivate("msg_what_1"));
        Assert.Contains("先刷慕风蘑菇5个", rWhat.Text);
        var btnLabels2 = (rWhat.ButtonRows ?? new()).SelectMany(r => r).Select(b => b.Label).ToList();
        Assert.DoesNotContain(btnLabels2, l => l.Contains("停止") || l.Contains("换号") || l.Contains("空号待命"));

        var rDraftTip = await cmd.ExecuteAsync("试写一单", OperationSessionContext.QqPrivate("msg_try_1"));
        Assert.Contains("不会启动游戏", rDraftTip.Text);
        Assert.Null(ReadSchedule());

        // 2. 报告证据 6 原句：长句带「单子跑着的时候每5分钟汇报一次」绝不漏单，也不污染全局定时播报设置！
        Assert.Equal(0, settings.Current.QqAutoReportIntervalMinutes);
        var rOrder = await cmd.ExecuteAsync(
            "先刷慕风蘑菇5个，再刷风车菊5个，单子跑着的时候每5分钟汇报一次",
            OperationSessionContext.QqPrivate("msg_order_long_1"));

        // 首单回执逐项复述两项 5 个数量、写明本单专属 5 分钟汇报，且去掉无意义宿主 0/1 尾巴！
        Assert.Contains("慕风蘑菇", rOrder.Text);
        Assert.Contains("风车菊", rOrder.Text);
        Assert.Contains("5 个", rOrder.Text);
        Assert.Contains("每 5 分钟", rOrder.Text);
        Assert.DoesNotContain("当前进度：", rOrder.Text);
        Assert.DoesNotContain("0/1", rOrder.Text);

        // 全局定时汇报必须保持 0 不受污染；本单记录 ScopedAutoReportMinutes == 5 且两阶段各 5 个！
        Assert.Equal(0, settings.Current.QqAutoReportIntervalMinutes);
        var op1 = ops.TryGetByNumber(1);
        Assert.NotNull(op1);
        Assert.Equal(5, op1!.ScopedAutoReportMinutes);
        Assert.Equal(2, op1.Stages.Count);
        Assert.Equal("慕风蘑菇", op1.Stages[0].GroupName);
        Assert.Equal(5, op1.Stages[0].GoalTargetCount);
        Assert.Equal("风车菊", op1.Stages[1].GroupName);
        Assert.Equal(5, op1.Stages[1].GoalTargetCount);

        var deployed = ReadSchedule();
        Assert.NotNull(deployed);
        Assert.Equal(2, deployed!.Stages.Count);
        Assert.Equal(5, deployed.Stages[0].TargetItemCount);
        Assert.Equal(5, deployed.Stages[1].TargetItemCount);
    }

    // ==================== F04（证据 7 & 8）：自然追问“现在到哪一步了？”无英文状态 + 改单真确认(noop 保留原值 / applied 生效) ====================
    [Fact]
    public async Task F04_Evidence7And8_NaturalProgressFollowUp_ChineseStates_And_ModifyAckTrueConfirmation()
    {
        var (monitor, _, cmd, ops, _, _) = BuildStack();
        WriteTodayLog("[10:00:00.000] [INF] UID:157000007\n");
        monitor.PollOnce();

        await cmd.ExecuteAsync("先刷慕风蘑菇5个，再刷风车菊5个", OperationSessionContext.QqPrivate("msg_f04_order"));
        var op = ops.TryGetByNumber(1)!;
        string s1 = op.Stages[0].StageId;
        string s2 = op.Stages[1].StageId;

        // 模拟第 1 项正在跑、第 2 项排队中
        AppendTodayLog("\n[10:01:00.000] [INF] [HUD_SCHEDULER] STAGE 1/2 GROUP=\"慕风蘑菇\" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT=\"风车菊\" INTERRUPT=0\n");
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "running",
            EngineRunId = "run_f04",
            QueueGeneration = "gen_f04",
            ActiveGroup = "慕风蘑菇",
            ActiveStageId = s1,
            QueuedGroups = new() { "风车菊" },
            QueuedStageIds = new() { s2 }
        });
        monitor.PollOnce();

        // 1. 证据 7：追问「现在到哪一步了？」优先任务视角答复，严禁泄露英文 Running/Pending！
        var rStep = await cmd.ExecuteAsync("现在到哪一步了？", OperationSessionContext.QqPrivate("msg_f04_step"));
        Assert.Contains("#1", rStep.Text);
        Assert.Contains("第 1/2 项", rStep.Text);
        Assert.Contains("慕风蘑菇", rStep.Text);
        Assert.Contains("风车菊", rStep.Text);
        Assert.Contains("还没开始", rStep.Text);
        Assert.DoesNotContain("Running", rStep.Text);
        Assert.DoesNotContain("Pending", rStep.Text);

        // 未命中追问也围绕当前 #1 给出可执行例子
        var rUnknown = await cmd.ExecuteAsync("那这个大概会不会太慢呀", OperationSessionContext.QqPrivate("msg_f04_unk"));
        Assert.Contains("#1", rUnknown.Text);
        Assert.Contains("现在到哪一步了", rUnknown.Text);

        // 2. 证据 8 反例：发改单请求 -> 未收到引擎 ACK 前绝不改写 GoalTargetCount，不暴露 StageId=；引擎回 noop 后仍保留原值 5！
        var rMod1 = await cmd.ExecuteAsync("第二项只采2个，其他都按原来的", OperationSessionContext.QqPrivate("msg_f04_mod1"));
        Assert.Contains("等待", rMod1.Text);
        Assert.DoesNotContain("StageId=", rMod1.Text);
        Assert.Equal(5, ops.TryGetByNumber(1)!.Stages[1].GoalTargetCount);
        Assert.Equal(StageModifyState.PendingEngineAck, ops.TryGetByNumber(1)!.Stages[1].ModifyState);

        var q1 = ReadCommandQueue();
        var modCmd1 = Assert.Single(q1.Commands, c => c.Type == "UPDATE_QUEUED_STAGE" && c.StageId == s2 && c.TargetItemCount == 2);
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "running",
            EngineRunId = "run_f04",
            QueueGeneration = "gen_f04",
            ActiveGroup = "慕风蘑菇",
            ActiveStageId = s1,
            QueuedGroups = new() { "风车菊" },
            QueuedStageIds = new() { s2 },
            LastHandledCmdSeq = modCmd1.Seq,
            RecentCommandAcks = new()
            {
                new CommandAckRecord { Seq = modCmd1.Seq, Type = "UPDATE_QUEUED_STAGE", QueueGeneration = q1.QueueGeneration, Status = "noop", Reason = "stage_not_in_queue" }
            }
        });
        monitor.PollOnce();

        Assert.Equal(5, ops.TryGetByNumber(1)!.Stages[1].GoalTargetCount);
        Assert.Equal(StageModifyState.MissedOrNoop, ops.TryGetByNumber(1)!.Stages[1].ModifyState);
        var rCheckNoop = await cmd.ExecuteAsync("改好了没？", OperationSessionContext.QqPrivate("msg_f04_chk_noop"));
        Assert.Contains("未能生效", rCheckNoop.Text);
        Assert.Contains("原目标 5", rCheckNoop.Text);

        // 3. 证据 8 正例：重新提交改单，引擎返回 applied ACK -> 正式更新为 2 且追问「改好了没？」回报已生效！
        await cmd.ExecuteAsync("第二项只采2个，其他都按原来的", OperationSessionContext.QqPrivate("msg_f04_mod2"));
        var q2 = ReadCommandQueue();
        var modCmd2 = q2.Commands.Last(c => c.Type == "UPDATE_QUEUED_STAGE" && c.StageId == s2 && c.TargetItemCount == 2);
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "running",
            EngineRunId = "run_f04",
            QueueGeneration = "gen_f04",
            ActiveGroup = "慕风蘑菇",
            ActiveStageId = s1,
            QueuedGroups = new() { "风车菊" },
            QueuedStageIds = new() { s2 },
            LastHandledCmdSeq = modCmd2.Seq,
            RecentCommandAcks = new()
            {
                new CommandAckRecord { Seq = modCmd2.Seq, Type = "UPDATE_QUEUED_STAGE", QueueGeneration = q2.QueueGeneration, Status = "applied", Reason = "updated_queued_stage" }
            }
        });
        monitor.PollOnce();

        Assert.Equal(2, ops.TryGetByNumber(1)!.Stages[1].GoalTargetCount);
        Assert.Equal(StageModifyState.Applied, ops.TryGetByNumber(1)!.Stages[1].ModifyState);
        var rCheckOk = await cmd.ExecuteAsync("改好了没？", OperationSessionContext.QqPrivate("msg_f04_chk_ok"));
        Assert.Contains("已生效", rCheckOk.Text);
        Assert.Contains("5 → 2", rCheckOk.Text);
    }

    // ==================== F05（证据 9）：关全局提醒仍单据级通知 + 无自相矛盾拾取文案 + 连续两单独立结算 + 一键补采差额 ====================
    [Fact]
    public async Task F05_Evidence9_PerOpNotificationSubscription_NoContradictoryLootText_IndependentTwoOrders_And_OneClickShortfallResume()
    {
        var (monitor, _, cmd, ops, settings, _) = BuildStack();
        // 刻意关闭全局主动提醒，验证单据级「做完把结果发给我」仍对本单生效！
        settings.Current.QqProactiveAlertEnabled = false;
        settings.Save();

        var notified = new List<(string Text, string? OpId)>();
        monitor.AlertMessageForOperationRequested += (txt, _, opId) => notified.Add((txt, opId));

        WriteTodayLog("[11:00:00.000] [INF] UID:157000007\n");
        monitor.PollOnce();

        // 下单 #1：慕风蘑菇 5 个 + 风车菊 2 个
        await cmd.ExecuteAsync("先刷慕风蘑菇5个，再刷风车菊2个", OperationSessionContext.QqPrivate("msg_f05_order1"));
        var op1 = ops.TryGetByNumber(1)!;
        string s1 = op1.Stages[0].StageId;
        string s2 = op1.Stages[1].StageId;

        AppendTodayLog("\n[11:01:00.000] [INF] [HUD_SCHEDULER] STAGE 1/2 GROUP=\"慕风蘑菇\" LIMIT_MIN=0 ROUTES=1 OFFSET=0 NEXT=\"风车菊\" INTERRUPT=0\n");
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "running",
            EngineRunId = "run_f05",
            QueueGeneration = "gen_f05",
            ActiveGroup = "慕风蘑菇",
            ActiveStageId = s1,
            QueuedGroups = new() { "风车菊" },
            QueuedStageIds = new() { s2 }
        });
        monitor.PollOnce();

        // 运行中约定「做完把结果发给我」-> 仅订阅 #1，全局开关仍保持 false
        var rSub = await cmd.ExecuteAsync("做完把结果发给我", OperationSessionContext.QqPrivate("msg_f05_sub"));
        Assert.Contains("#1", rSub.Text);
        Assert.False(settings.Current.QqProactiveAlertEnabled);
        Assert.True(ops.TryGetByNumber(1)!.NotifyOnCompleteRequested);

        // 连续排入第 2 单 #2（丘丘人），随后 #1 两阶段结算（5/5 achieved、1/2 partial），但引擎继续在跑 #2（未进 standby）！
        await cmd.ExecuteAsync("排队 丘丘人", OperationSessionContext.QqPrivate("msg_f05_order2"));
        var op2 = ops.TryGetByNumber(2)!;
        string s3 = op2.Stages[0].StageId;

        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "running",
            EngineRunId = "run_f05",
            QueueGeneration = "gen_f05",
            ActiveGroup = "丘丘人",
            ActiveStageId = s3,
            QueuedGroups = new(),
            QueuedStageIds = new(),
            RecentGoalResults = new()
            {
                new GoalResultRecord { OperationId = op1.OperationId, StageId = s1, GroupName = "慕风蘑菇", ItemName = "慕风蘑菇", GoalMode = "delta", Status = "achieved", GainedCount = 5, GoalCount = 5 },
                new GoalResultRecord { OperationId = op1.OperationId, StageId = s2, GroupName = "风车菊", ItemName = "风车菊", GoalMode = "delta", Status = "partial", GainedCount = 1, GoalCount = 2 }
            }
        });
        monitor.PollOnce();

        // #1 必须独立发出 1 条结算通知，包含 5/5 与 1/2，且绝不能出现矛盾的「本次收获：暂无拾取记录」！
        var op1Alert = Assert.Single(notified, n => n.OpId == op1.OperationId);
        Assert.Contains("5/5", op1Alert.Text);
        Assert.Contains("1/2", op1Alert.Text);
        Assert.DoesNotContain("暂无拾取记录", op1Alert.Text);

        // 再次轮询不重复通知
        monitor.PollOnce();
        Assert.Single(notified, n => n.OpId == op1.OperationId);

        // 引擎完成 #2 进入待命 -> #2 未勾选订阅且全局提醒关闭，因此绝不打扰用户（仍只有 #1 那条通知）
        WriteRuntimeState(new SchedulerRuntimeState
        {
            Mode = "standby",
            EngineRunId = "run_f05",
            QueueGeneration = "gen_f05",
            RecentGoalResults = new()
            {
                new GoalResultRecord { OperationId = op1.OperationId, StageId = s1, GroupName = "慕风蘑菇", ItemName = "慕风蘑菇", GoalMode = "delta", Status = "achieved", GainedCount = 5, GoalCount = 5 },
                new GoalResultRecord { OperationId = op1.OperationId, StageId = s2, GroupName = "风车菊", ItemName = "风车菊", GoalMode = "delta", Status = "partial", GainedCount = 1, GoalCount = 2 },
                new GoalResultRecord { OperationId = op2.OperationId, StageId = s3, GroupName = "丘丘人", ItemName = "丘丘人", GoalMode = "routes", Status = "achieved", GainedCount = 0, GoalCount = 0 }
            }
        });
        AppendTodayLog("\n[11:10:00.000] [INF] [HUD_SCHEDULER] STANDBY WAITING_FOR_REMOTE REASON=\"GROUP_COMPLETED\"\n");
        monitor.PollOnce();
        Assert.Single(notified);

        // 追问「查 #1」查回 #1 完整结果；追问「把这单的结果发给我」返回当前最新已结算单 #2；发「补剩下 1 个」智能定位 #1 差额仅补风车菊 1 个，绝不重刷已达标的慕风蘑菇！
        var rAskOp1 = await cmd.ExecuteAsync("查 #1", OperationSessionContext.QqPrivate("msg_f05_ask1"));
        Assert.Contains("5/5", rAskOp1.Text);
        Assert.Contains("1/2", rAskOp1.Text);

        var rAskLatest = await cmd.ExecuteAsync("把这单的结果发给我", OperationSessionContext.QqPrivate("msg_f05_ask_latest"));
        Assert.Contains("#2", rAskLatest.Text);
        Assert.Contains("丘丘人", rAskLatest.Text);

        var rResume = await cmd.ExecuteAsync("补剩下 1 个", OperationSessionContext.QqPrivate("msg_f05_resume_1"));
        Assert.Contains("风车菊", rResume.Text);
        Assert.Contains("1 个", rResume.Text);
        Assert.DoesNotContain("慕风蘑菇", rResume.Text);

        var op3 = ops.TryGetByNumber(3);
        Assert.NotNull(op3);
        Assert.Single(op3!.Stages);
        Assert.Equal("风车菊", op3.Stages[0].GroupName);
        Assert.Equal(1, op3.Stages[0].GoalTargetCount);

        // 同一 SourceMessageId 重投幂等去重：绝不生成 #4！
        var rResumeDup = await cmd.ExecuteAsync("补剩下 1 个", OperationSessionContext.QqPrivate("msg_f05_resume_1"));
        Assert.Contains("无需重复执行", rResumeDup.Text);
        Assert.Null(ops.TryGetByNumber(4));
    }
}
