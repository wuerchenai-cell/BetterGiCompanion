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
/// NaturalLanguageCommander 二次确认上下文、候选选择、角色/武器养成与 AI 兜底模块（F01 职责拆分）
/// </summary>
public sealed partial class NaturalLanguageCommander
{
    /// <summary>
    /// P0-1 授权门禁处理器：严格只读分析与方案拟定（写计划 0 次、排队 0 次、启动 0 次！）。
    /// 基于本机实时运行状态、当前账号区服日历、已安装路线、冷却记忆与库存缺口证据，给出有据可依的建议与待确认草案。
    /// </summary>
    private string HandleConsultDelegationPlan(SessionSnapshot state, ExtractedSlots slots)
    {
        var ctx = CurrentCtx;
        string raw = slots.NormalizedText ?? string.Empty;
        string accLabel = state.CurrentAccount.DisplayLabel;
        string accKey = state.CurrentAccount.AccountKey;
        string region = GetActiveServerRegion(state);
        bool allOpen = IsDomainAllOpenActive();

        // 1. 纯澄清句（如“我还没让你开始，我只是在问”）-> 确认零启动并说明当前草案状态
        if (string.IsNullOrWhiteSpace(slots.FarmTargetQuery) &&
            (raw.Contains("还没让你开始") || raw.Contains("没让你开始") || raw.Contains("只是在问") || raw.Contains("只是问问")))
        {
            string draftHint = ctx.HasFreshContext && ctx.HasAnyPending
                ? "当前仅保留一份待你点头的方案草案，尚未写入计划也未启动游戏（回复「取消」可清除草案）。"
                : "明白，当前没有启动或改动任何电脑任务。";
            return $"✅ 明白，现在只做沟通不会动手。{draftHint}";
        }

        // 2. 条件存量问句但缺目标名（如“有没有8个，够了就不用出门，不够再采”）
        string query = (slots.FarmTargetQuery ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(query) && ctx.HasFreshContext && !string.IsNullOrWhiteSpace(ctx.LastDiscussedMaterial))
        {
            query = ctx.LastDiscussedMaterial;
        }
        if (slots.IsConditionalStockCheck && string.IsNullOrWhiteSpace(query))
        {
            string cntDesc = slots.TargetCount > 0 ? $"背包凑到 {slots.TargetCount} 个就停（存量目标）" : "按背包存量缺口补采";
            Operations?.RecordDraftOrRejection("CONSULT_DRAFT", $"待补齐材料名的存量咨询（{cntDesc}）", CurrentSession, accKey, accLabel, "缺少具体材料名，未启动任何任务", "请告知具体材料名（如「风车菊 背包凑到 8 个就停」）");
            return $"📋 已理解您的要求：{cntDesc}。\n• 目前只差具体材料名尚未确认，因此未做任何操作。\n• 注：本机当前未读到最新背包库存；后续若需开包盘点，会短暂切入游戏界面读取实时数量。\n👉 请补充材料名称（例如回复「风车菊，背包凑到 {(slots.TargetCount > 0 ? slots.TargetCount : 8)} 个就停」）。";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"🧭 委托方案评估（仅拟定，未写入计划、未启动游戏）｜账号：{accLabel}（{region}服）");

        // 3. 诚实汇报电脑现场与“会不会打断”后果
        bool isBusy = state.IsActivelyWorking || state.Phase == SessionRunPhase.Paused;
        if (isBusy)
        {
            string curState = state.Phase == SessionRunPhase.Paused ? "已暂停挂起" : "正在运行";
            string prog = state.TotalTasks > 0 ? $"（{state.CompletedTasks}/{state.TotalTasks}）" : string.Empty;
            sb.AppendLine($"• 电脑当前：{curState}【{state.GroupName}】{prog}。");
            sb.AppendLine(slots.ConstraintDoNotInterruptCurrent
                ? "  → 遵循「不打断当前任务」约束：我会让当前这趟跑完，草案默认设为「排队接力」而非替换。"
                : "  → 影响评估：直接开始会中断当前任务；改用「排队接力」可在当前任务跑完后再执行，不会打断。");
        }
        else
        {
            sb.AppendLine($"• 电脑当前：{state.PhaseDisplayName}（暂无运行中的任务，后续执行不会打断其他作业）。");
        }

        var constraints = new List<string>();
        if (slots.ConstraintNoAccountSwitch) constraints.Add("保持当前账号不换号");
        if (slots.ConstraintDoNotInterruptCurrent) constraints.Add("不打断当前任务");
        if (slots.DurationMinutes > 0) constraints.Add($"时长预算 {slots.DurationMinutes} 分钟");
        if (slots.TargetCount > 0)
        {
            constraints.Add(slots.GoalMode == OperationGoalMode.TargetStock
                ? $"目标背包凑到 {slots.TargetCount} 个（存量模式）"
                : $"目标再采 {slots.TargetCount} 个（净增模式）");
        }
        if (constraints.Count > 0)
            sb.AppendLine($"• 已记住您的条件：{string.Join(" · ", constraints)}");

        // 4. 基于本机真实数据查日历 / 角色 / 武器 / 路线 / 冷却，构建待确认草案
        var draftStages = new List<FarmStage>();
        string draftTitle = string.IsNullOrWhiteSpace(query) ? "本次方案咨询" : query;

        if (!string.IsNullOrWhiteSpace(query))
        {
            bool explicitWeaponQuery = raw.Contains("专武", StringComparison.Ordinal) ||
                                       raw.Contains("武器", StringComparison.Ordinal);
            WeaponMaterialProfile? wp = null;
            CharacterMaterialProfile? ch = null;
            if (explicitWeaponQuery)
            {
                wp = WeaponMaterialCatalog.TryMatchWeapon(query, allowLooseAlias: true);
                ch = wp == null ? CharacterMaterialCatalog.TryMatchCharacter(query, allowLooseAlias: true) : null;
            }
            else
            {
                // 未明确提及武器/专武时，严格优先查角色图谱，防止“给仆人准备材料”被仆人专武抢先匹配！
                ch = CharacterMaterialCatalog.TryMatchCharacter(query, allowLooseAlias: true);
                wp = ch == null ? WeaponMaterialCatalog.TryMatchWeapon(query, allowLooseAlias: true) : null;
            }

            if (wp != null)
            {
                draftTitle = $"{wp.Name}（{wp.Rarity}★{wp.WeaponType}）";
                var wStages = CommandOrchestrator.BuildWeaponStagesForAccount(
                    state.BgiRootPath, _catalog, wp, _settings.Current, accKey,
                    out bool openToday, out string domName, out string domNote);
                draftStages.AddRange(wStages);
                sb.AppendLine(openToday
                    ? $"• 武器秘境：{domName}·{wp.DomainBook} 今日开放（已规划为首段清体力，默认严守脆弱树脂保护）。"
                    : $"• 武器秘境：{domName}·{wp.DomainBook} 今日未开放（{domNote}），因此仅推荐先刷大世界怪物。");
                sb.AppendLine($"• 大世界材料：精英怪【{wp.EliteMonster}】、普通怪【{wp.CommonMonster}】；本机匹配到 {wStages.Count} 段可执行路线。");
            }
            else if (ch != null)
            {
                draftTitle = $"{ch.Name}（{ch.Region}）";
                var (spOpt, _) = _catalog.ResolveTarget(state.BgiRootPath, ch.Specialty);
                var (moOpt, _) = _catalog.ResolveTarget(state.BgiRootPath, ch.MonsterDrop);
                var spCd = spOpt != null ? _cooldowns.CheckCooldown(accKey, spOpt.GroupName, spOpt.Category) : (false, (DateTime?)null, string.Empty);

                sb.AppendLine($"• 角色【{ch.Name}】突破材料：特产【{ch.Specialty}】、怪物掉落【{ch.MonsterDrop}】。");
                if (spOpt != null)
                {
                    string cdText = spCd.Item1 ? $"（冷却中：{spCd.Item3}，本次建议先跳过）" : $"（本机已装 {spOpt.EnabledPathingCount} 条路线，可直接采集）";
                    sb.AppendLine($"  1. 特产 {spOpt.GroupName}：{cdText}");
                    if (!spCd.Item1)
                    {
                        var st = CommandOrchestrator.CreateStageFromTargetOption(spOpt, slots.DurationMinutes, slots.TargetCount, goalMode: slots.GoalMode);
                        draftStages.Add(st);
                    }
                }
                else
                {
                    sb.AppendLine($"  1. 特产 {ch.Specialty}：本机暂未找到对应路线（需先同步脚本库）。");
                }

                if (moOpt != null)
                {
                    sb.AppendLine($"  2. 怪物 {moOpt.GroupName}：（本机已装 {moOpt.EnabledPathingCount} 条路线，随时可打）");
                    var st = CommandOrchestrator.CreateStageFromTargetOption(moOpt, slots.DurationMinutes, 0);
                    draftStages.Add(st);
                }
                else
                {
                    sb.AppendLine($"  2. 怪物 {ch.MonsterDrop}：本机暂未找到对应路线。");
                }

                // 顺带提供本号今日开放秘境参考
                string todayDomains = GenshinKnowledgeGraph.GetTodayOpenSummary(serverRegion: region, isAllDomainsOpenEvent: allOpen);
                string firstDomainLine = todayDomains.Split('\n').FirstOrDefault() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(firstDomainLine))
                    sb.AppendLine($"• 今日日历参考：{firstDomainLine}");
            }
            else
            {
                var (exact, cands) = _catalog.ResolveTarget(state.BgiRootPath, query);
                var chosen = exact ?? (cands.Count == 1 ? cands[0] : null);
                if (chosen != null)
                {
                    draftTitle = chosen.GroupName;
                    var cd = _cooldowns.CheckCooldown(accKey, chosen.GroupName, chosen.Category);
                    sb.AppendLine($"• 目标【{chosen.GroupName}】：本机已装 {chosen.EnabledPathingCount} 条路线" +
                                  (cd.IsOnCooldown ? $"；⚠️ 当前在冷却中（{cd.Reason}）。" : "，当前可采集。"));
                    draftStages.Add(CommandOrchestrator.CreateStageFromTargetOption(chosen, slots.DurationMinutes, slots.TargetCount, goalMode: slots.GoalMode));
                }
                else
                {
                    sb.AppendLine($"• 目标「{query}」暂未唯一匹配到本机路线（发「列出 特产」或「列出 怪物」可核对名称）。");
                }
            }
        }
        else
        {
            if (slots.IsConditionalStockCheck)
            {
                sb.AppendLine("• 缺失的关键信息：您还没有说明具体材料名称（例如「风车菊」或「慕风蘑菇」），因此暂不启动游戏。");
                sb.AppendLine("• 已理解您的规则：目标按背包存量核验，若已达标则不出门、不够再补采；请补充材料名（例如「风车菊有没有 8 个，够了就不用出门，不够再采」）。");
            }
            else
            {
                string todayDomains = GenshinKnowledgeGraph.GetTodayOpenSummary(serverRegion: region, isAllDomainsOpenEvent: allOpen);
                sb.AppendLine($"• 今日秘境开放参考：\n{todayDomains}");
            }
        }

        // 5. 诚实声明库存证据边界（绝不把未读到库存猜成 0）
        sb.AppendLine("• 库存核验：本机目前未读取到最新背包存量，暂不能计算当前差额（若授权按数量/存量模式执行，引擎会在开跑前短暂开包盘点真实基线）。");

        // 6. 将方案保存为当前会话待确认草案 + 记入任务账本（便于玩家追问“为什么没动 / 刚才那份”）
        var preferredMode = (slots.ConstraintDoNotInterruptCurrent || isBusy)
            ? DispatchScheduleMode.Enqueue
            : DispatchScheduleMode.Default;

        if (draftStages.Count > 0)
        {
            ClearPendingContext();
            ctx.PendingPresetStages = draftStages;
            ctx.PendingPresetTitle = draftTitle;
            ctx.PendingPresetSuffix = string.Empty;
            ctx.PendingScheduleMode = preferredMode;
            ctx.LastDiscussedMaterial = draftStages[0].GroupName;
            ctx.BoundAccountKey = accKey;
            ctx.LastContextAt = DateTime.Now;

            string chain = string.Join(" → ", draftStages.Select(s => s.GroupName));
            var draftRec = Operations?.RecordDraftOrRejection(
                "CONSULT_DRAFT",
                $"方案草案：{chain}",
                CurrentSession,
                accKey,
                accLabel,
                "已按咨询/等待点头要求仅整理方案，未写入计划也未启动游戏",
                preferredMode == DispatchScheduleMode.Enqueue ? "回复「排队」或「确认」按不打断方式加入队列，回复「取消」放弃" : "回复「确认」开始执行，或回家后自行操作");

            string tag = draftRec != null ? $" [{draftRec.ShortTag}]" : string.Empty;
            sb.Append($"👉 建议草案{tag}：【{chain}】{(preferredMode == DispatchScheduleMode.Enqueue ? "（排队不打断模式）" : "")}。\n现在尚未开始也不会动当前任务，等你点头回复「确认 / 排队」才会执行（或回复「取消」放弃）。");
        }
        else
        {
            Operations?.RecordDraftOrRejection(
                "CONSULT_DRAFT",
                $"咨询评估：{draftTitle}",
                CurrentSession,
                accKey,
                accLabel,
                "仅完成情况评估，未生成执行计划",
                "请补充具体目标或回复明确指令再开始");
            sb.Append("👉 当前仅做评估，未执行任何操作；如需安排请告诉我具体目标和是否现在开始。");
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// P1 中途改单处理器：优先修改当前会话待确认草案的第 N 项；若已派发则通过编排器跨端精准定位同一委托的第 N 项修改！
    /// </summary>
    private async Task<string> HandleModifyDelegationStageAsync(SessionSnapshot state, ExtractedSlots slots)
    {
        int idx = slots.ModifyStageIndex ?? 0;
        if (idx < 1) return "请说明要修改第几项，例如「第二项只采 2 个」。";

        int? newCnt = slots.TargetCount > 0 ? slots.TargetCount : null;
        int? newMin = slots.DurationMinutes > 0 ? slots.DurationMinutes : null;
        OperationGoalMode? newMode = slots.TargetCount > 0 ? slots.GoalMode : null;
        if (!newCnt.HasValue && !newMin.HasValue)
        {
            return $"已定位到第 {idx} 项，但未识别出要改成的数量或时长（例如「第 {idx} 项只采 2 个」或「第 {idx} 项改为 20 分钟」）。";
        }

        // 1. 先检查当前会话尚未确认的草案（PendingPresetStages 或 PendingCollisionPlan）
        var ctx = CurrentCtx;
        if (ctx.HasFreshContext)
        {
            List<FarmStage>? draftList = ctx.PendingCollisionPlan?.Stages ?? (ctx.PendingPresetStages.Count > 0 ? ctx.PendingPresetStages : null);
            if (draftList != null && idx <= draftList.Count)
            {
                var st = draftList[idx - 1];
                if (newCnt.HasValue)
                {
                    st.TargetItemCount = newCnt.Value;
                    if (string.IsNullOrWhiteSpace(st.TargetItemName)) st.TargetItemName = st.GroupName;
                    st.GoalMode = newMode == OperationGoalMode.TargetStock ? "stock" : "delta";
                }
                if (newMin.HasValue) st.DurationMinutes = newMin.Value;
                ctx.LastContextAt = DateTime.Now;
                if (ctx.PendingCollisionPlan != null)
                {
                    ctx.BoundPlanSignature = CommandOrchestrator.BuildPlanSignature(ctx.PendingCollisionPlan);
                }

                string desc = string.Join(" → ", draftList.Select((s, i) =>
                    $"{i + 1}.{s.GroupName}" + (s.TargetItemCount > 0 ? $"({s.TargetItemCount}个)" : (s.DurationMinutes > 0 ? $"({s.DurationMinutes}分)" : ""))));
                return $"✏️ 已更新待确认草案的第 {idx} 项【{st.GroupName}】，其余项与约束全部保持不变：\n• 最新方案：{desc}\n👉 请核对后回复「确认 / 排队 / 插队」生效（旧确认已刷新）。";
            }
        }

        // 2. 已派发委托 -> 跨端定位同一委托的第 N 项，区分待运行 / 运行中 / 已结束精准处理！
        var res = await _orchestrator.ModifyDelegationStageAsync(idx, newCnt, newMin, newMode, CurrentSession).ConfigureAwait(false);
        return res.Message;
    }

    private async Task<string> HandleConfirmPendingAsync(SessionSnapshot state, DispatchScheduleMode confirmMode)
    {
        var ctx = CurrentCtx;
        if (!string.IsNullOrWhiteSpace(ctx.BoundAccountKey) &&
            !string.IsNullOrWhiteSpace(state.CurrentAccount.AccountKey) &&
            !string.Equals(ctx.BoundAccountKey, state.CurrentAccount.AccountKey, StringComparison.OrdinalIgnoreCase))
        {
            ClearPendingContext();
            return "⚠️ 当前账号已切换，原会话中的待确认草案已自动失效，请重新下达指令。";
        }

        if (ctx.PendingAiCommands.Count > 0)
        {
            bool expired = (DateTime.Now - ctx.PendingAiCreatedAt).TotalMinutes > 5;
            var approvedCmds = ctx.PendingAiCommands.ToList();
            ClearPendingContext();
            if (expired)
            {
                return "⏳ 上一条 AI 待确认指令已超过 5 分钟有效期，已自动作废，请重新下达。";
            }

            var aliases = CollectKnownAliases();
            var execResults = new List<string>();
            foreach (string approved in approvedCmds)
            {
                string? prefOut = TryHandleAccountPrefShortcut(approved, _orchestrator.CurrentSnapshot);
                if (!string.IsNullOrWhiteSpace(prefOut))
                {
                    execResults.Add(prefOut);
                    continue;
                }
                var subReport = IntentPipeline.Parse(approved, aliases, hasFreshPendingContext: false, hasPendingCooldownConfirm: false);
                if (subReport.Intents.Count == 0 || subReport.Intents.Any(i => AiExecutionPolicy.IsForbiddenMetaIntent(i.Kind)))
                    continue;
                var subReply = await DispatchIntentsAsync(subReport, CancellationToken.None).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(subReply.Text)) execResults.Add(subReply.Text);
            }
            return execResults.Count > 0
                ? "✅ 已按主人确认执行：\n" + string.Join("\n\n", execResults)
                : "待确认的 AI 指令未能执行。";
        }
        if (ctx.PendingCollisionPlan != null)
        {
            if (confirmMode == DispatchScheduleMode.Default)
            {
                return $"⚠️ 为防冲撞当前任务【{state.GroupName}】，请明确回复「1 / 排队」「2 / 插队」「3 / 替换」，或回复「取消」保持现状。";
            }
            var plan = ctx.PendingCollisionPlan;
            string prefix = ctx.PendingCollisionPrefix;
            string suffix = ctx.PendingCollisionSuffix;
            ClearPendingContext();
            return await DispatchPlanWithCollisionGuardAsync(state, plan, confirmMode, prefix, suffix).ConfigureAwait(false);
        }
        if (ctx.PendingCooldownTarget != null)
        {
            var t = ctx.PendingCooldownTarget;
            var m = confirmMode != DispatchScheduleMode.Default ? confirmMode : ctx.PendingScheduleMode;
            int d = ctx.PendingDuration, c = ctx.PendingCount;
            var gm = ctx.PendingGoalMode;
            ClearPendingContext();
            return await ExecuteResolvedTargetAsync(state, t, m, d, c, bypassCooldown: true, goalMode: gm).ConfigureAwait(false);
        }
        if (ctx.PendingPresetStages.Count > 0)
        {
            string title = ctx.PendingPresetTitle;
            string suffix = ctx.PendingPresetSuffix;
            var stages = ctx.PendingPresetStages.ToList();
            var effMode = confirmMode != DispatchScheduleMode.Default ? confirmMode : ctx.PendingScheduleMode;
            ClearPendingContext();
            var plan = new FarmPlan
            {
                ResumeFromBreakpoint = true,
                StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                Stages = stages
            };
            string prefix = string.IsNullOrWhiteSpace(title)
                ? string.Empty
                : $"【{title}】养成编排（{string.Join(" → ", stages.Select(s => s.GroupName))}）：";
            return await DispatchPlanWithCollisionGuardAsync(state, plan, effMode, prefix, suffix).ConfigureAwait(false);
        }
        if (ctx.PendingCharBundle.Count > 0)
        {
            string charName = ctx.PendingCharName;
            var stages = ctx.PendingCharBundle.Select(b => CommandOrchestrator.CreateStageFromTargetOption(b)).ToList();
            var effMode = confirmMode != DispatchScheduleMode.Default ? confirmMode : ctx.PendingScheduleMode;
            ClearPendingContext();
            var plan = new FarmPlan
            {
                ResumeFromBreakpoint = true,
                StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                Stages = stages
            };
            string prefix = string.IsNullOrWhiteSpace(charName)
                ? string.Empty
                : $"【{charName}】养成编排（{string.Join(" → ", stages.Select(s => s.GroupName))}）：";
            return await DispatchPlanWithCollisionGuardAsync(state, plan, effMode, prefix).ConfigureAwait(false);
        }
        if (ctx.PendingCandidates.Count > 0)
        {
            if (confirmMode != DispatchScheduleMode.Default) ctx.PendingScheduleMode = confirmMode;
            return await HandleCandidateSelectionAsync(state, 1).ConfigureAwait(false);
        }
        return "当前没有待确认的选项。";
    }

    private async Task<string> HandleCandidateSelectionAsync(SessionSnapshot state, int oneBasedIdx)
    {
        var ctx = CurrentCtx;
        if (!string.IsNullOrWhiteSpace(ctx.BoundAccountKey) &&
            !string.IsNullOrWhiteSpace(state.CurrentAccount.AccountKey) &&
            !string.Equals(ctx.BoundAccountKey, state.CurrentAccount.AccountKey, StringComparison.OrdinalIgnoreCase))
        {
            ClearPendingContext();
            return "⚠️ 当前账号已切换，原会话中的候选列表已自动失效，请重新查询后再选择。";
        }

        if (ctx.PendingCollisionPlan != null)
        {
            var chosenMode = oneBasedIdx switch
            {
                1 => DispatchScheduleMode.Enqueue,
                2 => DispatchScheduleMode.Interrupt,
                3 => DispatchScheduleMode.ForceReplace,
                _ => DispatchScheduleMode.Default
            };
            if (chosenMode == DispatchScheduleMode.Default)
                return "请输入 1（排队接力）、2（插队优先）、3（立即替换），或回复「取消」。";

            var plan = ctx.PendingCollisionPlan;
            string prefix = ctx.PendingCollisionPrefix;
            string suffix = ctx.PendingCollisionSuffix;
            ClearPendingContext();
            return await DispatchPlanWithCollisionGuardAsync(state, plan, chosenMode, prefix, suffix).ConfigureAwait(false);
        }
        if (ctx.PendingParties.Count > 0)
        {
            if (oneBasedIdx < 1 || oneBasedIdx > ctx.PendingParties.Count)
                return $"序号超出范围，请输入 1~{ctx.PendingParties.Count}。";
            string party = ctx.PendingParties[oneBasedIdx - 1];
            ClearPendingContext();
            await SendProgressAckIfSlowAsync($"正在切换队伍【{party}】...").ConfigureAwait(false);
            var sp = await _orchestrator.SwitchPartyAsync(party, CurrentSession).ConfigureAwait(false);
            return sp.Message;
        }
        if (oneBasedIdx < 1 || oneBasedIdx > ctx.PendingCandidates.Count)
            return $"序号超出范围，请输入 1~{ctx.PendingCandidates.Count}。";
        var chosen = ctx.PendingCandidates[oneBasedIdx - 1];
        var m = ctx.PendingScheduleMode;
        int d = ctx.PendingDuration, c = ctx.PendingCount;
        var gm = ctx.PendingGoalMode;
        ClearPendingContext();
        return await ExecuteResolvedTargetAsync(state, chosen, m, d, c, bypassCooldown: false, goalMode: gm).ConfigureAwait(false);
    }

    private async Task<string> HandleInventoryAsync(SessionSnapshot state, string? query)
    {
        var ctx = CurrentCtx;
        string target = string.IsNullOrWhiteSpace(query) ? (ctx.HasFreshContext ? ctx.LastDiscussedMaterial : string.Empty) : query.Trim();
        if (string.IsNullOrWhiteSpace(target)) return "请指定需要盘点的材料名称，例如「查背包 植绒草」。";
        var plan = new FarmPlan
        {
            StandbyOnComplete = true,
            Stages = new() { new() { GroupName = $"查背包({target})", TaskKind = FarmTaskKinds.Inventory, InventoryItemNames = new() { target } } }
        };
        var res = await _orchestrator.DispatchFarmPlanAsync(plan, isInterrupt: true, session: CurrentSession).ConfigureAwait(false);
        return res.Message;
    }

    private async Task<string> HandleCharacterBuildAsync(SessionSnapshot state, string charName, bool autoExecute, DispatchScheduleMode scheduleMode = DispatchScheduleMode.Default)
    {
        var prof = CharacterMaterialCatalog.TryMatchCharacter(charName, allowLooseAlias: true);
        if (prof == null) return $"暂未收录角色「{charName}」的突破材料表，可直接发送「刷 特产名」或「刷 怪物名」启动采集。";

        var bundle = new List<TargetOption>();
        var (sp, _) = _catalog.ResolveTarget(state.BgiRootPath, prof.Specialty);
        var (mo, _) = _catalog.ResolveTarget(state.BgiRootPath, prof.MonsterDrop);
        if (sp != null) bundle.Add(sp);
        if (mo != null) bundle.Add(mo);

        if (autoExecute && bundle.Count > 0)
        {
            ClearPendingContext();
            var stages = bundle.Select(b => CommandOrchestrator.CreateStageFromTargetOption(b)).ToList();
            var plan = new FarmPlan
            {
                ResumeFromBreakpoint = true,
                StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                Stages = stages
            };
            string modeLabel = scheduleMode switch
            {
                DispatchScheduleMode.Enqueue => $"已为【{prof.Name}】排队加入养成连刷（{string.Join(" → ", bundle.Select(b => b.GroupName))}）",
                DispatchScheduleMode.Interrupt => $"已为【{prof.Name}】插队执行养成连刷（{string.Join(" → ", bundle.Select(b => b.GroupName))}）",
                _ => $"已启动【{prof.Name}】养成连刷（{string.Join(" → ", bundle.Select(b => b.GroupName))}）"
            };
            return await DispatchPlanWithCollisionGuardAsync(state, plan, scheduleMode, modeLabel).ConfigureAwait(false);
        }

        var ctx = CurrentCtx;
        ClearPendingContext();
        ctx.PendingCharBundle = bundle;
        ctx.PendingCharName = prof.Name;
        ctx.PendingScheduleMode = scheduleMode;
        ctx.LastDiscussedMaterial = prof.Specialty;
        ctx.BoundAccountKey = state.CurrentAccount.AccountKey;
        ctx.LastContextAt = DateTime.Now;

        string actionHint = state.IsActivelyWorking
            ? $"当前正在执行【{state.GroupName}】，回复「排队」将【{prof.Name}】材料安全排到当前任务之后；回复「插队」优先执行；回复「替换」中止当前并立即改刷（下次也可直接发「排队 养 {prof.Name}」）。"
            : $"回复「全刷」或「行」立即连刷（也可直接发「排队 养 {prof.Name}」或「直接养 {prof.Name}」）。";

        return $"【{prof.Name}】（{prof.Region}）核心养成素材：\n• 突破特产：{prof.Specialty}\n• 怪物掉落：{prof.MonsterDrop}\n{actionHint}";
    }

    private async Task<string> HandleWeaponBuildAsync(SessionSnapshot state, string weaponQuery, bool autoExecute, DispatchScheduleMode scheduleMode = DispatchScheduleMode.Default)
    {
        var prof = WeaponMaterialCatalog.TryMatchWeapon(weaponQuery, allowLooseAlias: true);
        if (prof == null)
            return $"暂未收录武器「{weaponQuery}」的突破材料表，可直接发送「刷 武器材料/秘境名」或「刷 怪物名」启动（发送「列出 武器」可浏览已收录的 {WeaponMaterialCatalog.All.Count} 把主流武器）。";

        var stages = CommandOrchestrator.BuildWeaponStagesForAccount(
            state.BgiRootPath, _catalog, prof, _settings.Current, state.CurrentAccount.AccountKey,
            out bool domainOpenToday, out string domainName, out string domainNote);

        string domainStatusLine = domainOpenToday
            ? $"• 武器秘境：{domainName} · {prof.DomainBook}（今日开放，已自动排入首段清体力 · 严守脆弱树脂保护{(string.IsNullOrWhiteSpace(domainNote) ? "" : "；" + domainNote)}）"
            : $"• 武器秘境：{domainName} · {prof.DomainBook}（今日未开放；{domainNote}）";
        string specialLine = string.IsNullOrWhiteSpace(prof.SpecialNote) ? string.Empty : $"\n• 机制提示：{prof.SpecialNote}";
        var missingMonsters = new List<string>();
        foreach (string mName in new[] { prof.EliteMonster, prof.CommonMonster }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var (exM, candsM) = _catalog.ResolveTarget(state.BgiRootPath, mName);
            if ((exM == null || exM.IsWeaponTarget) && !candsM.Any(c => !c.IsWeaponTarget))
                missingMonsters.Add(mName);
        }
        string missingLine = missingMonsters.Count > 0
            ? $"\n• ⚠ 本机缺路线：{string.Join("、", missingMonsters)}（请先在主控台点击「同步脚本库」补齐）"
            : string.Empty;
        string suffixNote = domainOpenToday
            ? "\n（今日武器本已排入首段自动清体力，已开启脆弱树脂保护：绝不消耗脆弱树脂）" + specialLine + missingLine
            : $"\n（今日武器本未开放，已自动仅编排大世界精英怪与小怪；{domainNote}）" + specialLine + missingLine;

        if (stages.Count == 0)
        {
            return $"【{prof.Name}】（{prof.Rarity}★{prof.WeaponType}）突破材料方案：\n" +
                   $"{domainStatusLine}\n" +
                   $"• 精英怪材料：{prof.EliteMonster}\n" +
                   $"• 普通怪材料：{prof.CommonMonster}\n" +
                   "⚠ 当前本机路线库暂未找到对应怪物路径且今日武器本未开放，请先在主控台点击「同步脚本库」补齐官方路线。";
        }

        if (autoExecute)
        {
            ClearPendingContext();
            var plan = new FarmPlan
            {
                ResumeFromBreakpoint = true,
                StandbyOnComplete = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None,
                Stages = stages
            };
            string chain = string.Join(" → ", stages.Select(s => s.GroupName));
            string modeLabel = scheduleMode switch
            {
                DispatchScheduleMode.Enqueue => $"已为武器【{prof.Name}】排队加入养成连刷（{chain}）",
                DispatchScheduleMode.Interrupt => $"已为武器【{prof.Name}】插队执行养成连刷（{chain}）",
                _ => $"已启动武器【{prof.Name}】养成连刷（{chain}）"
            };
            return await DispatchPlanWithCollisionGuardAsync(state, plan, scheduleMode, modeLabel, suffixNote).ConfigureAwait(false);
        }

        var ctx = CurrentCtx;
        ClearPendingContext();
        ctx.PendingPresetStages = stages;
        ctx.PendingPresetTitle = $"{prof.Name}（{prof.Rarity}★{prof.WeaponType}）";
        ctx.PendingPresetSuffix = suffixNote;
        ctx.PendingScheduleMode = scheduleMode;
        ctx.LastDiscussedMaterial = prof.EliteMonster;
        ctx.BoundAccountKey = state.CurrentAccount.AccountKey;
        ctx.LastContextAt = DateTime.Now;

        string plannedChain = string.Join(" → ", stages.Select(s => s.GroupName));
        string actionHint = state.IsActivelyWorking
            ? $"当前正在执行【{state.GroupName}】，回复「排队」将【{plannedChain}】安全排到当前任务之后；回复「插队」优先执行；回复「替换」中止当前并改刷（下次也可直接发「排队 养 {prof.Name}」）。"
            : $"今日一键编排：【{plannedChain}】\n回复「全刷」或「行」立即开刷（也可直接发「排队 养 {prof.Name}」或「直接养 {prof.Name}」）。";

        return $"【{prof.Name}】（{prof.Rarity}★{prof.WeaponType}）突破养成方案：\n" +
               $"{domainStatusLine}\n" +
               $"• 精英怪材料：{prof.EliteMonster}\n" +
               $"• 普通怪材料：{prof.CommonMonster}{specialLine}{missingLine}\n" +
               "• 武器经验矿：需要精锻魔矿时可发「刷 萃凝晶 和 水晶块」\n" +
               actionHint;
    }

    /// <summary>
    /// 智能兜底处理器：支持裸发材料名/角色名自动识别、空队名交互选队、查询版本等，减少无效“没听懂”回复。
    /// </summary>
    private async Task<string> HandleSmartUnknownFallbackAsync(SessionSnapshot state, string rawInput)
    {
        string text = (rawInput ?? string.Empty).Trim(' ', '，', ',', '。', '!', '！', '?', '？');
        if (string.IsNullOrWhiteSpace(text)) return BuildContextualMenu(state);

        // 1. 只发了「换队 / 切队」没带队名 -> 自动列出本号保存的全部 6 场景队伍，回复序号一键切队
        if (text is "换队" or "切队" or "切换队伍" or "换队伍")
        {
            var pref = _settings.Current.TryGetAccountPreference(state.CurrentAccount.AccountKey);
            var list = new List<(string Role, string Name)>();
            if (!string.IsNullOrWhiteSpace(pref?.MiningPartyName)) list.Add(("采矿队", pref!.MiningPartyName));
            if (!string.IsNullOrWhiteSpace(pref?.CombatPartyName)) list.Add(("战斗队", pref!.CombatPartyName));
            if (!string.IsNullOrWhiteSpace(pref?.GatherPartyName)) list.Add(("采集队", pref!.GatherPartyName));
            if (!string.IsNullOrWhiteSpace(pref?.DomainPartyName)) list.Add(("秘境队", pref!.DomainPartyName));
            if (!string.IsNullOrWhiteSpace(pref?.BossPartyName)) list.Add(("首领队", pref!.BossPartyName));
            if (!string.IsNullOrWhiteSpace(pref?.FriendshipPartyName)) list.Add(("好感队", pref!.FriendshipPartyName));
            if (list.Count == 0)
                return "当前账号尚未配置常用队伍。发送「换队 队伍名」可直接切换，或发「设置挖矿队 队伍名」保存常用队。";

            var ctx = CurrentCtx;
            ClearPendingContext();
            ctx.PendingParties = list.Select(x => x.Name).ToList();
            ctx.BoundAccountKey = state.CurrentAccount.AccountKey;
            ctx.LastContextAt = DateTime.Now;

            var sb = new StringBuilder();
            sb.AppendLine($"当前账号【{state.CurrentAccount.DisplayLabel}】已保存队伍，回复序号直接切换：");
            for (int i = 0; i < list.Count; i++)
                sb.AppendLine($"  {i + 1}. {list[i].Role}：{list[i].Name}");
            return sb.ToString().TrimEnd();
        }

        // 2. 手机查询当前版本信息
        if (text is "版本" or "版本号" or "检查更新" or "查版本")
        {
            string ver = typeof(NaturalLanguageCommander).Assembly.GetName().Version?.ToString(3) ?? "3.3.0";
            return $"当前版本：BetterGI Companion v{ver}\n已启用启动及每 6 小时自动检查更新（开源仓库：{_settings.Current.UpdateRepoOwnerAndName}）。";
        }

        // 3. 裸发已知角色名/武器名/专武俗称（如直接发「阿罗夏」「仆人专武」「雾切」「护摩」）-> 直接给出养成材料并可回复确认开刷
        if (text.Length is >= 2 and <= 10 && !text.Contains("什么") && !text.Contains("怎么"))
        {
            if (text.Contains("专武", StringComparison.Ordinal) || text.Contains("武器", StringComparison.Ordinal))
            {
                var wpCue = WeaponMaterialCatalog.TryMatchWeapon(text, allowLooseAlias: true);
                if (wpCue != null)
                {
                    return await HandleWeaponBuildAsync(state, wpCue.Name, autoExecute: false).ConfigureAwait(false);
                }
            }

            var ch = CharacterMaterialCatalog.TryMatchCharacter(text, allowLooseAlias: true);
            if (ch != null)
            {
                return await HandleCharacterBuildAsync(state, ch.Name, autoExecute: false).ConfigureAwait(false);
            }

            var wp = WeaponMaterialCatalog.TryMatchWeapon(text, allowLooseAlias: true);
            if (wp != null)
            {
                return await HandleWeaponBuildAsync(state, wp.Name, autoExecute: false).ConfigureAwait(false);
            }

            // 4. 裸发已知材料/怪物/矿石/配置组名（如直接发「慕风蘑菇」「水晶块」）-> 智能推荐一键开刷
            var (exact, cands) = _catalog.ResolveTarget(state.BgiRootPath, text);
            var hitList = exact != null ? new List<TargetOption> { exact } : cands.Take(5).ToList();
            if (hitList.Count > 0)
            {
                var ctx = CurrentCtx;
                ClearPendingContext();
                ctx.PendingCandidates = hitList;
                ctx.PendingScheduleMode = DispatchScheduleMode.Default;
                ctx.BoundAccountKey = state.CurrentAccount.AccountKey;
                ctx.LastContextAt = DateTime.Now;

                var sb = new StringBuilder();
                if (hitList.Count == 1)
                {
                    sb.AppendLine($"识别到目标：{hitList[0].DisplayText}");
                    sb.Append("回复「1」或「确认」立即执行；如需排队请发「排队 " + hitList[0].GroupName + "」。");
                }
                else
                {
                    sb.AppendLine($"识别到 {hitList.Count} 个相关目标，回复序号立即执行：");
                    for (int i = 0; i < hitList.Count; i++)
                        sb.AppendLine($"  {i + 1}. {hitList[i].DisplayText}");
                }
                return sb.ToString();
            }
        }

        // 证据 7 修复：追问未命中时，如果当前本号存在活跃/最近委托，围绕该单直接给出可执行的追问例子，而不是冷冰冰丢出通用词表！
        var latestOp = Operations?.TryGetLatest(state.CurrentAccount.AccountKey);
        if (latestOp != null && latestOp.ActionKind is not ("CONSULT_DRAFT" or "REJECTED"))
        {
            if (!latestOp.IsTerminal)
            {
                string modHint = latestOp.Stages.Count >= 2 ? "「第二项只采 2 个」" : "「暂停」";
                return $"未识别该指令（没太听懂这句）。当前正在处理委托 {latestOp.ShortTag}（{latestOp.Summary}），你可以直接问：\n" +
                       $"• 「现在到哪一步了？」（看当前项与差额）\n" +
                       $"• {modHint} 或 「改好了没？」\n" +
                       $"• 「做完把结果发给我」或「查 {latestOp.ShortTag}」";
            }
            return $"未识别该指令（没太听懂这句）。本号最近一单是 {latestOp.ShortTag}（{latestOp.Summary} · {latestOp.FormatGoalOutcomeZh()}），你可以发：\n" +
                   $"• 「把这单的结果发给我」或「查 {latestOp.ShortTag}」\n" +
                   "• 「看看能采什么」或直接发材料名开启新单（发「菜单 1」看简版帮助）。";
        }

        return "未识别该指令（没太听懂这句）。你可以先安全问一句「现在电脑在做什么」，或直接说「先刷慕风蘑菇5个，再刷风车菊5个」；发「菜单 1」看简洁用法，「菜单」看完整手册。";
    }

    private string ResolveTargetAccountKeyForSwitch(SessionSnapshot state, ExtractedSlots slots)
    {
        if (slots.PcTargetSwitchOther || string.IsNullOrWhiteSpace(slots.PcTargetAccountQuery))
        {
            var other = _vault.FindOtherProfile(state.CurrentAccount.AccountKey, state.CurrentAccount.Uid, _settings.Current.AccountAliases);
            return other?.AccountKey ?? state.CurrentAccount.AccountKey;
        }
        string q = slots.PcTargetAccountQuery.Trim();
        if (q.Length <= 2 && int.TryParse(q, out int idx))
        {
            var byIdx = _vault.GetProfileByIndex(idx);
            if (byIdx != null) return byIdx.AccountKey;
        }
        var found = _vault.FindProfile(q, _settings.Current.AccountAliases);
        return found?.AccountKey ?? state.CurrentAccount.AccountKey;
    }

    private FarmPlan? ResolvePlanFromSlots(string bgiRoot, ExtractedSlots slots, string targetAccountKey, out string? unresolvedNote)
    {
        unresolvedNote = null;
        bool standbyAfter = _orchestrator.PendingPowerAction == PostCompletionPowerAction.None;
        string targetRegion = GetServerRegionForAccount(targetAccountKey);

        // 1. 换号 + 武器全维养成（跨端 07：严格按目标账号区服与配队生成！）
        if (!string.IsNullOrWhiteSpace(slots.SwitchAccountWeaponQuery))
        {
            var wp = WeaponMaterialCatalog.TryMatchWeapon(slots.SwitchAccountWeaponQuery, allowLooseAlias: true);
            if (wp == null)
            {
                unresolvedNote = $"暂未收录武器「{slots.SwitchAccountWeaponQuery}」的突破材料表，已暂缓切号（可先发「换号」再发具体目标）。";
                return null;
            }
            var wStages = CommandOrchestrator.BuildWeaponStagesForAccount(
                bgiRoot, _catalog, wp, _settings.Current, targetAccountKey, out _, out _, out _);
            if (wStages.Count == 0)
            {
                unresolvedNote = $"本机路线库暂未找到武器「{wp.Name}」所需怪物路径且目标账号今日武器本未开放，已暂缓切号。";
                return null;
            }
            return new FarmPlan { OwnerAccountKey = targetAccountKey, ResumeFromBreakpoint = true, StandbyOnComplete = standbyAfter, Stages = wStages };
        }

        // 2. 换号 + 角色全维养成（如「换号 养阿罗夏」「切号 朋友 直接养仆人」）
        if (!string.IsNullOrWhiteSpace(slots.SwitchAccountCharacterQuery))
        {
            var ch = CharacterMaterialCatalog.TryMatchCharacter(slots.SwitchAccountCharacterQuery, allowLooseAlias: true);
            if (ch == null)
            {
                unresolvedNote = $"暂未收录角色「{slots.SwitchAccountCharacterQuery}」的突破材料表，已暂缓切号（可先发「换号」再发「刷 特产名」）。";
                return null;
            }
            var cStages = new List<FarmStage>();
            var (sp, _) = _catalog.ResolveTarget(bgiRoot, ch.Specialty);
            var (mo, _) = _catalog.ResolveTarget(bgiRoot, ch.MonsterDrop);
            if (sp != null) cStages.Add(CommandOrchestrator.CreateStageFromTargetOption(sp));
            if (mo != null) cStages.Add(CommandOrchestrator.CreateStageFromTargetOption(mo));
            if (cStages.Count == 0)
            {
                unresolvedNote = $"本机路线库暂未找到角色「{ch.Name}」对应的路线（{ch.Specialty}/{ch.MonsterDrop}），已暂缓切号。";
                return null;
            }
            return new FarmPlan { OwnerAccountKey = targetAccountKey, ResumeFromBreakpoint = true, StandbyOnComplete = standbyAfter, Stages = cStages };
        }

        // 3. 换号 + 多目标连刷（如「换号 刷 慕风蘑菇 和 风车菊」）
        if (slots.MultiFarmTargets is { Count: >= 2 })
        {
            var mStages = new List<FarmStage>();
            foreach (var seg in slots.MultiFarmTargets.Take(6))
            {
                var (ex, cands) = _catalog.ResolveTarget(bgiRoot, seg.TargetQuery);
                var chosen = ex ?? (cands.Count == 1 ? cands[0] : null);
                if (chosen != null)
                    mStages.Add(CommandOrchestrator.CreateStageFromTargetOption(chosen, seg.DurationMinutes, seg.TargetCount, goalMode: slots.GoalMode));
            }
            if (mStages.Count == 0)
            {
                unresolvedNote = "未能匹配换号附带的多目标刷取名称，已暂缓切号。";
                return null;
            }
            return new FarmPlan { OwnerAccountKey = targetAccountKey, ResumeFromBreakpoint = true, StandbyOnComplete = standbyAfter, Stages = mStages };
        }

        // 4. 换号 + 无参独立任务（如「换号 清体力」「换号 钓鱼」）
        if (!string.IsNullOrWhiteSpace(slots.SoloTaskName))
        {
            return new FarmPlan
            {
                OwnerAccountKey = targetAccountKey,
                StandbyOnComplete = standbyAfter,
                Stages = new() { new() { GroupName = slots.SoloDisplayName ?? slots.SoloTaskName, TaskKind = FarmTaskKinds.Solo, SoloTaskName = slots.SoloTaskName } }
            };
        }
        if (string.IsNullOrWhiteSpace(slots.FarmTargetQuery)) return null;

        // 5. 换号 + 原神知识图谱（地脉花 / 首领 BOSS / 秘境副本，严格按目标账号区服计算开放日！）
        var kLey = GenshinKnowledgeGraph.ResolveLeyLine(slots.FarmTargetQuery);
        if (kLey != null)
        {
            string ctry = !string.IsNullOrWhiteSpace(slots.LeyLineCountry) ? slots.LeyLineCountry! : kLey.Country;
            var leyOpt = new TargetOption { GroupName = kLey.DisplayName, SourceKey = $"leyline:{kLey.LeyLineType}", Category = "地脉与首领", EnabledPathingCount = 1 };
            return new FarmPlan { OwnerAccountKey = targetAccountKey, ResumeFromBreakpoint = false, StandbyOnComplete = standbyAfter, Stages = new() { CommandOrchestrator.CreateStageFromTargetOption(leyOpt, 0, slots.TargetCount, leyLineCountry: ctry) } };
        }
        var kBoss = GenshinKnowledgeGraph.ResolveBoss(slots.FarmTargetQuery);
        if (kBoss != null)
        {
            var bossOpt = new TargetOption { GroupName = kBoss.BossName, SourceKey = $"boss:{kBoss.BossName}", Category = "地脉与首领", Region = kBoss.Region, EnabledPathingCount = 1 };
            return new FarmPlan { OwnerAccountKey = targetAccountKey, ResumeFromBreakpoint = false, StandbyOnComplete = standbyAfter, Stages = new() { CommandOrchestrator.CreateStageFromTargetOption(bossOpt, 0, slots.TargetCount) } };
        }
        var (kDom, kSunIdx, kOpenToday, kSchedNote) = GenshinKnowledgeGraph.ResolveDomain(
            slots.FarmTargetQuery,
            serverRegion: targetRegion,
            isAllDomainsOpenEvent: IsDomainAllOpenActive());
        if (kDom != null)
        {
            if (!kOpenToday)
            {
                unresolvedNote = $"{kSchedNote}，已暂缓切号。";
                return null;
            }
            var domOpt = new TargetOption { GroupName = kDom.DomainName, SourceKey = $"domain:{kDom.DomainName}", Category = "秘境副本", Region = kDom.Region, EnabledPathingCount = 1 };
            return new FarmPlan { OwnerAccountKey = targetAccountKey, ResumeFromBreakpoint = false, StandbyOnComplete = standbyAfter, Stages = new() { CommandOrchestrator.CreateStageFromTargetOption(domOpt, 0, slots.TargetCount, sundaySelectedValue: kSunIdx) } };
        }

        // 6. 换号 + 大世界素材 / 配置组
        var (exact, _) = _catalog.ResolveTarget(bgiRoot, slots.FarmTargetQuery);
        if (exact == null)
        {
            unresolvedNote = $"未识别刷取目标「{slots.FarmTargetQuery}」，已暂缓切换（请核对材料名）。";
            return null;
        }
        return new FarmPlan
        {
            OwnerAccountKey = targetAccountKey,
            ResumeFromBreakpoint = true,
            StandbyOnComplete = standbyAfter,
            Stages = new() { CommandOrchestrator.CreateStageFromTargetOption(exact, slots.DurationMinutes, slots.TargetCount, leyLineCountry: slots.LeyLineCountry, goalMode: slots.GoalMode) }
        };
    }

}
