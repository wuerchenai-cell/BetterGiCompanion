using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Companion.Application.Diagnostics;
using Companion.Application.Orchestration;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Knowledge;
using Companion.Core.Nlu;
using Companion.Core.Operations;
using Companion.Core.Scheduling;
using Companion.Core.StateMachine;

namespace Companion.Application.Conversation;

/// <summary>
/// NaturalLanguageCommander 队列/状态报告、账号配队快捷口令、手机分页菜单与 AI 上下文模块（F01 职责拆分）
/// </summary>
public sealed partial class NaturalLanguageCommander
{
    private string BuildQueueReport(SessionSnapshot s)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"📋 实时任务队列｜{s.PhaseDisplayName}");
        sb.AppendLine($"👤 账号：{s.CurrentAccount.DisplayLabel} ({s.CurrentAccount.MaskedUid})");

        string prog = s.TotalTasks > 0
            ? $"{s.CompletedTasks}/{s.TotalTasks}（{s.ProgressPercent:F0}%）"
            : (s.IsActivelyWorking ? $"已跑 {s.CompletedTasks} 条" : "空闲/待命");
        string activeTag = s.SchedulerIsInterrupted ? "⚡插队执行中" : (s.IsActivelyWorking ? "▶ 正在执行" : "⏸ 当前状态");
        sb.AppendLine($"{activeTag}：{s.GroupName} · {prog}");

        // 1. 插队挂起栈
        if (s.SchedulerSuspendedStack.Count > 0)
        {
            sb.AppendLine("⏸ 已冻结原任务（插队完成后自动恢复）：");
            for (int i = 0; i < s.SchedulerSuspendedStack.Count; i++)
                sb.AppendLine($"  • {s.SchedulerSuspendedStack[i]}");
        }
        else if (!string.IsNullOrWhiteSpace(s.SchedulerSuspendedSummary))
        {
            sb.AppendLine($"⏸ 已冻结原任务：{s.SchedulerSuspendedSummary}");
        }

        // 2. 引擎已入队的后续排班（H02 手机友好：超过 8 项时紧凑折叠，防聊天窗口刷屏）
        if (s.SchedulerQueuedGroups.Count > 0)
        {
            const int maxMobileQueueItems = 8;
            sb.AppendLine($"📌 后续排队（共 {s.SchedulerQueuedGroups.Count} 项，按顺序自动接力）：");
            int showCount = Math.Min(s.SchedulerQueuedGroups.Count, maxMobileQueueItems);
            for (int i = 0; i < showCount; i++)
                sb.AppendLine($"  {i + 1}. {s.SchedulerQueuedGroups[i]}");
            if (s.SchedulerQueuedGroups.Count > maxMobileQueueItems)
                sb.AppendLine($"  … 其余 {s.SchedulerQueuedGroups.Count - maxMobileQueueItems} 项可在主控台「运行概览/任务排班」查看");
        }
        else
        {
            sb.AppendLine("📌 后续排队：暂无已生效的排队任务");
        }

        // 3. 尚未被引擎在路线交界点消费的待生效热命令（0 延迟白盒透视！）
        if (s.PendingEngineCommands.Count > 0)
        {
            const int maxPendingItems = 6;
            sb.AppendLine($"⏳ 待生效指令（共 {s.PendingEngineCommands.Count} 条，当前路线结束后立即生效）：");
            foreach (var cmd in s.PendingEngineCommands.Take(maxPendingItems))
            {
                string timeHint = string.IsNullOrWhiteSpace(cmd.CreatedAt) ? "" : $"（{cmd.CreatedAt[^8..]}）";
                sb.AppendLine($"  • {cmd.Summary}{timeHint}");
            }
            if (s.PendingEngineCommands.Count > maxPendingItems)
                sb.AppendLine($"  … 其余 {s.PendingEngineCommands.Count - maxPendingItems} 条待生效指令");
        }

        // 4. 预约控制动作（本条跑完停 / 定时暂停 / 刷完关机 / 多号巡航）
        var timers = BuildActiveReservationSummaries();
        if (timers.Count > 0)
            sb.AppendLine($"⏰ 预约动作：{string.Join(" · ", timers)}");

        // 操作指引
        var tips = new List<string>();
        if (s.SchedulerQueuedGroups.Count > 0) tips.Add("「删排队 1」「清空排队」");
        if (s.PendingEngineCommands.Count > 0) tips.Add("「撤回」撤回最后一条未生效指令");
        if (s.SchedulerIsInterrupted) tips.Add("「返回原任务」");
        if (tips.Count > 0)
            sb.AppendLine($"👉 管理队列：{string.Join(" / ", tips)}");
        else
            sb.AppendLine("👉 追加排队示例：「排队 遗迹守卫」「排队 养 仆人」「排队 养 雾切」");

        return sb.ToString().TrimEnd();
    }

    private List<string> BuildActiveReservationSummaries()
    {
        var list = new List<string>();
        if (_orchestrator.ArmPauseAfterCurrent) list.Add("本条路线跑完暂停");
        if (_orchestrator.TimerPauseDeadline.HasValue)
        {
            int rem = Math.Max(1, (int)Math.Ceiling((_orchestrator.TimerPauseDeadline.Value - DateTime.Now).TotalMinutes));
            list.Add($"约 {rem} 分钟后自动暂停");
        }
        if (_orchestrator.PendingPowerAction != PostCompletionPowerAction.None)
            list.Add(_orchestrator.PendingPowerAction == PostCompletionPowerAction.Shutdown ? "全部刷完自动关机" : "全部刷完自动休眠");
        if (_orchestrator.IsAutopilotRunning && !string.IsNullOrWhiteSpace(_orchestrator.AutopilotStatusText))
            list.Add(_orchestrator.AutopilotStatusText);
        return list;
    }

    /// <summary>
    /// 证据 5：首次私聊/新手欢迎与“试写一单”无副作用引导（围绕首单给出安全入口，绝不往空闲界面糊“停止/换号/空号待命”！）
    /// </summary>
    private CommandReply BuildOnboardingReply(SessionSnapshot s, string? rawInput)
    {
        string trimmed = (rawInput ?? string.Empty).Trim();
        if (trimmed.Contains("试写一单", StringComparison.Ordinal))
        {
            return new CommandReply
            {
                Text = "🧪 试写一单（不会改动电脑、不会启动游戏）：\n" +
                       "你可以这样发一句话，先让我帮你评估方案、等你点头再开始：\n" +
                       "• 「先帮我看看风车菊路线，别急着开，等我确认再动」\n" +
                       "或者准备好了直接下达首单：\n" +
                       "• 「先刷慕风蘑菇5个，再刷风车菊5个，单子跑着的时候每5分钟汇报一次」\n" +
                       "👉 发完后会给你单号（如 #1），随时可问「到哪一步了」「第二项只采 2 个」「做完把结果发给我」。",
                ButtonRows = new()
                {
                    new() { new("🔍 现在电脑在做什么", "现在电脑在做什么"), new("🌿 看看能采什么", "列出 特产") }
                }
            };
        }

        string statusLine = s.IsActivelyWorking
            ? $"当前电脑正在运行【{s.GroupName}】（{s.PhaseDisplayName}）。"
            : $"当前电脑状态：{s.PhaseDisplayName}（暂无运行中的任务）。";

        return new CommandReply
        {
            Text = $"👋 手机已经连上！{statusLine}\n" +
                   "• 想先安全测试（绝不启动游戏）：发「现在电脑在做什么」\n" +
                   "• 想安排采材料：发「先刷慕风蘑菇5个，再刷风车菊5个」或「先帮我看看风车菊路线，等我确认再动」\n" +
                   "• 想看全部指令：发「菜单 1」（简洁分页）或「菜单」（完整手册）。",
            ButtonRows = new()
            {
                new() { new("🔍 现在电脑在做什么", "现在电脑在做什么"), new("🌿 看看能采什么", "列出 特产"), new("🧪 试写一单", "试写一单") }
            }
        };
    }

    /// <summary>
    /// 证据 9：处理「做完把结果发给我」「只发这单」——在途单挂接单据专属通知订阅（关全局提醒也只发这单）；已结束单直接回原单结果卡！
    /// </summary>
    private CommandReply HandleSubscribeOperationResult(SessionSnapshot s)
    {
        if (Operations == null)
        {
            return new CommandReply { Text = "当前未启用本地任务账本，发送「状态」可查看实时进度。" };
        }

        var latest = Operations.TryGetLatest(s.CurrentAccount.AccountKey);
        if (latest == null)
        {
            return new CommandReply
            {
                Text = "当前账号下还没有进行中的任务单。等你下达采集任务（如「帮我再采 5 个风车菊」）后，可以随时说「做完把结果发给我」或直接附在同一句里。",
                ButtonRows = new() { new() { new("🌿 看看能采什么", "列出 特产"), new("🔍 现在电脑在做什么", "现在电脑在做什么") } }
            };
        }

        // 若最近单已经结束，直接把原单结果卡片发回给玩家！
        if (latest.IsTerminal && latest.ActionKind is not ("CONSULT_DRAFT" or "REJECTED"))
        {
            string report = Operations.QueryOperationReport(latest.ShortNumber, s.CurrentAccount.AccountKey, s.CurrentAccount.DisplayLabel);
            return new CommandReply
            {
                Text = report,
                ButtonRows = BuildOperationContextButtons(latest)
            };
        }

        // 在途单：绑定单据级完成通知订阅（即使全局主动提醒关闭，也只发这一单！）
        Operations.ConfigureOperationNotifications(latest.OperationId, notifyOnComplete: true, notifySessionKey: CurrentSession.SessionKey);
        string globalHint = _settings.Current.QqProactiveAlertEnabled
            ? "（全局主动通知已开启；若到时受 QQ 平台推送窗口限制，结果也会完整留在电脑，回「查 " + latest.ShortTag + "」随时取回）"
            : "（你虽关闭了全局主动提醒，但已为 " + latest.ShortTag + " 单独登记：仅这一单结束后发到本私聊；若平台推送受限，回「查 " + latest.ShortTag + "」随时取回）";

        return new CommandReply
        {
            Text = $"✅ 好的，{latest.ShortTag}（{latest.Summary}）结束后我会把核验结果发到这个私聊。{globalHint}",
            ButtonRows = BuildOperationContextButtons(latest)
        };
    }

    /// <summary>
    /// 证据 9：一键补采原单未达成差额（例如慕风蘑菇 5/5、风车菊 1/2 -> 只开风车菊再采 1 个的新单，绝不重刷已达标项！）
    /// </summary>
    private async Task<string> HandleResumeOperationShortfallAsync(SessionSnapshot s, int? requestedOpNumber)
    {
        if (Operations == null) return "当前未启用本地任务账本，无法自动计算差额。";

        var op = requestedOpNumber.HasValue
            ? Operations.TryGetByNumber(requestedOpNumber.Value)
            : Operations.TryGetLatest(s.CurrentAccount.AccountKey);
        if (!requestedOpNumber.HasValue && (op == null || op.GetShortfallStages().Count == 0))
        {
            // 若最新单无差额（例如中间又跑了一单别的任务），自动向上寻找本号最近一张存在未达成差额的终态委托！
            var fallback = Operations.GetRecentOperations(12).FirstOrDefault(o =>
                string.Equals(o.TargetAccountKey, s.CurrentAccount.AccountKey, StringComparison.OrdinalIgnoreCase) &&
                o.IsTerminal &&
                o.GetShortfallStages().Count > 0);
            if (fallback != null) op = fallback;
        }
        if (op == null)
        {
            return "未找到可补采的历史委托单，发送「查结果」可确认最近单号。";
        }

        var shortfalls = op.GetShortfallStages();
        if (shortfalls.Count == 0)
        {
            return $"委托 {op.ShortTag}（{op.Summary}）当前没有明确可补采的差额（状态：{op.FormatGoalOutcomeZh()}）。发送「查 {op.ShortTag}」可查看明细。";
        }

        var stages = new List<FarmStage>();
        var missingRoutes = new List<string>();
        foreach (var (st, rem) in shortfalls)
        {
            var (exact, cands) = _catalog.ResolveTarget(s.BgiRootPath, st.GroupName);
            var chosen = exact ?? (cands.Count == 1 ? cands[0] : null);
            if (chosen == null)
            {
                missingRoutes.Add(st.GroupName);
                continue;
            }
            stages.Add(CommandOrchestrator.CreateStageFromTargetOption(chosen, durationMinutes: 0, countOrRounds: rem, goalMode: OperationGoalMode.DeltaCount));
        }

        if (stages.Count == 0)
        {
            return $"未能为 {op.ShortTag} 的差额项找到本机路线（缺少：{string.Join("、", missingRoutes)}），请先在主控台同步官方脚本库。";
        }

        var plan = new FarmPlan
        {
            OwnerAccountKey = s.CurrentAccount.AccountKey,
            ResumeFromBreakpoint = false,
            StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
            Stages = stages
        };
        string desc = string.Join("、", stages.Select(x => $"{x.GroupName} {x.TargetItemCount} 个"));
        return await DispatchPlanWithCollisionGuardAsync(
            s,
            plan,
            DispatchScheduleMode.Default,
            successPrefix: $"🔁 已按原单 {op.ShortTag} 差额生成补采单（仅补未达标项：{desc}）：",
            notifyOnComplete: op.NotifyOnCompleteRequested).ConfigureAwait(false);
    }

    private List<List<ActionButton>> BuildOperationContextButtons(TrackedOperationRecord op)
    {
        var row = new List<ActionButton>();
        var shortfalls = op.GetShortfallStages();
        if (op.IsTerminal && shortfalls.Count > 0)
        {
            int totalRem = shortfalls.Sum(x => x.RemainingCount);
            row.Add(new($"🔁 补剩下 {totalRem} 个", $"补剩下 {totalRem} 个"));
            row.Add(new($"📋 查 {op.ShortTag} 明细", $"查 {op.ShortTag}"));
        }
        else if (!op.IsTerminal)
        {
            row.Add(new("📍 到哪一步了", "现在到哪一步了？"));
            if (op.Stages.Count >= 2)
                row.Add(new("✏️ 改第二项", "第二项只采 2 个，其他都按原来的"));
            if (!op.NotifyOnCompleteRequested)
                row.Add(new("🔔 做完发我", "做完把结果发给我"));
            row.Add(new($"📋 查 {op.ShortTag}", $"查 {op.ShortTag}"));
        }
        else
        {
            row.Add(new($"📋 查 {op.ShortTag}", $"查 {op.ShortTag}"));
            row.Add(new("🌿 看看能采什么", "列出 特产"));
        }
        return new() { row };
    }

    private string BuildStatusReport(SessionSnapshot s, string? rawInput = null)
    {
        var sb = new StringBuilder();
        var latestOp = Operations?.TryGetLatest(s.CurrentAccount.AccountKey);
        bool isTaskFocusedAsk = !string.IsNullOrWhiteSpace(rawInput) &&
                                (rawInput.Contains("到哪一步", StringComparison.Ordinal) ||
                                 rawInput.Contains("到哪了", StringComparison.Ordinal) ||
                                 rawInput.Contains("做到哪", StringComparison.Ordinal) ||
                                 rawInput.Contains("采到哪", StringComparison.Ordinal) ||
                                 rawInput.Contains("电脑在做什么", StringComparison.Ordinal) ||
                                 rawInput.Contains("电脑在干嘛", StringComparison.Ordinal) ||
                                 rawInput.Contains("进度", StringComparison.Ordinal));

        // 证据 7 修复：在原私聊追问「现在到哪一步了？ / 进度」时，优先从玩家委托视角清晰回答当前单与每一项进展，彻底消灭英文 Running/Pending！
        if (latestOp != null && latestOp.ActionKind is not ("CONSULT_DRAFT" or "REJECTED") && (!latestOp.IsTerminal || isTaskFocusedAsk))
        {
            if (latestOp.Stages.Count >= 1)
            {
                var activeStage = latestOp.Stages.FirstOrDefault(st =>
                    !string.IsNullOrWhiteSpace(s.ActiveStageId) &&
                    string.Equals(st.StageId, s.ActiveStageId, StringComparison.OrdinalIgnoreCase))
                    ?? latestOp.Stages.FirstOrDefault(st => st.ExecutionState == OperationExecutionState.Running)
                    ?? latestOp.Stages.FirstOrDefault(st => !st.IsTerminal)
                    ?? latestOp.Stages[0];

                sb.AppendLine($"📍 委托 {latestOp.ShortTag}｜{latestOp.FormatExecutionStateZh()}（{latestOp.FormatGoalOutcomeZh()}）");
                if (!latestOp.IsTerminal)
                {
                    string goalPart = activeStage.GoalTargetCount > 0
                        ? (activeStage.GoalMode == OperationGoalMode.TargetStock ? $"目标背包凑到 {activeStage.GoalTargetCount} 个" : $"目标再采 {activeStage.GoalTargetCount} 个")
                        : "按路线执行";
                    string verifyPart = activeStage.VerifiedDelta.HasValue
                        ? $"，已核实 {activeStage.VerifiedDelta.Value} 个、还差 {Math.Max(0, activeStage.GoalTargetCount - activeStage.VerifiedDelta.Value)} 个"
                        : (activeStage.GoalTargetCount > 0 ? "，数量待核实" : "");
                    sb.AppendLine($"• 当前第 {activeStage.StageIndex}/{latestOp.Stages.Count} 项：{activeStage.GroupName}（{goalPart}{verifyPart}）");
                    foreach (var other in latestOp.Stages.Where(x => x.StageIndex != activeStage.StageIndex).OrderBy(x => x.StageIndex))
                    {
                        string otherState = other.IsTerminal
                            ? other.FormatStageLine()
                            : $"第 {other.StageIndex} 项 {other.GroupName}" + (other.GoalTargetCount > 0 ? $"（目标 {other.GoalTargetCount} 个）还没开始" : "还没开始");
                        sb.AppendLine($"• {otherState}");
                    }
                }
                else
                {
                    foreach (var st in latestOp.Stages.OrderBy(x => x.StageIndex))
                    {
                        sb.AppendLine($"• {st.FormatStageLine()}");
                    }
                }
                var pendingMods = latestOp.Stages.Where(st => st.ModifyState != StageModifyState.None).ToList();
                if (pendingMods.Count > 0)
                {
                    foreach (var pm in pendingMods) sb.AppendLine($"• 改单状态：{pm.FormatModifyStatusLine()}");
                }
                if (isTaskFocusedAsk)
                {
                    sb.Append($"👉 账号：{s.CurrentAccount.DisplayLabel}｜状态：{s.PhaseDisplayName}（发「查 {latestOp.ShortTag}」看完整明细，发「状态」看宿主详情）");
                    return sb.ToString().TrimEnd();
                }
                sb.AppendLine("—");
            }
        }

        sb.AppendLine($"📊 挂机实况｜{s.PhaseDisplayName}");
        sb.AppendLine($"👤 账号：{s.CurrentAccount.DisplayLabel} ({s.CurrentAccount.MaskedUid})");

        string prog = s.TotalTasks > 0
            ? $"{s.CompletedTasks}/{s.TotalTasks}（{s.ProgressPercent:F0}%）"
            : (s.IsActivelyWorking ? $"已跑 {s.CompletedTasks} 条" : "待命中");
        sb.AppendLine($"📍 任务：{s.GroupName} · {prog}");

        // 实时透视排队、插队挂起与待引擎生效指令（消除黑盒感！）
        if (!string.IsNullOrWhiteSpace(s.SchedulerSuspendedSummary))
            sb.AppendLine($"⏸ 挂起原任务：{s.SchedulerSuspendedSummary}");

        var upcoming = s.EffectiveUpcomingGroups;
        if (upcoming.Count > 0)
        {
            const int maxStatusUpcoming = 6;
            string upText = upcoming.Count <= maxStatusUpcoming
                ? string.Join(" → ", upcoming)
                : $"{string.Join(" → ", upcoming.Take(maxStatusUpcoming))} → …（共 {upcoming.Count} 项，发「查队列」看明细）";
            sb.AppendLine($"📋 后续排队（{upcoming.Count}项）：{upText}");
        }

        var nonQueuePending = s.PendingEngineCommands
            .Where(c => !string.Equals(c.Type, "ENQUEUE", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(c.Type, "REPLACE_ALL", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(c.Type, "INTERRUPT", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (nonQueuePending.Count > 0)
            sb.AppendLine($"⏳ 待生效指令：{string.Join("；", nonQueuePending.Select(c => c.Summary))}");

        var reservations = BuildActiveReservationSummaries();
        if (reservations.Count > 0)
            sb.AppendLine($"⏰ 预约动作：{string.Join(" · ", reservations)}");

        if (s.SessionStartTime.HasValue && s.EffectiveElapsedSeconds > 0)
        {
            var ts = TimeSpan.FromSeconds(s.EffectiveElapsedSeconds);
            string elapsedStr = ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}小时{ts.Minutes}分" : $"{Math.Max(1, (int)Math.Ceiling(ts.TotalMinutes))}分钟";
            string etaPart = s.EstimatedRemainingMinutes.HasValue ? $"｜预计还需约 {Math.Max(1, (int)Math.Ceiling(s.EstimatedRemainingMinutes.Value))} 分钟" : "";
            sb.AppendLine($"⏱ 已挂机：{elapsedStr}{etaPart}");
        }
        else if (s.EstimatedRemainingMinutes.HasValue)
        {
            sb.AppendLine($"⏱ 预计还需约 {Math.Max(1, (int)Math.Ceiling(s.EstimatedRemainingMinutes.Value))} 分钟完成");
        }

        if (!string.IsNullOrWhiteSpace(s.ActiveCombatStrategyName))
            sb.AppendLine($"⚔ 战斗方案：{s.ActiveCombatStrategyName}");

        var curPref = _settings.Current.TryGetAccountPreference(s.CurrentAccount.AccountKey);
        bool hasNahidaMode = curPref?.HasNahida ?? NahidaBagSyncAdvisor.HasNahidaInParty(s.DetectedPartyMembers);
        string nahidaModeLabel = hasNahidaMode ? "有草神（优先草神路线+背包补录）" : "无草神（自动避开草神专属路线）";
        var partySummaryParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(curPref?.MiningPartyName)) partySummaryParts.Add($"挖矿→{curPref.MiningPartyName}");
        if (!string.IsNullOrWhiteSpace(curPref?.CombatPartyName)) partySummaryParts.Add($"打怪→{curPref.CombatPartyName}");
        if (!string.IsNullOrWhiteSpace(curPref?.GatherPartyName)) partySummaryParts.Add($"采集→{curPref.GatherPartyName}");
        string autoPartyLabel = partySummaryParts.Count > 0 ? $"｜自动切队：{string.Join("、", partySummaryParts)}" : "";
        sb.AppendLine($"🌿 本号路线：{nahidaModeLabel}{autoPartyLabel}");

        string sessionDetail = FormatLootTopList(s.SessionLoot, 10);
        string nahidaNote = s.SessionNahidaBonusCount > 0 ? $"｜含草神扫码补录 +{s.SessionNahidaBonusCount}" : "";
        sb.AppendLine(s.SessionTotalLootCount > 0
            ? $"🎁 本次已刷（共 {s.SessionTotalLootCount} 件，约 {s.ItemsPerHour:F0}/h｜宝箱 {s.SessionChestCount}｜战斗 {s.SessionFightCount} 场{nahidaNote}）：\n  {sessionDetail}"
            : $"🎁 本次已刷：暂无拾取（宝箱 {s.SessionChestCount}｜战斗 {s.SessionFightCount} 场）");
        if (s.SessionNahidaBonusCount == 0 && s.SessionNahidaScanCount > 0)
        {
            sb.AppendLine($"🌿 本次捕获到草神扫码 {s.SessionNahidaScanCount} 次（通过助手「挑材料刷」或手机发「刷 材料名」可自动按背包差值补录草神扫到的真实数量）");
        }

        string todayDetail = FormatLootTopList(s.AccountTodayLoot, 10);
        string multiAcc = s.CurrentAccount.TodayAccountCount > 1 ? $"（全部 {s.CurrentAccount.TodayAccountCount} 个号共 {s.TodayTotalLootCount} 件）" : "";
        sb.AppendLine(s.AccountTodayTotalLootCount > 0
            ? $"📦 本号今日累计（共 {s.AccountTodayTotalLootCount} 件）{multiAcc}：\n  {todayDetail}"
            : $"📦 本号今日累计：0 件{multiAcc}");

        if (s.AccountTodaySeriesSummaries.Count > 0)
            sb.AppendLine("⚗ 3合1折算：" + string.Join(" · ", s.AccountTodaySeriesSummaries.Take(4).Select(x => x.ShortLabel)));

        var recentOp = Operations?.TryGetLatest(s.CurrentAccount.AccountKey);
        if (recentOp != null)
        {
            sb.AppendLine($"🧾 最近任务：{recentOp.ShortTag} {recentOp.Summary} · {recentOp.FormatExecutionStateZh()}（{recentOp.FormatGoalOutcomeZh()}，发「查 {recentOp.ShortTag}」看明细）");
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 紧凑 2 行当前进度与收获附注（清晰可读、不刷屏）
    /// </summary>
    private static string AppendFarmedProgressSummary(string replyText, SessionSnapshot before, SessionSnapshot after)
    {
        if (string.IsNullOrWhiteSpace(replyText)) return replyText;
        if (replyText.Contains("挂机实况", StringComparison.Ordinal) || replyText.Contains("当前进度：", StringComparison.Ordinal))
            return replyText;

        var s = after;
        var sessionLootSource = after.SessionTotalLootCount > 0 ? after : before;

        string prog = s.TotalTasks > 0
            ? $"{s.GroupName}（{s.CompletedTasks}/{s.TotalTasks}，{s.ProgressPercent:F0}%）"
            : $"{s.GroupName}（{s.PhaseDisplayName}）";

        string bonusPart = sessionLootSource.SessionNahidaBonusCount > 0 ? $"，含草神补录 +{sessionLootSource.SessionNahidaBonusCount}" : "";
        string lootSummary = sessionLootSource.SessionTotalLootCount > 0
            ? $"本次 {sessionLootSource.SessionTotalLootCount} 件{bonusPart}（{FormatLootTopList(sessionLootSource.SessionLoot, 4)}）｜今日 {s.AccountTodayTotalLootCount} 件"
            : $"本次暂无拾取｜今日 {s.AccountTodayTotalLootCount} 件";

        return $"{replyText.TrimEnd()}\n—\n当前进度：{prog}\n收获概览：{lootSummary}";
    }

    private static string FormatLootTopList(IReadOnlyList<LootEntry> items, int maxItems)
    {
        if (items == null || items.Count == 0) return "暂无";
        string top = string.Join("、", items.Take(maxItems).Select(x => $"{x.Name}×{x.Count}"));
        return items.Count > maxItems ? $"{top} 等共 {items.Count} 种" : top;
    }

    private string BuildCombatStrategySummary(SessionSnapshot s)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.IsNullOrWhiteSpace(s.ActiveCombatStrategyName)
            ? "⚔ 当前日志暂未检测到已触发的战斗脚本。"
            : $"⚔ 当前实测生效战斗方案：【{s.ActiveCombatStrategyName}】（识别队伍：{s.DetectedPartyMembers}）");
        var list = _catalog.InspectScriptGroupStrategies(s.BgiRootPath);
        if (list.Count > 0)
        {
            sb.AppendLine($"全局默认：{list[0].GlobalStrategyName}");
            foreach (var item in list.Take(6))
                sb.AppendLine($"• {item.GroupName} → {item.ConfiguredStrategyName}");
        }
        return sb.ToString().TrimEnd();
    }

    private string BuildAccountListText(SessionSnapshot s)
    {
        var profiles = _vault.GetProfiles();
        var sb = new StringBuilder();
        sb.AppendLine($"👤 当前状态：{s.PhaseDisplayName} · {s.CurrentAccount.DisplayLabel} ({s.CurrentAccount.MaskedUid})");
        sb.AppendLine($"🗄️ 免密保险箱已存 {profiles.Count} 个账号：");
        for (int i = 0; i < profiles.Count; i++)
        {
            var p = profiles[i];
            string alias = string.IsNullOrWhiteSpace(p.Alias) ? "未备注" : p.Alias;
            sb.AppendLine($"  {i + 1}. {alias} [{p.MaskedUid}]");
        }
        return sb.ToString().TrimEnd();
    }

    internal static string BuildContextualMenu(SessionSnapshot s, string? rawInput = null)
    {
        string accLabel = string.IsNullOrWhiteSpace(s.CurrentAccount.DisplayLabel) ? "默认账号" : s.CurrentAccount.DisplayLabel;
        string header = $"当前状态：{s.PhaseDisplayName} · {accLabel}";
        string trimmed = (rawInput ?? string.Empty).Trim();

        // H02 手机端精简分页：支持「菜单 1 / 菜单 2 / 菜单 3 / 简版菜单 / 快捷菜单」单页短输出；完整版与分页版共享 F02 单一数据源 CompanionCapabilities！
        if (trimmed is "简版菜单" or "快捷菜单" ||
            trimmed.EndsWith("简版", StringComparison.OrdinalIgnoreCase))
        {
            return CompanionCapabilities.BuildCompactMobileMenu(1, header);
        }

        var pageMatch = System.Text.RegularExpressions.Regex.Match(
            trimmed, @"^(?:菜单|帮助|指令|help|menu)\s*([1-9])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (pageMatch.Success && int.TryParse(pageMatch.Groups[1].Value, out int pageNum))
        {
            return CompanionCapabilities.BuildCompactMobileMenu(pageNum, header);
        }

        return CompanionCapabilities.BuildFullHelpGuide(header);
    }

    private string? TryHandleAccountPrefShortcut(string? rawMessage, SessionSnapshot state)
    {
        if (string.IsNullOrWhiteSpace(rawMessage)) return null;
        string msg = rawMessage.Trim();
        string curKey = state.CurrentAccount.AccountKey;
        string curLabel = state.CurrentAccount.DisplayLabel;

        // 1. 查看当前账号 6 场景配队与草神设置
        if (msg is "查配队" or "查看配队" or "查看本号配置" or "本号配置" or "配队配置")
        {
            var p = _settings.Current.TryGetAccountPreference(curKey);
            bool nahida = p?.HasNahida ?? NahidaBagSyncAdvisor.HasNahidaInParty(state.DetectedPartyMembers);
            string CombatFallback(string? specific, string? fallback, string fbName) =>
                !string.IsNullOrWhiteSpace(specific) ? specific :
                (!string.IsNullOrWhiteSpace(fallback) ? $"未单独设（自动继承{fbName}：{fallback}）" : "未设置");

            return $"当前账号【{curLabel}】6 场景刷图与配队设置：\n" +
                   $"• 草神路线：{(nahida ? "有草神（优先草神高效路线）" : "无草神（优先无草神通用路线）")}\n" +
                   $"• 采矿队伍：{(string.IsNullOrWhiteSpace(p?.MiningPartyName) ? "未设置" : p.MiningPartyName)}\n" +
                   $"• 大世界战斗队：{(string.IsNullOrWhiteSpace(p?.CombatPartyName) ? "未设置" : p.CombatPartyName)}\n" +
                   $"• 特产采集队：{(string.IsNullOrWhiteSpace(p?.GatherPartyName) ? "未设置" : p.GatherPartyName)}\n" +
                   $"• 秘境主力队：{CombatFallback(p?.DomainPartyName, p?.CombatPartyName, "战斗队")}\n" +
                   $"• 首领攻坚队：{CombatFallback(p?.BossPartyName, !string.IsNullOrWhiteSpace(p?.DomainPartyName) ? p.DomainPartyName : p?.CombatPartyName, !string.IsNullOrWhiteSpace(p?.DomainPartyName) ? "秘境队" : "战斗队")}\n" +
                   $"• 地脉好感队：{(string.IsNullOrWhiteSpace(p?.FriendshipPartyName) ? "未设置" : p.FriendshipPartyName)}\n" +
                   "发送「设置秘境队 队名」「设置首领队 队名」「设置好感队 队名」「设置挖矿队 队名」「本号无草神」可随时调整。";
        }

        // 2. 设置有无草神（支持「本号无草神」「朋友没草神」「自己有草神」等）
        var nahidaMatch = System.Text.RegularExpressions.Regex.Match(
            msg,
            @"^(?:设置)?(?<who>[\u4e00-\u9fa5A-Za-z0-9_]{0,12}?)(?:的?号)?(?<neg>没有|无|没|不要|不用|关闭|禁用|有|开启|启用)(?:草神|纳西妲)(?:路线)?$");
        if (nahidaMatch.Success)
        {
            string who = nahidaMatch.Groups["who"].Value.Trim();
            string neg = nahidaMatch.Groups["neg"].Value;
            bool hasNahida = neg is "有" or "开启" or "启用";

            string targetKey = curKey;
            string targetLabel = curLabel;
            if (!string.IsNullOrWhiteSpace(who) && who is not ("本" or "我" or "当前" or "这个"))
            {
                var found = _vault.FindProfile(who, _settings.Current.AccountAliases);
                if (found != null)
                {
                    targetKey = found.AccountKey;
                    targetLabel = string.IsNullOrWhiteSpace(found.Alias) ? found.MaskedUid : found.Alias;
                }
            }

            if (string.IsNullOrWhiteSpace(targetKey) || targetKey == "default")
                return "暂未识别到具体账号 UID，请先进入一次游戏大世界后再设置草神偏好。";

            var pref = _settings.Current.GetOrCreateAccountPreference(targetKey);
            pref.HasNahida = hasNahida;
            _settings.Save();
            return hasNahida
                ? $"已保存：账号【{targetLabel}】标记为「有草神」，后续将优先选用草神路线并自动按背包差值补录数量。"
                : $"已保存：账号【{targetLabel}】标记为「无草神」，后续刷特产将自动避开草神专属路线、优先选用无草神通用路线。";
        }

        // 3. 设置/清空 6 场景自动切队（采矿 / 战斗 / 采集 / 秘境 / 首领 / 地脉好感）
        var partyMatch = System.Text.RegularExpressions.Regex.Match(
            msg,
            @"^(?<act>设置|修改|绑定|清空|取消)?(?:本号|当前号?)?(?<role>挖矿|采矿|矿石|打怪|战斗|打架|锄地|采花|采集|特产|秘境|副本|圣遗物|首领|BOSS|boss|攻坚|好感|地脉好感|地脉)队(?:伍)?[\s,，、:：\-—]*(?:为|设为|改成|是)?[\s,，、:：\-—]*(?<name>.*)$");
        if (partyMatch.Success)
        {
            string act = partyMatch.Groups["act"].Value;
            string role = partyMatch.Groups["role"].Value;
            string partyName = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(partyMatch.Groups["name"].Value);
            bool isClear = act is "清空" or "取消" || partyName is "无" or "空" or "不换" or "取消";
            if (!isClear && string.IsNullOrWhiteSpace(partyName)) return null;
            if (string.IsNullOrWhiteSpace(curKey) || curKey == "default")
                return "暂未识别到具体账号 UID，请先进入一次游戏大世界后再设置队伍。";

            var pref = _settings.Current.GetOrCreateAccountPreference(curKey);
            string finalName = isClear ? string.Empty : partyName;
            string roleTitle;
            if (role is "挖矿" or "采矿" or "矿石") { pref.MiningPartyName = finalName; roleTitle = "采矿"; }
            else if (role is "打怪" or "战斗" or "打架" or "锄地") { pref.CombatPartyName = finalName; roleTitle = "大世界战斗"; }
            else if (role is "秘境" or "副本" or "圣遗物") { pref.DomainPartyName = finalName; roleTitle = "秘境副本"; }
            else if (role is "首领" or "BOSS" or "boss" or "攻坚") { pref.BossPartyName = finalName; roleTitle = "首领 BOSS"; }
            else if (role is "好感" or "地脉好感" or "地脉") { pref.FriendshipPartyName = finalName; roleTitle = "地脉好感"; }
            else { pref.GatherPartyName = finalName; roleTitle = "特产采集"; }

            _settings.Save();
            return isClear
                ? $"已清空账号【{curLabel}】的{roleTitle}自动切队设置。"
                : $"已为账号【{curLabel}】保存：{roleTitle}任务自动切换至队伍【{finalName}】。";
        }

        return null;
    }

    /// <summary>
    /// 证据 5 & 7 修复：按当前运行状态与活动委托动态裁剪快捷按钮——空闲无单时绝不出现「停止」「换号」「空号待命」等危险或无关按钮！
    /// </summary>
    private List<List<ActionButton>> BuildQuickButtons(SessionSnapshot s)
    {
        var latestOp = Operations?.TryGetLatest(s.CurrentAccount.AccountKey);
        if (latestOp != null && !latestOp.IsTerminal && latestOp.ActionKind is not ("CONSULT_DRAFT" or "REJECTED"))
        {
            var row1 = new List<ActionButton>
            {
                new("📍 到哪一步了", "现在到哪一步了？"),
                new($"📋 查 {latestOp.ShortTag}", $"查 {latestOp.ShortTag}")
            };
            if (latestOp.Stages.Count >= 2)
                row1.Add(new("✏️ 改第二项", "第二项只采 2 个，其他都按原来的"));
            var row2 = new List<ActionButton>
            {
                new("⏸ 暂停", "暂停"),
                new("📸 截屏", "截屏"),
                new("⏹ 停止", "停止")
            };
            return new() { row1, row2 };
        }

        if (s.IsActivelyWorking || s.Phase == SessionRunPhase.Paused)
        {
            return new()
            {
                new() { new("📊 状态", "状态"), new("📋 查队列", "查队列"), new("📸 截屏", "截屏") },
                new() { new(s.Phase == SessionRunPhase.Paused ? "▶ 继续" : "⏸ 暂停", s.Phase == SessionRunPhase.Paused ? "继续" : "暂停"), new("⏹ 停止", "停止") }
            };
        }

        if (latestOp != null && latestOp.IsTerminal && latestOp.GetShortfallStages().Count > 0)
        {
            int rem = latestOp.GetShortfallStages().Sum(x => x.RemainingCount);
            return new()
            {
                new() { new($"🔁 补剩下 {rem} 个", $"补剩下 {rem} 个"), new($"📋 查 {latestOp.ShortTag}", $"查 {latestOp.ShortTag}"), new("🌿 看看能采什么", "列出 特产") }
            };
        }

        // 空闲且无活跃单：只给安全、直接可走的 3 个入口，零误触风险！
        return new()
        {
            new() { new("🔍 现在电脑在做什么", "现在电脑在做什么"), new("🌿 看看能采什么", "列出 特产"), new("🧪 试写一单", "试写一单") }
        };
    }

    private IReadOnlyList<string> CollectKnownAliases()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "自己", "朋友" };
        foreach (var p in _vault.GetProfiles()) if (!string.IsNullOrWhiteSpace(p.Alias)) set.Add(p.Alias);
        foreach (var v in _settings.Current.AccountAliases.Values) if (!string.IsNullOrWhiteSpace(v)) set.Add(v);
        return set.ToList();
    }

    private static bool IsAccountPrefShortcutCommand(string rawMessage)
    {
        string t = TextNormalizer.CleanRawInput(rawMessage);
        if (string.IsNullOrWhiteSpace(t)) return false;
        return t is "本号有草神" or "我有草神" or "有草神" or "这个号有草神" or "开启草神路线" or "使用草神路线"
            or "本号无草神" or "本号没有草神" or "我没草神" or "没有草神" or "无草神" or "这个号没草神" or "不用草神路线" or "关闭草神路线"
            or "草神自动" or "自动草神"
            || System.Text.RegularExpressions.Regex.IsMatch(t, @"^(?:设置|绑定|默认)?(?:挖矿队|采矿队|打怪队|战斗队|锄地队|采集队|采花队|特产队|秘境队|副本队|首领队|boss队|BOSS队|好感队|地脉好感队)\s*", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            || System.Text.RegularExpressions.Regex.IsMatch(t, @"^(?:清空|清除|重置)(?:挖矿队|打怪队|战斗队|采集队|秘境队|副本队|首领队|boss队|BOSS队|好感队|所有队伍|配队)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private bool HasAnyPending() => CurrentCtx.HasAnyPending;

    private void ClearPendingContext() => CurrentCtx.ClearPending();

    private async Task SendProgressAckIfSlowAsync(string msg)
    {
        var cb = _progressAck.Value;
        if (cb != null) try { await cb(msg).ConfigureAwait(false); } catch { }
    }

    private void RecordConversationTurn(string userMsg, string? assistantReply)
    {
        var history = CurrentCtx.RecentHistory;
        if (!string.IsNullOrWhiteSpace(userMsg))
            history.Add(("user", userMsg.Trim()));
        if (!string.IsNullOrWhiteSpace(assistantReply))
            history.Add(("assistant", assistantReply.Trim()));
        while (history.Count > 12) history.RemoveAt(0);
    }

    private string GetServerRegionForAccount(string? accountKey)
    {
        var pref = !string.IsNullOrWhiteSpace(accountKey)
            ? _settings.Current.TryGetAccountPreference(accountKey)
            : null;
        if (!string.IsNullOrWhiteSpace(pref?.ServerRegion)) return pref.ServerRegion;
        return string.IsNullOrWhiteSpace(_settings.Current.DefaultServerRegion) ? "CN" : _settings.Current.DefaultServerRegion;
    }

    private string GetActiveServerRegion(SessionSnapshot state) =>
        GetServerRegionForAccount(state.CurrentAccount.AccountKey);

    private bool IsDomainAllOpenActive() =>
        _settings.Current.DomainAllOpenUntil.HasValue && _settings.Current.DomainAllOpenUntil.Value > DateTime.Now;

    private AiAgentContext BuildAiAgentContext(SessionSnapshot snap)
    {
        var pref = _settings.Current.TryGetAccountPreference(snap.CurrentAccount.AccountKey);
        var parts = new List<string>();
        if (pref != null)
        {
            if (pref.HasNahida.HasValue) parts.Add(pref.HasNahida.Value ? "有草神" : "无草神");
            if (!string.IsNullOrWhiteSpace(pref.MiningPartyName)) parts.Add($"采矿:{pref.MiningPartyName}");
            if (!string.IsNullOrWhiteSpace(pref.CombatPartyName)) parts.Add($"战斗:{pref.CombatPartyName}");
            if (!string.IsNullOrWhiteSpace(pref.GatherPartyName)) parts.Add($"采集:{pref.GatherPartyName}");
            if (!string.IsNullOrWhiteSpace(pref.DomainPartyName)) parts.Add($"秘境:{pref.DomainPartyName}");
            if (!string.IsNullOrWhiteSpace(pref.BossPartyName)) parts.Add($"首领:{pref.BossPartyName}");
            if (!string.IsNullOrWhiteSpace(pref.FriendshipPartyName)) parts.Add($"好感:{pref.FriendshipPartyName}");
        }
        var cooldowns = _cooldowns.GetActiveCooldowns(snap.CurrentAccount.AccountKey)
            .Select(c => $"{c.GroupName}(剩{c.RemainingText})")
            .ToList();
        return new AiAgentContext(
            CurrentCtx.RecentHistory.ToList(),
            GenshinKnowledgeGraph.GetTodayOpenSummary(serverRegion: GetActiveServerRegion(snap), isAllDomainsOpenEvent: IsDomainAllOpenActive()).Replace("\n", " | "),
            parts.Count > 0 ? string.Join("，", parts) : "未单独配置（自动继承当前队伍）",
            cooldowns);
    }

    private static List<string> SelectMostRelevantTargetsForAi(string userMsg, IReadOnlyList<TargetOption> all, int maxCount)
    {
        if (all.Count == 0) return new List<string>();
        var ranked = all
            .Select(t =>
            {
                double score = ChineseFuzzyMatcher.ComputeSimilarity(userMsg, t.GroupName);
                foreach (string a in t.SearchAliases)
                {
                    if (!string.IsNullOrWhiteSpace(a) && userMsg.Contains(a, StringComparison.OrdinalIgnoreCase))
                        score = Math.Max(score, 0.95);
                    else
                        score = Math.Max(score, ChineseFuzzyMatcher.ComputeSimilarity(userMsg, a));
                }
                if (t.IsUserScriptGroup || t.IsDomainTarget || t.IsLeyLineTarget) score += 0.05;
                return (Name: t.GroupName, Score: score);
            })
            .OrderByDescending(x => x.Score)
            .Select(x => x.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .ToList();
        return ranked;
    }
}
