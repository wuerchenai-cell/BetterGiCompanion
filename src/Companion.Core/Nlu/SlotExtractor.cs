using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Companion.Core.StateMachine;

namespace Companion.Core.Nlu;

/// <summary>
/// NLU 阶段 2：独立槽位抽取器（将账号指向、时长、件数、闹钟、电源动作、换队、否定与概念问句拆解为显式结构化槽位）
/// </summary>
public static partial class SlotExtractor
{
    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*(?:小时|钟头|h|hr|hrs)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex InlineHoursRegex();

    [GeneratedRegex(@"(\d+)\s*(?:分钟|分|min|mins|m)(?![a-zA-Z])", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex InlineMinutesRegex();

    [GeneratedRegex(@"(\d+)\s*(?:个|件|朵|颗|块|只|株|份|次|把|轮|遍)", RegexOptions.Compiled)]
    private static partial Regex InlineCountRegex();

    [GeneratedRegex(@"(今早|明早|明天|今晚|晚上|夜里|下午|上午|凌晨)?\s*(\d{1,2})\s*(?:点|:|：)\s*(半|\d{1,2})?\s*分?\s*(?:左右)?(?:帮我)?(?:停|暂停|停止|下线)", RegexOptions.Compiled)]
    private static partial Regex InlineStopClockRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*(小时|h|分钟|分|m)\s*(?:以?后)?(?:帮我)?(?:停|暂停|停止)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex InlineTimerPauseRegex();

    [GeneratedRegex(@"(?:定时暂停|定时停止|定时停|定时)\s*(\d+(?:\.\d+)?)\s*(小时|钟头|h|分钟|分|m)?", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex PrefixTimerPauseRegex();

    [GeneratedRegex(@"(?:刷完|跑完|打完|采完|弄完|结束后|全部完成|完后|等会)[^，,。；;]*(关机|关电脑|休眠|待机|睡眠)", RegexOptions.Compiled)]
    private static partial Regex PostPowerRegex();

    [GeneratedRegex(@"^(?:把?队伍换成|把队换成|队换成|换队|切队|切换队伍|换队伍|切队伍)[\s,，、。:：;；\-—]*?(?:为|成|到|至)?[\s,，、。:：;；\-—]*(.+)$", RegexOptions.Compiled)]
    private static partial Regex DirectSwitchPartyRegex();

    [GeneratedRegex(@"(?:帮我|给我|请)?(?:把?队伍换成|把队换成|队换成|换成队伍|切换队伍到|切队到|换队到)[\s,，、。:：;；\-—]*([^\s，,。；;!！]+)", RegexOptions.Compiled)]
    private static partial Regex EmbeddedSwitchPartyRegex();

    [GeneratedRegex(@"^(?:设置备注|账号备注|备注|改名|起名|命名)\s*(\S+)\s+(.+)$", RegexOptions.Compiled)]
    private static partial Regex AliasPrefixRegex();

    [GeneratedRegex(@"^(?:给|把)\s*(?:账号\s*)?(\S+?)\s*(?:备注|改名|起名|命名)(?:为|叫|成)?\s*(.+)$", RegexOptions.Compiled)]
    private static partial Regex AliasSubjectRegex();

    [GeneratedRegex(@"^(?:删掉?|删除|移除)(?:第)?\s*(\d+)\s*(?:个)?(?:排队|队列)$|^(?:删排队|删除排队|删队列|删除队列|移除排队)\s*(\d+)$", RegexOptions.Compiled)]
    private static partial Regex RemoveQueueRegex();

    private static readonly string[] ConceptQuestionMarkers =
    {
        "什么意思", "啥意思", "怎么设置", "怎么用", "怎么弄", "如何设置", "是什么意思", "是什么呀", "怎么开启", "怎么关闭"
    };

    private static readonly string[] NegationBeforeFarmMarkers =
    {
        "不要刷", "别刷", "不想刷", "不用刷", "不要采", "别采", "不要打", "别打", "先别刷", "先不刷",
        "不要全号", "别全号", "不要多号", "别多号", "不要巡航", "别巡航", "不要清日常", "别清日常",
        "不要清体力", "别清体力", "不要一条龙", "别一条龙", "不要换号", "别换号", "不要切号", "别切号",
        "不要养", "别养", "不想养", "不用养", "不要强化", "别强化", "不要跑", "别跑", "不要启动", "别启动",
        "切勿", "禁止全号", "禁止刷", "禁止换号", "先别换号", "先别全号", "先别养", "千万别"
    };

    private static readonly Regex ExplicitNegationRegex = new(
        @"(?:^|[，,。；;\s])(?:请)?(?:先)?(?:不要|别|勿|不用|不想|切勿|千万别|千万不要|禁止)\s*(?:再|去|帮我|给我)?(?:刷|采|打|挖|养|强化|升级|培养|换号|切号|全号|所有号|全部账号|全部号|多号|巡航|一条龙|清日常|清体力|跑|执行|启动|开)",
        RegexOptions.Compiled);

    private static readonly Regex ExplicitReplaceNegationBypassRegex = new(
        @"^(?:别刷了|不刷了|不刷当前)[，,\s]*(?:去|改|换成)",
        RegexOptions.Compiled);

    // P0 授权门禁：识别“先看看/替我想想/我点头再开始/等我到家自己点/我只是在问/先让我看一下”等未授权/待确认表达
    private static readonly string[] ApprovalGateMarkers =
    {
        "我点头再", "我点头你再", "点头再开始", "点头才开始", "等我点头", "等我确认", "我确认再", "确认再动", "确认后再", "确认再开",
        "等我到家", "到家自己点", "自己点", "等我回去", "还没回家", "先替我想想", "替我想想", "帮我想想", "先想想",
        "先看看", "先看下", "先看一下", "先帮我评估", "帮我评估", "评估一下", "评估下", "先出个方案", "先出方案", "给我出个方案", "给我方案", "看看今天能做什么", "今天能做什么",
        "告诉我理由", "说说理由", "给我理由", "还没让你开始", "还没让你动", "没让你开始", "我只是在问", "只是在问", "只是问问", "先问一下", "先问问",
        "先别开始", "先别动", "别急着开", "先不要开始", "先不要动", "别直接开始", "别直接动", "先让我看"
    };

    private static readonly string[] AdvisoryMarkers =
    {
        "会不会打断", "会不会影响", "会不会停", "会不会顶掉", "能做什么", "能刷什么", "可以做什么", "怎么安排",
        "准备材料", "准备素材", "先替我想想", "替我想想", "帮我想想", "告诉我理由", "说说理由", "给个建议", "出个主意", "行不行"
    };

    private static readonly Regex ConditionalStockRegex = new(
        @"(?:够了就不用|够了就不|够的话就不用|够的话就不|不够再采|不够再刷|不够的话再|背包凑到|背包凑够|凑到\s*\d+\s*(?:个|朵|颗|块|只|株|份)?就停|凑够\s*\d+\s*(?:个|朵|颗|块|只|株|份)?就停)",
        RegexOptions.Compiled);

    private static readonly Regex ModifyStageRegex = new(
        @"(?:把)?第\s*([1-6一二三四五六两])\s*(?:项|个|段|步|条)(?:任务|目标)?",
        RegexOptions.Compiled);

    private static readonly Regex FollowUpNativeRegex = new(
        @"(?:刷完|跑完|打完|采完|完成后|结束后)(?:再|就|后|自动)?(?:接力|运行|启动|执行)(?:原生配置组|配置组|Pulonia计划|Pulonia|一条龙)\s*([^\s，,。；;!！]*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ScopedAutoReportRegex = new(
        @"(?:(?:只在?)?(?:单子|这单|本单|这个任务|这次)(?:跑着(?:的)?时候|运行时|跑着时|期间)?[，,\s]*)?(?:每隔?|每|定时)\s*(\d+)\s*(?:分钟|分)\s*(?:汇报|播报|发进度|报一次|发状态)(?:一次)?",
        RegexOptions.Compiled);

    private static readonly Regex NotifyOnCompleteTailRegex = new(
        @"(?:做完|刷完|采完|打完|跑完|结束后|好了|完了)(?:之后|以后|后)?(?:把?结果)?(?:发给我|告诉我|通知我|发我|回我)|只发这单",
        RegexOptions.Compiled);

    private static readonly Regex LocalConstraintStripRegex = new(
        @"(?:别换号|不要换号|不换号|别切号|不要切号|不切号|别打断[^，,。；;]*|不要打断[^，,。；;]*|不打断[^，,。；;]*|别停当前[^，,。；;]*|先别开始|先别动|先不要开始|先不要动|别急着开|别直接开始)",
        RegexOptions.Compiled);

    private static int ParseSmallChineseOrArabicIndex(string token) => token switch
    {
        "1" or "一" => 1,
        "2" or "二" or "两" => 2,
        "3" or "三" => 3,
        "4" or "四" => 4,
        "5" or "五" => 5,
        "6" or "六" => 6,
        _ => 0
    };

    private static bool DetectApprovalRequired(string norm)
    {
        if (string.IsNullOrWhiteSpace(norm)) return false;
        if (ApprovalGateMarkers.Any(m => norm.Contains(m, StringComparison.OrdinalIgnoreCase))) return true;
        // 典型条件假设问句：“如果现在去采XX，会不会……”
        if ((norm.Contains("如果现在", StringComparison.Ordinal) || norm.Contains("要是现在", StringComparison.Ordinal) || norm.Contains("假如现在", StringComparison.Ordinal)) &&
            (norm.Contains("会不会", StringComparison.Ordinal) || norm.Contains("吗", StringComparison.Ordinal) || norm.Contains("?", StringComparison.Ordinal) || norm.Contains("？", StringComparison.Ordinal)))
        {
            return true;
        }
        return false;
    }

    private static bool DetectAdvisoryConsultation(string norm) =>
        !string.IsNullOrWhiteSpace(norm) &&
        AdvisoryMarkers.Any(m => norm.Contains(m, StringComparison.OrdinalIgnoreCase));

    private static bool DetectLongFeedbackOrNote(string norm)
    {
        if (string.IsNullOrWhiteSpace(norm)) return false;
        if (norm.Contains("bug", StringComparison.OrdinalIgnoreCase) ||
            norm.Contains("逻辑有问题", StringComparison.Ordinal) ||
            norm.Contains("好像默认", StringComparison.Ordinal) ||
            norm.Contains("但是不识别", StringComparison.Ordinal) ||
            norm.Contains("没有办法换队", StringComparison.Ordinal))
        {
            return true;
        }

        if (norm.Length >= 20 &&
            (norm.Contains("好像", StringComparison.Ordinal) ||
             norm.Contains("估计是", StringComparison.Ordinal) ||
             norm.Contains("明明", StringComparison.Ordinal) ||
             norm.Contains("觉得", StringComparison.Ordinal)) &&
            !Regex.IsMatch(norm, @"^(?:帮我|请)?(?:先)?(?:排队|插队|改刷|刷|采|打|挖|养|换号|切号|换队|全号)"))
        {
            return true;
        }
        return false;
    }

    private static bool DetectExplicitActionNegation(string norm)
    {
        if (string.IsNullOrWhiteSpace(norm)) return false;
        // 豁免合法精确停止/取消/显式改刷指令
        if (norm is "不刷了" or "取消" or "算了" or "不用了" or "不要了"
            or "关闭定时汇报" or "取消定时汇报" or "关闭自动汇报" or "别自动汇报" or "取消定时播报" or "关闭定时播报"
            or "取消关机" or "取消休眠" or "不要关机" or "不关机" or "不休眠" or "别关机" or "别休眠"
            or "取消定时" or "关闭定时" or "不要定时"
            or "取消巡航" or "停止巡航" or "中止巡航" or "取消多号巡航")
        {
            return false;
        }
        if (ExplicitReplaceNegationBypassRegex.IsMatch(norm)) return false;

        return NegationBeforeFarmMarkers.Any(m => norm.Contains(m, StringComparison.OrdinalIgnoreCase)) ||
               ExplicitNegationRegex.IsMatch(norm);
    }

    private static readonly (string[] Keywords, string SoloTaskName, string DisplayName)[] SoloTaskMappings =
    {
        (new[] { "自动秘境", "打秘境", "清体力", "刷秘境", "打副本", "清树脂", "刷圣遗物本", "打天赋本", "打武器本" }, "AutoDomain", "自动秘境"),
        (new[] { "自动讨伐", "打首领", "刷boss", "打boss", "刷首领", "讨伐首领" }, "AutoBoss", "自动讨伐首领"),
        (new[] { "自动伐木", "砍树", "刷木头", "采木头" }, "AutoWood", "自动伐木"),
        (new[] { "自动钓鱼", "去钓鱼" }, "AutoFishing", "自动钓鱼"),
        (new[] { "自动烹饪", "自动做饭", "做菜" }, "AutoCook", "自动烹饪"),
        (new[] { "自动七圣召唤", "打七圣召唤", "打牌" }, "AutoGeniusInvokation", "自动七圣召唤")
    };

    public static ExtractedSlots Extract(string rawInput, IReadOnlyList<string> knownAccountAliases, DateTime? nowOverride = null)
    {
        string cleaned = TextNormalizer.CleanRawInput(rawInput);
        string norm = TextNormalizer.NormalizeQuantifiersSafely(cleaned);

        var slots = new ExtractedSlots
        {
            RawInput = rawInput,
            NormalizedText = norm
        };
        if (string.IsNullOrEmpty(norm)) return slots;

        // 1. 概念问句、反馈吐槽长句（实机 Bug #7）、P0 授权门禁与委托边界约束、广义否定作用域守卫（A01）
        slots.IsConceptQuestion = ConceptQuestionMarkers.Any(m => norm.Contains(m, StringComparison.OrdinalIgnoreCase));
        slots.IsLongFeedbackOrNote = DetectLongFeedbackOrNote(norm);
        slots.RequiresUserApproval = DetectApprovalRequired(norm);
        slots.IsAdvisoryOrConsultation = DetectAdvisoryConsultation(norm);
        slots.ConstraintNoAccountSwitch = norm.Contains("别换号") || norm.Contains("不要换号") || norm.Contains("不换号") || norm.Contains("别切号") || norm.Contains("不要切号") || norm.Contains("不切号");
        slots.ConstraintDoNotInterruptCurrent = norm.Contains("别打断") || norm.Contains("不要打断") || norm.Contains("不打断") || norm.Contains("别停当前") || norm.Contains("让它跑完") || norm.Contains("别顶掉");
        slots.IsConditionalStockCheck = ConditionalStockRegex.IsMatch(norm);

        // P0 精准区分“含局部边界约束的咨询委托”与“整句纯粹否定禁止”：
        // 例如「我在给仆人准备材料，先看看，别换号，别打断现在这趟」-> 剥离局部约束后走 ConsultDelegationPlan，而非整句丢弃！
        // 而「不要全号清日常」「不要刷植绒草」「别换号」（无咨询/委托目标）-> 依然 100% 命中 HasNegationBeforeAction 零副作用拦截！
        if (slots.RequiresUserApproval || slots.IsAdvisoryOrConsultation)
        {
            string withoutLocalConstraints = LocalConstraintStripRegex.Replace(norm, " ");
            slots.HasNegationBeforeAction = DetectExplicitActionNegation(withoutLocalConstraints);
        }
        else
        {
            slots.HasNegationBeforeAction = DetectExplicitActionNegation(norm);
        }

        // P1 中途改单序号抽取（如“第二项只采2个，其他都按原来的”）
        var modM = ModifyStageRegex.Match(norm);
        if (modM.Success &&
            (norm.Contains("只采") || norm.Contains("只刷") || norm.Contains("只打") || norm.Contains("改成") || norm.Contains("改为") ||
             norm.Contains("换成") || norm.Contains("改到") || norm.Contains("调整") || norm.Contains("改一下") || norm.Contains("按原来")))
        {
            int idxVal = ParseSmallChineseOrArabicIndex(modM.Groups[1].Value);
            if (idxVal >= 1) slots.ModifyStageIndex = idxVal;
        }

        // 跨端 11 生产入口：后置受控原生配置组 / Pulonia / 一条龙接力提取
        var fuM = FollowUpNativeRegex.Match(cleaned);
        if (fuM.Success)
        {
            string rawTail = fuM.Groups[1].Value.Trim(' ', '，', ',', '。', '【', '】', '"', '「', '」');
            if (fuM.Value.Contains("Pulonia", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(rawTail))
            {
                slots.FollowUpIsPulonia = true;
                slots.FollowUpNativeGroup = rawTail;
            }
            else if (fuM.Value.Contains("一条龙", StringComparison.Ordinal))
            {
                slots.FollowUpIsPulonia = false;
                slots.FollowUpNativeGroup = string.IsNullOrWhiteSpace(rawTail) ? "默认配置" : rawTail;
            }
            else if (!string.IsNullOrWhiteSpace(rawTail))
            {
                slots.FollowUpIsPulonia = false;
                slots.FollowUpNativeGroup = rawTail;
            }
        }

        // 2. 换队优先识别（Bug-26 & Bug-27：使用未转钟点前的原始 cleaned 保留“一点红”等队名，并彻底清洗前导逗号/冒号/引号！）
        var directParty = DirectSwitchPartyRegex().Match(cleaned);
        if (directParty.Success)
        {
            slots.PartyName = SanitizePartyName(directParty.Groups[1].Value);
        }
        else
        {
            var embParty = EmbeddedSwitchPartyRegex().Match(cleaned);
            if (embParty.Success)
            {
                slots.PartyName = SanitizePartyName(embParty.Groups[1].Value);
            }
        }

        // 3. 备注设置
        var aliasPre = AliasPrefixRegex().Match(cleaned);
        if (aliasPre.Success)
        {
            slots.AliasSelector = aliasPre.Groups[1].Value.Trim();
            slots.AliasNewName = TrimPoliteTail(aliasPre.Groups[2].Value);
        }
        else
        {
            var aliasSub = AliasSubjectRegex().Match(cleaned);
            if (aliasSub.Success)
            {
                slots.AliasSelector = aliasSub.Groups[1].Value.Trim();
                slots.AliasNewName = TrimPoliteTail(aliasSub.Groups[2].Value);
            }
        }

        // 4. 删除排队序号
        var rmQ = RemoveQueueRegex().Match(norm);
        if (rmQ.Success)
        {
            string numStr = !string.IsNullOrEmpty(rmQ.Groups[1].Value) ? rmQ.Groups[1].Value : rmQ.Groups[2].Value;
            if (int.TryParse(numStr, out int qIdx) && qIdx >= 1)
            {
                slots.QueueRemoveIndex = qIdx - 1;
            }
        }

        // 5. 纯数字候选选择
        if (int.TryParse(norm, out int numSel) && numSel >= 1 && numSel <= 20)
        {
            slots.SelectedCandidateNumber = numSel;
        }

        // 6. 完后电源动作（含取消关机/休眠，可与其他意图组合！）
        if (norm.Contains("取消关机") || norm.Contains("取消休眠") || norm.Contains("不要关机") || norm.Contains("别关机") || norm.Contains("不关机") || norm.Contains("不要休眠") || norm.Contains("别休眠") || norm.Contains("不休眠"))
        {
            slots.PostPowerAction = PostCompletionPowerAction.None;
        }
        else
        {
            var pwrM = PostPowerRegex().Match(norm);
            if (pwrM.Success)
            {
                string kw = pwrM.Groups[1].Value;
                slots.PostPowerAction = kw.Contains("关") ? PostCompletionPowerAction.Shutdown : PostCompletionPowerAction.Hibernate;
            }
        }

        // 7. 定时暂停 / 闹钟停机（同时支持「15分钟后停」「定时暂停 15分钟」「取消定时」）
        if (norm.Contains("取消定时") || norm.Contains("关闭定时") || norm.Contains("不要定时"))
        {
            slots.TimerPauseMinutes = 0;
        }
        else
        {
            var clkM = InlineStopClockRegex().Match(norm);
            if (clkM.Success && int.TryParse(clkM.Groups[2].Value, out int ch))
            {
                string period = clkM.Groups[1].Value;
                string minRaw = clkM.Groups[3].Value;
                int cm = minRaw == "半" ? 30 : (int.TryParse(minRaw, out int mv) ? mv : 0);
                var (diff, targetTime) = TextNormalizer.ComputeClockDeadline(period, ch, cm, nowOverride);
                slots.TimerPauseMinutes = diff;
                slots.StopAtClockTime = targetTime;
            }
            else
            {
                var tpM = InlineTimerPauseRegex().Match(norm);
                if (tpM.Success && double.TryParse(tpM.Groups[1].Value, out double tv))
                {
                    string u = tpM.Groups[2].Value.ToLowerInvariant();
                    slots.TimerPauseMinutes = u.StartsWith("h") || u.Contains("小时") ? (int)Math.Round(tv * 60) : (int)Math.Round(tv);
                }
                else
                {
                    var preTpM = PrefixTimerPauseRegex().Match(norm);
                    if (preTpM.Success && double.TryParse(preTpM.Groups[1].Value, out double ptv) && ptv > 0)
                    {
                        string u = preTpM.Groups[2].Value.ToLowerInvariant();
                        slots.TimerPauseMinutes = u.StartsWith("h") || u.Contains("小时") || u.Contains("钟头") ? (int)Math.Round(ptv * 60) : (int)Math.Round(ptv);
                    }
                }
            }
        }

        // 8. 本单/全局定时汇报与完成后通知尾句抽取（证据 6 & 9：先剥离避免“每5分钟汇报”污染刷取时长或触发状态查词！）
        string withoutReport = norm;
        var scRepM = ScopedAutoReportRegex.Match(norm);
        if (scRepM.Success && int.TryParse(scRepM.Groups[1].Value, out int repMinVal))
        {
            slots.AutoReportIntervalMinutes = Math.Clamp(repMinVal, 0, 240);
            bool hasScopeHint = norm.Contains("单子跑着", StringComparison.Ordinal) ||
                                norm.Contains("这单", StringComparison.Ordinal) ||
                                norm.Contains("本单", StringComparison.Ordinal) ||
                                norm.Contains("这次", StringComparison.Ordinal) ||
                                norm.Contains("这个任务", StringComparison.Ordinal);
            withoutReport = ScopedAutoReportRegex.Replace(withoutReport, " ");
            bool hasOtherActionContent = Regex.IsMatch(withoutReport, @"(?:刷|采|打|挖|养|秘境|地脉|首领|一条龙|排队|插队)");
            slots.AutoReportScopeCurrentTaskOnly = hasScopeHint || hasOtherActionContent;
        }
        if (NotifyOnCompleteTailRegex.IsMatch(norm))
        {
            slots.NotifyOnCompleteRequested = true;
            withoutReport = NotifyOnCompleteTailRegex.Replace(withoutReport, " ");
        }

        // 8b. 刷取时长与件数（剥离定时停与定时汇报短语避免误抽）
        string withoutTimer = InlineStopClockRegex().Replace(withoutReport, " ");
        withoutTimer = InlineTimerPauseRegex().Replace(withoutTimer, " ");
        withoutTimer = PrefixTimerPauseRegex().Replace(withoutTimer, " ");
        var hrM = InlineHoursRegex().Match(withoutTimer);
        if (hrM.Success && double.TryParse(hrM.Groups[1].Value, out double hrs) && hrs > 0)
        {
            slots.DurationMinutes = (int)Math.Round(hrs * 60);
        }
        else
        {
            var minM = InlineMinutesRegex().Match(withoutTimer);
            if (minM.Success && int.TryParse(minM.Groups[1].Value, out int mins) && mins > 0)
            {
                slots.DurationMinutes = mins;
            }
        }

        var cntM = InlineCountRegex().Match(withoutTimer);
        if (cntM.Success && int.TryParse(cntM.Groups[1].Value, out int cnt) && cnt > 0)
        {
            slots.TargetCount = cnt;
            bool isStockGoal = slots.IsConditionalStockCheck ||
                               Regex.IsMatch(withoutTimer, @"(?:背包)?(?:凑到|凑够|攒到|攒够|补到|补够|刷到|采到|达到|有没有)\s*\d+\s*(?:个|件|朵|颗|块|只|株|份|把|根)");
            slots.GoalMode = isStockGoal
                ? Operations.OperationGoalMode.TargetStock
                : Operations.OperationGoalMode.DeltaCount;
        }

        // 9. 状态 + 截屏复合查询标志（覆盖「刷了多少」「现在到哪一步了」「现在电脑在做什么」等自然口语，但排除定时汇报设定词）
        slots.WantScreenshot = withoutReport.Contains("截屏") || withoutReport.Contains("截图") || withoutReport.Contains("看画面") || withoutReport.Contains("看看画面") || withoutReport.Contains("现在画面") || withoutReport.Contains("看下画面");
        slots.WantStatus = withoutReport.Contains("状态") || withoutReport.Contains("进度") || withoutReport.Contains("刷到哪") || withoutReport.Contains("挂机实况") || withoutReport.Contains("汇报") ||
                           withoutReport.Contains("收获") || withoutReport.Contains("战报") || withoutReport.Contains("成果") ||
                           withoutReport.Contains("到哪一步") || withoutReport.Contains("到哪了") || withoutReport.Contains("做到哪") || withoutReport.Contains("采到哪") ||
                           withoutReport.Contains("电脑在做什么") || withoutReport.Contains("电脑在干嘛") || withoutReport.Contains("电脑在干什么") ||
                           withoutReport.Contains("刷了多少") || withoutReport.Contains("刷去多少") || withoutReport.Contains("刷了啥") || withoutReport.Contains("刷了什么") ||
                           withoutReport.Contains("刷到啥") || withoutReport.Contains("刷到什么") || withoutReport.Contains("采了多少") || withoutReport.Contains("挖了多少") ||
                           withoutReport.Contains("打了多少") || withoutReport.Contains("捡了多少") || withoutReport.Contains("捡了啥") || withoutReport.Contains("捡了什么");

        // 10. 账号指向与防顶号守卫（彻底结构化修复 Bug-15 / Bug-25 / Bug-26！）
        ExtractAccountDirectives(norm, knownAccountAliases, slots);

        // 11. 独立任务、地脉国家与一条龙识别（若语句中已明确点名了具体秘境/首领/地脉名，绝不粗暴吞掉降级为无参 SoloTask！）
        foreach (var ctry in new[] { "蒙德", "璃月", "稻妻", "须弥", "枫丹", "纳塔" })
        {
            if (norm.Contains(ctry, StringComparison.Ordinal))
            {
                slots.LeyLineCountry = ctry;
                break;
            }
        }

        bool hasSpecificKnowledgeTarget =
            Companion.Core.Knowledge.GenshinKnowledgeGraph.ResolveDomain(norm).Entry != null ||
            Companion.Core.Knowledge.GenshinKnowledgeGraph.ResolveBoss(norm) != null ||
            Companion.Core.Knowledge.GenshinKnowledgeGraph.ResolveLeyLine(norm) != null;

        if (!hasSpecificKnowledgeTarget)
        {
            foreach (var (kws, soloName, disp) in SoloTaskMappings)
            {
                if (kws.Any(k => norm.Contains(k, StringComparison.OrdinalIgnoreCase)))
                {
                    slots.SoloTaskName = soloName;
                    slots.SoloDisplayName = disp;
                    break;
                }
            }
        }
        if (norm.Contains("一条龙") && !slots.IsConceptQuestion)
        {
            slots.OneDragonConfig = "默认配置";
        }

        return slots;
    }

    private static void ExtractAccountDirectives(string norm, IReadOnlyList<string> knownAliases, ExtractedSlots slots)
    {
        if (slots.IsConceptQuestion) return;

        // 是否包含“让电脑退号不登录/空号待命”的显式短语
        string[] explicitLogoutPhrases =
        {
            "空号待命", "空号不登录", "两个号都别登", "电脑先别登", "先关游戏", "退号待命",
            "我要上线", "我上线了", "退回大门", "让位待命"
        };
        if (explicitLogoutPhrases.Any(p => norm.Contains(p, StringComparison.OrdinalIgnoreCase)))
        {
            slots.UserWantsStandbyNoAccount = true;
        }

        // 是否包含“玩完了 / 换回我的号”恢复原号短语
        string[] resumePrimaryPhrases =
        {
            "我不玩了", "玩完了", "我玩够了", "你继续吧", "重新上号", "恢复上号", "换回我的号", "切回原号"
        };
        if (resumePrimaryPhrases.Any(p => norm.Contains(p, StringComparison.OrdinalIgnoreCase)))
        {
            slots.UserFinishedPlaying = true;
        }

        // 若句中明确约束“别换号/不换号”，直接禁止触发换号解析！
        if (slots.ConstraintNoAccountSwitch)
        {
            return;
        }

        // 用户自己要玩某个号（如“我要玩自己”“我现在要自己玩了”“我现在要玩游戏了”“我要上朋友号”）
        bool mentionsUserPlaying =
            norm.Contains("我要玩") || norm.Contains("要玩游戏") || norm.Contains("现在要玩") || norm.Contains("要自己玩") || norm.Contains("自己玩了") ||
            norm.Contains("我要自己玩") || norm.Contains("交回控制") || norm.Contains("我要上") || norm.Contains("手机玩") || norm.Contains("我玩自己") || norm.Contains("我上自己");
        slots.UserWantsToPlaySelf = mentionsUserPlaying;

        // 只有在出现明确指向“电脑切换目标”的动词/分段词时，才把其中出现的账号名当作电脑目标（杜绝「我要上朋友号」反手在电脑登录朋友号顶号！）
        // 严禁把「给我刷植绒草」「帮我刷xxx」里的「给我/帮我」误判为换号指令！
        bool startsWithPoliteForMe = norm.StartsWith("给我", StringComparison.Ordinal) &&
                                     !norm.StartsWith("给我的号", StringComparison.Ordinal) &&
                                     !norm.StartsWith("给我号", StringComparison.Ordinal);
        bool hasPcDirectSwitchClause =
            norm.Contains("你刷") || norm.Contains("你帮我切") || norm.Contains("帮我切") || norm.Contains("把电脑切") ||
            norm.Contains("电脑切") || norm.Contains("电脑刷") || norm.Contains("换另一个号") || norm.Contains("切另一个号") ||
            norm.StartsWith("换号") || norm.StartsWith("切号") || norm.StartsWith("切换账号") ||
            (!startsWithPoliteForMe && (norm.StartsWith("给") || norm.StartsWith("麻烦给") || norm.StartsWith("帮我给"))) ||
            (norm.StartsWith("上") && (norm.Contains("刷") || norm.Contains("采") || norm.Contains("打")) && (norm.Contains("号") || knownAliases.Any(a => !string.IsNullOrWhiteSpace(a) && norm.Contains(a, StringComparison.OrdinalIgnoreCase)))) ||
            norm.StartsWith("用我的号") || norm.StartsWith("用自己") || norm.StartsWith("切回自己");

        if (mentionsUserPlaying && !hasPcDirectSwitchClause)
        {
            // Bug-15 & Bug-25 铁律：只说了自己要玩/上某个号，没让电脑切另一个号 -> 一律安全走空号待命！
            slots.UserWantsStandbyNoAccount = true;
            return;
        }

        // 从电脑指向子句中提取账号目标（支持序号、别名、“我的号/自己号”、“另一个号”）
        string pcSegment = norm;
        foreach (var sep in new[] { "你帮我切", "你帮我", "你刷", "电脑切", "把电脑切", "帮我切" })
        {
            int idx = norm.IndexOf(sep, StringComparison.Ordinal);
            if (idx >= 0)
            {
                pcSegment = norm[idx..];
                break;
            }
        }

        // 1. 通用「换号 / 切号 / 切换账号 / 换另一个号 / 切另一个号」前缀（支持带空格或不带空格，如「换号 养阿罗夏」「换号养仆人专武」「切号 朋友 刷 虹灵的净土 4次」一步直达！）
        var genericSwitchM = Regex.Match(pcSegment, @"^(?:换另一个号|切另一个号|换号|切号|切换账号)[\s,，、。:：]*(.*)$");
        if (genericSwitchM.Success)
        {
            string tail = genericSwitchM.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(tail))
            {
                slots.PcTargetSwitchOther = true;
                return;
            }

            // 检查 tail 开头是否指定了具体账号（如「切号 朋友 养阿罗夏」「切号朋友刷植绒草」「换号 2 刷水晶块」）
            var firstTokM = Regex.Match(tail, @"^(\d{1,2}|[^\s，,。刷采打去跑养]+)\s*(.*)$");
            if (firstTokM.Success)
            {
                string tok = firstTokM.Groups[1].Value.Trim();
                string cleanTok = tok.Replace("的号", "").Replace("号", "").Trim();
                string restAfterAcc = firstTokM.Groups[2].Value.Trim(' ', '，', ',', '、', '。');
                if (TryMatchExplicitAccountToken(tok, cleanTok, knownAliases, out string? accQ))
                {
                    slots.PcTargetAccountQuery = accQ;
                    if (!string.IsNullOrWhiteSpace(restAfterAcc))
                        slots.SwitchAccountActionText = restAfterAcc;
                    return;
                }
            }

            // tail 不是账号名而是直接跟了业务动作（如「换号 养阿罗夏」「换号养仆人专武」「换号 刷 慕风蘑菇」）-> 切换另一个号并直接执行 tail！
            slots.PcTargetSwitchOther = true;
            slots.SwitchAccountActionText = tail;
            return;
        }

        if (pcSegment.Contains("另一个"))
        {
            slots.PcTargetSwitchOther = true;
            return;
        }

        // 2. “切到/换到/给/切XX号” 仅在目标匹配已知账号别名、含「号」字或为「自己/我的/朋友」时才算换号（Bug-26 修复：「切到植绒草」「给我刷植绒草」绝不算换号；「换回我的号」交由 UserFinishedPlaying 处理！）
        if (slots.UserFinishedPlaying) return;
        var switchToM = Regex.Match(pcSegment, @"(?:切号|换号|切到|换到|切回|切换到|登录|给|用|上|切(?!回)(?=[^\s，,。]{1,8}号)|换(?!回)(?=[^\s，,。]{1,8}号))\s*(\d{1,2}|[^\s，,。刷采打去跑养]+)");
        if (switchToM.Success && (hasPcDirectSwitchClause || pcSegment.Contains("号")))
        {
            string fullMatch = switchToM.Value;
            string cand = switchToM.Groups[1].Value.Trim();
            string cleanedCand = cand.Replace("的号", "").Replace("号", "").Trim();
            // 若是「给我刷xxx / 用我...」且不带「号」字，属于口语助词，严禁当成换号！
            if ((fullMatch.StartsWith("给", StringComparison.Ordinal) || fullMatch.StartsWith("用", StringComparison.Ordinal)) &&
                cleanedCand is "我" or "我的" && !cand.Contains("号"))
            {
                return;
            }
            if (TryMatchExplicitAccountToken(cand, cleanedCand, knownAliases, out string? matchedAcc))
            {
                slots.PcTargetAccountQuery = matchedAcc;
                string remainder = pcSegment[(switchToM.Index + switchToM.Length)..].Trim(' ', '，', ',', '、', '。');
                if (!string.IsNullOrWhiteSpace(remainder))
                    slots.SwitchAccountActionText = remainder;
            }
        }
    }

    private static bool TryMatchExplicitAccountToken(string rawCand, string cleanedCand, IReadOnlyList<string> knownAliases, out string? matchedAccount)
    {
        matchedAccount = null;
        if (string.IsNullOrWhiteSpace(cleanedCand)) return false;

        if (int.TryParse(cleanedCand, out int idxNum) && idxNum >= 1 && idxNum <= 10)
        {
            matchedAccount = cleanedCand;
            return true;
        }
        if (cleanedCand is "我" or "我的" or "自己")
        {
            matchedAccount = "自己";
            return true;
        }
        var matchedAlias = knownAliases.FirstOrDefault(a =>
            !string.IsNullOrWhiteSpace(a) &&
            (string.Equals(a, cleanedCand, StringComparison.OrdinalIgnoreCase) ||
             cleanedCand.Contains(a, StringComparison.OrdinalIgnoreCase)));
        if (matchedAlias != null)
        {
            matchedAccount = matchedAlias;
            return true;
        }
        if (rawCand.EndsWith("号") && cleanedCand.Length >= 1 && cleanedCand.Length <= 8 &&
            cleanedCand is not ("空" or "另一个" or "换" or "切"))
        {
            matchedAccount = cleanedCand;
            return true;
        }
        return false;
    }

    /// <summary>
    /// 统一净化队伍名：剥离首尾中英文逗号/冒号/引号/书名号/中括号与口语尾词，杜绝「换队，妮露绽放队」把逗号带进游戏 OCR 匹配导致换队失败！
    /// </summary>
    public static string SanitizePartyName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        char[] trimChars =
        {
            ' ', '\t', '\r', '\n', '\u3000',
            ',', '，', '、', '。', '.', ':', '：', ';', '；', '!', '！', '?', '？',
            '"', '\'', '“', '”', '‘', '’', '【', '】', '[', ']', '「', '」', '《', '》', '(', ')', '（', '）', '-', '—', '·'
        };
        string s = raw.Trim().Trim(trimChars);
        s = TrimPoliteTail(s).Trim(trimChars);
        return s;
    }

    private static string TrimPoliteTail(string s)
    {
        string res = (s ?? string.Empty).Trim().TrimEnd('!', '！', '。', '，', ',', '?', '？');
        foreach (var t in new[] { "吧", "呗", "呀", "啊", "哦", "呢" })
        {
            if (res.Length > t.Length + 1 && res.EndsWith(t, StringComparison.Ordinal))
            {
                res = res[..^t.Length].Trim();
                break;
            }
        }
        return res;
    }
}
