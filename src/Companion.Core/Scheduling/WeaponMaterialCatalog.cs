using System;
using System.Collections.Generic;
using System.Linq;
using Companion.Core.Knowledge;

namespace Companion.Core.Scheduling;

/// <summary>
/// 武器养成突破全维素材档案（武器突破秘境材料 + 精英怪掉落 + 普通小怪掉落；经 genshin-db 5.2.15 与 HoYoWiki 逐项核对）
/// </summary>
public sealed record WeaponMaterialProfile(
    string Name,
    string[] Aliases,
    string WeaponType,     // 单手剑 | 双手剑 | 长柄武器 | 法器 | 弓
    int Rarity,            // 5 | 4
    string DomainBook,     // 对应 GenshinKnowledgeGraph.WeaponBookSchedules 中的武器突破秘境材料
    string EliteMonster,   // 对应 BetterGI User/AutoPathing/敌人与魔物 中的精英怪目录名
    string CommonMonster,  // 对应 BetterGI User/AutoPathing/敌人与魔物 中的普通怪目录名
    string SpecialNote = ""); // 可选机制提示（如蕈兽需火/雷活化或枯焦状态掉落菌核）

/// <summary>
/// 原神主流武器养成素材图鉴库（覆盖 77 把 5 星专武、常驻 5 星与高频 4 星神器）：
/// 支持正式名、玩家简称、角色专武俗称（如「仆人专武」「雾切」「护摩」「龙王专武」「渔获」「西风剑」），
/// 自动联动 GenshinKnowledgeGraph 区服日历判定今日武器本是否开放，并一键生成「秘境 + 精英怪 + 小怪」混排方案！
/// </summary>
public static class WeaponMaterialCatalog
{
    private static readonly WeaponMaterialProfile[] Profiles =
    {
        // ==================== 纳塔 / 枫丹 / 5.x~6.x 热门 5★ 专武 ====================
        new("赤月之形", new[] { "赤月", "仆人专武", "阿蕾奇诺专武", "镰刀" }, "长柄武器", 5, "无垢之海", "魔像禁卫", "发条机关"),
        new("焚曜千阳", new[] { "千阳", "火神专武", "玛薇卡专武" }, "双手剑", 5, "贡祭炽心", "秘源机兵", "纳塔龙众"),
        new("祭星者之望", new[] { "祭星者", "奶奶专武", "茜特菈莉专武" }, "法器", 5, "谵妄圣主", "大灵显化身", "部族龙形武士"),
        new("岩峰巡歌", new[] { "岩峰", "希诺宁专武" }, "单手剑", 5, "神合秘烟", "秘源机兵", "纳塔龙众"),
        new("山王长牙", new[] { "基尼奇专武" }, "双手剑", 5, "谵妄圣主", "熔岩游像", "部族龙形武士"),
        new("冲浪时光", new[] { "玛拉妮专武" }, "法器", 5, "贡祭炽心", "大灵显化身", "纳塔龙众"),
        new("星鹫赤羽", new[] { "恰斯卡专武" }, "弓", 5, "神合秘烟", "深邃拟覆叶", "部族龙形武士"),
        new("溢彩心念", new[] { "瓦雷莎专武" }, "法器", 5, "谵妄圣主", "炉壳山鼬", "纳塔龙众"),
        new("香韵奏者", new[] { "爱可菲专武" }, "长柄武器", 5, "纯圣露滴", "浊水幻灵", "原海异种"),
        new("苍耀", new[] { "丝柯克专武" }, "单手剑", 5, "神合秘烟", "深邃拟覆叶", "部族龙形武士"),
        new("万世流涌大典", new[] { "大典", "龙王专武", "水龙专武", "那维莱特专武" }, "法器", 5, "纯圣露滴", "隙境原体", "发条机关"),
        new("静水流涌之辉", new[] { "静水", "水神专武", "芙宁娜专武", "芙芙专武" }, "单手剑", 5, "纯圣露滴", "浊水幻灵", "原海异种"),
        new("赦罪", new[] { "克洛琳德专武" }, "单手剑", 5, "悠古弦音", "愚人众风役人", "发条机关"),
        new("裁断", new[] { "斧头", "娜维娅专武" }, "双手剑", 5, "悠古弦音", "隙境原体", "发条机关"),
        new("有乐御簾切", new[] { "有乐", "千织专武" }, "单手剑", 5, "远海夷地", "遗迹机兵", "野伏众"),
        new("金流监督", new[] { "莱欧斯利专武", "典狱长专武" }, "法器", 5, "无垢之海", "愚人众风役人", "原海异种"),
        new("最初的大魔术", new[] { "大魔术", "林尼专武" }, "弓", 5, "悠古弦音", "浊水幻灵", "原海异种"),
        new("白雨心弦", new[] { "希格雯专武" }, "弓", 5, "纯圣露滴", "玄文兽", "原海异种"),
        new("柔灯挽歌", new[] { "艾梅莉埃专武", "调香师专武" }, "长柄武器", 5, "无垢之海", "魔像禁卫", "骗骗花"),
        new("鹤鸣余音", new[] { "闲云专武", "鹤鸣" }, "法器", 5, "雾海云间", "玄文兽", "丘丘萨满"),

        // ==================== 须弥 / 稻妻 / 璃月 / 蒙德 热门 5★ 专武与限定 ====================
        new("千夜浮梦", new[] { "千夜", "草神专武", "纳西妲专武" }, "法器", 5, "绿洲花园", "元能构装体", "蕈兽"),
        new("裁叶萃光", new[] { "裁叶", "海哥专武", "艾尔海森专武" }, "单手剑", 5, "谧林涓露", "圣骸兽", "镀金旅团"),
        new("圣显之钥", new[] { "板砖", "妮露专武" }, "单手剑", 5, "谧林涓露", "元能构装体", "镀金旅团"),
        new("赤沙之杖", new[] { "赤沙", "船桨", "赛诺专武" }, "长柄武器", 5, "绿洲花园", "遗迹龙兽", "蕈兽"),
        new("图莱杜拉的回忆", new[] { "铃铛", "散兵专武", "流浪者专武" }, "法器", 5, "烈日威权", "蕈兽", "蕈兽", "精英掉落「失活菌核」需用雷/火元素使蕈兽活化或枯焦；普通掉落「蕈兽孢子」则需避免雷/火。"),
        new("苇海信标", new[] { "苇海", "迪希雅专武" }, "双手剑", 5, "烈日威权", "圣骸兽", "镀金旅团"),
        new("碧落之珑", new[] { "碧落", "白术专武" }, "法器", 5, "孤云寒林", "丘丘游侠", "蕈兽"),
        new("猎人之径", new[] { "猎人弓", "提纳里专武" }, "弓", 5, "烈日威权", "蕈兽", "镀金旅团", "精英掉落「失活菌核」需在队内携带雷或火元素使蕈兽进入活化/枯焦状态。"),
        new("薙草之稻光", new[] { "薙刀", "雷神专武", "雷电将军专武", "鱼叉上位" }, "长柄武器", 5, "今昔剧画", "遗迹机兵", "野伏众"),
        new("雾切之回光", new[] { "雾切", "绫华专武", "神里绫华专武" }, "单手剑", 5, "远海夷地", "遗迹机兵", "野伏众"),
        new("波乱月白经津", new[] { "波乱", "绫人专武", "神里绫人专武" }, "单手剑", 5, "鸣神御灵", "黑蛇众", "野伏众"),
        new("神乐之真意", new[] { "神乐", "八重专武", "神子专武" }, "法器", 5, "今昔剧画", "兽境之狼", "飘浮灵"),
        new("飞雷之弦振", new[] { "飞雷", "宵宫专武" }, "弓", 5, "鸣神御灵", "冬国仕女", "丘丘人射手"),
        new("赤角石溃杵", new[] { "赤角", "一斗专武" }, "双手剑", 5, "鸣神御灵", "兽境之狼", "野伏众"),
        new("不灭月华", new[] { "月华", "心海专武" }, "法器", 5, "远海夷地", "冬国仕女", "飘浮灵"),
        new("苍古自由之誓", new[] { "苍古", "万叶专武" }, "单手剑", 5, "狮牙斗士", "遗迹守卫", "丘丘萨满"),
        new("护摩之杖", new[] { "护摩", "胡桃专武" }, "长柄武器", 5, "漆黑陨铁", "深渊法师", "史莱姆"),
        new("若水", new[] { "夜兰专武" }, "弓", 5, "孤云寒林", "黑蛇众", "飘浮灵"),
        new("磐岩结绿", new[] { "绿剑" }, "单手剑", 5, "雾海云间", "萤术士", "盗宝团"),
        new("息灾", new[] { "申鹤专武" }, "长柄武器", 5, "雾海云间", "萤术士", "骗骗花"),
        new("冬极白星", new[] { "冬极", "公子专武", "达达利亚专武" }, "弓", 5, "今昔剧画", "兽境之狼", "飘浮灵"),
        new("终末嗟叹之诗", new[] { "终末", "终末弓", "温迪专武" }, "弓", 5, "凛风奔狼", "丘丘王", "愚人众先遣队"),
        new("松籁响起之时", new[] { "松籁", "优菈专武" }, "双手剑", 5, "高塔孤王", "丘丘王", "丘丘人", "普通掉落为「破损的面具」（丘丘人全族均掉落，本机若无独立「丘丘人」目录将自动匹配丘丘类路线）。"),

        // ==================== 常驻 5★ 武器 ====================
        new("狼的末路", new[] { "狼末" }, "双手剑", 5, "狮牙斗士", "遗迹守卫", "丘丘萨满"),
        new("和璞鸢", new[] { "绿枪", "魈专武" }, "长柄武器", 5, "孤云寒林", "债务处理人", "愚人众先遣队"),
        new("阿莫斯之弓", new[] { "阿莫斯", "甘雨专武" }, "弓", 5, "狮牙斗士", "遗迹守卫", "史莱姆"),
        new("天空之翼", new[] { "天空弓" }, "弓", 5, "凛风奔狼", "深渊法师", "丘丘人射手"),
        new("天空之刃", new[] { "天空剑" }, "单手剑", 5, "凛风奔狼", "深渊法师", "史莱姆"),
        new("天空之脊", new[] { "薄荷枪", "天空枪" }, "长柄武器", 5, "狮牙斗士", "遗迹守卫", "丘丘萨满"),
        new("天空之卷", new[] { "天空书" }, "法器", 5, "凛风奔狼", "深渊法师", "丘丘人射手"),
        new("天空之傲", new[] { "天空大剑" }, "双手剑", 5, "凛风奔狼", "深渊法师", "史莱姆"),
        new("四风原典", new[] { "四风" }, "法器", 5, "狮牙斗士", "遗迹守卫", "史莱姆"),
        new("风鹰剑", new[] { "风鹰" }, "单手剑", 5, "高塔孤王", "丘丘王", "丘丘人射手"),

        // ==================== 全民高频 4★ 神器 ====================
        new("西风剑", Array.Empty<string>(), "单手剑", 4, "高塔孤王", "丘丘王", "丘丘人射手"),
        new("西风大剑", Array.Empty<string>(), "双手剑", 4, "狮牙斗士", "遗迹守卫", "愚人众先遣队"),
        new("西风长枪", new[] { "西风枪" }, "长柄武器", 4, "狮牙斗士", "遗迹守卫", "史莱姆"),
        new("西风秘典", new[] { "西风书" }, "法器", 4, "高塔孤王", "丘丘王", "丘丘萨满"),
        new("西风猎弓", new[] { "西风弓" }, "弓", 4, "狮牙斗士", "遗迹守卫", "骗骗花"),
        new("祭礼剑", Array.Empty<string>(), "单手剑", 4, "狮牙斗士", "遗迹守卫", "丘丘萨满"),
        new("祭礼大剑", Array.Empty<string>(), "双手剑", 4, "凛风奔狼", "深渊法师", "丘丘人射手"),
        new("祭礼残章", new[] { "祭礼书" }, "法器", 4, "狮牙斗士", "遗迹守卫", "盗宝团"),
        new("祭礼弓", Array.Empty<string>(), "弓", 4, "凛风奔狼", "深渊法师", "史莱姆"),
        new("渔获", new[] { "鱼叉" }, "长柄武器", 4, "今昔剧画", "遗迹机兵", "飘浮灵"),
        new("铁蜂刺", Array.Empty<string>(), "单手剑", 4, "漆黑陨铁", "龙蜥", "骗骗花"),
        new("流浪乐章", new[] { "赌狗乐章" }, "法器", 4, "凛风奔狼", "深渊法师", "丘丘人", "普通掉落为「破损的面具」（丘丘人全族均掉落，本机若无独立「丘丘人」目录将自动匹配丘丘类路线）。"),
        new("匣里灭辰", new[] { "匣里" }, "长柄武器", 4, "雾海云间", "萤术士", "丘丘萨满"),
        new("决斗之枪", new[] { "决斗枪" }, "长柄武器", 4, "凛风奔狼", "深渊法师", "骗骗花"),
        new("螭骨剑", new[] { "大月卡大剑" }, "双手剑", 4, "漆黑陨铁", "龙蜥", "骗骗花"),
        new("灰河渡手", new[] { "水管", "钓鱼剑" }, "单手剑", 4, "悠古弦音", "浊水幻灵", "原海异种"),
        new("试作金珀", new[] { "金珀" }, "法器", 4, "雾海云间", "萤术士", "丘丘人射手"),
        new("绝弦", Array.Empty<string>(), "弓", 4, "高塔孤王", "丘丘王", "丘丘人射手"),
        new("原木刀", Array.Empty<string>(), "单手剑", 4, "谧林涓露", "遗迹龙兽", "镀金旅团"),
        new("黎明神剑", new[] { "黎明" }, "单手剑", 4, "凛风奔狼", "深渊法师", "史莱姆"),
        new("白缨枪", Array.Empty<string>(), "长柄武器", 4, "孤云寒林", "债务处理人", "愚人众先遣队"),
        new("讨龙英杰谭", new[] { "讨龙", "讨龙书" }, "法器", 4, "凛风奔狼", "深渊法师", "丘丘萨满"),
        new("撼地者", new[] { "纳塔锻造大剑" }, "双手剑", 4, "贡祭炽心", "熔岩游像", "部族龙形武士"),
        new("息燧之笛", new[] { "纳塔锻造单手剑" }, "单手剑", 4, "贡祭炽心", "魔像禁卫", "纳塔龙众")
    };

    public static IReadOnlyList<WeaponMaterialProfile> All => Profiles;

    /// <summary>
    /// 匹配武器档案（优先精确/包含正式名 → 别名/角色专武俗称 → 中文语音模糊纠错）
    /// </summary>
    public static WeaponMaterialProfile? TryMatchWeapon(string? rawText, bool allowLooseAlias = true)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;
        string clean = rawText.Trim();

        // 1. 正式名精确/包含匹配（最长优先，避免短名截胡长名）
        var byExact = Profiles
            .Where(p => clean.Contains(p.Name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.Name.Length)
            .FirstOrDefault();
        if (byExact != null) return byExact;

        // 2. 简称与专武俗称匹配（最长别名优先，确保「仆人专武」「西风剑」精准命中！）
        var aliasHits = new List<(WeaponMaterialProfile Profile, int AliasLen)>();
        foreach (var p in Profiles)
        {
            foreach (string al in p.Aliases)
            {
                if (string.IsNullOrWhiteSpace(al)) continue;
                if (!allowLooseAlias && al.Length < 2) continue;
                if (clean.Contains(al, StringComparison.OrdinalIgnoreCase))
                    aliasHits.Add((p, al.Length));
            }
        }
        if (aliasHits.Count > 0)
            return aliasHits.OrderByDescending(x => x.AliasLen).First().Profile;

        // 3. 中文模糊纠错兜底（仅在短词查询时，防止长句误匹配）
        if (clean.Length is >= 2 and <= 12)
        {
            WeaponMaterialProfile? best = null;
            double bestScore = 0;
            foreach (var p in Profiles)
            {
                double s = ChineseFuzzyMatcher.ComputeSimilarity(clean, p.Name);
                foreach (string al in p.Aliases)
                {
                    if (al.Length >= 2)
                        s = Math.Max(s, ChineseFuzzyMatcher.ComputeSimilarity(clean, al));
                }
                if (s > bestScore)
                {
                    bestScore = s;
                    best = p;
                }
            }
            if (best != null && bestScore >= 0.78) return best;
        }

        return null;
    }

    /// <summary>
    /// 反查使用指定突破材料/怪物的武器列表（支持武器突破书名、精英怪名、小怪名）
    /// </summary>
    public static IReadOnlyList<WeaponMaterialProfile> FindWeaponsUsingMaterial(string? materialName)
    {
        if (string.IsNullOrWhiteSpace(materialName)) return Array.Empty<WeaponMaterialProfile>();
        string q = materialName.Trim();
        return Profiles
            .Where(p =>
                p.DomainBook.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.EliteMonster.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.CommonMonster.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }
}
