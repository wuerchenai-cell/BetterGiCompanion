using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Companion.Core.Nlu;

/// <summary>
/// NLU 阶段 1：安全文本清洗与中文量词/钟点规范化（完整内置 Bug-12/27 修复）
/// </summary>
public static partial class TextNormalizer
{
    [GeneratedRegex(@"<@!?[^>]+>", RegexOptions.Compiled)]
    private static partial Regex MentionRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"(?<![\d一二两三四五六七八九十半])个小时", RegexOptions.Compiled)]
    private static partial Regex BareHourRegex();

    [GeneratedRegex(@"(?<=[\d一二两三四五六七八九十半])个小时", RegexOptions.Compiled)]
    private static partial Regex QuantifiedHourRegex();

    [GeneratedRegex(@"([一二两三四五六七八九十半]+)\s*(小时|分钟|分|个|件|朵|颗|块|只|株|份)", RegexOptions.Compiled)]
    private static partial Regex ChineseUnitNumberRegex();

    [GeneratedRegex(@"(今早|明早|明天|今晚|晚上|夜里|下午|上午|凌晨)\s*([一二两三四五六七八九十]{1,3})\s*点(?=\s*(?:半|\d|分|左右|停|暂停|停止|下线|关机|休眠|$))", RegexOptions.Compiled)]
    private static partial Regex ClockWordChineseHourRegex();

    [GeneratedRegex(@"(?:^|[，,。\s])([一二两三四五六七八九十]{1,3})\s*点(?=\s*(?:半|\d{1,2}\s*分?)?\s*(?:左右)?(?:帮我)?(?:停|暂停|停止|下线|关机|休眠))", RegexOptions.Compiled)]
    private static partial Regex BareStopClockChineseHourRegex();

    public static string CleanRawInput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = MentionRegex().Replace(raw, " ").Trim();
        if (s.StartsWith('/')) s = s[1..].Trim();
        s = s.Replace('\u3000', ' ');
        s = MultiSpaceRegex().Replace(s, " ").Trim();
        return s;
    }

    /// <summary>
    /// 仅针对明确的时间量词与闹钟语境转数字，绝不误伤「刷一点植绒草」「换队 一点红」等非钟点短语！
    /// </summary>
    public static string NormalizeQuantifiersSafely(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string s = text.Trim();

        // 1. 先把独立“个小时”转为“1小时”（如“刷个小时植绒草”->“刷1小时植绒草”），再去掉已有数字后的“个”
        s = BareHourRegex().Replace(s, "1小时");
        s = QuantifiedHourRegex().Replace(s, "小时");
        s = s.Replace("半小时", "30分钟", StringComparison.Ordinal)
             .Replace("半个小时", "30分钟", StringComparison.Ordinal)
             .Replace("一刻钟", "15分钟", StringComparison.Ordinal);

        // 2. 带单位的中文数字（如“两小时”“三十个”“十分钟”）
        s = ChineseUnitNumberRegex().Replace(s, m =>
        {
            string cn = m.Groups[1].Value;
            string unit = m.Groups[2].Value;
            if (cn == "半" && unit == "小时") return "30分钟";
            double val = ParseSimpleChineseNumber(cn);
            return val > 0 ? $"{(val % 1 == 0 ? ((int)val).ToString() : val.ToString("0.#"))}{unit}" : m.Value;
        });

        // 3. 仅在明确带时段词或停机动作词的钟点语境下，才把“十一点”转为“11点”
        s = ClockWordChineseHourRegex().Replace(s, m =>
        {
            double val = ParseSimpleChineseNumber(m.Groups[2].Value);
            return val >= 1 && val <= 24 ? $"{m.Groups[1].Value}{(int)val}点" : m.Value;
        });
        s = BareStopClockChineseHourRegex().Replace(s, m =>
        {
            double val = ParseSimpleChineseNumber(m.Groups[1].Value);
            if (val < 1 || val > 24) return m.Value;
            string prefix = m.Value[0] is '，' or ',' or '。' or ' ' ? m.Value[..1] : string.Empty;
            return $"{prefix}{(int)val}点";
        });

        return s;
    }

    public static double ParseSimpleChineseNumber(string cn)
    {
        if (string.IsNullOrWhiteSpace(cn)) return 0;
        if (cn == "半") return 0.5;
        if (cn == "两" || cn == "二") return 2;

        var map = new Dictionary<char, int>
        {
            ['零'] = 0, ['一'] = 1, ['二'] = 2, ['两'] = 2, ['三'] = 3,
            ['四'] = 4, ['五'] = 5, ['六'] = 6, ['七'] = 7, ['八'] = 8, ['九'] = 9
        };

        if (cn.Length == 1 && map.TryGetValue(cn[0], out int single)) return single;

        int tenIdx = cn.IndexOf('十');
        if (tenIdx >= 0)
        {
            int tens = tenIdx == 0 ? 1 : (map.TryGetValue(cn[0], out int t) ? t : 0);
            int ones = tenIdx + 1 < cn.Length && map.TryGetValue(cn[tenIdx + 1], out int o) ? o : 0;
            return tens * 10 + ones;
        }
        return 0;
    }

    /// <summary>
    /// 统一钟点闹钟计算器（Bug-12/27 修复：明确带「明天/明早」必落到次日，绝不误判为今天！）
    /// </summary>
    public static (int DiffMinutes, DateTime TargetTime) ComputeClockDeadline(string periodWord, int hour, int minute, DateTime? nowOverride = null)
    {
        DateTime now = nowOverride ?? DateTime.Now;
        int h = Math.Clamp(hour, 0, 23);
        int m = Math.Clamp(minute, 0, 59);
        string p = (periodWord ?? string.Empty).Trim();

        if ((p is "晚上" or "今晚" or "夜里" or "下午") && h >= 1 && h <= 11)
        {
            h += 12;
        }
        else if (p == "凌晨" && h == 12)
        {
            h = 0;
        }

        DateTime target = now.Date.AddHours(h).AddMinutes(m);
        if (p is "明天" or "明早")
        {
            target = now.Date.AddDays(1).AddHours(h).AddMinutes(m);
        }
        else if (target <= now.AddMinutes(1))
        {
            target = target.AddDays(1);
        }

        int diff = Math.Max(1, (int)Math.Ceiling((target - now).TotalMinutes));
        return (diff, target);
    }
}
