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
    [GeneratedRegex(@"^(?:先?插个?队|先刷|优先刷)\s*(?:刷|采|打|挖)?\s*(.+)$", RegexOptions.Compiled)]
    private static partial Regex InterruptPrefixRegex();

    [GeneratedRegex(@"^(?:排队|接着刷|稍后刷|后面刷)\s*(?:刷|采|打|挖)?\s*(.+)$", RegexOptions.Compiled)]
    private static partial Regex EnqueuePrefixRegex();

    [GeneratedRegex(@"(?:去刷|去采|去打|开始刷|帮我刷|给我刷|刷一下|采一下|打一下|刷(?!完)|采(?!完)|打(?!完)|挖(?!完))\s*([^，,。；;！!]+)", RegexOptions.Compiled)]
    private static partial Regex FarmActionRegex();

    [GeneratedRegex(@"(?:查背包|背包|查一下背包|查库存|看看有几个)\s*(.*)$", RegexOptions.Compiled)]
    private static partial Regex InventoryRegex();

    [GeneratedRegex(@"(?:谁用|谁需要|哪些角色用|什么角色用)\s*(.+)$", RegexOptions.Compiled)]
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

        // 守卫 1：概念问句（如「空号是什么意思」）直接拒绝误触发控制操作
        if (slots.IsConceptQuestion)
        {
            intents.Add(new ParsedIntent(IntentKind.Unknown, 0.0, "ConceptQuestionGuard", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 2：纯菜单/帮助
        if (text is "菜单" or "帮助" or "指令" or "功能" or "help" or "menu")
        {
            intents.Add(new ParsedIntent(IntentKind.Menu, 1.0, "ExactMenu", slots));
            return BuildReport(rawInput, text, slots, intents);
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

        // 守卫 4：有未过期上下文时的肯定确认/取消/序号选择（Bug-12）
        string compact = text.Replace("，", "").Replace(",", "").Replace("！", "").Replace("!", "").Replace("。", "");
        if (hasFreshPendingContext)
        {
            if (slots.SelectedCandidateNumber.HasValue)
            {
                intents.Add(new ParsedIntent(IntentKind.SelectCandidateNumber, 1.0, "PendingCandidateNum", slots));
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

        // 守卫 8：角色培养查询 & 谁用材料查询（受 Bug-16 严格外号守卫保护）
        var whoUsesM = WhoUsesRegex().Match(text);
        if (whoUsesM.Success)
        {
            slots.FarmTargetQuery = whoUsesM.Groups[1].Value.Trim();
            intents.Add(new ParsedIntent(IntentKind.QueryWhoUsesMaterial, 0.95, "WhoUsesMaterial", slots));
            return BuildReport(rawInput, text, slots, intents);
        }
        if (text.Contains("突破") || text.Contains("培养") || text.Contains("要啥材料") || text.Contains("用啥材料") || text.StartsWith("养"))
        {
            var ch = CharacterMaterialCatalog.TryMatchCharacter(text, allowLooseAlias: false);
            if (ch != null)
            {
                slots.FarmTargetQuery = ch.Name;
                intents.Add(new ParsedIntent(IntentKind.QueryCharacterBuild, 0.95, "CharacterBuild", slots));
                return BuildReport(rawInput, text, slots, intents);
            }
            // 即使未来遇到尚未录入的新角色，发送「养 xxx / xxx 突破」也不再装糊涂回「没听懂」，而是明确交由角色培养处理器给出友好提示！
            string fallbackChar = text
                .Replace("培养", "").Replace("突破材料", "").Replace("突破", "")
                .Replace("要啥材料", "").Replace("用啥材料", "").Replace("材料", "");
            if (fallbackChar.StartsWith("我要养", StringComparison.Ordinal)) fallbackChar = fallbackChar[3..];
            else if (fallbackChar.StartsWith("想养", StringComparison.Ordinal) || fallbackChar.StartsWith("帮我养", StringComparison.Ordinal))
                fallbackChar = fallbackChar.StartsWith("帮我养") ? fallbackChar[3..] : fallbackChar[2..];
            else if (fallbackChar.StartsWith("养", StringComparison.Ordinal)) fallbackChar = fallbackChar[1..];
            fallbackChar = fallbackChar.Trim();
            if (fallbackChar.Length >= 2 && fallbackChar.Length <= 8)
            {
                slots.FarmTargetQuery = fallbackChar;
                intents.Add(new ParsedIntent(IntentKind.QueryCharacterBuild, 0.85, "CharacterBuildUnlisted", slots));
                return BuildReport(rawInput, text, slots, intents);
            }
        }

        // 守卫 9：背包查数
        var invM = InventoryRegex().Match(text);
        if (invM.Success)
        {
            slots.FarmTargetQuery = invM.Groups[1].Value.Trim();
            intents.Add(new ParsedIntent(IntentKind.CheckInventory, 0.92, "CheckInventory", slots));
            return BuildReport(rawInput, text, slots, intents);
        }

        // 守卫 10：复合动作组合（支持「换号+刷+完后关机」「看进度+顺便截图」「刷xxx+晚上11点停」一次办完！）
        if (slots.WantStatus) intents.Add(new ParsedIntent(IntentKind.Status, 0.95, "StatusQuery", slots));
        if (slots.WantScreenshot) intents.Add(new ParsedIntent(IntentKind.Screenshot, 0.95, "ScreenshotQuery", slots));

        // 提取刷取目标（严格受否定句守卫约束：Bug-24 「不要刷植绒草」绝不开刷！）
        bool hasFarmAction = false;
        IntentKind farmKind = IntentKind.FarmStart;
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
                    intents.Add(new ParsedIntent(IntentKind.FarmStart, 0.95, "SoloTaskStart", slots));
                }
                hasFarmAction = true;
            }
            else
            {
                var intM = InterruptPrefixRegex().Match(text);
                var enqM = EnqueuePrefixRegex().Match(text);
                string? rawFarmTarget = null;
                if (intM.Success)
                {
                    farmKind = IntentKind.FarmInterrupt;
                    rawFarmTarget = intM.Groups[1].Value;
                }
                else if (enqM.Success)
                {
                    farmKind = IntentKind.FarmEnqueue;
                    rawFarmTarget = enqM.Groups[1].Value;
                }
                else
                {
                    var fm = FarmActionRegex().Match(text);
                    if (fm.Success)
                    {
                        rawFarmTarget = fm.Groups[1].Value;
                    }
                }

                if (!string.IsNullOrWhiteSpace(rawFarmTarget))
                {
                    slots.FarmTargetQuery = CleanFarmTargetPhrase(rawFarmTarget);
                    if (!string.IsNullOrWhiteSpace(slots.FarmTargetQuery))
                    {
                        if (slots.PcTargetSwitchOther || !string.IsNullOrWhiteSpace(slots.PcTargetAccountQuery))
                        {
                            intents.Add(new ParsedIntent(IntentKind.SwitchAccount, 0.97, "SwitchAccountWithFarm", slots));
                        }
                        else
                        {
                            intents.Add(new ParsedIntent(farmKind, 0.92, "FarmTarget", slots));
                        }
                        hasFarmAction = true;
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

    private static string CleanFarmTargetPhrase(string phrase)
    {
        string s = (phrase ?? string.Empty).Trim();
        // 剥离时长、件数、电源尾句与口语助词
        s = Regex.Replace(s, @"\d+(?:\.\d+)?\s*(?:小时|钟头|分钟|分|h|hr|hrs|min|mins|m)(?![a-zA-Z])", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\d+\s*(?:个|件|朵|颗|块|只|株|份)", " ");
        s = Regex.Replace(s, @"(?:刷完|跑完|打完|采完|完后).*$", " ");
        s = Regex.Replace(s, @"(?:今早|明早|明天|今晚|晚上|夜里|下午|上午|凌晨)?\s*\d{1,2}\s*(?:点|:|：).*$", " ");
        foreach (var noise in new[] { "一点", "一些", "点儿", "一下", "吧", "呗", "呀", "啊", "哦", "这个", "那个" })
        {
            s = s.Replace(noise, " ", StringComparison.Ordinal);
        }
        // 剥离“去蒙德/去至冬”地区介词前缀
        s = Regex.Replace(s, @"^(?:去|到)?(?:蒙德|璃月|稻妻|须弥|枫丹|纳塔|挪德卡莱|至冬)(?:采集|采|刷|打|挖)?", "");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    private static NluResolutionReport BuildReport(string raw, string norm, ExtractedSlots slots, List<ParsedIntent> intents)
    {
        string desc = string.Join(" + ", intents.Select(i => $"{i.Kind}({i.RuleMatched})"));
        return new NluResolutionReport(raw, norm, slots, intents, desc);
    }
}
