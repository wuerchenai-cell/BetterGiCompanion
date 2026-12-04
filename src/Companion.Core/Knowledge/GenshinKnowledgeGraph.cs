using System;
using System.Collections.Generic;
using System.Linq;

namespace Companion.Core.Knowledge;

public sealed record DomainCatalogEntry(
    string DomainName,
    string Kind, // "圣遗物" | "天赋" | "武器"
    string Region,
    string[] Aliases,
    DayOfWeek[]? OpenDays = null, // null = 每日开放；非空 = 特定星期开放（含周日）
    string SundayNote = "");

public sealed record BossCatalogEntry(
    string BossName,
    string Region,
    string[] Aliases);

public sealed record LeyLineSpec(
    string LeyLineType,   // "藏金之花" | "启示之花"
    string DisplayName,   // "地脉·摩拉(藏金之花)" | "地脉·经验书(启示之花)"
    string Country);

/// <summary>
/// 离线原神全领域知识图谱（秘境副本 + 圣遗物俗称 + 星期轮换日历 + 40体力首领BOSS + 地脉花）：
/// 让用户无论说正式秘境名、圣遗物套装俗称、角色圣遗物本还是语音错别字，都能 20ms 内精准解析！
/// </summary>
public static class GenshinKnowledgeGraph
{
    private static readonly DayOfWeek[] MonThuSun = { DayOfWeek.Monday, DayOfWeek.Thursday, DayOfWeek.Sunday };
    private static readonly DayOfWeek[] TueFriSun = { DayOfWeek.Tuesday, DayOfWeek.Friday, DayOfWeek.Sunday };
    private static readonly DayOfWeek[] WedSatSun = { DayOfWeek.Wednesday, DayOfWeek.Saturday, DayOfWeek.Sunday };

    public static IReadOnlyList<DomainCatalogEntry> Domains { get; } = new List<DomainCatalogEntry>
    {
        // ==================== 主流圣遗物秘境（每日开放） ====================
        new("虹灵的净土", "圣遗物", "纳塔", new[] { "黑曜", "黑曜本", "绘卷", "绘卷本", "勇者套", "黑曜秘典", "烬城勇者绘卷", "纳塔圣遗物", "火神圣遗物", "玛薇卡圣遗物" }),
        new("荒废砌造坞", "圣遗物", "纳塔", new[] { "深廊", "深廊本", "长夜", "长夜本", "丝柯克圣遗物", "瓦雷莎圣遗物", "长夜之誓", "深廊终曲" }),
        new("罪祸的终末", "圣遗物", "枫丹", new[] { "猎人本", "剧团本", "逐影猎人", "黄金剧团", "猎人套", "剧团套", "枫丹圣遗物", "龙王圣遗物", "那维莱特圣遗物", "芙宁娜圣遗物" }),
        new("褪色的剧场", "圣遗物", "枫丹", new[] { "谐律", "谐律本", "谐律异想断章", "未竟的遐思", "仆人圣遗物", "阿蕾奇诺圣遗物", "克洛琳德圣遗物", "燃烧套" }),
        new("临瀑之城", "圣遗物", "枫丹", new[] { "回声", "回声本", "昔时之歌", "娜维娅圣遗物", "岩套新本" }),
        new("缘觉塔", "圣遗物", "须弥", new[] { "草套", "草本", "饰金", "饰金本", "深林的记忆", "饰金之梦", "草神圣遗物", "纳西妲圣遗物", "须弥圣遗物" }),
        new("赤金的城墟", "圣遗物", "须弥", new[] { "沙上", "楼阁", "乐园", "散兵圣遗物", "流浪者圣遗物", "妮露圣遗物" }),
        new("熔铁的孤堡", "圣遗物", "须弥", new[] { "水仙", "花海", "水仙之梦", "花海甘露之光" }),
        new("椛染之庭", "圣遗物", "稻妻", new[] { "绝缘", "绝缘本", "追忆", "追忆本", "绝缘之旗印", "追忆之注连", "雷神圣遗物", "稻妻圣遗物" }),
        new("沉眠之庭", "圣遗物", "稻妻", new[] { "海染", "华馆", "海染本", "华馆本", "一斗圣遗物", "心海圣遗物" }),
        new("无妄引咎密宫", "圣遗物", "璃月", new[] { "魔女", "火本", "魔女本", "渡火", "炽烈的炎之魔女", "胡桃圣遗物" }),
        new("铭记之谷", "圣遗物", "蒙德", new[] { "风本", "风套", "翠绿", "少女套", "万叶圣遗物" }),
        new("芬德尼尔之顶", "圣遗物", "蒙德", new[] { "冰本", "水本", "冰套", "沉沦", "冰风迷途的勇士", "绫华圣遗物" }),
        new("华池岩岫", "圣遗物", "璃月", new[] { "宗室", "宗室本", "染血", "昔日宗室之仪" }),
        new("山脊守望", "圣遗物", "璃月", new[] { "千岩", "苍白", "千岩本", "苍白本", "钟离圣遗物", "优菈圣遗物" }),
        new("岩中幽谷", "圣遗物", "璃月", new[] { "辰砂", "余响", "魈圣遗物", "绫人圣遗物" }),
        new("仲夏庭园", "圣遗物", "蒙德", new[] { "如雷", "雷本", "如雷的盛怒" }),
        new("孤云凌霄之处", "圣遗物", "璃月", new[] { "磐岩", "逆飞", "老岩本" }),

        // ==================== 天赋培养秘境（含周日提示，涵盖蒙德至至冬） ====================
        new("荒坠的圣迹", "天赋", "至冬", new[] { "至冬天赋", "慈爱", "坚忍", "荣光", "至冬天赋本" }),
        new("无光的深都", "天赋", "挪德卡莱", new[] { "挪德卡莱天赋", "月光", "乐园", "浪迹", "挪德卡莱天赋本" }),
        new("蕴火的幽墟", "天赋", "纳塔", new[] { "纳塔天赋", "角逐", "焚燔", "焚曜", "纷争", "火神天赋", "纳塔天赋本" }),
        new("苍白的遗荣", "天赋", "枫丹", new[] { "枫丹天赋", "公平", "正义", "秩序", "枫丹天赋本", "水神天赋", "龙王天赋" }),
        new("昏识塔", "天赋", "须弥", new[] { "须弥天赋", "诤言", "巧思", "笃行", "须弥天赋本", "草神天赋" }),
        new("菫色之庭", "天赋", "稻妻", new[] { "堇色之庭", "稻妻天赋", "浮世", "风雅", "天光", "稻妻天赋本" }),
        new("太山府", "天赋", "璃月", new[] { "璃月天赋", "繁荣", "勤劳", "黄金", "璃月天赋本" }),
        new("忘却之峡", "天赋", "蒙德", new[] { "蒙德天赋", "自由", "抗争", "诗文", "蒙德天赋本" }),

        // ==================== 武器突破秘境（涵盖蒙德至至冬） ====================
        new("妄念的创痕", "武器", "至冬", new[] { "至冬武器", "至冬武器本", "苍星军势", "藏窖灵浆", "凛雪帝皇" }),
        new("失落的月庭", "武器", "挪德卡莱", new[] { "挪德卡莱武器", "挪德卡莱武器本", "奇巧秘器", "长夜燧火", "终北遗嗣" }),
        new("深古瞭望所", "武器", "纳塔", new[] { "纳塔武器", "纳塔武器本", "贡祭炽心", "谵妄圣主", "神合秘烟" }),
        new("深潮的余响", "武器", "枫丹", new[] { "枫丹武器", "枫丹武器本", "悠古弦音", "纯圣露滴", "无垢之海" }),
        new("有顶塔", "武器", "须弥", new[] { "须弥武器", "须弥武器本", "谧林涓露", "绿洲花园", "烈日威权" }),
        new("砂流之庭", "武器", "稻妻", new[] { "稻妻武器", "稻妻武器本", "远海夷地", "鸣神御灵", "今昔剧画" }),
        new("震雷连山密宫", "武器", "璃月", new[] { "璃月武器", "璃月武器本", "孤云寒林", "雾海云间", "漆黑陨铁" }),
        new("塞西莉亚苗圃", "武器", "蒙德", new[] { "蒙德武器", "蒙德武器本", "高塔孤王", "凛风奔狼", "狮牙斗士" })
    };

    /// <summary>
    /// 细粒度天赋书名到开放星期与秘境名的映射（蒙德→至冬全覆盖，修正「焚燔」「菫色之庭」字形）
    /// </summary>
    public static IReadOnlyList<(string MaterialBook, string DomainName, DayOfWeek[] OpenDays, int SundayIndex)> BookSchedules { get; } = new[]
    {
        ("自由", "忘却之峡", MonThuSun, 1), ("抗争", "忘却之峡", TueFriSun, 2), ("诗文", "忘却之峡", WedSatSun, 3),
        ("繁荣", "太山府", MonThuSun, 1), ("勤劳", "太山府", TueFriSun, 2), ("黄金", "太山府", WedSatSun, 3),
        ("浮世", "菫色之庭", MonThuSun, 1), ("风雅", "菫色之庭", TueFriSun, 2), ("天光", "菫色之庭", WedSatSun, 3),
        ("诤言", "昏识塔", MonThuSun, 1), ("巧思", "昏识塔", TueFriSun, 2), ("笃行", "昏识塔", WedSatSun, 3),
        ("公平", "苍白的遗荣", MonThuSun, 1), ("正义", "苍白的遗荣", TueFriSun, 2), ("秩序", "苍白的遗荣", WedSatSun, 3),
        ("角逐", "蕴火的幽墟", MonThuSun, 1), ("焚燔", "蕴火的幽墟", TueFriSun, 2), ("纷争", "蕴火的幽墟", WedSatSun, 3),
        ("月光", "无光的深都", MonThuSun, 1), ("乐园", "无光的深都", TueFriSun, 2), ("浪迹", "无光的深都", WedSatSun, 3),
        ("慈爱", "荒坠的圣迹", MonThuSun, 1), ("坚忍", "荒坠的圣迹", TueFriSun, 2), ("荣光", "荒坠的圣迹", WedSatSun, 3)
    };

    /// <summary>
    /// 细粒度 24 种武器突破秘境材料的开放星期与秘境名映射（蒙德→至冬全覆盖，含周日自选序号！）
    /// </summary>
    public static IReadOnlyList<(string MaterialBook, string DomainName, DayOfWeek[] OpenDays, int SundayIndex)> WeaponBookSchedules { get; } = new[]
    {
        ("高塔孤王", "塞西莉亚苗圃", MonThuSun, 1), ("凛风奔狼", "塞西莉亚苗圃", TueFriSun, 2), ("狮牙斗士", "塞西莉亚苗圃", WedSatSun, 3),
        ("孤云寒林", "震雷连山密宫", MonThuSun, 1), ("雾海云间", "震雷连山密宫", TueFriSun, 2), ("漆黑陨铁", "震雷连山密宫", WedSatSun, 3),
        ("远海夷地", "砂流之庭", MonThuSun, 1), ("鸣神御灵", "砂流之庭", TueFriSun, 2), ("今昔剧画", "砂流之庭", WedSatSun, 3),
        ("谧林涓露", "有顶塔", MonThuSun, 1), ("绿洲花园", "有顶塔", TueFriSun, 2), ("烈日威权", "有顶塔", WedSatSun, 3),
        ("悠古弦音", "深潮的余响", MonThuSun, 1), ("纯圣露滴", "深潮的余响", TueFriSun, 2), ("无垢之海", "深潮的余响", WedSatSun, 3),
        ("贡祭炽心", "深古瞭望所", MonThuSun, 1), ("谵妄圣主", "深古瞭望所", TueFriSun, 2), ("神合秘烟", "深古瞭望所", WedSatSun, 3),
        ("奇巧秘器", "失落的月庭", MonThuSun, 1), ("长夜燧火", "失落的月庭", TueFriSun, 2), ("终北遗嗣", "失落的月庭", WedSatSun, 3),
        ("苍星军势", "妄念的创痕", MonThuSun, 1), ("藏窖灵浆", "妄念的创痕", TueFriSun, 2), ("凛雪帝皇", "妄念的创痕", WedSatSun, 3)
    };

    public static IReadOnlyList<BossCatalogEntry> Bosses { get; } = new List<BossCatalogEntry>
    {
        new("秘源机兵·构型械", "纳塔", new[] { "秘源机兵", "构型械", "火神boss" }),
        new("深邃摹结株", "纳塔", new[] { "摹结株", "花boss" }),
        new("灵觉隐修的迷者", "纳塔", new[] { "迷者", "奶奶boss", "茜特菈莉boss" }),
        new("贪食匿叶龙山王", "纳塔", new[] { "匿叶龙山王", "山王", "基尼奇boss" }),
        new("金焰绒翼龙暴君", "纳塔", new[] { "绒翼龙暴君", "火龙boss" }),
        new("水形幻人", "枫丹", new[] { "水人", "芙宁娜boss" }),
        new("白石与黄铜的造像", "枫丹", new[] { "魔像督军", "仆人boss", "阿蕾奇诺boss" }),
        new("实验性场力发生装置", "枫丹", new[] { "重力boss", "场力发生装置", "莱欧斯利boss" }),
        new("千年珍珠骏麟", "枫丹", new[] { "海马", "骏麟", "龙王boss", "那维莱特boss" }),
        new("冰风组曲", "枫丹", new[] { "歌裴莉娅", "科培琉司", "舞者boss" }),
        new("铁甲熔火帝皇", "枫丹", new[] { "火螃蟹", "熔火帝皇" }),
        new("隐山猊兽", "璃月", new[] { "猊兽", "闲云boss" }),
        new("深罪浸礼者", "须弥", new[] { "浸礼者" }),
        new("风蚀沙虫", "须弥", new[] { "沙虫" }),
        new("兆载永劫龙兽", "须弥", new[] { "龙兽", "飞天龙兽" }),
        new("半永恒统辖矩阵", "须弥", new[] { "矩阵", "三角boss" }),
        new("掣电树", "须弥", new[] { "雷树" }),
        new("翠翎恐蕈", "须弥", new[] { "草鸡", "蘑菇鸡" }),
        new("无相之草", "须弥", new[] { "草无相", "草神boss" }),
        new("恒常机关阵列", "稻妻", new[] { "恒常", "无相铁" }),
        new("魔偶剑鬼", "稻妻", new[] { "剑鬼", "万叶boss" }),
        new("雷音权现", "稻妻", new[] { "雷音", "雷神boss" }),
        new("黄金王兽", "稻妻", new[] { "流血狗boss", "王兽" }),
        new("深海龙蜥之群", "稻妻", new[] { "双龙蜥", "渊下宫boss" }),
        new("遗迹巨蛇", "璃月", new[] { "巨蛇", "层岩boss" }),
        new("古岩龙蜥", "璃月", new[] { "岩龙蜥", "胡桃boss" }),
        new("纯水精灵", "璃月", new[] { "纯水", "行秋boss" }),
        new("急冻树", "蒙德", new[] { "冰树" }),
        new("爆炎树", "璃月", new[] { "火树" }),
        new("无相之风", "蒙德", new[] { "风无相" }),
        new("无相之雷", "蒙德", new[] { "雷无相" }),
        new("无相之岩", "璃月", new[] { "岩无相" }),
        new("无相之冰", "蒙德", new[] { "冰无相" }),
        new("无相之火", "稻妻", new[] { "火无相" }),
        new("无相之水", "稻妻", new[] { "水无相" })
    };

    /// <summary>
    /// D02 修复：按游戏区服从 UTC 精确计算服务器游戏日（凌晨 4 点换日，脱离本机 Windows 时区）。
    /// CN / Asia / SAR = UTC+8；Europe = UTC+1；America = UTC-5。
    /// </summary>
    public static DateTime ComputeServerGameDay(string? serverRegion = "CN", DateTime? nowOverride = null)
    {
        if (nowOverride.HasValue)
        {
            if (nowOverride.Value.Kind == DateTimeKind.Utc)
            {
                return nowOverride.Value.Add(GetServerUtcOffset(serverRegion)).AddHours(-4);
            }
            return nowOverride.Value.AddHours(-4);
        }
        return DateTime.UtcNow.Add(GetServerUtcOffset(serverRegion)).AddHours(-4);
    }

    public static TimeSpan GetServerUtcOffset(string? serverRegion)
    {
        string r = (serverRegion ?? "CN").Trim().ToUpperInvariant();
        return r switch
        {
            "AMERICA" or "NA" or "US" or "美服" => TimeSpan.FromHours(-5),
            "EUROPE" or "EU" or "欧服" => TimeSpan.FromHours(1),
            _ => TimeSpan.FromHours(8) // CN / Asia / SAR / 亚服 / 国服 / 港澳台服
        };
    }

    /// <summary>
    /// 解析秘境名称（支持正式名、圣遗物俗称、天赋书名、模糊语音纠错），并基于区服时区与限时全开状态校验今日是否开放！
    /// </summary>
    public static (DomainCatalogEntry? Entry, int SundayIndex, bool IsOpenToday, string ScheduleNote) ResolveDomain(
        string? query,
        DateTime? nowOverride = null,
        string? serverRegion = "CN",
        bool isAllDomainsOpenEvent = false)
    {
        if (string.IsNullOrWhiteSpace(query)) return (null, 0, true, string.Empty);
        // 兼容常见字形输入（焚曜/焚播 -> 焚燔；堇色之庭 -> 菫色之庭）
        string q = query.Trim().Replace("焚曜", "焚燔").Replace("焚播", "焚燔").Replace("堇色之庭", "菫色之庭");
        DateTime gameDay = ComputeServerGameDay(serverRegion, nowOverride);
        DayOfWeek dow = gameDay.DayOfWeek;

        // 1. 先查细粒度武器突破材料与天赋书名（精确判断今日是否开放 + 周日/全开自选序号！）
        foreach (var b in WeaponBookSchedules.Concat(BookSchedules))
        {
            if (q.Contains(b.MaterialBook, StringComparison.OrdinalIgnoreCase))
            {
                var dom = Domains.FirstOrDefault(d => d.DomainName == b.DomainName);
                bool open = isAllDomainsOpenEvent || b.OpenDays.Contains(dow);
                bool needExplicitIdx = dow == DayOfWeek.Sunday || isAllDomainsOpenEvent;
                string daysText = FormatOpenDays(b.OpenDays);
                string note = isAllDomainsOpenEvent
                    ? $"活动限时全开期间（已指定「{b.MaterialBook}」序号 {b.SundayIndex}）"
                    : (open
                        ? (dow == DayOfWeek.Sunday ? $"今日周日全开（已自动指定「{b.MaterialBook}」序号 {b.SundayIndex}）" : $"今日开放「{b.MaterialBook}」")
                        : $"注意：「{b.MaterialBook}」常规仅在{daysText}开放，当前服务器日（{FormatDay(dow)}）暂未开放！");
                return (dom, needExplicitIdx ? b.SundayIndex : 0, open, note);
            }
        }

        // 2. 精确 / 别名 / 模糊匹配秘境
        DomainCatalogEntry? best = null;
        double bestScore = 0;
        foreach (var d in Domains)
        {
            double s = ChineseFuzzyMatcher.ComputeSimilarity(q, d.DomainName);
            foreach (string al in d.Aliases)
            {
                double sa = ChineseFuzzyMatcher.ComputeSimilarity(q, al);
                if (sa > s) s = sa;
            }
            if (s > bestScore)
            {
                bestScore = s;
                best = d;
            }
        }

        if (best != null && bestScore >= 0.72)
        {
            return (best, 0, true, string.Empty);
        }
        return (null, 0, true, string.Empty);
    }

    /// <summary>
    /// 解析 40 体力大世界首领 BOSS（支持简称、外号、模糊纠错）
    /// </summary>
    public static BossCatalogEntry? ResolveBoss(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        string q = query.Trim();
        BossCatalogEntry? best = null;
        double bestScore = 0;
        foreach (var b in Bosses)
        {
            double s = ChineseFuzzyMatcher.ComputeSimilarity(q, b.BossName);
            foreach (string al in b.Aliases)
            {
                double sa = ChineseFuzzyMatcher.ComputeSimilarity(q, al);
                if (sa > s) s = sa;
            }
            if (s > bestScore)
            {
                bestScore = s;
                best = b;
            }
        }
        return best != null && bestScore >= 0.72 ? best : null;
    }

    /// <summary>
    /// 解析地脉花目标（摩拉花/藏金之花 vs 经验书花/启示之花 + 可选国家）
    /// </summary>
    public static LeyLineSpec? ResolveLeyLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string t = text.Trim();
        bool isMora = t.Contains("摩拉") || t.Contains("金币") || t.Contains("黄花") || t.Contains("藏金");
        bool isExp = t.Contains("经验") || t.Contains("蓝花") || t.Contains("启示");
        bool isGeneric = t.Contains("地脉") && !t.Contains("旧枝"); // 严守 Bug-31：地脉的旧枝是深渊法师！

        if (!isMora && !isExp && !isGeneric) return null;

        string type = isMora ? "藏金之花" : "启示之花";
        string disp = isMora ? "地脉·摩拉(藏金之花)" : "地脉·经验书(启示之花)";
        string country = "枫丹";
        foreach (string c in new[] { "蒙德", "璃月", "稻妻", "须弥", "枫丹", "纳塔" })
        {
            if (t.Contains(c, StringComparison.OrdinalIgnoreCase)) { country = c; break; }
        }
        return new LeyLineSpec(type, disp, country);
    }

    public static string GetTodayOpenSummary(DateTime? nowOverride = null, string? serverRegion = "CN", bool isAllDomainsOpenEvent = false)
    {
        DateTime gameDay = ComputeServerGameDay(serverRegion, nowOverride);
        DayOfWeek dow = gameDay.DayOfWeek;
        var openBooks = (isAllDomainsOpenEvent ? BookSchedules : BookSchedules.Where(b => b.OpenDays.Contains(dow))).Select(b => b.MaterialBook).Distinct().ToList();
        var openWeapons = (isAllDomainsOpenEvent ? WeaponBookSchedules : WeaponBookSchedules.Where(b => b.OpenDays.Contains(dow))).Select(b => b.MaterialBook).Distinct().ToList();
        string header = isAllDomainsOpenEvent ? $"{FormatDay(dow)}（限时全开）" : FormatDay(dow);
        return $"{header}开放天赋书：{string.Join("、", openBooks)}\n{header}开放武器材料：{string.Join("、", openWeapons)}";
    }

    private static string FormatOpenDays(DayOfWeek[] days) => string.Join("/", days.Select(FormatDay));

    private static string FormatDay(DayOfWeek d) => d switch
    {
        DayOfWeek.Monday => "周一",
        DayOfWeek.Tuesday => "周二",
        DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四",
        DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六",
        _ => "周日"
    };
}
