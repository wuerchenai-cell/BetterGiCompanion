using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Operations;
using Companion.Core.Scheduling;
using Companion.Core.StateMachine;

namespace Companion.Application.Operations;

/// <summary>
/// 跨端统一任务卡协调器（三端单一事实源 · 多阶段整单聚合版）：
/// 1. 分开保存主委托与每个子阶段（TrackedStageRecord），按 (OperationId, StageId) 合并全部引擎结果，彻底杜绝首段吞次段/末段掩前段；
/// 2. 支持晚到有效引擎证据更正（如启动对账暂标 Unverified 后收到真实结果），同时保持派发严格幂等；
/// 3. 绑定每个会话的队列展示快照防误删，并隔离不同账号的最近查询（不静默跨号回退）；
/// 4. 记录未执行的咨询草案与拦截拒绝原因，让玩家追问「为什么没动 / 还差多少」随时有据可查。
/// </summary>
public sealed class OperationCoordinatorService
{
    private readonly IOperationLedgerStore _store;
    private readonly ISchedulerEngineBridge? _bridge;
    private readonly IAuditLogger _logger;
    private readonly ConcurrentDictionary<string, QueuePresentationSnapshot> _queuePresentations = new(StringComparer.OrdinalIgnoreCase);

    public event Action<TrackedOperationRecord>? OperationUpdated;

    public OperationCoordinatorService(
        IOperationLedgerStore store,
        IAuditLogger logger,
        ISchedulerEngineBridge? bridge = null)
    {
        _store = store;
        _logger = logger;
        _bridge = bridge;
    }

    public IOperationLedgerStore Ledger => _store;

    public IReadOnlyList<TrackedOperationRecord> GetRecentOperations(int maxCount = 20) =>
        _store.GetRecent(maxCount);

    public TrackedOperationRecord? TryGetByNumber(int shortNumber) =>
        _store.FindByIdOrNumber(shortNumber.ToString());

    public TrackedOperationRecord? TryGetLatest(string? accountKey = null) =>
        _store.GetLatest(accountKey);

    /// <summary>
    /// 供监控器与自动收尾获取与当前引擎运行（或本轮刚结算）精确关联的整单任务卡，彻底废除单看 RecentGoalResults.LastOrDefault()！
    /// </summary>
    public TrackedOperationRecord? TryResolveOperationForRun(string? engineRunId, string? accountKey, IReadOnlyList<GoalResultRecord>? recentGoalResults = null)
    {
        var recent = _store.GetRecent(30);
        if (recentGoalResults != null && recentGoalResults.Count > 0)
        {
            for (int i = recentGoalResults.Count - 1; i >= 0; i--)
            {
                var g = recentGoalResults[i];
                var hit = recent.FirstOrDefault(o =>
                    (!string.IsNullOrWhiteSpace(g.OperationId) && string.Equals(o.OperationId, g.OperationId, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(g.StageId) && (string.Equals(o.StageId, g.StageId, StringComparison.OrdinalIgnoreCase) || o.Stages.Any(s => string.Equals(s.StageId, g.StageId, StringComparison.OrdinalIgnoreCase)))));
                if (hit != null) return hit;
            }
        }
        if (!string.IsNullOrWhiteSpace(engineRunId))
        {
            var byRun = recent.FirstOrDefault(o =>
                string.Equals(o.EngineRunId, engineRunId, StringComparison.Ordinal) &&
                o.ActionKind is not ("CONSULT_DRAFT" or "REJECTED"));
            if (byRun != null) return byRun;
        }
        if (!string.IsNullOrWhiteSpace(accountKey))
        {
            return recent.FirstOrDefault(o =>
                string.Equals(o.TargetAccountKey, accountKey, StringComparison.OrdinalIgnoreCase) &&
                o.ActionKind is not ("CONSULT_DRAFT" or "REJECTED"));
        }
        return null;
    }

    private TrackedOperationRecord? UpdateRecord(string operationId, Action<TrackedOperationRecord> mutator)
    {
        var rec = _store.FindByIdOrNumber(operationId);
        if (rec == null) return null;
        mutator(rec);
        rec.UpdatedAtUtc = DateTime.UtcNow;
        _store.Upsert(rec);
        return rec;
    }

    /// <summary>
    /// 登记一条新操作并分配跨端短号 #N；若同一平台 SourceMessageId 曾已处理，直接返回原记录防重！
    /// </summary>
    public (TrackedOperationRecord Record, bool IsDuplicateMessage) BeginOperation(
        string actionKind,
        string summary,
        OperationSessionContext? session,
        string accountKey,
        string accountLabel,
        OperationGoalMode goalMode = OperationGoalMode.RoutesOnly,
        string goalItemName = "",
        int goalTargetCount = 0,
        int plannedRuns = 0,
        string? parentOperationId = null)
    {
        var effectiveSession = session ?? OperationSessionContext.SchedulerTimer;
        if (!string.IsNullOrWhiteSpace(effectiveSession.SourceMessageId))
        {
            var existing = _store.FindBySourceMessageId(effectiveSession.SourceMessageId);
            if (existing != null)
            {
                _logger.Info("Operations", $"拦截重复投递消息 msgId={effectiveSession.SourceMessageId}，返回已有任务 #{existing.ShortNumber}");
                return (existing, true);
            }
        }

        var rec = _store.CreateOperation(
            actionKind,
            summary,
            effectiveSession,
            accountKey,
            accountLabel,
            "default",
            parentOperationId);

        rec.GoalMode = goalMode;
        rec.GoalItemName = goalItemName ?? string.Empty;
        rec.GoalTargetCount = Math.Max(0, goalTargetCount);
        rec.PlannedRuns = Math.Max(0, plannedRuns);
        rec.UpdatedAtUtc = DateTime.UtcNow;
        _store.Upsert(rec);

        _logger.Info("Operations", $"登记任务卡 #{rec.ShortNumber} [{actionKind}] {summary} (acc={PrivacySanitizer.MaskAccountKey(accountKey)}, src={effectiveSession.SourceChannel})");
        RaiseUpdated(rec);
        return (rec, false);
    }

    /// <summary>
    /// P0-2：为多段（或单段）委托写入完整的子阶段明细，后续每个阶段按 StageId 独立核算！
    /// </summary>
    public void AttachStages(string operationId, IReadOnlyList<FarmStage> stages)
    {
        if (stages == null || stages.Count == 0) return;
        var updated = UpdateRecord(operationId, op =>
        {
            op.Stages = stages.Select((st, idx) => new TrackedStageRecord
            {
                StageIndex = idx + 1,
                StageId = st.StageId,
                GroupName = st.GroupName,
                TaskKind = string.IsNullOrWhiteSpace(st.TaskKind) ? FarmTaskKinds.Pathing : st.TaskKind,
                GoalMode = ResolveStageGoalMode(st),
                GoalItemName = !string.IsNullOrWhiteSpace(st.TargetItemName) ? st.TargetItemName : st.GroupName,
                GoalTargetCount = st.TargetItemCount > 0 ? st.TargetItemCount : st.RoundCount,
                DurationMinutes = st.DurationMinutes,
                PlannedRuns = st.RoundCount > 0 ? st.RoundCount : Math.Max(1, st.RouteCount),
                ExecutionState = OperationExecutionState.Accepted,
                GoalOutcome = OperationGoalOutcome.Pending,
                UpdatedAtUtc = DateTime.UtcNow
            }).ToList();
            op.StageId = stages[0].StageId;
        });
        if (updated != null) RaiseUpdated(updated);
    }

    /// <summary>
    /// P1 中途改单：同步修改任务卡内第 N 项子阶段的目标参数，保留其余阶段原样。
    /// </summary>
    public TrackedStageRecord? UpdateStageGoalParameters(
        string operationId,
        int oneBasedStageIndex,
        int? newTargetCount,
        int? newDurationMinutes,
        OperationGoalMode? newGoalMode)
    {
        TrackedStageRecord? targetStage = null;
        var updated = UpdateRecord(operationId, op =>
        {
            targetStage = op.Stages.FirstOrDefault(s => s.StageIndex == oneBasedStageIndex);
            if (targetStage == null) return;
            if (newTargetCount.HasValue && newTargetCount.Value > 0)
            {
                targetStage.GoalTargetCount = newTargetCount.Value;
                if (targetStage.GoalMode == OperationGoalMode.RoutesOnly)
                    targetStage.GoalMode = newGoalMode ?? OperationGoalMode.DeltaCount;
            }
            if (newGoalMode.HasValue && newGoalMode.Value != OperationGoalMode.RoutesOnly)
            {
                targetStage.GoalMode = newGoalMode.Value;
            }
            if (newDurationMinutes.HasValue && newDurationMinutes.Value > 0)
            {
                targetStage.DurationMinutes = newDurationMinutes.Value;
            }
            targetStage.UpdatedAtUtc = DateTime.UtcNow;
            if (op.Stages.Count == 1)
            {
                op.GoalTargetCount = targetStage.GoalTargetCount;
                op.GoalMode = targetStage.GoalMode;
            }
        });
        if (updated != null) RaiseUpdated(updated);
        return targetStage;
    }

    /// <summary>
    /// 证据 8：登记已发往引擎的改单请求（PendingEngineAck），绝不提前假称“已生效”，等待引擎 ACK applied 后再正式更新目标！
    /// </summary>
    public TrackedStageRecord? MarkStageModifyPending(
        string operationId,
        int oneBasedStageIndex,
        string queueGeneration,
        long commandSeq,
        int? newTargetCount,
        int? newDurationMinutes,
        OperationGoalMode? newGoalMode)
    {
        TrackedStageRecord? targetStage = null;
        var updated = UpdateRecord(operationId, op =>
        {
            targetStage = op.Stages.FirstOrDefault(s => s.StageIndex == oneBasedStageIndex);
            if (targetStage == null) return;
            targetStage.PendingModifyQueueGen = queueGeneration ?? string.Empty;
            targetStage.PendingModifyCommandSeq = commandSeq;
            targetStage.PendingModifyOldTargetCount = targetStage.GoalTargetCount;
            targetStage.PendingModifyNewTargetCount = newTargetCount;
            targetStage.PendingModifyOldDurationMin = targetStage.DurationMinutes;
            targetStage.PendingModifyNewDurationMin = newDurationMinutes;
            targetStage.PendingModifyGoalMode = newGoalMode;
            targetStage.ModifyState = StageModifyState.PendingEngineAck;
            targetStage.ModifyStatusNote = "已发给电脑，等待引擎确认";
            targetStage.UpdatedAtUtc = DateTime.UtcNow;
        });
        if (updated != null) RaiseUpdated(updated);
        return targetStage;
    }

    /// <summary>
    /// 证据 6 & 9：把“单子跑着的时候每 N 分钟汇报一次”与“做完把结果发给我”绑定在具体任务卡上，绝不污染全局设置！
    /// </summary>
    public TrackedOperationRecord? ConfigureOperationNotifications(
        string operationId,
        int? scopedAutoReportMinutes = null,
        bool? notifyOnComplete = null,
        string? notifySessionKey = null)
    {
        var updated = UpdateRecord(operationId, op =>
        {
            if (scopedAutoReportMinutes.HasValue && scopedAutoReportMinutes.Value >= 0)
            {
                op.ScopedAutoReportMinutes = Math.Clamp(scopedAutoReportMinutes.Value, 0, 240);
                if (op.ScopedAutoReportMinutes > 0 && !op.LastScopedReportUtc.HasValue)
                    op.LastScopedReportUtc = DateTime.UtcNow;
            }
            if (notifyOnComplete.HasValue)
            {
                op.NotifyOnCompleteRequested = notifyOnComplete.Value;
            }
            if (!string.IsNullOrWhiteSpace(notifySessionKey))
            {
                op.NotifyOnCompleteSessionKey = notifySessionKey;
            }
        });
        if (updated != null) RaiseUpdated(updated);
        return updated;
    }

    /// <summary>标记某张单据已完成当前结果签名的结算通知（支持连续两单各自独立结算 + 晚到实质更正补发）</summary>
    public void MarkCompletionNotified(string operationId, string outcomeSignature)
    {
        var updated = UpdateRecord(operationId, op =>
        {
            op.CompletionNotificationEmitted = true;
            op.LastNotifiedOutcomeSignature = outcomeSignature ?? string.Empty;
        });
        if (updated != null) RaiseUpdated(updated);
    }

    /// <summary>记录本单专属定时进度播报的最近一次播报时间</summary>
    public void TouchScopedAutoReportTime(string operationId, DateTime utcNow)
    {
        UpdateRecord(operationId, op => op.LastScopedReportUtc = utcNow);
    }

    /// <summary>
    /// 证据 8：供玩家追问「改好了没？」「第二项改了吗？」时，精确复述旧值、新值、所涉阶段与引擎真实确认结果。
    /// </summary>
    public string QueryLatestModifyStatusReport(string? currentAccountKey)
    {
        var recent = _store.GetRecent(25);
        TrackedOperationRecord? op = null;
        if (!string.IsNullOrWhiteSpace(currentAccountKey) && !string.Equals(currentAccountKey, "default", StringComparison.OrdinalIgnoreCase))
        {
            op = recent.FirstOrDefault(o =>
                string.Equals(o.TargetAccountKey, currentAccountKey, StringComparison.OrdinalIgnoreCase) &&
                o.Stages.Any(s => s.ModifyState != StageModifyState.None));
        }
        op ??= recent.FirstOrDefault(o => o.Stages.Any(s => s.ModifyState != StageModifyState.None));

        if (op == null)
        {
            return "最近没有待确认或刚执行的改单记录。如需调整当前委托，可发「第二项只采 2 个」。";
        }

        var modifiedStages = op.Stages.Where(s => s.ModifyState != StageModifyState.None).OrderBy(s => s.StageIndex).ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"🔍 委托 {op.ShortTag} 改单状态核对：");
        foreach (var st in modifiedStages)
        {
            sb.AppendLine($"• {st.FormatModifyStatusLine()}");
            if (st.IsTerminal)
            {
                sb.AppendLine($"  （该项已结束：{st.FormatStageLine()}）");
            }
        }
        var unchanged = op.Stages.Where(s => s.ModifyState == StageModifyState.None).OrderBy(s => s.StageIndex).ToList();
        if (unchanged.Count > 0)
        {
            sb.AppendLine("• 其余阶段保持原计划：" + string.Join("；", unchanged.Select(u =>
                u.GoalTargetCount > 0 ? $"第 {u.StageIndex} 项 {u.GroupName}({u.GoalTargetCount}个)" : $"第 {u.StageIndex} 项 {u.GroupName}")));
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// P1：把未执行的咨询方案（CONSULT_DRAFT）或被拦截/拒绝原因（REJECTED）也纳入最近记录，供玩家追问「为什么没动」回查！
    /// </summary>
    public TrackedOperationRecord RecordDraftOrRejection(
        string actionKind,
        string summary,
        OperationSessionContext? session,
        string accountKey,
        string accountLabel,
        string reason,
        string nextStepHint,
        bool isRejected = false)
    {
        var effectiveSession = session ?? OperationSessionContext.SchedulerTimer;
        var rec = _store.CreateOperation(actionKind, summary, effectiveSession, accountKey, accountLabel);
        rec.ExecutionState = isRejected ? OperationExecutionState.Rejected : OperationExecutionState.Accepted;
        rec.GoalOutcome = isRejected ? OperationGoalOutcome.Failed : OperationGoalOutcome.Pending;
        rec.FailureReason = isRejected ? reason : string.Empty;
        rec.LatestEvidence = isRejected ? string.Empty : reason;
        rec.NextStepHint = nextStepHint ?? string.Empty;
        rec.UpdatedAtUtc = DateTime.UtcNow;
        _store.Upsert(rec);
        RaiseUpdated(rec);
        return rec;
    }

    public void MarkDispatched(
        string operationId,
        string queueGeneration,
        long commandSeq,
        string stageId,
        string engineRunId,
        string planSignature,
        string evidence,
        OperationExecutionState state = OperationExecutionState.Dispatched)
    {
        var updated = UpdateRecord(operationId, op =>
        {
            if (!string.IsNullOrWhiteSpace(queueGeneration)) op.QueueGeneration = queueGeneration;
            if (commandSeq > 0) op.CommandSeq = commandSeq;
            if (!string.IsNullOrWhiteSpace(stageId)) op.StageId = stageId;
            if (!string.IsNullOrWhiteSpace(engineRunId)) op.EngineRunId = engineRunId;
            if (!string.IsNullOrWhiteSpace(planSignature)) op.PlanSignature = planSignature;
            if (!string.IsNullOrWhiteSpace(evidence)) op.LatestEvidence = evidence;
            if (!op.IsTerminal) op.ExecutionState = state;
            foreach (var st in op.Stages)
            {
                if (st.ExecutionState == OperationExecutionState.Accepted)
                    st.ExecutionState = OperationExecutionState.Dispatched;
            }
        });
        if (updated != null) RaiseUpdated(updated);
    }

    public void MarkExecutionOutcome(
        string operationId,
        OperationExecutionState execState,
        OperationGoalOutcome goalOutcome,
        string evidenceOrReason,
        string nextStepHint = "",
        bool isFailure = false)
    {
        var updated = UpdateRecord(operationId, op =>
        {
            op.ExecutionState = execState;
            op.GoalOutcome = goalOutcome;
            if (isFailure)
                op.FailureReason = evidenceOrReason;
            else if (!string.IsNullOrWhiteSpace(evidenceOrReason))
                op.LatestEvidence = evidenceOrReason;
            if (!string.IsNullOrWhiteSpace(nextStepHint))
                op.NextStepHint = nextStepHint;
        });
        if (updated != null) RaiseUpdated(updated);
    }

    public void RecordDeliveryOutcome(string operationId, OperationDeliveryState deliveryState, string note = "")
    {
        var updated = UpdateRecord(operationId, op =>
        {
            op.DeliveryState = deliveryState;
            op.DeliveryNote = note ?? string.Empty;
        });
        if (updated != null) RaiseUpdated(updated);
    }

    /// <summary>
    /// 从最新 SessionSnapshot 同步推进全部活跃或可接受晚到证据的任务卡：
    /// • 按 (OperationId, StageId) 合并全部阶段结果（绝不用 FirstOrDefault 丢掉第二段！）；
    /// • 支持晚到有效引擎回执更正 Unverified 状态，同时严守派发幂等！
    /// </summary>
    public List<TrackedOperationRecord> SyncFromSnapshot(SessionSnapshot snap)
    {
        var changed = new List<TrackedOperationRecord>();
        var recent = _store.GetRecent(40);
        if (recent.Count == 0) return changed;

        var acks = snap.RecentCommandAcks ?? Array.Empty<CommandAckRecord>();
        var goalResults = snap.RecentGoalResults ?? Array.Empty<GoalResultRecord>();

        foreach (var op in recent)
        {
            if (op.ActionKind is "CONSULT_DRAFT" or "REJECTED") continue;

            // 1. 查找与该任务卡匹配的【全部】引擎阶段结果（无论顺序 5/5->2/5 还是 2/5->5/5 都完整收集！）
            var matchedGoals = goalResults.Where(g =>
                (!string.IsNullOrWhiteSpace(op.OperationId) && string.Equals(g.OperationId, op.OperationId, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(op.StageId) && string.Equals(g.StageId, op.StageId, StringComparison.OrdinalIgnoreCase)) ||
                op.Stages.Any(s => !string.IsNullOrWhiteSpace(s.StageId) && string.Equals(g.StageId, s.StageId, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (matchedGoals.Count > 0)
            {
                // 仅当任务尚可接受晚到证据，或至少有一个子阶段的结果相比已落盘状态发生了实质更新时写入（幂等不重刷）
                bool shouldApply = op.CanAcceptLateEvidence || HasNewerStageEvidence(op, matchedGoals);
                if (shouldApply)
                {
                    bool mutated = false;
                    var updated = UpdateRecord(op.OperationId, target =>
                    {
                        if (target.Stages.Count > 0)
                        {
                            foreach (var gr in matchedGoals)
                            {
                                var stRec = target.Stages.FirstOrDefault(s =>
                                    !string.IsNullOrWhiteSpace(gr.StageId) &&
                                    string.Equals(s.StageId, gr.StageId, StringComparison.OrdinalIgnoreCase))
                                    ?? target.Stages.FirstOrDefault(s => string.Equals(s.GroupName, gr.GroupName, StringComparison.OrdinalIgnoreCase));
                                if (stRec != null && ApplyGoalResultToStage(stRec, gr))
                                {
                                    mutated = true;
                                }
                            }
                            if (mutated)
                            {
                                target.RecomputeAggregateFromStages();
                            }
                        }
                        else
                        {
                            // 兼容旧单段无 Stages 列表记录
                            ApplyGoalResultLegacySingle(target, matchedGoals[^1]);
                            mutated = true;
                        }
                    });
                    if (mutated && updated != null)
                    {
                        changed.Add(updated);
                        RaiseUpdated(updated);
                    }
                }
            }

            // 1b. 证据 8：同步所有待引擎确认的阶段改单 ACK（UPDATE_QUEUED_STAGE / UPDATE_ACTIVE_STAGE），仅在引擎回 applied 后才正式更新目标！
            if (acks.Count > 0 && op.Stages.Any(s => s.ModifyState == StageModifyState.PendingEngineAck && s.PendingModifyCommandSeq > 0))
            {
                bool modChanged = false;
                var modUpdated = UpdateRecord(op.OperationId, target =>
                {
                    foreach (var st in target.Stages.Where(s => s.ModifyState == StageModifyState.PendingEngineAck && s.PendingModifyCommandSeq > 0))
                    {
                        var modAck = QueueWatermarkComparer.FindMatchingAck(st.PendingModifyQueueGen, st.PendingModifyCommandSeq, snap.QueueGeneration, acks);
                        if (modAck == null) continue;
                        string ackSt = (modAck.Status ?? string.Empty).Trim().ToLowerInvariant();
                        if (ackSt == "applied")
                        {
                            if (st.PendingModifyNewTargetCount.HasValue && st.PendingModifyNewTargetCount.Value > 0)
                            {
                                st.GoalTargetCount = st.PendingModifyNewTargetCount.Value;
                                if (st.GoalMode == OperationGoalMode.RoutesOnly)
                                    st.GoalMode = st.PendingModifyGoalMode ?? OperationGoalMode.DeltaCount;
                            }
                            if (st.PendingModifyGoalMode.HasValue && st.PendingModifyGoalMode.Value != OperationGoalMode.RoutesOnly)
                                st.GoalMode = st.PendingModifyGoalMode.Value;
                            if (st.PendingModifyNewDurationMin.HasValue && st.PendingModifyNewDurationMin.Value > 0)
                                st.DurationMinutes = st.PendingModifyNewDurationMin.Value;

                            st.ModifyState = StageModifyState.Applied;
                            st.ModifyStatusNote = "引擎已确认生效";
                            st.UpdatedAtUtc = DateTime.UtcNow;
                            if (target.Stages.Count == 1)
                            {
                                target.GoalTargetCount = st.GoalTargetCount;
                                target.GoalMode = st.GoalMode;
                            }
                            modChanged = true;
                        }
                        else if (ackSt == "noop")
                        {
                            st.ModifyState = StageModifyState.MissedOrNoop;
                            st.ModifyStatusNote = string.Equals(modAck.Reason, "stage_not_in_queue", StringComparison.OrdinalIgnoreCase)
                                ? "修改抵达前该项已不在排队中"
                                : (string.Equals(modAck.Reason, "stage_not_active", StringComparison.OrdinalIgnoreCase)
                                    ? "修改抵达前该项已切换结束"
                                    : $"未命中目标阶段({modAck.Reason})");
                            st.UpdatedAtUtc = DateTime.UtcNow;
                            modChanged = true;
                        }
                        else if (ackSt is "rejected" or "failed")
                        {
                            st.ModifyState = StageModifyState.Rejected;
                            st.ModifyStatusNote = string.IsNullOrWhiteSpace(modAck.Reason) ? "引擎拒绝修改" : modAck.Reason;
                            st.UpdatedAtUtc = DateTime.UtcNow;
                            modChanged = true;
                        }
                    }
                });
                if (modChanged && modUpdated != null)
                {
                    if (!changed.Any(c => c.OperationId == modUpdated.OperationId)) changed.Add(modUpdated);
                    RaiseUpdated(modUpdated);
                }
            }

            // 如果经过阶段同步已全段终结，无需再覆盖运行态
            var latestOp = _store.FindByIdOrNumber(op.OperationId);
            if (latestOp == null || !latestOp.CanAcceptLateEvidence) continue;

            // 2. 匹配命令回执（实验⑤ 换队失败绝不标 applied + 跨端 06 同代精确匹配）
            if (latestOp.CommandSeq > 0 && acks.Count > 0 && !latestOp.IsTerminal)
            {
                var matchedAck = QueueWatermarkComparer.FindMatchingAck(latestOp.QueueGeneration, latestOp.CommandSeq, snap.QueueGeneration, acks);
                if (matchedAck != null)
                {
                    var updated = UpdateRecord(latestOp.OperationId, target => ApplyCommandAck(target, matchedAck));
                    if (updated != null)
                    {
                        changed.Add(updated);
                        RaiseUpdated(updated);
                    }
                    continue;
                }
            }

            // 3. 活跃阶段态同步（运行中 / 已暂停 / 人工取消）
            if (latestOp.IsTerminal) continue;
            var activeStageRec = latestOp.Stages.FirstOrDefault(s =>
                !string.IsNullOrWhiteSpace(snap.ActiveStageId) &&
                string.Equals(s.StageId, snap.ActiveStageId, StringComparison.OrdinalIgnoreCase));
            bool stageMatchesActive = activeStageRec != null ||
                                      (!string.IsNullOrWhiteSpace(latestOp.StageId) &&
                                       string.Equals(latestOp.StageId, snap.ActiveStageId, StringComparison.OrdinalIgnoreCase));

            if (stageMatchesActive && snap.IsActivelyWorking)
            {
                bool needUpdate = latestOp.ExecutionState != OperationExecutionState.Running ||
                                  (activeStageRec != null && activeStageRec.ExecutionState != OperationExecutionState.Running);
                if (needUpdate)
                {
                    var updated = UpdateRecord(latestOp.OperationId, target =>
                    {
                        target.ExecutionState = OperationExecutionState.Running;
                        if (!string.IsNullOrWhiteSpace(snap.EngineRunId)) target.EngineRunId = snap.EngineRunId;
                        var st = target.Stages.FirstOrDefault(s => string.Equals(s.StageId, snap.ActiveStageId, StringComparison.OrdinalIgnoreCase));
                        if (st != null && !st.IsTerminal) st.ExecutionState = OperationExecutionState.Running;
                        target.LatestEvidence = $"引擎正在执行【{snap.GroupName}】（{snap.CompletedTasks}/{Math.Max(1, snap.TotalTasks)}）";
                    });
                    if (updated != null)
                    {
                        changed.Add(updated);
                        RaiseUpdated(updated);
                    }
                }
            }
            else if (stageMatchesActive && snap.Phase == SessionRunPhase.Paused && latestOp.ExecutionState != OperationExecutionState.Paused)
            {
                var updated = UpdateRecord(latestOp.OperationId, target =>
                {
                    target.ExecutionState = OperationExecutionState.Paused;
                    var st = target.Stages.FirstOrDefault(s => string.Equals(s.StageId, snap.ActiveStageId, StringComparison.OrdinalIgnoreCase));
                    if (st != null && !st.IsTerminal) st.ExecutionState = OperationExecutionState.Paused;
                    target.LatestEvidence = $"已在【{snap.GroupName}】暂停挂起";
                    target.NextStepHint = "发送「继续」或在浮窗点击恢复即可继续执行。";
                });
                if (updated != null)
                {
                    changed.Add(updated);
                    RaiseUpdated(updated);
                }
            }
            else if (snap.LastRunWasCancelled &&
                     (stageMatchesActive ||
                      (!string.IsNullOrWhiteSpace(latestOp.EngineRunId) && string.Equals(latestOp.EngineRunId, snap.EngineRunId, StringComparison.Ordinal))) &&
                     latestOp.ExecutionState is OperationExecutionState.Running or OperationExecutionState.Paused or OperationExecutionState.Dispatched)
            {
                var updated = UpdateRecord(latestOp.OperationId, target =>
                {
                    foreach (var st in target.Stages.Where(s => !s.IsTerminal))
                    {
                        st.ExecutionState = OperationExecutionState.Cancelled;
                        st.GoalOutcome = OperationGoalOutcome.Cancelled;
                        st.Reason = "任务已按停止指令中止";
                    }
                    if (target.Stages.Count > 0)
                    {
                        target.RecomputeAggregateFromStages();
                    }
                    else
                    {
                        target.ExecutionState = OperationExecutionState.Cancelled;
                        target.GoalOutcome = OperationGoalOutcome.Cancelled;
                        target.FailureReason = "任务已按停止指令中止";
                        target.NextStepHint = "如需续刷，请重新下发任务指令。";
                    }
                });
                if (updated != null)
                {
                    changed.Add(updated);
                    RaiseUpdated(updated);
                }
            }
        }

        return changed;
    }

    private static bool HasNewerStageEvidence(TrackedOperationRecord op, List<GoalResultRecord> matchedGoals)
    {
        if (op.Stages.Count == 0)
        {
            return op.ExecutionState == OperationExecutionState.Unverified || op.GoalOutcome == OperationGoalOutcome.Unverified;
        }
        foreach (var gr in matchedGoals)
        {
            var st = op.Stages.FirstOrDefault(s => !string.IsNullOrWhiteSpace(gr.StageId) && string.Equals(s.StageId, gr.StageId, StringComparison.OrdinalIgnoreCase))
                     ?? op.Stages.FirstOrDefault(s => string.Equals(s.GroupName, gr.GroupName, StringComparison.OrdinalIgnoreCase));
            if (st == null) continue;
            var incomingOutcome = MapStatusToOutcome(gr.Status);
            if (st.GoalOutcome != incomingOutcome || st.VerifiedDelta != gr.GainedCount || st.FinalCount != gr.FinalCount)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 启动对账：核对上次退出或崩溃前遗留的非终态任务，绝不盲目重跑有副作用操作；
    /// 无法从当前 runtime_state 核实结果的显式标为 Unverified（但保留 CanAcceptLateEvidence 允许迟到有效证据更正！）。
    /// </summary>
    public int ReconcileOnStartup(string bgiRoot, SessionSnapshot snap)
    {
        SyncFromSnapshot(snap);
        int reconciled = 0;
        var recent = _store.GetRecent(40);
        foreach (var op in recent)
        {
            if (op.IsTerminal || op.ActionKind is "CONSULT_DRAFT" or "REJECTED") continue;

            bool stillLiveInSameEngine = snap.IsBgiProcessRunning &&
                                         !string.IsNullOrWhiteSpace(snap.EngineRunId) &&
                                         string.Equals(op.EngineRunId, snap.EngineRunId, StringComparison.Ordinal) &&
                                         (snap.IsActivelyWorking || snap.Phase == SessionRunPhase.Paused);

            bool stillPendingInQueue = snap.PendingEngineCommands.Any(c =>
                c.Seq == op.CommandSeq &&
                (string.IsNullOrWhiteSpace(op.QueueGeneration) ||
                 string.Equals(c.QueueGeneration, op.QueueGeneration, StringComparison.Ordinal)));

            if (stillLiveInSameEngine || stillPendingInQueue) continue;

            var updated = UpdateRecord(op.OperationId, target =>
            {
                foreach (var st in target.Stages.Where(s => !s.IsTerminal))
                {
                    st.ExecutionState = OperationExecutionState.Unverified;
                    st.GoalOutcome = OperationGoalOutcome.Unverified;
                    st.Reason = "程序重启前未收到该阶段终态回执";
                }
                target.ExecutionState = OperationExecutionState.Unverified;
                target.GoalOutcome = OperationGoalOutcome.Unverified;
                target.FailureReason = "程序重启前该任务未收到引擎终态回执，已核对当前运行态但未自动重跑";
                target.NextStepHint = "请发送「状态」或「截屏」确认游戏现场后再决定是否重新下发。";
            });
            if (updated != null)
            {
                reconciled++;
                RaiseUpdated(updated);
            }
        }

        if (reconciled > 0)
        {
            _logger.Warn("Operations", $"启动对账完成：已将 {reconciled} 条上次未闭环任务标记为待核实（未自动重跑）");
        }
        return reconciled;
    }

    public QueuePresentationSnapshot SaveQueuePresentation(string sessionKey, SessionSnapshot snap)
    {
        string key = string.IsNullOrWhiteSpace(sessionKey) ? "default" : sessionKey.Trim();
        var items = new List<QueuePresentationItem>();
        int count = snap.SchedulerQueuedGroups.Count;
        for (int i = 0; i < count; i++)
        {
            string stageId = i < snap.SchedulerQueuedStageIds.Count ? snap.SchedulerQueuedStageIds[i] : string.Empty;
            items.Add(new QueuePresentationItem(i + 1, stageId, snap.SchedulerQueuedGroups[i]));
        }

        var presentation = new QueuePresentationSnapshot
        {
            SessionKey = key,
            AccountKey = snap.CurrentAccount.AccountKey ?? string.Empty,
            QueueGeneration = snap.QueueGeneration ?? string.Empty,
            EngineRunId = snap.EngineRunId ?? string.Empty,
            CapturedAtUtc = DateTime.UtcNow,
            Items = items
        };
        _queuePresentations[key] = presentation;
        return presentation;
    }

    public (bool Ok, int ZeroBasedIndex, string StageId, string TargetLabel, string ErrorMessage) ResolveRemovalFromPresentation(
        string sessionKey,
        int oneBasedIdx,
        SessionSnapshot currentSnap)
    {
        if (oneBasedIdx < 1)
        {
            return (false, -1, string.Empty, string.Empty, "排队序号必须从 1 开始，例如「删排队 1」。");
        }

        string key = string.IsNullOrWhiteSpace(sessionKey) ? "default" : sessionKey.Trim();
        if (_queuePresentations.TryGetValue(key, out var presented) &&
            (DateTime.UtcNow - presented.CapturedAtUtc).TotalMinutes <= 15)
        {
            if (!string.IsNullOrWhiteSpace(presented.AccountKey) &&
                !string.IsNullOrWhiteSpace(currentSnap.CurrentAccount.AccountKey) &&
                !string.Equals(presented.AccountKey, currentSnap.CurrentAccount.AccountKey, StringComparison.OrdinalIgnoreCase))
            {
                return (false, -1, string.Empty, string.Empty,
                    "当前账号已切换，刚才查看的是旧账号的排队列表。为防误删，请先发送「查队列」刷新当前账号列表后再删除。");
            }

            if (oneBasedIdx > presented.Items.Count)
            {
                return (false, -1, string.Empty, string.Empty,
                    $"刚才查看的队列共 {presented.Items.Count} 项，序号 {oneBasedIdx} 超出范围，请发「查队列」确认最新序号。");
            }

            var targetItem = presented.Items[oneBasedIdx - 1];
            if (!string.IsNullOrWhiteSpace(targetItem.StageId))
            {
                int liveIdx = -1;
                for (int i = 0; i < currentSnap.SchedulerQueuedStageIds.Count; i++)
                {
                    if (string.Equals(currentSnap.SchedulerQueuedStageIds[i], targetItem.StageId, StringComparison.OrdinalIgnoreCase))
                    {
                        liveIdx = i;
                        break;
                    }
                }

                if (liveIdx < 0)
                {
                    string activeHint = string.Equals(currentSnap.ActiveStageId, targetItem.StageId, StringComparison.OrdinalIgnoreCase)
                        ? "已开始执行"
                        : "已执行结束或已离队";
                    return (false, -1, targetItem.StageId, targetItem.GroupName,
                        $"你刚才看到的第 {oneBasedIdx} 项【{targetItem.GroupName}】{activeHint}，为防误删后面的排队任务已拦截本次删除。请发「查队列」获取最新列表。");
                }

                return (true, liveIdx, targetItem.StageId, targetItem.GroupName, string.Empty);
            }
        }

        int directIdx = oneBasedIdx - 1;
        if (directIdx >= currentSnap.SchedulerQueuedGroups.Count)
        {
            return (false, -1, string.Empty, string.Empty,
                currentSnap.SchedulerQueuedGroups.Count == 0
                    ? "当前没有后续排队任务可删除。"
                    : $"当前队列共 {currentSnap.SchedulerQueuedGroups.Count} 项，序号 {oneBasedIdx} 超出范围。");
        }

        string liveStageId = directIdx < currentSnap.SchedulerQueuedStageIds.Count
            ? currentSnap.SchedulerQueuedStageIds[directIdx]
            : string.Empty;
        return (true, directIdx, liveStageId, currentSnap.SchedulerQueuedGroups[directIdx], string.Empty);
    }

    /// <summary>
    /// 回答玩家四问（哪个号、做了什么、拿到多少/还差多少、为什么停及下一步）：
    /// P1 修复：指定当前账号且本号无记录时，绝不静默冒充其他账号的结果，而是显式声明本号无记录并标注上一账号编号！
    /// </summary>
    public string QueryOperationReport(int? shortNumber, string? accountKey = null, string? accountLabel = null)
    {
        if (shortNumber.HasValue)
        {
            var byNum = _store.FindByIdOrNumber(shortNumber.Value.ToString());
            if (byNum == null)
                return $"未找到任务编号 #{shortNumber.Value} 的本地记录（发送「查结果」可查看最近一条任务）。";
            return byNum.FormatPlayerSummary(includeDetails: true);
        }

        bool hasSpecificAccount = !string.IsNullOrWhiteSpace(accountKey) &&
                                  !string.Equals(accountKey, "default", StringComparison.OrdinalIgnoreCase);

        TrackedOperationRecord? op = hasSpecificAccount
            ? _store.GetLatest(accountKey)
            : _store.GetLatest(null);

        if (op == null)
        {
            if (hasSpecificAccount)
            {
                var otherAccOp = _store.GetLatest(null);
                string curAccDisplay = string.IsNullOrWhiteSpace(accountLabel) ? accountKey! : accountLabel!;
                if (otherAccOp != null)
                {
                    return $"当前账号【{curAccDisplay}】暂无任务记录。\n（注：本机其他账号【{otherAccOp.TargetAccountLabel}】有最近记录 #{otherAccOp.ShortNumber} {otherAccOp.Summary}，如需查看请直接回复「#{otherAccOp.ShortNumber}」。）";
                }
                return $"当前账号【{curAccDisplay}】暂无任务记录。";
            }
            return "本机暂无已登记的任务记录。通过 QQ、主控台或浮窗下达任务后，随时可发「刚才那条」或「查结果」回查完整状态。";
        }

        var sb = new StringBuilder();
        sb.Append(op.FormatPlayerSummary(includeDetails: true));

        var others = _store.GetRecent(10)
            .Where(x => x.ShortNumber != op.ShortNumber &&
                        (!hasSpecificAccount || string.Equals(x.TargetAccountKey, accountKey, StringComparison.OrdinalIgnoreCase)))
            .Take(3)
            .ToList();
        if (others.Count > 0)
        {
            sb.AppendLine();
            sb.Append("🗂 本号近期记录：");
            sb.Append(string.Join(" · ", others.Select(x => $"#{x.ShortNumber} {x.Summary}")));
        }
        return sb.ToString().TrimEnd();
    }

    private static OperationGoalMode ResolveStageGoalMode(FarmStage st)
    {
        string gm = (st.GoalMode ?? string.Empty).Trim().ToLowerInvariant();
        if (gm == "stock") return OperationGoalMode.TargetStock;
        if (gm == "delta") return OperationGoalMode.DeltaCount;
        if (st.TargetItemCount > 0) return OperationGoalMode.DeltaCount;
        if (st.RoundCount > 0 && st.TaskKind is FarmTaskKinds.AutoDomain or FarmTaskKinds.AutoLeyLine or FarmTaskKinds.AutoBoss)
            return OperationGoalMode.RunCount;
        return OperationGoalMode.RoutesOnly;
    }

    private static OperationGoalOutcome MapStatusToOutcome(string? status) =>
        (status ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "achieved" => OperationGoalOutcome.Achieved,
            "partial" => OperationGoalOutcome.Partial,
            "unverified" => OperationGoalOutcome.Unverified,
            "cancelled" => OperationGoalOutcome.Cancelled,
            _ => OperationGoalOutcome.Failed
        };

    private static bool ApplyGoalResultToStage(TrackedStageRecord st, GoalResultRecord result)
    {
        var nextOutcome = MapStatusToOutcome(result.Status);
        var nextExec = nextOutcome switch
        {
            OperationGoalOutcome.Achieved => OperationExecutionState.Completed,
            OperationGoalOutcome.Partial => OperationExecutionState.Completed,
            OperationGoalOutcome.Unverified => OperationExecutionState.Unverified,
            OperationGoalOutcome.Cancelled => OperationExecutionState.Cancelled,
            _ => OperationExecutionState.Failed
        };
        string friendlyReason = TranslateGoalReason(result.Reason, nextOutcome);

        bool changed = st.GoalOutcome != nextOutcome ||
                       st.ExecutionState != nextExec ||
                       st.BaselineCount != result.BaselineCount ||
                       st.FinalCount != result.FinalCount ||
                       st.VerifiedDelta != result.GainedCount ||
                       st.CompletedRuns != Math.Max(st.CompletedRuns, result.CompletedRuns) ||
                       !string.Equals(st.Reason, friendlyReason, StringComparison.Ordinal);

        if (!changed) return false;

        st.BaselineCount = result.BaselineCount;
        st.FinalCount = result.FinalCount;
        st.VerifiedDelta = result.GainedCount;
        if (result.GoalCount > 0) st.GoalTargetCount = result.GoalCount;
        if (!string.IsNullOrWhiteSpace(result.ItemName)) st.GoalItemName = result.ItemName;
        st.CompletedRuns = Math.Max(st.CompletedRuns, result.CompletedRuns);
        if (result.PlannedRuns > 0) st.PlannedRuns = result.PlannedRuns;
        st.GoalOutcome = nextOutcome;
        st.ExecutionState = nextExec;
        st.Reason = friendlyReason;
        st.UpdatedAtUtc = DateTime.UtcNow;
        return true;
    }

    private static string TranslateGoalReason(string? rawReason, OperationGoalOutcome outcome)
    {
        string r = (rawReason ?? string.Empty).Trim();
        return r switch
        {
            "ROUTES_EXHAUSTED_BEFORE_TARGET" or "routes_exhausted_short_of_goal" => "可用路线已全部跑完但尚未达到目标数量",
            "INVENTORY_READ_FAILED" or "INVENTORY_UNAVAILABLE" => "路线已跑完，但背包库存读取失败，无法核实实际净增",
            "HOST_LACKS_PARAM_DOMAIN" => "当前 BetterGI 宿主缺少指定秘境参数接口，已保护树脂未擅自改刷通用秘境",
            "PARTY_SWITCH_FAILED" => "依赖的队伍切换失败，为防带错队已暂停执行该阶段",
            "USER_CANCELLED" => "已按停止指令中止",
            _ => outcome == OperationGoalOutcome.Achieved ? string.Empty : r
        };
    }

    private static void ApplyCommandAck(TrackedOperationRecord op, CommandAckRecord ack)
    {
        string st = (ack.Status ?? string.Empty).Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(ack.StageId) && string.IsNullOrWhiteSpace(op.StageId))
        {
            op.StageId = ack.StageId;
        }

        if (st == "failed" || st == "rejected")
        {
            op.ExecutionState = st == "rejected" ? OperationExecutionState.Rejected : OperationExecutionState.Failed;
            op.GoalOutcome = OperationGoalOutcome.Failed;
            op.FailureReason = string.IsNullOrWhiteSpace(ack.Reason) ? $"引擎执行失败 ({ack.Type})" : ack.Reason;
            op.LatestEvidence = $"命令 #{ack.Seq} ({ack.Type}) 执行失败";
            op.NextStepHint = string.Equals(ack.Type, "SWITCH_PARTY", StringComparison.OrdinalIgnoreCase)
                ? "请确认游戏内队伍名称完全一致且不在战斗/联机状态，可发「截屏」检查后重试。"
                : "请发送「状态」或「截屏」查看原因后重试。";
            return;
        }

        if (st == "superseded")
        {
            op.ExecutionState = OperationExecutionState.Cancelled;
            op.GoalOutcome = OperationGoalOutcome.Cancelled;
            op.FailureReason = string.IsNullOrWhiteSpace(ack.Reason) ? "已被后续更新的同类型指令覆盖跳过" : ack.Reason;
            op.LatestEvidence = $"命令 #{ack.Seq} ({ack.Type}) 已被更新指令替代";
            return;
        }

        if (st == "noop")
        {
            op.ExecutionState = OperationExecutionState.Completed;
            op.GoalOutcome = OperationGoalOutcome.Achieved;
            op.LatestEvidence = string.IsNullOrWhiteSpace(ack.Reason) ? "目标状态已满足（幂等跳过）" : ack.Reason;
            return;
        }

        if (st == "applied")
        {
            bool isImmediateAction = ack.Type is "SWITCH_PARTY" or "SKIP_STAGE" or "CLEAR_QUEUE" or "REMOVE_QUEUE_AT" or "RESUME_STACK" or "RELOAD_PROGRESS" or "UPDATE_QUEUED_STAGE" or "UPDATE_ACTIVE_STAGE";
            if (isImmediateAction)
            {
                op.ExecutionState = OperationExecutionState.Completed;
                op.GoalOutcome = OperationGoalOutcome.Achieved;
                op.LatestEvidence = string.IsNullOrWhiteSpace(ack.Reason) ? $"引擎已执行生效（{ack.Type}）" : ack.Reason;
            }
            else
            {
                op.ExecutionState = OperationExecutionState.Running;
                op.LatestEvidence = $"引擎已接单并开始调度（{ack.Type}，seq={ack.Seq}）";
            }
        }
    }

    private static void ApplyGoalResultLegacySingle(TrackedOperationRecord op, GoalResultRecord result)
    {
        op.BaselineCount = result.BaselineCount;
        op.FinalCount = result.FinalCount;
        op.VerifiedDelta = result.GainedCount;
        op.CompletedRuns = Math.Max(op.CompletedRuns, result.CompletedRuns);
        if (result.PlannedRuns > 0) op.PlannedRuns = result.PlannedRuns;

        var outcome = MapStatusToOutcome(result.Status);
        string item = !string.IsNullOrWhiteSpace(result.ItemName) ? result.ItemName : op.GoalItemName;
        int target = result.GoalCount > 0 ? result.GoalCount : op.GoalTargetCount;
        int gained = result.GainedCount ?? 0;

        op.GoalOutcome = outcome;
        op.ExecutionState = outcome switch
        {
            OperationGoalOutcome.Achieved => OperationExecutionState.Completed,
            OperationGoalOutcome.Partial => OperationExecutionState.Completed,
            OperationGoalOutcome.Unverified => OperationExecutionState.Unverified,
            OperationGoalOutcome.Cancelled => OperationExecutionState.Cancelled,
            _ => OperationExecutionState.Failed
        };
        op.FailureReason = TranslateGoalReason(result.Reason, outcome);
        op.LatestEvidence = outcome switch
        {
            OperationGoalOutcome.Achieved when target > 0 && op.GoalMode == OperationGoalMode.DeltaCount => $"已净增【{item}】{gained}/{target} 个（{result.BaselineCount} → {result.FinalCount}）",
            OperationGoalOutcome.Achieved when target > 0 && op.GoalMode == OperationGoalMode.TargetStock => $"背包【{item}】已达 {result.FinalCount}/{target} 个（本次净增 +{gained}）",
            OperationGoalOutcome.Partial when target > 0 => $"路线已跑完，实际取得【{item}】{gained}/{target}（还差 {Math.Max(0, target - gained)} 个）",
            OperationGoalOutcome.Unverified => $"【{result.GroupName}】路线已执行，库存核验未返回有效数值",
            _ => $"【{result.GroupName}】{op.FailureReason}"
        };
        op.NextStepHint = outcome switch
        {
            OperationGoalOutcome.Achieved => "无需处理，可直接下发下一项任务。",
            OperationGoalOutcome.Partial => $"可稍后等刷新、换号或回复「再刷 {item} {Math.Max(0, target - gained)}个」补齐剩余差额。",
            OperationGoalOutcome.Unverified => "请发「截屏」或「查背包」人工确认实际数量后再决定是否补刷。",
            _ => "请发「截屏」或「状态」排查现场原因。"
        };
    }

    private void RaiseUpdated(TrackedOperationRecord rec)
    {
        try { OperationUpdated?.Invoke(rec); } catch { }
    }
}
