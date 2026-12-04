using System;
using System.Collections.Generic;
using System.Linq;

namespace Companion.Core.Knowledge;

/// <summary>
/// 离线高精度中文模糊匹配算法（零外部模型依赖、毫秒级计算）：
/// 结合常见语音同音归一 + Damerau-Levenshtein 编辑距离 + 字符 Bigram 重合度，
/// 高效纠正手机语音输入错别字、简称与口语变体（如「红林净土」->「虹灵的净土」、「木峰磨姑」->「慕风蘑菇」）。
/// </summary>
public static class ChineseFuzzyMatcher
{
    private static readonly Dictionary<char, char> PhoneticNormMap = new()
    {
        // 常见特产、秘境、圣遗物与角色语音误识同音归并
        ['沟'] = '钩', ['勾'] = '钩', ['织'] = '植', ['紫'] = '植', ['茸'] = '绒', ['荣'] = '绒',
        ['磨'] = '蘑', ['魔'] = '蘑', ['木'] = '慕', ['暮'] = '慕', ['墓'] = '慕', ['峰'] = '风', ['封'] = '风', ['姑'] = '菇',
        ['魄'] = '珀', ['秀'] = '绣', ['菲'] = '绯', ['赛'] = '塞', ['局'] = '菊',
        ['流'] = '琉', ['离'] = '璃', ['红'] = '虹', ['林'] = '灵', ['耀'] = '曜',
        ['跃'] = '曜', ['园'] = '缘', ['觉'] = '绝', ['决'] = '绝', ['花'] = '椛',
        ['化'] = '华', ['古'] = '孤', ['泥'] = '妮', ['路'] = '露',
        ['录'] = '露', ['罗'] = '洛', ['拉'] = '菈',
        ['那'] = '纳', ['西'] = '希', ['达'] = '妲', ['芙'] = '扶', ['宁'] = '妮',
        ['晶'] = '精', ['金'] = '精', ['水'] = '谁', ['石'] = '实', ['地'] = '帝',
        ['卖'] = '脉', ['麦'] = '脉', ['摩'] = '莫', ['书'] = '树',
        // 常见队伍名称同音/语音误识归并（实机 Bug #3b：永动队 -> 永冻队、挖旷队 -> 挖矿队等）
        ['动'] = '冻', ['栋'] = '冻', ['洞'] = '冻',
        ['瓦'] = '挖', ['旷'] = '矿', ['狂'] = '矿',
        ['顿'] = '盾', ['钝'] = '盾', ['兵'] = '冰', ['站'] = '战'
    };

    public static string NormalizePhonetic(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var chars = input.Trim().ToLowerInvariant().ToCharArray();
        var sb = new System.Text.StringBuilder(chars.Length);
        foreach (char c in chars)
        {
            // 忽略标点与秘境/BOSS名中口语常省略的连接虚词（如「虹灵的净土」vs「红林净土」）
            if (char.IsWhiteSpace(c) || c is '·' or '-' or '_' or '—' or '：' or ':' or '（' or '）' or '(' or ')' or '的' or '之')
                continue;
            sb.Append(PhoneticNormMap.TryGetValue(c, out char mapped) ? mapped : c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// 计算两个中文词条的综合相似度（0.0 ~ 1.0）
    /// </summary>
    public static double ComputeSimilarity(string? query, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(candidate)) return 0.0;
        string qRaw = query.Trim();
        string cRaw = candidate.Trim();

        if (string.Equals(qRaw, cRaw, StringComparison.OrdinalIgnoreCase)) return 1.0;

        string q = NormalizePhonetic(qRaw);
        string c = NormalizePhonetic(cRaw);
        if (string.IsNullOrEmpty(q) || string.IsNullOrEmpty(c)) return 0.0;
        if (q == c) return 0.98;

        // 明确包含关系给予高基础分
        if (c.Contains(q, StringComparison.Ordinal))
        {
            double ratio = (double)q.Length / c.Length;
            return Math.Min(0.95, 0.78 + ratio * 0.17);
        }
        if (q.Contains(c, StringComparison.Ordinal) && c.Length >= 2)
        {
            double ratio = (double)c.Length / q.Length;
            return Math.Min(0.92, 0.72 + ratio * 0.18);
        }

        // Damerau-Levenshtein 归一编辑相似度
        int dist = DamerauLevenshteinDistance(q, c);
        int maxLen = Math.Max(q.Length, c.Length);
        double editSim = maxLen > 0 ? Math.Max(0.0, 1.0 - (double)dist / maxLen) : 0.0;

        // 单字 + Bigram 重合度
        double charOverlap = ComputeCharOverlap(q, c);
        double bigramSim = ComputeBigramJaccard(q, c);

        return Math.Round(editSim * 0.55 + charOverlap * 0.25 + bigramSim * 0.20, 4);
    }

    public static int DamerauLevenshteinDistance(string a, string b)
    {
        int n = a.Length, m = b.Length;
        if (n == 0) return m;
        if (m == 0) return n;

        var d = new int[n + 1, m + 1];
        for (int i = 0; i <= n; i++) d[i, 0] = i;
        for (int j = 0; j <= m; j++) d[0, j] = j;

        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(
                    Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                    d[i - 1, j - 1] + cost);

                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
                }
            }
        }
        return d[n, m];
    }

    private static double ComputeCharOverlap(string a, string b)
    {
        var setA = new HashSet<char>(a);
        var setB = new HashSet<char>(b);
        int inter = setA.Count(ch => setB.Contains(ch));
        int denom = Math.Max(setA.Count, setB.Count);
        return denom == 0 ? 0.0 : (double)inter / denom;
    }

    private static double ComputeBigramJaccard(string a, string b)
    {
        if (a.Length < 2 || b.Length < 2) return ComputeCharOverlap(a, b);
        var bgA = new HashSet<string>();
        var bgB = new HashSet<string>();
        for (int i = 0; i < a.Length - 1; i++) bgA.Add(a.Substring(i, 2));
        for (int i = 0; i < b.Length - 1; i++) bgB.Add(b.Substring(i, 2));
        int inter = bgA.Count(x => bgB.Contains(x));
        int union = bgA.Count + bgB.Count - inter;
        return union == 0 ? 0.0 : (double)inter / union;
    }
}
