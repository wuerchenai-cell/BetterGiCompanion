using System;
using System.Collections.Generic;
using System.Linq;
using Companion.Core.Accounts;
using Companion.Core.Scheduling;

namespace Companion.Core.StateMachine;

/// <summary>
/// 显式唯一有限状态机阶段枚举（Single Source of Truth）
/// 彻底取代原先分散在 BgiDataService / MainWindow / runtime_state.json 中的多个互相冲突的布尔标志！
/// </summary>
public enum SessionRunPhase
{
    /// <summary>BetterGI 进程未运行</summary>
    Offline = 0,
    /// <summary>BetterGI 已运行但无活动任务</summary>
    Idle = 1,
    /// <summary>BetterGI 正在执行普通配置组</summary>
    RunningNormalGroup = 2,
    /// <summary>正在执行定时分段排班引擎（HudTimeScheduler）</summary>
    RunningScheduler = 3,
    /// <summary>任务已按 F9 暂停（停止时必须执行 F10→F9→F10 破暂停死锁！）</summary>
    Paused = 4,
    /// <summary>正在停止当前任务</summary>
    Stopping = 5,
    /// <summary>调度引擎处于大世界原地待命（此时 StallTimer 强制归零，严禁误报“疑似卡住”！）</summary>
    StandbyReady = 6,
    /// <summary>调度引擎处于游戏内登录大门待命</summary>
    GateStandby = 7,
    /// <summary>已关闭原神进入真·空号不登录待命（0 顶号风险、0 显存占用）</summary>
    NoAccountStandby = 8,
    /// <summary>正在执行全自动免密换号事务（90 秒保护锁生效中）</summary>
    SwitchingAccount = 9
}

/// <summary>
/// 全部刷完后的电源自动化动作
/// </summary>
public enum PostCompletionPowerAction
{
    None = 0,
    Hibernate = 1,
    Shutdown = 2
}

/// <summary>
/// 实时拾取物条目（纯领域模型，不绑定 WPF ImageSource）
/// </summary>
public sealed record LootEntry(
    string Name,
    int Count,
    int ItemId = 0,
    int QualityLevel = 0,
    string MaterialType = "",
    string IconFilePath = "")
{
    public bool HasIcon => !string.IsNullOrWhiteSpace(IconFilePath);
}

/// <summary>
/// 同系列养成素材 3 合 1 等价折算摘要
/// </summary>
public sealed record MaterialSeriesSummary(
    string SeriesName,
    int LowCount,
    int MidCount,
    int HighCount,
    string LowName,
    string MidName,
    string HighName)
{
    public double EquivalentHigh => HighCount + MidCount / 3.0 + LowCount / 9.0;
    public int TotalRawCount => LowCount + MidCount + HighCount;
    public string ShortLabel => $"{SeriesName}≈{EquivalentHigh:F1}紫";
}

/// <summary>
/// 异常 / 未走完 / 阵亡路线条目
/// </summary>
public sealed record RouteIssueEntry(
    string ScriptName,
    string FolderPath,
    string Reason,
    int Count,
    double DurationSeconds = 0);

/// <summary>
/// 单次配置组运行摘要
/// </summary>
public sealed record GroupRunRecord(
    string GroupName,
    string AccountKey,
    DateTime? StartTime,
    DateTime? EndTime,
    int CompletedScripts,
    int TotalScripts,
    bool IsFinished,
    double TotalDurationSeconds);

/// <summary>
/// 系统完整实时状态快照（由 StateStore 唯一产出，驱动 HUD、Studio 主控台、QQ 机器人和预警自愈引擎）
/// </summary>
public sealed record SessionSnapshot
{
    public string BgiRootPath { get; init; } = string.Empty;
    public bool IsBgiProcessRunning { get; init; }
    public bool IsGenshinProcessRunning { get; init; }
    public bool IsChildSession { get; init; }
    public uint? ChildSessionId { get; init; }

    /// <summary>显式唯一状态机阶段</summary>
    public SessionRunPhase Phase { get; init; } = SessionRunPhase.Offline;
    public string PhaseDisplayName => Phase switch
    {
        SessionRunPhase.Offline => "未启动",
        SessionRunPhase.Idle => "空闲就绪",
        SessionRunPhase.RunningNormalGroup => "配置组运行中",
        SessionRunPhase.RunningScheduler => SchedulerIsInterrupted ? "插队执行中" : "排班运行中",
        SessionRunPhase.Paused => "已暂停 (F9)",
        SessionRunPhase.Stopping => "正在停止",
        SessionRunPhase.StandbyReady => "原地待命",
        SessionRunPhase.GateStandby => "大门待命",
        SessionRunPhase.NoAccountStandby => "空号待命",
        SessionRunPhase.SwitchingAccount => "自动换号中",
        _ => "未知"
    };

    /// <summary>是否处于真正跑图/战斗作业中（严格排除 StandbyReady / GateStandby / NoAccountStandby，根治假卡死警报！）</summary>
    public bool IsActivelyWorking => Phase is SessionRunPhase.RunningNormalGroup or SessionRunPhase.RunningScheduler;

    /// <summary>排班引擎是否处于热态（可直接 0ms 写入 command_queue.json 唤醒/插队/排队）</summary>
    public bool CanHotDispatchScheduler =>
        IsBgiProcessRunning &&
        Phase is SessionRunPhase.RunningScheduler or SessionRunPhase.StandbyReady or SessionRunPhase.GateStandby;

    /// <summary>是否处于 F9 暂停态（停止时必须走 F10→F9→F10 破暂停死锁！）</summary>
    public bool NeedsPauseDeadlockBreak => Phase == SessionRunPhase.Paused;

    public string GroupName { get; init; } = "未检测到活动配置组";
    public string CurrentTaskName { get; init; } = "--";
    public string LiveActionBadge { get; init; } = string.Empty;
    public string ActiveCombatStrategyName { get; init; } = string.Empty;
    public string DetectedPartyMembers { get; init; } = string.Empty;

    public int TotalTasks { get; init; }
    public int CompletedTasks { get; init; }
    public int ThisRunCompletedCount { get; init; }
    public int SuccessCount { get; init; }
    public int IncompleteCount { get; init; }
    public bool LastRunWasIncomplete { get; init; }
    /// <summary>本次运行是否由人工取消/F10 停止（实机 Bug #4 修复：严禁将人工停止误报为“任务已完成｜已进入待命”！）</summary>
    public bool LastRunWasCancelled { get; init; }
    public string LastIncompleteReason { get; init; } = string.Empty;

    // 排班调度上下文
    public int SchedulerStageIndex { get; init; }
    public int SchedulerTotalStages { get; init; }
    public string SchedulerStageGroup { get; init; } = string.Empty;
    public int SchedulerLimitMinutes { get; init; }
    public DateTime? SchedulerStageStartTime { get; init; }
    public string SchedulerNextHint { get; init; } = string.Empty;
    public bool SchedulerIsInterrupted { get; init; }
    public int SchedulerInterruptDepth { get; init; }
    public string SchedulerSuspendedSummary { get; init; } = string.Empty;
    public IReadOnlyList<string> SchedulerSuspendedStack { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> SchedulerQueuedGroups { get; init; } = Array.Empty<string>();
    /// <summary>与 SchedulerQueuedGroups 一一对应的稳定阶段 StageId（用于精确删除防索引错位！）</summary>
    public IReadOnlyList<string> SchedulerQueuedStageIds { get; init; } = Array.Empty<string>();
    public string EngineRunId { get; init; } = string.Empty;
    public string QueueGeneration { get; init; } = string.Empty;
    public string ActiveStageId { get; init; } = string.Empty;
    public IReadOnlyList<CommandAckRecord> RecentCommandAcks { get; init; } = Array.Empty<CommandAckRecord>();
    public IReadOnlyList<GoalResultRecord> RecentGoalResults { get; init; } = Array.Empty<GoalResultRecord>();
    public bool IsRuntimeMirrorStale { get; init; }
    /// <summary>尚未被 JS 调度引擎在路线交界点消费的待生效热命令（0 毫秒消除 QQ 指令发出去却看不见的黑盒感！）</summary>
    public IReadOnlyList<PendingEngineCommand> PendingEngineCommands { get; init; } = Array.Empty<PendingEngineCommand>();
    public IReadOnlyList<string> ActiveTriggers { get; init; } = Array.Empty<string>();

    /// <summary>
    /// A07 修复：实时融合后的完整后续任务预览（模拟 ENQUEUE / REPLACE_ALL / CLEAR_QUEUE / REMOVE_QUEUE_AT(按 StageId 或索引) / 多阶段 INTERRUPT）。
    /// </summary>
    public IReadOnlyList<string> EffectiveUpcomingGroups
    {
        get
        {
            var items = new List<(string Label, string StageId)>();
            for (int i = 0; i < SchedulerQueuedGroups.Count; i++)
            {
                string sid = i < SchedulerQueuedStageIds.Count ? SchedulerQueuedStageIds[i] : string.Empty;
                items.Add((SchedulerQueuedGroups[i], sid));
            }
            foreach (var cmd in PendingEngineCommands)
            {
                string t = (cmd.Type ?? string.Empty).ToUpperInvariant();
                if (t == "CLEAR_QUEUE")
                {
                    items.Clear();
                }
                else if (t == "REMOVE_QUEUE_AT")
                {
                    if (!string.IsNullOrWhiteSpace(cmd.TargetStageId))
                    {
                        int hit = items.FindIndex(x => string.Equals(x.StageId, cmd.TargetStageId, StringComparison.OrdinalIgnoreCase));
                        if (hit >= 0) items.RemoveAt(hit);
                    }
                    else if (cmd.TargetQueueIndex >= 0 && cmd.TargetQueueIndex < items.Count)
                    {
                        items.RemoveAt(cmd.TargetQueueIndex);
                    }
                }
                else if (t == "ENQUEUE")
                {
                    foreach (string s in cmd.StageNames)
                        items.Add(($"{s} (待生效)", string.Empty));
                }
                else if (t == "REPLACE_ALL")
                {
                    items.Clear();
                    foreach (string s in cmd.StageNames)
                        items.Add(($"{s} (待切换)", string.Empty));
                }
                else if (t == "INTERRUPT" && cmd.StageNames.Count > 0)
                {
                    for (int idx = cmd.StageNames.Count - 1; idx >= 0; idx--)
                    {
                        items.Insert(0, ($"⚡{cmd.StageNames[idx]} (待插队)", string.Empty));
                    }
                }
            }
            return items.Select(x => x.Label).ToList();
        }
    }

    // 计时、效率与健康指标
    public DateTime? SessionStartTime { get; init; }
    public DateTime? LastActivityTime { get; init; }
    public double EffectiveElapsedSeconds { get; init; }
    public double PausedTotalSeconds { get; init; }
    /// <summary>仅当 IsActivelyWorking == true 时才累计停滞秒数，待命态强制为 0！</summary>
    public double StallSeconds { get; init; }
    public int RecentStuckRecoveries { get; init; }
    public int ConsecutiveFocusMismatchCount { get; init; }
    public string FocusBlockingWindowName { get; init; } = string.Empty;
    public double? EstimatedRemainingMinutes { get; init; }
    public double ItemsPerHour { get; init; }

    public int SessionChestCount { get; init; }
    public int SessionFightCount { get; init; }
    public int SessionDeathCount { get; init; }
    public int SessionInteractCount { get; init; }
    /// <summary>本次通过草神（纳西妲）背包净增校准精准补录的数量（已扣除 F 键日志拾取，绝不重复算）</summary>
    public int SessionNahidaBonusCount { get; init; }
    /// <summary>本次日志中捕获到的草神长按 E 转圈扫码次数</summary>
    public int SessionNahidaScanCount { get; init; }
    public int TodayFightDetectSuccessCount { get; init; }
    public int TodayFightDetectFailCount { get; init; }
    public int TodayFightTimeoutCount { get; init; }

    // 当前账号与分账收获
    public AccountDisplayInfo CurrentAccount { get; init; } = new();
    public IReadOnlyList<LootEntry> SessionLoot { get; init; } = Array.Empty<LootEntry>();
    public int SessionTotalLootCount { get; init; }
    public IReadOnlyList<MaterialSeriesSummary> SessionSeriesSummaries { get; init; } = Array.Empty<MaterialSeriesSummary>();

    public IReadOnlyList<LootEntry> AccountTodayLoot { get; init; } = Array.Empty<LootEntry>();
    public int AccountTodayTotalLootCount { get; init; }
    public IReadOnlyList<MaterialSeriesSummary> AccountTodaySeriesSummaries { get; init; } = Array.Empty<MaterialSeriesSummary>();

    public IReadOnlyList<LootEntry> TodayLoot { get; init; } = Array.Empty<LootEntry>();
    public int TodayTotalLootCount { get; init; }

    public IReadOnlyList<GroupRunRecord> TodayGroupRuns { get; init; } = Array.Empty<GroupRunRecord>();
    public IReadOnlyList<RouteIssueEntry> RouteIssues { get; init; } = Array.Empty<RouteIssueEntry>();

    // 热键状态
    public string SuspendHotkey { get; init; } = string.Empty;
    public string SuspendHotkeyType { get; init; } = string.Empty;
    public string CancelHotkey { get; init; } = string.Empty;
    public string CancelHotkeyType { get; init; } = string.Empty;
    public bool HasSuspendHotkey => !string.IsNullOrWhiteSpace(SuspendHotkey);
    public bool HasCancelHotkey => !string.IsNullOrWhiteSpace(CancelHotkey);

    public int LogLineCount { get; init; }
    public double ProgressPercent => TotalTasks > 0 ? Math.Clamp(CompletedTasks * 100.0 / TotalTasks, 0, 100) : 0;
}

/// <summary>
/// 显式有限状态机归约器：将进程状态、日志解析状态、runtime_state.json 镜像与事务覆盖态收敛为唯一无歧义的 SessionRunPhase
/// </summary>
public static class SessionStateReducer
{
    public sealed record RawInputs(
        bool IsBgiRunning,
        bool IsSwitchingAccount,
        bool IsInNoAccountStandby,
        bool LogSaysPaused,
        bool LogSaysRunning,
        bool LogSaysStoppedByCancel,
        bool LogSaysSchedulerActive,
        bool LogSaysStandby,
        bool LogSaysGateStandby,
        string? RuntimeStateMode);

    public static SessionRunPhase ComputePhase(RawInputs input)
    {
        if (input.IsSwitchingAccount) return SessionRunPhase.SwitchingAccount;
        if (input.IsInNoAccountStandby) return SessionRunPhase.NoAccountStandby;
        if (!input.IsBgiRunning) return SessionRunPhase.Offline;

        // 优先尊重 F9 暂停态（哪怕在调度器里暂停，停止也必须走破暂停死锁！）
        if (input.LogSaysPaused) return SessionRunPhase.Paused;

        string rtMode = (input.RuntimeStateMode ?? string.Empty).Trim().ToLowerInvariant();
        bool rtExited = rtMode is "cancelled" or "done";

        if (input.LogSaysSchedulerActive && !rtExited)
        {
            if (input.LogSaysGateStandby || rtMode == "gate_standby")
                return SessionRunPhase.GateStandby;
            if (input.LogSaysStandby || rtMode == "standby")
                return SessionRunPhase.StandbyReady;
            if (input.LogSaysRunning || rtMode == "running")
                return SessionRunPhase.RunningScheduler;
        }

        if (input.LogSaysRunning)
        {
            return SessionRunPhase.RunningNormalGroup;
        }

        return SessionRunPhase.Idle;
    }
}
