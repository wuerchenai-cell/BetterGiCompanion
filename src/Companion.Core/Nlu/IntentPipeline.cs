using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Companion.Core.Scheduling;

namespace Companion.Core.Nlu;

/// <summary>
/// NLU 阶段 3：可解释、零隐式打架的 4 阶段意图解析管道
/// 输出结构化 NluResolutionReport，同时驱动 QQ 机器人和主控台「自然语言沙盒模拟器」！
/// </summary>
public static partial class IntentPipeline
{
    [GeneratedRegex(@"^(?:先?插个?队|优先(?:刷|打|采|养|执行)?)\s*(.+)$", RegexOptions.Compiled)]
    private static partial Regex InterruptPrefixRegex();

    [GeneratedRegex(@"^(?:排队|加入队列|加到队列|接着|稍后|后面|等会儿?|待会儿?|(?:刷完|跑完|打完|采完)(?:这个|当前|这把|这条)(?:再|去|就)?|完成后(?:再|去))\s*(.+)$", RegexOptions.Compiled)]
    private static partial Regex EnqueuePrefixRegex();

    [GeneratedRegex(@"^(?:改刷|换刷|直接替换(?:为|成)?|强制替换(?:为|成)?|立即替换(?:为|成)?|替换(?:为|成)?|顶掉(?:改刷|换成)?|(?:别刷了|不刷当前)(?:去|改)?)\s*(.+)$", RegexOptions.Compiled)]
    private static partial Regex ForceReplacePrefixRegex();

    [GeneratedRegex(@"^先刷\s*(.+)$", RegexOptions.Compiled)]
    private static partial Regex FirstFarmPrefixRegex();

    [GeneratedRegex(@"(?:去刷|去采|去打|开始刷|开始采|开始打|开始挖|帮我刷|帮我采|给我刷|给我采|连刷|刷一下|采一下|打一下|先刷|运行|执行|跑一下|跑|刷(?!完)|采(?!完)|打(?!完)|挖(?!完))\s*([^。；;！!]+)", RegexOptions.Compiled)]
    private static partial Regex FarmActionRegex();

    [GeneratedRegex(@"^(?:帮我(?:看看|查下|查一下)?|看看|查下|查一下|请问)?\s*([\u4e00-\u9fa5A-Za-z]{2,10}?)\s*(?:背包里?|库存里?)?(?:有没有|够不够|有几|是否够|凑到|凑够)", RegexOptions.Compiled)]
    private static partial Regex ConditionalStockTargetRegex();

    [GeneratedRegex(@"^(?:列出|浏览|找|找一下|查一下|看看有哪些|有哪些)\s*(配置组|原生配置组|武器|武器养成|秘境|副本|地脉|首领|BOSS|JS|脚本|特产|地方特产|怪物|魔物|矿石|矿物|食材|锄地|全部)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BrowseCatalogRegex();

    [GeneratedRegex(@"(?:每隔?|定时)\s*(\d+)\s*(?:分钟|分)\s*(?:汇报|播报|发进度|报一次|发状态)|(?:定时汇报|定时播报|自动汇报)\s*(\d+)\s*(?:分钟|分)?", RegexOptions.Compiled)]
    private static partial Regex SetAutoReportRegex();

    [GeneratedRegex(@"(?:然后|接着|再|顺便)\s*(?:去)?(?:刷|采|打|挖|跑)|[、+]|(?:\s+(?:和|跟|以及)\s+)|(?:和|跟|以及)(?=[\u4e00-\u9fa5A-Za-z])", RegexOptions.Compiled)]
    private static partial Regex MultiTargetSplitRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*(?:小时|钟头|h|hr|hrs)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SegHoursRegex();

    [GeneratedRegex(@"(\d+)\s*(?:分钟|分|min|mins|m)(?![a-zA-Z])", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SegMinutesRegex();

    [GeneratedRegex(@"(\d+)\s*(?:个|件|朵|颗|块|只|株|份|次|把|轮|遍)", RegexOptions.Compiled)]
    private static partial Regex SegCountRegex();

    [GeneratedRegex(@"(?:查背包|背包|查一下背包|查库存|看看有几个)\s*(.*)$", RegexOptions.Compiled)]
    private static partial Regex InventoryRegex();

    [GeneratedRegex(@"(?:谁用|谁需要|哪些角色用|什么角色用|哪些武器用|什么武器用|什么用)\s*(.+)$", RegexOptions.Compiled)]
    private static partial Regex WhoUsesRegex();

    [GeneratedRegex(@"今天\s*([^\s，,。刷有几]+?)\s*(?:刷了|采了|打了|捡了|有多少|几个)", RegexOptions.Compiled)]
    private static partial Regex SingleLootCountRegex();

    private static readonly string[] ConfirmWords = { "对", "是的", "没错", "行", "好", "好的", "确认", "就这个", "行那就刷吧", "那就刷吧", "刷吧", "全刷" };
    private static readonly string[] CancelWords = { "取消", "算了", "不用了", "不要了" };

    public static NluResolutionReport Parse(
        string rawInput,
        IReadOnlyList<string> knownAccountAliases,
        bool hasFreshPendingContext = false,
        bool hasPendingCooldownConfirm = false,
        DateTime? nowOverride = null)
    {
        var slots = SlotExtractor.Extract(rawInput, knownAccountAliases, nowOverride);
        string text = slots.NormalizedText;
        var intents = new List<ParsedIntent>();

        if (string.IsNullOrWhiteSpace(text))
        {
            intents.Add(new ParsedIntent(IntentKind.Menu, 1.0, "EmptyInput", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 1：概念问句与长段反馈吐槽（实机 Bug #7）直接拒绝误触发控制操作
        if (slots.IsConceptQuestion)
        {
            intents.Add(new ParsedIntent(IntentKind.Unknown, 0.0, "ConceptQuestionGuard", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (slots.IsLongFeedbackOrNote)
        {
            slots.PostPowerAction = null;
            slots.TimerPauseMinutes = null;
            intents.Add(new ParsedIntent(IntentKind.Unknown, 0.0, "FeedbackNoteGuard", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 1a：跨端任务卡查询、追问、欢迎新手引导、改单确认、通知约定与一键补采（证据 5 / 7 / 8 / 9）
        string cleanNoPunct = Regex.Replace(text, @"[？?！!。，,、\s]+", "");
        if (cleanNoPunct is "你好" or "您好" or "哈喽" or "hi" or "hello"
            or "你好我第一次用" or "我第一次用" or "第一次用" or "新手" or "新手引导" or "新手教程"
            or "我现在能干什么" or "我能干什么" or "你能干什么" or "能干什么" or "怎么开始" or "试写一单")
        {
            intents.Add(new ParsedIntent(IntentKind.GreetingOrOnboarding, 1.0, "GreetingOrOnboarding", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        if (cleanNoPunct is "改好了没" or "改好了吗" or "改生效了吗" or "改成功了吗" or "改单结果" or "修改生效了吗" or "改了吗"
            || Regex.IsMatch(cleanNoPunct, @"^第[1-6一二三四五六两](?:项|个|段)改(?:好|成|生效)?了吗?$"))
        {
            intents.Add(new ParsedIntent(IntentKind.QueryModifyStatus, 1.0, "QueryModifyStatus", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        if (cleanNoPunct is "把这单的结果发给我" or "这单的结果发给我" or "把结果发给我" or "这单结果" or "看看这单结果" or "这单怎么样了")
        {
            intents.Add(new ParsedIntent(IntentKind.QueryRecentOperation, 1.0, "QueryThisOperationResult", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        if (Regex.IsMatch(cleanNoPunct, @"^(?:补剩下|补采剩下|补差额|补采差额|补采)\d*(?:个|朵|颗|块|只|株|份)?$") ||
            Regex.IsMatch(text, @"^补采\s*#?(\d+)$"))
        {
            var mNum = Regex.Match(text, @"#(\d+)");
            if (mNum.Success && int.TryParse(mNum.Groups[1].Value, out int opN)) slots.QueryOperationNumber = opN;
            intents.Add(new ParsedIntent(IntentKind.ResumeOperationShortfall, 0.98, "ResumeOperationShortfall", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        if (cleanNoPunct is "做完把结果发给我" or "刷完把结果发给我" or "做好了告诉我" or "做完告诉我" or "刷完告诉我" or "做完发给我" or "刷完发给我" or "只发这单" or "完了把结果发我")
        {
            slots.NotifyOnCompleteRequested = true;
            intents.Add(new ParsedIntent(IntentKind.SubscribeOperationResult, 0.98, "SubscribeOperationResult", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        if (text is "刚才那条" or "刚才那个" or "刚才那份" or "结果" or "任务结果" or "查结果" or "最近任务" or "最近结果" or "查最近任务"
            or "为什么没动" or "怎么没动" or "怎么没开始" or "为什么没开始" or "还差多少" or "刚才那份还差多少" or "刚才那条还差多少")
        {
            intents.Add(new ParsedIntent(IntentKind.QueryRecentOperation, 1.0, "QueryRecentOperation", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        var opNumMatch = Regex.Match(text, @"^(?:查|查看|任务|结果|状态)?\s*#(\d{1,6})$");
        if (opNumMatch.Success && int.TryParse(opNumMatch.Groups[1].Value, out int opNo))
        {
            slots.QueryOperationNumber = opNo;
            intents.Add(new ParsedIntent(IntentKind.QueryRecentOperation, 1.0, "QueryOperationByNumber", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 1a-2（P1 中途改单）：识别“第二项只采 2 个，其他都按原来的”等阶段修改指令
        if (slots.ModifyStageIndex.HasValue && !slots.RequiresUserApproval)
        {
            intents.Add(new ParsedIntent(IntentKind.ModifyDelegationStage, 0.96, "ModifyDelegationStage", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 1a-3（P0 授权门禁铁闸）：只要用户表达了“先看看/替我想想/我点头再开始/等我到家自己点/我只是在问/会不会打断”，
        // 无论从句里有没有“采/刷/打/养”等动词，一律拦截至只读 ConsultDelegationPlan，绝不允许自动写计划、排队或启动！
        if (slots.RequiresUserApproval || slots.IsAdvisoryOrConsultation)
        {
            // 仍尽力提取出玩家想咨询的目标（角色/武器/材料）以便给出有依据的方案建议，但严禁产生任何写意图！
            ExtractConsultationTargetHint(text, slots);
            slots.PostPowerAction = null;
            intents.Add(new ParsedIntent(IntentKind.ConsultDelegationPlan, 0.98, "ApprovalGateConsult", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 1b（A01 修复）：广义明确否定作用域前置拦截（早于全号巡航、换号、养成、刷取和完后关机！）
        // 例如「不要全号清日常」「不要刷植绒草」「不要养仆人」「不要换号」「不要刷植绒草，刷完关机」均不得触发任何写操作或独立关机预约！
        if (slots.HasNegationBeforeAction)
        {
            slots.PostPowerAction = null;
            slots.TimerPauseMinutes = null;
            intents.Add(new ParsedIntent(IntentKind.NegatedAction, 1.0, "ExplicitNegationGuard", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 2：纯菜单/帮助/指令集（含手机分页菜单：菜单 1 / 菜单 2 / 菜单 3 / 简版菜单 / 菜单 全部）
        if (text is "菜单" or "帮助" or "指令" or "指令集" or "指令列表" or "口令" or "命令" or "用法" or "功能" or "功能列表" or "怎么用" or "help" or "menu"
            or "简版菜单" or "快捷菜单" or "菜单全部" or "全部菜单" or "完整菜单" or "完整帮助"
            || Regex.IsMatch(text, @"^(?:菜单|帮助|指令|help|menu)\s*(?:[1-9]|全部|完整|简版)$", RegexOptions.IgnoreCase))
        {
            intents.Add(new ParsedIntent(IntentKind.Menu, 1.0, "ExactMenu", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 2b：浏览目录（如「列出 特产」「找 怪物」「有哪些配置组」）
        var browseM = BrowseCatalogRegex().Match(text);
        if (browseM.Success && !string.IsNullOrWhiteSpace(browseM.Groups[1].Value))
        {
            slots.FarmTargetQuery = browseM.Groups[1].Value.Trim();
            intents.Add(new ParsedIntent(IntentKind.BrowseCatalog, 0.96, "BrowseCatalog", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 2c：手机远程设定/关闭定时进度播报（证据 6 修复：仅当整句纯粹是定时播报设置时才直接返回！
        // 若与多目标/单目标采集在同一个长句中，绝不早退漏单，而是把 AutoReportIntervalMinutes + Scoped 标志随采集单一起下发！）
        if (text is "关闭定时汇报" or "取消定时汇报" or "关闭自动汇报" or "别自动汇报" or "取消定时播报" or "关闭定时播报")
        {
            slots.AutoReportIntervalMinutes = 0;
            intents.Add(new ParsedIntent(IntentKind.SetAutoReport, 0.98, "DisableAutoReport", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        var reportM = SetAutoReportRegex().Match(text);
        if (reportM.Success && !slots.AutoReportScopeCurrentTaskOnly)
        {
            string strippedReport = SetAutoReportRegex().Replace(text, " ").Trim(' ', '，', ',', '。', '；', ';');
            bool pureAutoReportSetting = string.IsNullOrWhiteSpace(strippedReport) ||
                                         !Regex.IsMatch(strippedReport, @"(?:刷|采|打|挖|养|秘境|地脉|首领|一条龙|排队|插队|换号)");
            if (pureAutoReportSetting)
            {
                string numStr = !string.IsNullOrEmpty(reportM.Groups[1].Value) ? reportM.Groups[1].Value : reportM.Groups[2].Value;
                if (int.TryParse(numStr, out int repMin))
                {
                    slots.AutoReportIntervalMinutes = Math.Clamp(repMin, 0, 240);
                    intents.Add(new ParsedIntent(IntentKind.SetAutoReport, 0.96, "SetAutoReport", slots));
                    return BuildReport(rawInput, text, slots, intents);
                }
            }
        }

        // 守卫 3：精准控制直达词（注意 Bug-32：「继续刷」始终走恢复暂停，绝不绕过冷却！）
        if (text is "暂停" or "先暂停" or "停一下")
        {
            intents.Add(new ParsedIntent(IntentKind.Pause, 1.0, "ExactPause", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text is "继续" or "恢复" or "继续刷" or "接着跑" or "解除暂停")
        {
            intents.Add(new ParsedIntent(IntentKind.Resume, 1.0, "ExactResume", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text is "停止" or "全停" or "终止" or "不刷了")
        {
            intents.Add(new ParsedIntent(IntentKind.Stop, 1.0, "ExactStop", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text is "跑完停" or "跑完这条停" or "跑完这条就停" or "跑完这把停" or "本条跑完停")
        {
            intents.Add(new ParsedIntent(IntentKind.ArmPauseAfterCurrent, 1.0, "ArmPause", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text is "下一段" or "切下一段" or "跳段" or "跳过当前")
        {
            intents.Add(new ParsedIntent(IntentKind.SkipStage, 1.0, "SkipStage", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text is "返回原任务" or "回原任务" or "恢复原任务")
        {
            intents.Add(new ParsedIntent(IntentKind.ResumeInterruptedStack, 1.0, "ResumeStack", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text is "撤回" or "撤销" or "撤回上条")
        {
            intents.Add(new ParsedIntent(IntentKind.UndoLastCommand, 1.0, "Undo", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text is "清空排队" or "清空队列")
        {
            intents.Add(new ParsedIntent(IntentKind.ClearQueue, 1.0, "ClearQueue", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text is "队列" or "查队列" or "查排队" or "排队状态" or "队列状态" or "排队列表" or "任务队列" or "当前队列" or "排队情况" or "看看队列" or "看看排队" or "排了什么" or "排了啥" or "后面刷什么" or "后面刷啥" or "接下来刷什么" or "接下来刷啥" or "还有什么任务" or "还有啥任务" ||
            text.Contains("排队状态") || text.Contains("队列状态") || text.Contains("排队列表") || text.Contains("查一下排队") || text.Contains("查一下队列"))
        {
            intents.Add(new ParsedIntent(IntentKind.QueryQueue, 1.0, "QueryQueue", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text is "账号" or "账号列表" or "我的账号" or "有哪些号")
        {
            intents.Add(new ParsedIntent(IntentKind.ListAccounts, 1.0, "ListAccounts", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text is "体检" or "系统体检" or "诊断" or "健康检查")
        {
            intents.Add(new ParsedIntent(IntentKind.RunHealthDiagnostics, 1.0, "Diagnostics", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text.Contains("战斗方案") || text.Contains("战斗策略") || text.Contains("打怪脚本"))
        {
            intents.Add(new ParsedIntent(IntentKind.QueryCombatStrategy, 0.95, "CombatStrategy", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text is "冷却" or "查冷却" or "看看冷却" or "查一下冷却" or "冷却列表" or "哪些在冷却" or "cd")
        {
            intents.Add(new ParsedIntent(IntentKind.ListCooldowns, 1.0, "ListCooldowns", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text.StartsWith("清冷却") || text.StartsWith("重置冷却") || text.StartsWith("清空冷却"))
        {
            slots.FarmTargetQuery = text.Replace("清冷却", "").Replace("重置冷却", "").Replace("清空冷却", "").Trim();
            intents.Add(new ParsedIntent(IntentKind.ClearCooldown, 0.95, "ClearCooldown", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 3b：今日秘境日历（含天赋书与武器突破材料）、历练点、幽境危战、多账号全自动巡航（支持叠加完后关机/休眠）
        if (text is "今日秘境" or "今天秘境" or "今日天赋" or "今日武器" or "今天武器" or "今日武器本" or "今天武器本" or "今天开什么本" or "今天开啥本" or "今天刷什么天赋" or "今天刷啥天赋" or "今天刷什么武器" or "今天刷啥武器" or "今日开放" ||
            text.Contains("今天开哪些") || text.Contains("今天开什么天赋") || text.Contains("今天开什么武器") || text.Contains("今日开放秘境"))
        {
            intents.Add(new ParsedIntent(IntentKind.QueryTodayDomains, 0.98, "TodayDomains", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text is "领历练点" or "领取历练点" or "领取历练点奖励" or "领日常" or "领日常奖励" or "领委托奖励")
        {
            intents.Add(new ParsedIntent(IntentKind.ClaimDailyRewards, 0.98, "ClaimDailyRewards", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text is "幽境危战" or "打幽境危战" or "刷幽境危战" or "自动幽境危战")
        {
            intents.Add(new ParsedIntent(IntentKind.RunAutoStygian, 0.98, "RunAutoStygian", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text is "取消巡航" or "停止巡航" or "中止巡航" or "取消多号巡航")
        {
            intents.Add(new ParsedIntent(IntentKind.CancelMultiAccountAutopilot, 0.98, "CancelAutopilot", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text.Contains("全号") || text.Contains("所有号") || text.Contains("全部账号") || text.Contains("全部号") || text.Contains("多号巡航"))
        {
            bool looksLikeAutopilot = text.Contains("日常") || text.Contains("一条龙") || text.Contains("清体力") ||
                                      text.Contains("地脉") || text.Contains("摩拉") || text.Contains("经验") ||
                                      text.Contains("巡航") || text.Contains("秘境");
            if (looksLikeAutopilot)
            {
                if (text.Contains("地脉") || text.Contains("摩拉") || text.Contains("经验"))
                    slots.AutopilotMode = text.Contains("经验") ? "清体力地脉(经验书)" : "清体力地脉(摩拉)";
                else if (text.Contains("清体力") || text.Contains("秘境"))
                    slots.AutopilotMode = "清体力秘境";
                else
                    slots.AutopilotMode = "一条龙";
                intents.Add(new ParsedIntent(IntentKind.StartMultiAccountAutopilot, 0.97, "StartMultiAccountAutopilot", slots));
                if (slots.PostPowerAction.HasValue)
                    intents.Add(new ParsedIntent(IntentKind.SetPostPowerAction, 0.94, "PostPowerActionWithAutopilot", slots));
                return BuildReport(rawInput, text, slots, intents);
            }
        }

        // 守卫 4：有未过期上下文时的肯定确认/排队/插队/替换/取消/序号选择（Bug-12 + 防冲撞单指决策）
        string compact = text.Replace("，", "").Replace(",", "").Replace("！", "").Replace("!", "").Replace("。", "");
        if (hasFreshPendingContext)
        {
            if (slots.SelectedCandidateNumber.HasValue)
            {
                intents.Add(new ParsedIntent(IntentKind.SelectCandidateNumber, 1.0, "PendingCandidateNum", slots));
                return BuildReport(rawInput, text, slots, intents);
            }
            if (compact is "排队" or "排队刷" or "排队接力" or "加入队列" or "加到队列" or "排后面")
            {
                slots.ScheduleMode = DispatchScheduleMode.Enqueue;
                intents.Add(new ParsedIntent(IntentKind.ConfirmPending, 1.0, "PendingConfirmEnqueue", slots));
                return BuildReport(rawInput, text, slots, intents);
            }
            if (compact is "插队" or "插队刷" or "插队优先" or "优先刷")
            {
                slots.ScheduleMode = DispatchScheduleMode.Interrupt;
                intents.Add(new ParsedIntent(IntentKind.ConfirmPending, 1.0, "PendingConfirmInterrupt", slots));
                return BuildReport(rawInput, text, slots, intents);
            }
            if (compact is "替换" or "立即替换" or "强制替换" or "直接替换" or "覆盖" or "顶掉")
            {
                slots.ScheduleMode = DispatchScheduleMode.ForceReplace;
                intents.Add(new ParsedIntent(IntentKind.ConfirmPending, 1.0, "PendingConfirmReplace", slots));
                return BuildReport(rawInput, text, slots, intents);
            }
            if (ConfirmWords.Any(w => string.Equals(compact, w, StringComparison.OrdinalIgnoreCase)) ||
                (hasPendingCooldownConfirm && compact is "强刷" or "强制刷"))
            {
                intents.Add(new ParsedIntent(IntentKind.ConfirmPending, 1.0, "PendingConfirm", slots));
                return BuildReport(rawInput, text, slots, intents);
            }
            if (CancelWords.Any(w => string.Equals(compact, w, StringComparison.OrdinalIgnoreCase)))
            {
                intents.Add(new ParsedIntent(IntentKind.CancelPending, 1.0, "PendingCancel", slots));
                return BuildReport(rawInput, text, slots, intents);
            }
        }

        // 守卫 4b：无待确认上下文时单发「排队」直接查看当前排队状态（不报未识别！）
        if (compact is "排队" or "看排队")
        {
            intents.Add(new ParsedIntent(IntentKind.QueryQueue, 0.96, "BareQueryQueue", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 正交抽取调度时机前缀（使「排队/插队/改刷」可与「养角色 / 历练点 / 幽境危战 / 秘境 / 地脉 / 首领 / 连刷 / 单材料」任意组合！）
        string coreText = ExtractDispatchScheduleMode(text, slots);
        slots.CoreActionText = coreText;

        // 守卫 4b：支持「排队 领历练点」「插队 打幽境危战」等带调度前缀的快捷日常指令
        if (coreText is "领历练点" or "领取历练点" or "领取历练点奖励" or "领日常" or "领日常奖励" or "领委托奖励")
        {
            intents.Add(new ParsedIntent(IntentKind.ClaimDailyRewards, 0.98, "ClaimDailyRewards", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (coreText is "幽境危战" or "打幽境危战" or "刷幽境危战" or "自动幽境危战")
        {
            intents.Add(new ParsedIntent(IntentKind.RunAutoStygian, 0.98, "RunAutoStygian", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 5：删除队列 / 备注设置 / 换队
        if (slots.QueueRemoveIndex.HasValue)
        {
            intents.Add(new ParsedIntent(IntentKind.RemoveQueueAt, 1.0, "RemoveQueueAt", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (!string.IsNullOrWhiteSpace(slots.AliasSelector) && !string.IsNullOrWhiteSpace(slots.AliasNewName))
        {
            intents.Add(new ParsedIntent(IntentKind.SaveAccountAlias, 1.0, "SaveAccountAlias", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (!string.IsNullOrWhiteSpace(slots.PartyName))
        {
            intents.Add(new ParsedIntent(IntentKind.SwitchParty, 0.96, "SwitchParty", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 6：精准问答（谁的号 / 还要多久 / 今天某个材料刷了几个）
        if (text.Contains("谁的号") || text.Contains("哪个号") || text.Contains("挂的是谁"))
        {
            intents.Add(new ParsedIntent(IntentKind.QueryAccountWho, 0.95, "QueryAccountWho", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text.Contains("还要多久") || text.Contains("几分钟完") || text.Contains("什么时候刷完"))
        {
            intents.Add(new ParsedIntent(IntentKind.QueryEta, 0.95, "QueryEta", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        var singleLootM = SingleLootCountRegex().Match(text);
        if (singleLootM.Success)
        {
            slots.FarmTargetQuery = singleLootM.Groups[1].Value.Trim();
            intents.Add(new ParsedIntent(IntentKind.QuerySingleLootCount, 0.95, "QuerySingleLootCount", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 7：空号待命 / 恢复原号
        if (slots.UserWantsStandbyNoAccount && string.IsNullOrWhiteSpace(slots.PcTargetAccountQuery) && !slots.PcTargetSwitchOther)
        {
            intents.Add(new ParsedIntent(IntentKind.LogoutToNoAccountStandby, 0.98, "LogoutNoAccountStandby", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (slots.UserFinishedPlaying && string.IsNullOrWhiteSpace(slots.PcTargetAccountQuery) && !slots.PcTargetSwitchOther)
        {
            intents.Add(new ParsedIntent(IntentKind.EnterRestorePrimaryAccount, 0.96, "RestorePrimaryAccount", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 8：角色 & 武器全维培养查询 + 谁用材料反查（支持正交组合：排队养仆人 / 排队养仆人专武 / 插队养雾切 / 强化护摩 / 刷完这个去养龙王专武！）
        var whoUsesM = WhoUsesRegex().Match(coreText);
        if (whoUsesM.Success)
        {
            slots.FarmTargetQuery = whoUsesM.Groups[1].Value.Trim();
            intents.Add(new ParsedIntent(IntentKind.QueryWhoUsesMaterial, 0.95, "WhoUsesMaterial", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        // 剥离「去养 / 帮我养」中的轻动词前缀以统一识别角色/武器养成（同时支持正交前置「换号 / 切号 朋友 / 切朋友号」！）
        bool hasAccountSwitch = slots.PcTargetSwitchOther || !string.IsNullOrWhiteSpace(slots.PcTargetAccountQuery);
        string buildBasis = hasAccountSwitch && !string.IsNullOrWhiteSpace(slots.SwitchAccountActionText)
            ? slots.SwitchAccountActionText!
            : coreText;
        string charProbe = Regex.Replace(buildBasis, @"^(?:去|帮我|给我|继续)?\s*", "");
        bool isDirectBuildFarm = charProbe.StartsWith("直接养", StringComparison.Ordinal) ||
                                 charProbe.StartsWith("一键养", StringComparison.Ordinal) ||
                                 charProbe.Contains("材料全刷", StringComparison.Ordinal) ||
                                 charProbe.Contains("全刷材料", StringComparison.Ordinal) ||
                                 (charProbe.StartsWith("给", StringComparison.Ordinal) && charProbe.Contains("刷材料", StringComparison.Ordinal)) ||
                                 slots.ScheduleMode != DispatchScheduleMode.Default || // 带明确「排队/插队/改刷」即表示直接执行养成编排！
                                 hasAccountSwitch; // 「换号 养阿罗夏」「切朋友号 养仆人专武」一步换号并自动执行养成！
        bool hasExplicitWeaponCue = charProbe.Contains("专武", StringComparison.Ordinal) ||
                                    charProbe.Contains("武器", StringComparison.Ordinal) ||
                                    charProbe.StartsWith("强化", StringComparison.Ordinal) ||
                                    charProbe.StartsWith("精炼", StringComparison.Ordinal) ||
                                    charProbe.StartsWith("升武器", StringComparison.Ordinal) ||
                                    charProbe.StartsWith("拉武器", StringComparison.Ordinal);
        bool hasBuildTrigger = hasExplicitWeaponCue ||
                               charProbe.StartsWith("直接养", StringComparison.Ordinal) ||
                               charProbe.StartsWith("一键养", StringComparison.Ordinal) ||
                               charProbe.Contains("材料全刷", StringComparison.Ordinal) ||
                               charProbe.Contains("全刷材料", StringComparison.Ordinal) ||
                               (charProbe.StartsWith("给", StringComparison.Ordinal) && charProbe.Contains("刷材料", StringComparison.Ordinal)) ||
                               charProbe.Contains("突破", StringComparison.Ordinal) ||
                               charProbe.Contains("培养", StringComparison.Ordinal) ||
                               charProbe.Contains("要啥材料", StringComparison.Ordinal) ||
                               charProbe.Contains("用啥材料", StringComparison.Ordinal) ||
                               charProbe.StartsWith("养", StringComparison.Ordinal);
        if (hasBuildTrigger)
        {
            // 清洗动作词，供精确/模糊匹配武器或角色（如「养 雾切」→「雾切」、「强化 护摩」→「护摩」）
            string strippedBuildTarget = charProbe
                .Replace("培养", "").Replace("突破材料", "").Replace("突破", "")
                .Replace("要啥材料", "").Replace("用啥材料", "").Replace("刷材料", "").Replace("材料全刷", "").Replace("全刷材料", "").Replace("材料", "");
            foreach (string pre in new[] { "直接养武器", "直接养", "一键养武器", "一键养", "我要养", "帮我养", "帮我把", "想养", "养武器", "升武器", "拉武器", "强化武器", "精炼武器", "强化", "精炼", "养", "给" })
            {
                if (strippedBuildTarget.StartsWith(pre, StringComparison.Ordinal))
                {
                    strippedBuildTarget = strippedBuildTarget[pre.Length..];
                    break;
                }
            }
            strippedBuildTarget = strippedBuildTarget.Trim();

            // 规则 8a：含明确武器词（专武/武器/强化/精炼）时，严格优先走武器图鉴，杜绝「养 仆人专武」被角色「仆人」截胡！
            if (hasExplicitWeaponCue)
            {
                var wpExplicit = WeaponMaterialCatalog.TryMatchWeapon(charProbe, allowLooseAlias: true)
                    ?? WeaponMaterialCatalog.TryMatchWeapon(strippedBuildTarget, allowLooseAlias: true);
                if (wpExplicit != null)
                {
                    slots.FarmTargetQuery = wpExplicit.Name;
                    slots.AutoExecuteCharacterBuild = isDirectBuildFarm;
                    if (hasAccountSwitch)
                    {
                        slots.SwitchAccountWeaponQuery = wpExplicit.Name;
                        intents.Add(new ParsedIntent(IntentKind.SwitchAccount, 0.97, "SwitchAccountWithWeaponBuild", slots));
                    }
                    else
                    {
                        intents.Add(new ParsedIntent(IntentKind.QueryWeaponBuild, 0.96, isDirectBuildFarm ? "WeaponBuildDirect" : "WeaponBuild", slots));
                    }
                    if (slots.TimerPauseMinutes.HasValue)
                        intents.Add(new ParsedIntent(IntentKind.SetTimerPause, 0.94, "TimerPauseWithWeaponBuild", slots));
                    if (slots.PostPowerAction.HasValue)
                        intents.Add(new ParsedIntent(IntentKind.SetPostPowerAction, 0.94, "PostPowerActionWithWeaponBuild", slots));
                    return BuildReport(rawInput, text, slots, intents);
                }
                if (strippedBuildTarget.Length is >= 2 and <= 12)
                {
                    slots.FarmTargetQuery = strippedBuildTarget;
                    slots.AutoExecuteCharacterBuild = isDirectBuildFarm;
                    if (hasAccountSwitch)
                    {
                        slots.SwitchAccountWeaponQuery = strippedBuildTarget;
                        intents.Add(new ParsedIntent(IntentKind.SwitchAccount, 0.88, "SwitchAccountWithWeaponBuildUnlisted", slots));
                    }
                    else
                    {
                        intents.Add(new ParsedIntent(IntentKind.QueryWeaponBuild, 0.86, "WeaponBuildUnlisted", slots));
                    }
                    return BuildReport(rawInput, text, slots, intents);
                }
            }

            // 规则 8b：通用养成词（「养 xxx / 排队养 xxx / 换号 养 xxx」）先查角色，未命中再查武器图鉴（如「养 雾切」「换号 养阿罗夏」「换号 养雾切」）
            var ch = CharacterMaterialCatalog.TryMatchCharacter(charProbe, allowLooseAlias: true);
            if (ch != null)
            {
                slots.FarmTargetQuery = ch.Name;
                slots.AutoExecuteCharacterBuild = isDirectBuildFarm;
                if (hasAccountSwitch)
                {
                    slots.SwitchAccountCharacterQuery = ch.Name;
                    intents.Add(new ParsedIntent(IntentKind.SwitchAccount, 0.97, "SwitchAccountWithCharBuild", slots));
                }
                else
                {
                    intents.Add(new ParsedIntent(IntentKind.QueryCharacterBuild, 0.95, isDirectBuildFarm ? "CharacterBuildDirect" : "CharacterBuild", slots));
                }
                if (slots.TimerPauseMinutes.HasValue)
                    intents.Add(new ParsedIntent(IntentKind.SetTimerPause, 0.94, "TimerPauseWithCharBuild", slots));
                if (slots.PostPowerAction.HasValue)
                    intents.Add(new ParsedIntent(IntentKind.SetPostPowerAction, 0.94, "PostPowerActionWithCharBuild", slots));
                return BuildReport(rawInput, text, slots, intents);
            }

            var wpFallback = WeaponMaterialCatalog.TryMatchWeapon(strippedBuildTarget, allowLooseAlias: true)
                ?? WeaponMaterialCatalog.TryMatchWeapon(charProbe, allowLooseAlias: false);
            if (wpFallback != null)
            {
                slots.FarmTargetQuery = wpFallback.Name;
                slots.AutoExecuteCharacterBuild = isDirectBuildFarm;
                if (hasAccountSwitch)
                {
                    slots.SwitchAccountWeaponQuery = wpFallback.Name;
                    intents.Add(new ParsedIntent(IntentKind.SwitchAccount, 0.97, "SwitchAccountWithWeaponBuild", slots));
                }
                else
                {
                    intents.Add(new ParsedIntent(IntentKind.QueryWeaponBuild, 0.95, isDirectBuildFarm ? "WeaponBuildDirect" : "WeaponBuild", slots));
                }
                if (slots.TimerPauseMinutes.HasValue)
                    intents.Add(new ParsedIntent(IntentKind.SetTimerPause, 0.94, "TimerPauseWithWeaponBuild", slots));
                if (slots.PostPowerAction.HasValue)
                    intents.Add(new ParsedIntent(IntentKind.SetPostPowerAction, 0.94, "PostPowerActionWithWeaponBuild", slots));
                return BuildReport(rawInput, text, slots, intents);
            }

            // 规则 8c：未收录新角色/新武器友好兜底
            if (strippedBuildTarget.Length is >= 2 and <= 8)
            {
                slots.FarmTargetQuery = strippedBuildTarget;
                slots.AutoExecuteCharacterBuild = isDirectBuildFarm;
                if (hasAccountSwitch)
                {
                    slots.SwitchAccountCharacterQuery = strippedBuildTarget;
                    intents.Add(new ParsedIntent(IntentKind.SwitchAccount, 0.86, "SwitchAccountWithCharBuildUnlisted", slots));
                }
                else
                {
                    intents.Add(new ParsedIntent(IntentKind.QueryCharacterBuild, 0.85, "CharacterBuildUnlisted", slots));
                }
                return BuildReport(rawInput, text, slots, intents);
            }
        }

        // 守卫 9：背包查数（P0/P1 修复：凡包含「采/刷/打/挖」动作或「背包凑到N个/够了就不用/不够再采」条件存量诉求，绝不截胡为纯查背包！）
        bool looksLikeStockFarmRequest = slots.IsConditionalStockCheck ||
                                         slots.GoalMode == Operations.OperationGoalMode.TargetStock ||
                                         FarmActionRegex().IsMatch(text);
        if (!looksLikeStockFarmRequest)
        {
            var invM = InventoryRegex().Match(text);
            if (invM.Success)
            {
                slots.FarmTargetQuery = invM.Groups[1].Value.Trim();
                intents.Add(new ParsedIntent(IntentKind.CheckInventory, 0.92, "CheckInventory", slots));
                return BuildReport(rawInput, text, slots, intents);
            }
        }
        else if (slots.IsConditionalStockCheck && !FarmActionRegex().IsMatch(text))
        {
            // 例如“风车菊有没有8个，够了就不用出门，不够再采”或“有没有8个，够了就不用出门，不够再采”
            string candidate = Regex.Replace(text, @"(?:查一下|看看|帮我|请问|背包|里)?(?:有没有|够不够|有几个).*$", "").Trim(' ', '，', ',', '。', '？', '?');
            candidate = CleanFarmTargetPhrase(candidate);
            slots.FarmTargetQuery = candidate;
            slots.GoalMode = Operations.OperationGoalMode.TargetStock;
            intents.Add(new ParsedIntent(IntentKind.ConsultDelegationPlan, 0.94, "ConditionalStockCheck", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 10：复合动作组合（支持「换号+刷+完后关机」「看进度+顺便截图」「刷xxx+晚上11点停」一次办完！）
        if (slots.WantStatus) intents.Add(new ParsedIntent(IntentKind.Status, 0.95, "StatusQuery", slots));
        if (slots.WantScreenshot) intents.Add(new ParsedIntent(IntentKind.Screenshot, 0.95, "ScreenshotQuery", slots));

        // 提取刷取目标（严格受否定句守卫约束：Bug-24 「不要刷植绒草」绝不开刷！自动继承正交调度模式）
        bool hasFarmAction = false;
        IntentKind farmKind = slots.ScheduleMode switch
        {
            DispatchScheduleMode.Enqueue => IntentKind.FarmEnqueue,
            DispatchScheduleMode.Interrupt => IntentKind.FarmInterrupt,
            _ => IntentKind.FarmStart
        };
        if (!slots.HasNegationBeforeAction)
        {
            if (!string.IsNullOrWhiteSpace(slots.OneDragonConfig))
            {
                intents.Add(new ParsedIntent(IntentKind.LaunchOneDragon, 0.95, "OneDragon", slots));
                hasFarmAction = true;
            }
            else if (!string.IsNullOrWhiteSpace(slots.SoloTaskName))
            {
                if (slots.PcTargetSwitchOther || !string.IsNullOrWhiteSpace(slots.PcTargetAccountQuery))
                {
                    intents.Add(new ParsedIntent(IntentKind.SwitchAccount, 0.97, "SwitchAccountWithSolo", slots));
                }
                else
                {
                    intents.Add(new ParsedIntent(farmKind, 0.95, "SoloTaskStart", slots));
                }
                hasFarmAction = true;
            }
            else
            {
                string farmProbeText = hasAccountSwitch && !string.IsNullOrWhiteSpace(slots.SwitchAccountActionText)
                    ? slots.SwitchAccountActionText!
                    : coreText;
                string? rawFarmTarget = null;
                if (slots.ScheduleMode != DispatchScheduleMode.Default)
                {
                    var fmCore = FarmActionRegex().Match(farmProbeText);
                    rawFarmTarget = fmCore.Success ? fmCore.Groups[1].Value : farmProbeText;
                }
                else
                {
                    var firstM = FirstFarmPrefixRegex().Match(farmProbeText);
                    if (firstM.Success)
                    {
                        farmKind = IntentKind.FarmInterrupt;
                        rawFarmTarget = firstM.Groups[1].Value;
                    }
                    else
                    {
                        var fm = FarmActionRegex().Match(farmProbeText);
                        if (fm.Success)
                        {
                            rawFarmTarget = fm.Groups[1].Value;
                        }
                        else if (slots.IsConditionalStockCheck)
                        {
                            // 条件存量表达（如“风车菊有没有8个，够了就不用出门，不够再采”或无材料名的“有没有8个，够了就不用出门，不够再采”）
                            var cst = ConditionalStockTargetRegex().Match(farmProbeText);
                            string cand = cst.Success ? CleanFarmTargetPhrase(cst.Groups[1].Value) : string.Empty;
                            if (!string.IsNullOrWhiteSpace(cand) &&
                                cand is not ("背包" or "库存" or "现在" or "目前" or "电脑" or "帮我" or "看看" or "里面" or "包里"))
                            {
                                rawFarmTarget = cand;
                            }
                            else
                            {
                                // 缺少关键材料名：绝不误建「查背包(...)」也绝不启动，明确转交方案咨询只问缺的那一点！
                                slots.FarmTargetQuery = string.Empty;
                                intents.Add(new ParsedIntent(IntentKind.ConsultDelegationPlan, 0.92, "ConditionalStockNeedsTarget", slots));
                                hasFarmAction = true;
                            }
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(rawFarmTarget))
                {
                    // 先检查是否包含自然多目标连刷（如「刷 慕风蘑菇 和 风车菊」「先刷 水晶块 30分钟，再刷 植绒草 50个」）
                    // 注意：先剥离逗号后的完后电源/定时/本单汇报/完成后发我尾句再切分，避免把尾句误切进目标列表！
                    string rawWithoutTail = Regex.Replace(
                        rawFarmTarget,
                        @"[，,]\s*(?:(?:只在?)?(?:单子|这单|本单|这次|这个任务)(?:跑着|运行|期间)|每隔?\s*\d+\s*(?:分钟|分)|每\s*\d+\s*(?:分钟|分)\s*(?:汇报|播报|发)|做完|刷完|跑完|打完|采完|完后|然后关机|然后休眠|\d+(?:\.\d+)?\s*(?:小时|分钟|分|h|m)\s*(?:以?后)?(?:帮我)?(?:停|暂停|停止)).*$",
                        "",
                        RegexOptions.IgnoreCase);
                    var multiSegs = TryExtractMultiFarmSegments(rawWithoutTail);
                    if (multiSegs.Count >= 2)
                    {
                        // 「先刷 A 再刷 B」属于有序多段连刷，而非插队（仅显式带「插队」才走插队）
                        if (farmKind == IntentKind.FarmInterrupt && slots.ScheduleMode != DispatchScheduleMode.Interrupt)
                        {
                            farmKind = IntentKind.FarmStart;
                        }
                        slots.MultiFarmTargets = multiSegs;
                        slots.FarmTargetQuery = multiSegs[0].TargetQuery;
                        if (slots.PcTargetSwitchOther || !string.IsNullOrWhiteSpace(slots.PcTargetAccountQuery))
                            intents.Add(new ParsedIntent(IntentKind.SwitchAccount, 0.97, "SwitchAccountWithMultiFarm", slots));
                        else
                            intents.Add(new ParsedIntent(farmKind, 0.94, "MultiFarmTargets", slots));
                        hasFarmAction = true;
                    }
                    else
                    {
                        // 单目标时只保留首个逗号前的核心目标短语，避免把逗号后的辅助子句（如“，背包凑到5个就停”）混入材料名
                        string singleRaw = rawWithoutTail.Split(new[] { '，', ',' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? rawWithoutTail;
                        slots.FarmTargetQuery = CleanFarmTargetPhrase(singleRaw);
                        if (!string.IsNullOrWhiteSpace(slots.FarmTargetQuery))
                        {
                            // 若句中含条件存量表达（如“有没有8个，够了就不用出门，不够再采”），提取不到干净材料名时不要误启动！
                            if (slots.IsConditionalStockCheck && slots.FarmTargetQuery is "够了" or "不够" or "出门" or "就停")
                            {
                                slots.FarmTargetQuery = string.Empty;
                                intents.Add(new ParsedIntent(IntentKind.ConsultDelegationPlan, 0.92, "ConditionalStockNeedsTarget", slots));
                                hasFarmAction = true;
                            }
                            else if (slots.PcTargetSwitchOther || !string.IsNullOrWhiteSpace(slots.PcTargetAccountQuery))
                            {
                                intents.Add(new ParsedIntent(IntentKind.SwitchAccount, 0.97, "SwitchAccountWithFarm", slots));
                                hasFarmAction = true;
                            }
                            else
                            {
                                intents.Add(new ParsedIntent(farmKind, 0.92, "FarmTarget", slots));
                                hasFarmAction = true;
                            }
                        }
                    }
                }
            }
        }

        // 纯换号（未附带刷取目标）
        if (!hasFarmAction && (slots.PcTargetSwitchOther || !string.IsNullOrWhiteSpace(slots.PcTargetAccountQuery)))
        {
            intents.Add(new ParsedIntent(IntentKind.SwitchAccount, 0.96, "SwitchAccountOnly", slots));
        }

        // 附加定时停机 / 完后电源动作（可叠加到刷取意图上一起执行！）
        if (slots.TimerPauseMinutes.HasValue)
        {
            intents.Add(new ParsedIntent(IntentKind.SetTimerPause, 0.94, "TimerPause", slots));
        }
        if (slots.PostPowerAction.HasValue)
        {
            intents.Add(new ParsedIntent(IntentKind.SetPostPowerAction, 0.94, "PostPowerAction", slots));
        }

        if (intents.Count == 0)
        {
            intents.Add(new ParsedIntent(IntentKind.Unknown, 0.0, "Unmatched", slots));
        }

        return BuildReport(rawInput, text, slots, intents);
    }

    private static List<FarmTargetSegment> TryExtractMultiFarmSegments(string rawPhrase)
    {
        var result = new List<FarmTargetSegment>();
        if (string.IsNullOrWhiteSpace(rawPhrase)) return result;

        // 仅当存在明确的多目标连接词（再刷/然后刷/接着刷/和/跟/以及/、/+）时才触发多段拆分
        string normalized = rawPhrase
            .Replace("连着刷", "")
            .Replace("一起刷", "")
            .Replace("，再", " 再")
            .Replace(",再", " 再")
            .Replace("，然后", " 然后")
            .Replace(",然后", " 然后")
            .Replace("，接着", " 接着")
            .Replace(",接着", " 接着");
        if (!MultiTargetSplitRegex().IsMatch(normalized)) return result;

        var parts = MultiTargetSplitRegex().Split(normalized);
        foreach (string rawPart in parts)
        {
            string p = rawPart.Trim(' ', '，', ',', '、', '。');
            if (string.IsNullOrWhiteSpace(p)) continue;

            int segMins = 0;
            var hm = SegHoursRegex().Match(p);
            if (hm.Success && double.TryParse(hm.Groups[1].Value, out double hrs) && hrs > 0)
                segMins = (int)Math.Round(hrs * 60);
            else
            {
                var mm = SegMinutesRegex().Match(p);
                if (mm.Success && int.TryParse(mm.Groups[1].Value, out int mins) && mins > 0)
                    segMins = mins;
            }

            int segCnt = 0;
            var cm = SegCountRegex().Match(p);
            if (cm.Success && int.TryParse(cm.Groups[1].Value, out int cnt) && cnt > 0)
                segCnt = cnt;

            string cleanedName = CleanFarmTargetPhrase(p);
            if (!string.IsNullOrWhiteSpace(cleanedName) && cleanedName.Length >= 2)
            {
                result.Add(new FarmTargetSegment(cleanedName, segMins, segCnt));
            }
        }
        return result.Count >= 2 ? result : new List<FarmTargetSegment>();
    }

    private static string CleanFarmTargetPhrase(string phrase)
    {
        string s = (phrase ?? string.Empty).Trim();
        // 剥离时长、件数/次数、电源尾句与口语助词
        s = Regex.Replace(s, @"\d+(?:\.\d+)?\s*(?:小时|钟头|分钟|分|h|hr|hrs|min|mins|m)(?![a-zA-Z])", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\d+\s*(?:个|件|朵|颗|块|只|株|份|次|把|轮|遍)", " ");
        s = Regex.Replace(s, @"(?:清体力|清树脂|刷完|跑完|打完|采完|完后).*$", " ");
        s = Regex.Replace(s, @"(?:今早|明早|明天|今晚|晚上|夜里|下午|上午|凌晨)?\s*\d{1,2}\s*(?:点|:|：).*$", " ");
        foreach (var noise in new[] { "一点", "一些", "点儿", "一下", "吧", "呗", "呀", "啊", "哦", "这个", "那个", "清体力", "清树脂", "背包凑到", "背包凑够", "凑到", "凑够", "就停", "就不用出门", "不够再采", "不够再刷" })
        {
            s = s.Replace(noise, " ", StringComparison.Ordinal);
        }
        // 剥离“去蒙德/去至冬”地区介词前缀（先 Trim 再剥离，防止前导空格使 ^ 失效！）
        s = s.Trim();
        s = Regex.Replace(s, @"^(?:去|到)?(?:蒙德|璃月|稻妻|须弥|枫丹|纳塔|挪德卡莱|至冬)(?:采集|采|刷|打|挖)?", "");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    /// <summary>
    /// 供只读咨询方案提取玩家提到的角色、武器或采集目标（绝不产生任何写动作）
    /// </summary>
    private static void ExtractConsultationTargetHint(string text, ExtractedSlots slots)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        // 1. 尝试识别角色名/俗称（如“我在给仆人准备材料”）
        var charMatch = Regex.Match(text, @"(?:给|养|培养|练)\s*([\u4e00-\u9fa5A-Za-z]{2,8}?)(?:准备|刷|采|打|查|看|的|突破|材料|素材|专武|武器)");
        if (charMatch.Success)
        {
            string who = charMatch.Groups[1].Value.Trim();
            var wp = Companion.Core.Scheduling.WeaponMaterialCatalog.TryMatchWeapon(who + (text.Contains("专武") ? "专武" : ""), allowLooseAlias: true);
            if (wp != null && (text.Contains("专武") || text.Contains("武器")))
            {
                slots.FarmTargetQuery = wp.Name;
                return;
            }
            var ch = Companion.Core.Scheduling.CharacterMaterialCatalog.TryMatchCharacter(who, allowLooseAlias: true);
            if (ch != null)
            {
                slots.FarmTargetQuery = ch.Name;
                return;
            }
        }

        // 2. 尝试扫描从句中的采集/刷取目标（如“如果现在去采风车菊，会不会打断电脑上的事”）
        var fm = FarmActionRegex().Match(text);
        if (fm.Success)
        {
            string rawSeg = fm.Groups[1].Value.Split(new[] { '，', ',', '？', '?', '。', '；', ';' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
            rawSeg = Regex.Replace(rawSeg, @"(?:之前|前|会不会.*|能做什么.*|等我.*|我点头.*|我确认.*|先让我.*)$", "");
            string cleaned = CleanFarmTargetPhrase(rawSeg);
            if (!string.IsNullOrWhiteSpace(cleaned) && cleaned.Length is >= 2 and <= 12)
            {
                slots.FarmTargetQuery = cleaned;
                return;
            }
        }
    }

    private static string ExtractDispatchScheduleMode(string text, ExtractedSlots slots)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var intM = InterruptPrefixRegex().Match(text);
        if (intM.Success)
        {
            string rest = intM.Groups[1].Value.Trim();
            if (!string.IsNullOrWhiteSpace(rest))
            {
                slots.ScheduleMode = DispatchScheduleMode.Interrupt;
                return rest;
            }
        }

        var enqM = EnqueuePrefixRegex().Match(text);
        if (enqM.Success)
        {
            string rest = enqM.Groups[1].Value.Trim();
            if (!string.IsNullOrWhiteSpace(rest) && rest is not ("关机" or "休眠" or "停" or "暂停" or "停止"))
            {
                slots.ScheduleMode = DispatchScheduleMode.Enqueue;
                return rest;
            }
        }

        var repM = ForceReplacePrefixRegex().Match(text);
        if (repM.Success)
        {
            string rest = repM.Groups[1].Value.Trim();
            if (!string.IsNullOrWhiteSpace(rest))
            {
                slots.ScheduleMode = DispatchScheduleMode.ForceReplace;
                return rest;
            }
        }

        return text;
    }

    private static NluResolutionReport BuildReport(string raw, string norm, ExtractedSlots slots, List<ParsedIntent> intents)
    {
        string desc = string.Join(" + ", intents.Select(i => $"{i.Kind}({i.RuleMatched})"));
        return new NluResolutionReport(raw, norm, slots, intents, desc);
    }
}
