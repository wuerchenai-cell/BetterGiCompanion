using System;
using System.Collections.Generic;
using System.Linq;

namespace Companion.Core.Operations;

/// <summary>
/// 玩家目标判定模式（区分“再采 5 个”、“背包凑到 5 个”、“执行 4 次”与“跑完路线”）
/// </summary>
public enum OperationGoalMode
{
    RoutesOnly = 0,
    DeltaCount = 1,   // 再采 / 再刷 N 个（按净增判定）
    TargetStock = 2,  // 背包凑到 / 凑够 N 个（按最终存量判定）
    RunCount = 3      // 执行 N 次（秘境/地脉/首领按实测完成次数判定）
}

/// <summary>
/// 玩家目标达成状态（与“路线是否跑完”严格解耦，绝不把 2/5 或背包读取失败混报成完成）
/// </summary>
public enum OperationGoalOutcome
{
    Pending = 0,
    Achieved = 1,     // 已达成（如 5/5）
    Partial = 2,      // 部分完成（如路线已用完，实际取得 2/5，还差 3）
    Unverified = 3,   // 数量未核实（背包或奖励读数缺失，绝不推断为 0 或达成）
    Failed = 4,       // 明确失败（如宿主缺少指定秘境参数被拦截、换队硬前置失败）
    Cancelled = 5     // 人工停止/取消
}

/// <summary>
/// 游戏执行层状态（独立回答“游戏做到了哪一步”）
/// </summary>
public enum OperationExecutionState
{
    Accepted = 0,         // 电脑已受理并持久化，等待派发或引擎接单
    Dispatched = 1,       // 已写入队列或发送启动请求，等待引擎回执/心跳
    QueuedInEngine = 2,   // 引擎已确认排入
    Running = 3,          // 正在执行
    Paused = 4,           // 已确认暂停
    Completed = 5,        // 执行阶段已结束
    Rejected = 6,         // 引擎明确拒绝（附原因）
    Failed = 7,           // 执行失败
    Cancelled = 8,        // 已取消
    Unverified = 9        // 重启后或缺少唯一关联证据，结果待核实
}

/// <summary>
/// QQ 通知送达状态（独立回答“手机能否看到结果”，绝不用文字结果冒充图片送达）
/// </summary>
public enum OperationDeliveryState
{
    NotNeeded = 0,
    Pending = 1,
    Submitted = 2,            // 平台已受理文字（及图片，如有）
    TextSubmittedImageFailed = 3, // 文字已受理但图片提交失败
    FailedSavedLocally = 4    // 平台拒绝或超窗，已留存本机随时可查「刚才那条 / 结果」
}

/// <summary>
/// 跨端统一操作会话上下文（隔离 QQ 私聊、QQ 群聊、主控台、浮窗与定时器的待确认草案与幂等键）
/// </summary>
public sealed record OperationSessionContext(
    string SessionKey,
    string SourceChannel,
    string? SourceMessageId = null)
{
    public static OperationSessionContext DesktopStudio { get; } = new("desktop:studio", "主控台");
    public static OperationSessionContext MiniHud { get; } = new("desktop:minihud", "游戏浮窗");
    public static OperationSessionContext SchedulerTimer { get; } = new("system:timer", "定时规则");

    public static OperationSessionContext QqPrivate(string? messageId = null) =>
        new("qq:c2c", "QQ私聊", messageId);

    public static OperationSessionContext QqGroup(string groupId, string? messageId = null) =>
        new($"qq:group:{groupId}", "QQ群聊", messageId);
}

/// <summary>
/// QQ 队列列表快照绑定（确保用户回复旧消息中的「删排队 2」时严格绑定当时看到的 StageId，队首前移绝不误删下一项）
/// </summary>
public sealed class QueuePresentationSnapshot
{
    public string SessionKey { get; set; } = string.Empty;
    public string AccountKey { get; set; } = string.Empty;
    public string QueueGeneration { get; set; } = string.Empty;
    public string EngineRunId { get; set; } = string.Empty;
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    public List<QueuePresentationItem> Items { get; set; } = new();
}

public sealed record QueuePresentationItem(int OneBasedIndex, string StageId, string GroupName);

/// <summary>
/// 阶段改单确认状态（证据 8：严格区分“已发送改单等待引擎确认”与“引擎已实际生效 / 已错过阶段未生效”）
/// </summary>
public enum StageModifyState
{
    None = 0,
    PendingEngineAck = 1,
    Applied = 2,
    MissedOrNoop = 3,
    Rejected = 4
}

/// <summary>
/// 委托内的单个阶段记录（P0-2 修复：多段委托分开追踪每段独立目标与结果，彻底消除“首段终结吞掉次段”与“末段掩盖前段不足”的矛盾！）
/// </summary>
public sealed class TrackedStageRecord
{
    public int StageIndex { get; set; }
    public string StageId { get; set; } = string.Empty;
    public string GroupName { get; set; } = string.Empty;
    public string TaskKind { get; set; } = "pathing";
    public OperationGoalMode GoalMode { get; set; } = OperationGoalMode.RoutesOnly;
    public string GoalItemName { get; set; } = string.Empty;
    public int GoalTargetCount { get; set; }
    public int DurationMinutes { get; set; }
    public int PlannedRuns { get; set; }
    public int CompletedRuns { get; set; }
    public int? BaselineCount { get; set; }
    public int? FinalCount { get; set; }
    public int? VerifiedDelta { get; set; }
    public OperationExecutionState ExecutionState { get; set; } = OperationExecutionState.Accepted;
    public OperationGoalOutcome GoalOutcome { get; set; } = OperationGoalOutcome.Pending;
    public string Reason { get; set; } = string.Empty;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    // 证据 8：改单回执与真实生效追踪（发送时先标 PendingEngineAck，等引擎 ACK applied 才正式生效并改写目标！）
    public string PendingModifyQueueGen { get; set; } = string.Empty;
    public long PendingModifyCommandSeq { get; set; }
    public int? PendingModifyOldTargetCount { get; set; }
    public int? PendingModifyNewTargetCount { get; set; }
    public int? PendingModifyOldDurationMin { get; set; }
    public int? PendingModifyNewDurationMin { get; set; }
    public OperationGoalMode? PendingModifyGoalMode { get; set; }
    public StageModifyState ModifyState { get; set; } = StageModifyState.None;
    public string ModifyStatusNote { get; set; } = string.Empty;

    public bool IsTerminal =>
        ExecutionState is OperationExecutionState.Completed
            or OperationExecutionState.Rejected
            or OperationExecutionState.Failed
            or OperationExecutionState.Cancelled
            or OperationExecutionState.Unverified;

    public string FormatModifyStatusLine()
    {
        if (ModifyState == StageModifyState.None) return string.Empty;
        string changeText = PendingModifyNewTargetCount.HasValue
            ? $"目标 {(PendingModifyOldTargetCount?.ToString() ?? "?")} → {PendingModifyNewTargetCount.Value}"
            : (PendingModifyNewDurationMin.HasValue
                ? $"时长 {(PendingModifyOldDurationMin?.ToString() ?? "不限")} → {PendingModifyNewDurationMin.Value} 分钟"
                : "参数调整");
        string stateText = ModifyState switch
        {
            StageModifyState.PendingEngineAck => "已发给电脑，正在等引擎确认生效",
            StageModifyState.Applied => "已生效（引擎已确认）",
            StageModifyState.MissedOrNoop => $"未能生效（{ModifyStatusNote}，仍按原目标 {GoalTargetCount} 执行）",
            StageModifyState.Rejected => $"被拒绝（{ModifyStatusNote}，仍按原目标 {GoalTargetCount} 执行）",
            _ => string.Empty
        };
        return $"第 {StageIndex} 项【{GroupName}】{changeText}：{stateText}";
    }

    public string FormatStageLine()
    {
        string item = string.IsNullOrWhiteSpace(GoalItemName) ? GroupName : GoalItemName;
        if (GoalMode == OperationGoalMode.DeltaCount && GoalTargetCount > 0)
        {
            if (GoalOutcome == OperationGoalOutcome.Unverified)
                return $"{StageIndex}. {GroupName}：数量未核实（背包读数缺失）";
            if (VerifiedDelta.HasValue)
            {
                int rem = Math.Max(0, GoalTargetCount - VerifiedDelta.Value);
                return GoalOutcome == OperationGoalOutcome.Achieved
                    ? $"{StageIndex}. {item}：已取得 {VerifiedDelta.Value}/{GoalTargetCount}（目标达成）"
                    : $"{StageIndex}. {item}：已核实取得 {VerifiedDelta.Value}/{GoalTargetCount}，还差 {rem} 个";
            }
            return $"{StageIndex}. {item}：目标再采 {GoalTargetCount} 个（{FormatStageExec()}）";
        }
        if (GoalMode == OperationGoalMode.TargetStock && GoalTargetCount > 0)
        {
            if (GoalOutcome == OperationGoalOutcome.Unverified)
                return $"{StageIndex}. {GroupName}：存量未核实（背包读数缺失）";
            if (FinalCount.HasValue)
            {
                int rem = Math.Max(0, GoalTargetCount - FinalCount.Value);
                return GoalOutcome == OperationGoalOutcome.Achieved
                    ? $"{StageIndex}. {item}：背包已达 {FinalCount.Value}/{GoalTargetCount}（凑齐）"
                    : $"{StageIndex}. {item}：背包当前 {FinalCount.Value}/{GoalTargetCount}，还差 {rem} 个";
            }
            return $"{StageIndex}. {item}：目标背包凑到 {GoalTargetCount} 个（{FormatStageExec()}）";
        }
        if (GoalMode == OperationGoalMode.RunCount && PlannedRuns > 0)
        {
            return $"{StageIndex}. {GroupName}：已完成 {CompletedRuns}/{PlannedRuns} 次（{FormatStageOutcome()}）";
        }
        string extra = string.IsNullOrWhiteSpace(Reason) ? string.Empty : $"（{Reason}）";
        return $"{StageIndex}. {GroupName}：{FormatStageOutcome()}{extra}";
    }

    private string FormatStageExec() => ExecutionState switch
    {
        OperationExecutionState.Running => "运行中",
        OperationExecutionState.Paused => "已暂停",
        OperationExecutionState.Completed => "已结束",
        OperationExecutionState.Failed => "失败",
        OperationExecutionState.Cancelled => "已取消",
        OperationExecutionState.Unverified => "待核实",
        _ => "待执行"
    };

    private string FormatStageOutcome() => GoalOutcome switch
    {
        OperationGoalOutcome.Achieved => "已完成",
        OperationGoalOutcome.Partial => "部分完成",
        OperationGoalOutcome.Unverified => "结果待核实",
        OperationGoalOutcome.Failed => "未成功",
        OperationGoalOutcome.Cancelled => "已中止",
        _ => FormatStageExec()
    };
}

/// <summary>
/// 跨端共享的统一本地任务卡（QQ、浮窗、主控台三端共用同一份持久记录）
/// </summary>
public sealed class TrackedOperationRecord
{
    public int ShortNumber { get; set; }
    public string OperationId { get; set; } = string.Empty;
    public string? ParentOperationId { get; set; }
    public string SourceChannel { get; set; } = string.Empty;
    public string SessionKey { get; set; } = string.Empty;
    public string? SourceMessageId { get; set; }

    public string ActionKind { get; set; } = string.Empty; // Farm | SwitchParty | SwitchAccount | RemoveQueue | Pause | Resume | NativeFollowUp | CONSULT_DRAFT | REJECTED
    public string Summary { get; set; } = string.Empty;
    public string TargetAccountKey { get; set; } = string.Empty;
    public string TargetAccountLabel { get; set; } = string.Empty;
    public string TargetInstance { get; set; } = "default";
    public string PlanSignature { get; set; } = string.Empty;

    // 引擎关联标识
    public string QueueGeneration { get; set; } = string.Empty;
    public long CommandSeq { get; set; }
    public string EngineRunId { get; set; } = string.Empty;
    public string StageId { get; set; } = string.Empty;

    /// <summary>多段委托的子阶段明细列表（与父任务卡按 StageId 独立合并引擎回执，统一产出整单唯一结论）</summary>
    public List<TrackedStageRecord> Stages { get; set; } = new();

    // 玩家目标与观测值（单段或整单摘要）
    public OperationGoalMode GoalMode { get; set; } = OperationGoalMode.RoutesOnly;
    public string GoalItemName { get; set; } = string.Empty;
    public int GoalTargetCount { get; set; }
    public int? BaselineCount { get; set; }
    public int? FinalCount { get; set; }
    public int? VerifiedDelta { get; set; }
    public int CompletedRuns { get; set; }
    public int PlannedRuns { get; set; }

    // 四个独立维度的状态与证据
    public OperationExecutionState ExecutionState { get; set; } = OperationExecutionState.Accepted;
    public OperationGoalOutcome GoalOutcome { get; set; } = OperationGoalOutcome.Pending;
    public OperationDeliveryState DeliveryState { get; set; } = OperationDeliveryState.NotNeeded;

    public string LatestEvidence { get; set; } = string.Empty;
    public string FailureReason { get; set; } = string.Empty;
    public string NextStepHint { get; set; } = string.Empty;
    public string DeliveryNote { get; set; } = string.Empty;

    // 证据 6 & 9：本单专属作用域汇报与完成通知约定（绝不污染全局设置，且连续两单各自独立结算通知！）
    public int ScopedAutoReportMinutes { get; set; }
    public DateTime? LastScopedReportUtc { get; set; }
    public bool NotifyOnCompleteRequested { get; set; }
    public string NotifyOnCompleteSessionKey { get; set; } = string.Empty;
    public bool CompletionNotificationEmitted { get; set; }
    public string LastNotifiedOutcomeSignature { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public string FormatExecutionStateZh() => ExecutionState switch
    {
        OperationExecutionState.Accepted => "已登记",
        OperationExecutionState.Dispatched => "已发往电脑",
        OperationExecutionState.QueuedInEngine => "排队中",
        OperationExecutionState.Running => "正在执行",
        OperationExecutionState.Paused => "已暂停",
        OperationExecutionState.Completed => "已结束",
        OperationExecutionState.Rejected => "已拦截",
        OperationExecutionState.Failed => "未成功",
        OperationExecutionState.Cancelled => "已中止",
        OperationExecutionState.Unverified => "待核实",
        _ => "处理中"
    };

    public string FormatGoalOutcomeZh() => GoalOutcome switch
    {
        OperationGoalOutcome.Achieved => "已达成",
        OperationGoalOutcome.Partial => "部分完成",
        OperationGoalOutcome.Unverified => "数量待核实",
        OperationGoalOutcome.Failed => "未成功",
        OperationGoalOutcome.Cancelled => "已中止",
        _ => "进行中"
    };

    /// <summary>返回本单未达成且存在明确差额的阶段清单，供「补剩下 N 个」精确补采差额</summary>
    public List<(TrackedStageRecord Stage, int RemainingCount)> GetShortfallStages()
    {
        var list = new List<(TrackedStageRecord, int)>();
        if (Stages != null && Stages.Count > 0)
        {
            foreach (var st in Stages.OrderBy(s => s.StageIndex))
            {
                if (st.GoalOutcome == OperationGoalOutcome.Achieved) continue;
                if (st.GoalMode == OperationGoalMode.DeltaCount && st.GoalTargetCount > 0)
                {
                    int got = Math.Max(0, st.VerifiedDelta ?? 0);
                    int rem = Math.Max(0, st.GoalTargetCount - got);
                    if (rem > 0) list.Add((st, rem));
                }
                else if (st.GoalMode == OperationGoalMode.TargetStock && st.GoalTargetCount > 0)
                {
                    int cur = Math.Max(0, st.FinalCount ?? 0);
                    int rem = Math.Max(0, st.GoalTargetCount - cur);
                    if (rem > 0) list.Add((st, rem));
                }
            }
        }
        return list;
    }

    public bool IsTerminal =>
        ExecutionState is OperationExecutionState.Completed
            or OperationExecutionState.Rejected
            or OperationExecutionState.Failed
            or OperationExecutionState.Cancelled
            or OperationExecutionState.Unverified;

    /// <summary>
    /// 是否仍可接受晚到的有效引擎证据更正展示（例如重启先标 Unverified 或多段任务尚有未结算子阶段）
    /// </summary>
    public bool CanAcceptLateEvidence =>
        !IsTerminal ||
        ExecutionState == OperationExecutionState.Unverified ||
        GoalOutcome == OperationGoalOutcome.Unverified ||
        (Stages != null && Stages.Any(s => !s.IsTerminal || s.GoalOutcome is OperationGoalOutcome.Pending or OperationGoalOutcome.Unverified));

    public string ShortTag => ShortNumber > 0 ? $"#{ShortNumber}" : OperationId;

    /// <summary>
    /// P0-2 整单唯一木桶聚合裁判：
    /// 由全部子阶段共同决定整单 ExecutionState / GoalOutcome / FailureReason / NextStepHint，
    /// 无论多段按 5/5→2/5 还是 2/5→5/5 结算，手机查询、浮窗、桌面、完成通知、自动休眠和原生接力读取完全一致的整单结论！
    /// </summary>
    public void RecomputeAggregateFromStages()
    {
        if (Stages == null || Stages.Count == 0) return;

        bool anyFailed = Stages.Any(s => s.GoalOutcome == OperationGoalOutcome.Failed || s.ExecutionState is OperationExecutionState.Failed or OperationExecutionState.Rejected);
        bool anyCancelled = Stages.Any(s => s.GoalOutcome == OperationGoalOutcome.Cancelled || s.ExecutionState == OperationExecutionState.Cancelled);
        bool anyPartial = Stages.Any(s => s.GoalOutcome == OperationGoalOutcome.Partial);
        bool anyUnverified = Stages.Any(s => s.GoalOutcome == OperationGoalOutcome.Unverified || s.ExecutionState == OperationExecutionState.Unverified);
        bool anyRunning = Stages.Any(s => s.ExecutionState == OperationExecutionState.Running);
        bool anyPaused = Stages.Any(s => s.ExecutionState == OperationExecutionState.Paused);
        bool anyPending = Stages.Any(s => !s.IsTerminal || s.GoalOutcome == OperationGoalOutcome.Pending);
        bool allAchieved = Stages.All(s => s.GoalOutcome == OperationGoalOutcome.Achieved);

        if (anyFailed)
        {
            GoalOutcome = OperationGoalOutcome.Failed;
            ExecutionState = anyPending ? (anyRunning ? OperationExecutionState.Running : OperationExecutionState.Dispatched) : OperationExecutionState.Failed;
        }
        else if (anyCancelled)
        {
            GoalOutcome = OperationGoalOutcome.Cancelled;
            ExecutionState = OperationExecutionState.Cancelled;
        }
        else if (anyPartial)
        {
            GoalOutcome = OperationGoalOutcome.Partial;
            ExecutionState = anyPending ? (anyRunning ? OperationExecutionState.Running : OperationExecutionState.Dispatched) : OperationExecutionState.Completed;
        }
        else if (anyUnverified)
        {
            GoalOutcome = OperationGoalOutcome.Unverified;
            ExecutionState = anyPending ? (anyRunning ? OperationExecutionState.Running : OperationExecutionState.Dispatched) : OperationExecutionState.Unverified;
        }
        else if (allAchieved)
        {
            GoalOutcome = OperationGoalOutcome.Achieved;
            ExecutionState = OperationExecutionState.Completed;
        }
        else
        {
            GoalOutcome = OperationGoalOutcome.Pending;
            if (anyPaused) ExecutionState = OperationExecutionState.Paused;
            else if (anyRunning) ExecutionState = OperationExecutionState.Running;
        }

        // 若为单段任务，把第一段数据镜像到顶层字段保持向后兼容
        if (Stages.Count == 1)
        {
            var s0 = Stages[0];
            BaselineCount = s0.BaselineCount;
            FinalCount = s0.FinalCount;
            VerifiedDelta = s0.VerifiedDelta;
            CompletedRuns = s0.CompletedRuns;
            PlannedRuns = s0.PlannedRuns;
        }
        else
        {
            CompletedRuns = Stages.Sum(s => s.CompletedRuns);
            PlannedRuns = Stages.Sum(s => Math.Max(1, s.PlannedRuns));
        }

        var gaps = Stages.Where(s => s.GoalOutcome is OperationGoalOutcome.Partial or OperationGoalOutcome.Failed or OperationGoalOutcome.Unverified or OperationGoalOutcome.Cancelled).ToList();
        if (gaps.Count > 0)
        {
            FailureReason = string.Join("；", gaps.Select(g =>
            {
                if (g.GoalOutcome == OperationGoalOutcome.Partial && g.GoalTargetCount > 0)
                {
                    int got = g.GoalMode == OperationGoalMode.TargetStock ? (g.FinalCount ?? 0) : (g.VerifiedDelta ?? 0);
                    int rem = Math.Max(0, g.GoalTargetCount - got);
                    return $"{g.GroupName}仅达成 {got}/{g.GoalTargetCount}（还差 {rem} 个）";
                }
                return string.IsNullOrWhiteSpace(g.Reason) ? $"{g.GroupName}未完全达成({g.GoalOutcome})" : $"{g.GroupName}：{g.Reason}";
            }));

            var partialNeed = gaps.FirstOrDefault(g => g.GoalOutcome == OperationGoalOutcome.Partial && g.GoalTargetCount > 0);
            if (partialNeed != null)
            {
                int got = partialNeed.GoalMode == OperationGoalMode.TargetStock ? (partialNeed.FinalCount ?? 0) : (partialNeed.VerifiedDelta ?? 0);
                int rem = Math.Max(0, partialNeed.GoalTargetCount - got);
                string item = string.IsNullOrWhiteSpace(partialNeed.GoalItemName) ? partialNeed.GroupName : partialNeed.GoalItemName;
                NextStepHint = rem > 0 ? $"可稍后等刷新、换号或回复「再刷 {item} {rem}个」补齐剩余差额。" : "请检查路线覆盖度。";
            }
            else if (anyUnverified)
            {
                NextStepHint = "部分阶段库存未核实，请发「截屏」或「查背包」人工确认。";
            }
            else if (anyFailed)
            {
                NextStepHint = "请查看上述失败阶段原因，发「截屏」或「状态」排查后再重试。";
            }
        }
        else if (allAchieved)
        {
            FailureReason = string.Empty;
            NextStepHint = "全部阶段均已达标，无需处理。";
        }

        LatestEvidence = string.Join("；", Stages.Select(s => s.FormatStageLine()));
    }

    /// <summary>
    /// 生成面向玩家的一眼可读四要素卡片（回答：哪个号、做了什么、拿到多少/还差多少、为什么停与下一步）
    /// </summary>
    public string FormatPlayerSummary(bool includeDetails = false)
    {
        string acc = string.IsNullOrWhiteSpace(TargetAccountLabel) ? "当前账号" : TargetAccountLabel;
        string execLabel = ExecutionState switch
        {
            OperationExecutionState.Accepted => ActionKind == "CONSULT_DRAFT" ? "仅方案待确认（未启动）" : "电脑已收到，等待派发",
            OperationExecutionState.Dispatched => "已下发，等待引擎接单",
            OperationExecutionState.QueuedInEngine => "引擎已接单排队中",
            OperationExecutionState.Running => "正在执行",
            OperationExecutionState.Paused => "已暂停",
            OperationExecutionState.Completed => GoalOutcome == OperationGoalOutcome.Partial ? "执行结束（部分完成）" : "执行已结束",
            OperationExecutionState.Rejected => "已拦截/未执行",
            OperationExecutionState.Failed => "执行失败",
            OperationExecutionState.Cancelled => "已取消",
            _ => "结果待核实"
        };

        string goalText = FormatGoalProgressText();
        string deliveryText = DeliveryState switch
        {
            OperationDeliveryState.FailedSavedLocally => "｜QQ未送达(已存本机)",
            OperationDeliveryState.TextSubmittedImageFailed => "｜QQ文字已发(图失败)",
            _ => string.Empty
        };

        if (!includeDetails)
        {
            // 修复报告问题：简版同样保留投递失败标记（不再静默省略 QQ 未送达提示）
            string head = $"{ShortTag} [{acc}] {Summary} · {execLabel}{deliveryText}";
            if (!string.IsNullOrWhiteSpace(goalText)) head += $"（{goalText}）";
            if (!string.IsNullOrWhiteSpace(FailureReason)) head += $"\n原因：{FailureReason}";
            if (!string.IsNullOrWhiteSpace(NextStepHint)) head += $"\n下一步：{NextStepHint}";
            return head;
        }

        var lines = new List<string>
        {
            $"📌 任务 {ShortTag}｜账号：{acc}｜来源：{SourceChannel}{deliveryText}",
            $"• 目标：{Summary}",
            $"• 执行：{execLabel}" + (Stages.Count <= 1 && !string.IsNullOrWhiteSpace(LatestEvidence) ? $"（{LatestEvidence}）" : string.Empty)
        };
        if (Stages.Count >= 2)
        {
            lines.Add("• 分段核验结果：");
            foreach (var st in Stages.OrderBy(x => x.StageIndex))
            {
                lines.Add($"  {st.FormatStageLine()}");
            }
        }
        else if (!string.IsNullOrWhiteSpace(goalText))
        {
            lines.Add($"• 成果：{goalText}");
        }
        if (!string.IsNullOrWhiteSpace(FailureReason))
            lines.Add($"• 原因：{FailureReason}");
        if (!string.IsNullOrWhiteSpace(DeliveryNote))
            lines.Add($"• 通知：{DeliveryNote}");
        if (!string.IsNullOrWhiteSpace(NextStepHint))
            lines.Add($"• 建议：{NextStepHint}");
        return string.Join("\n", lines);
    }

    public string FormatGoalProgressText()
    {
        if (Stages != null && Stages.Count >= 2)
        {
            return string.Join("；", Stages.OrderBy(s => s.StageIndex).Select(s => s.FormatStageLine()));
        }
        if (GoalMode == OperationGoalMode.DeltaCount && GoalTargetCount > 0)
        {
            string item = string.IsNullOrWhiteSpace(GoalItemName) ? "目标材料" : GoalItemName;
            if (GoalOutcome == OperationGoalOutcome.Unverified)
                return $"{item} 数量未核实（背包读数缺失）";
            if (VerifiedDelta.HasValue)
            {
                int rem = Math.Max(0, GoalTargetCount - VerifiedDelta.Value);
                return GoalOutcome == OperationGoalOutcome.Achieved
                    ? $"{item} 已取得 {VerifiedDelta.Value}/{GoalTargetCount}（目标达成）"
                    : $"{item} 已核实取得 {VerifiedDelta.Value}/{GoalTargetCount}，还差 {rem} 个";
            }
            return $"目标再采 {GoalTargetCount} 个 {item}（等待盘点）";
        }

        if (GoalMode == OperationGoalMode.TargetStock && GoalTargetCount > 0)
        {
            string item = string.IsNullOrWhiteSpace(GoalItemName) ? "目标材料" : GoalItemName;
            if (GoalOutcome == OperationGoalOutcome.Unverified)
                return $"{item} 存量未核实（背包读数缺失）";
            if (FinalCount.HasValue)
            {
                int rem = Math.Max(0, GoalTargetCount - FinalCount.Value);
                return GoalOutcome == OperationGoalOutcome.Achieved
                    ? $"{item} 背包已达 {FinalCount.Value}/{GoalTargetCount}（凑齐）"
                    : $"{item} 背包当前 {FinalCount.Value}/{GoalTargetCount}，还差 {rem} 个";
            }
            return $"目标背包凑到 {GoalTargetCount} 个 {item}";
        }

        if (GoalMode == OperationGoalMode.RunCount && PlannedRuns > 0)
        {
            return $"已完成 {CompletedRuns}/{PlannedRuns} 次";
        }

        return GoalOutcome switch
        {
            OperationGoalOutcome.Achieved => "已完成",
            OperationGoalOutcome.Partial => "部分完成",
            OperationGoalOutcome.Unverified => "结果待核实",
            OperationGoalOutcome.Failed => "未成功",
            OperationGoalOutcome.Cancelled => "已中止",
            _ => string.Empty
        };
    }
}

/// <summary>
/// 跨端队列代际与命令水位统一比较器（跨端报告 06：显示、撤回与引擎三处共用同一判定）
/// </summary>
public static class QueueWatermarkComparer
{
    public static bool IsSameGeneration(string? commandGeneration, string? runtimeGeneration)
    {
        string cg = (commandGeneration ?? string.Empty).Trim();
        string rg = (runtimeGeneration ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cg) || string.IsNullOrEmpty(rg)) return true; // 兼容老版无代际文件
        return string.Equals(cg, rg, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判定指定 (commandGeneration, commandSeq) 是否仍处于“待引擎消费”状态。
    /// 若队列已换代而引擎镜像仍停留在旧代，旧代的高水位绝不能盖住新代 seq=1 的待执行命令！
    /// </summary>
    public static bool IsCommandPending(
        string? commandGeneration,
        long commandSeq,
        string? runtimeGeneration,
        long runtimeLastHandledSeq,
        IReadOnlyList<Scheduling.CommandAckRecord>? runtimeAcks = null)
    {
        if (commandSeq <= 0) return false;
        string cg = (commandGeneration ?? string.Empty).Trim();
        string rg = (runtimeGeneration ?? string.Empty).Trim();

        // 若两者均有代际且不相等：说明命令文件已进入新代，而运行镜像尚未切到新代 -> 该命令仍在等待消费！
        if (!string.IsNullOrEmpty(cg) && !string.IsNullOrEmpty(rg) &&
            !string.Equals(cg, rg, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (runtimeLastHandledSeq > 0 && commandSeq <= runtimeLastHandledSeq)
            return false;

        if (runtimeAcks != null)
        {
            foreach (var ack in runtimeAcks)
            {
                if (ack.Seq != commandSeq) continue;
                if (IsSameGeneration(cg, string.IsNullOrWhiteSpace(ack.QueueGeneration) ? rg : ack.QueueGeneration))
                    return false;
            }
        }
        return true;
    }

    public static Scheduling.CommandAckRecord? FindMatchingAck(
        string? commandGeneration,
        long commandSeq,
        string? runtimeGeneration,
        IReadOnlyList<Scheduling.CommandAckRecord>? runtimeAcks)
    {
        if (commandSeq <= 0 || runtimeAcks == null || runtimeAcks.Count == 0) return null;
        string cg = (commandGeneration ?? string.Empty).Trim();
        string rg = (runtimeGeneration ?? string.Empty).Trim();
        for (int i = runtimeAcks.Count - 1; i >= 0; i--)
        {
            var ack = runtimeAcks[i];
            if (ack.Seq != commandSeq) continue;
            string ackGen = string.IsNullOrWhiteSpace(ack.QueueGeneration) ? rg : ack.QueueGeneration;
            if (IsSameGeneration(cg, ackGen)) return ack;
        }
        return null;
    }
}

/// <summary>
/// 实机 Bug #3b 队伍名称同音/模糊纠错器（如把语音/手误“永动队”自动对齐到已知队伍“永冻队”）
/// </summary>
public static class PartyNameFuzzyMatcher
{
    public static (string ResolvedName, bool WasCorrected, string? OriginalInput) ResolveKnownPartyName(
        string rawInput,
        IEnumerable<string>? knownPartyNames)
    {
        string clean = (rawInput ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(clean) || knownPartyNames == null)
            return (clean, false, null);

        var candidates = knownPartyNames
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (candidates.Count == 0) return (clean, false, null);

        // 1. 精确命中直接返回
        var exact = candidates.FirstOrDefault(c => string.Equals(c, clean, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return (exact, false, null);

        // 2. 去掉末尾“队/队伍”后精确命中（如输入「永冻」匹配「永冻队」）
        string StripSuffix(string s) => s.EndsWith("队伍", StringComparison.Ordinal) ? s[..^2]
            : (s.EndsWith("队", StringComparison.Ordinal) ? s[..^1] : s);

        string cleanCore = StripSuffix(clean);
        var coreExact = candidates.FirstOrDefault(c => string.Equals(StripSuffix(c), cleanCore, StringComparison.OrdinalIgnoreCase));
        if (coreExact != null) return (coreExact, !string.Equals(coreExact, clean, StringComparison.Ordinal), clean);

        // 3. 语音同音/编辑距离模糊纠错（如「永动队」->「永冻队」，仅在唯一高置信度 >= 0.72 时自动纠正）
        string? best = null;
        double bestScore = 0;
        double secondScore = 0;
        foreach (string c in candidates)
        {
            double s1 = Knowledge.ChineseFuzzyMatcher.ComputeSimilarity(clean, c);
            double s2 = (cleanCore.Length >= 2 && StripSuffix(c).Length >= 2)
                ? Knowledge.ChineseFuzzyMatcher.ComputeSimilarity(cleanCore, StripSuffix(c))
                : 0;
            double score = Math.Max(s1, s2);
            if (score > bestScore)
            {
                secondScore = bestScore;
                bestScore = score;
                best = c;
            }
            else if (score > secondScore)
            {
                secondScore = score;
            }
        }

        if (best != null && bestScore >= 0.72 && (bestScore - secondScore >= 0.08 || bestScore >= 0.85))
        {
            return (best, true, clean);
        }

        return (clean, false, null);
    }
}
