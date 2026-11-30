using System;
using System.Collections.Generic;
using System.Linq;

namespace Companion.Core.Scheduling;

/// <summary>
/// 角色培养突破素材定义
/// </summary>
public sealed record CharacterMaterialProfile(
    string Name,
    string[] Aliases,
    string Specialty,
    string MonsterDrop,
    string Region);

/// <summary>
/// 原神全角色突破材料速查库（含 Bug-16 修复后的严格外号守卫，杜绝普通话“父亲/前辈”误触发角色匹配）
/// </summary>
public static class CharacterMaterialCatalog
{
    private static readonly CharacterMaterialProfile[] Profiles =
    {
        // 蒙德
        new("温迪", new[] { "风神", "巴巴托斯" }, "塞西莉亚花", "史莱姆", "蒙德"),
        new("迪卢克", new[] { "卢姥爷" }, "小灯草", "愚人众先遣队", "蒙德"),
        new("琴", new[] { "琴团长" }, "蒲公英籽", "丘丘人", "蒙德"),
        new("可莉", new[] { "火花骑士" }, "慕风蘑菇", "丘丘萨满", "蒙德"),
        new("莫娜", Array.Empty<string>(), "慕风蘑菇", "骗骗花", "蒙德"),
        new("阿贝多", Array.Empty<string>(), "塞西莉亚花", "丘丘萨满", "蒙德"),
        new("优菈", new[] { "浪花骑士" }, "蒲公英籽", "丘丘人", "蒙德"),
        new("班尼特", new[] { "火神班尼特", "六星火神" }, "风车菊", "盗宝团", "蒙德"),
        new("菲谢尔", new[] { "皇女", "小艾咪" }, "小灯草", "丘丘人射手", "蒙德"),
        new("砂糖", Array.Empty<string>(), "风车菊", "骗骗花", "蒙德"),
        new("行秋", Array.Empty<string>(), "霓裳花", "丘丘人", "璃月"),
        new("芭芭拉", Array.Empty<string>(), "慕风蘑菇", "丘丘萨满", "蒙德"),
        new("雷泽", Array.Empty<string>(), "钩钩果", "丘丘人", "蒙德"),
        new("诺艾尔", new[] { "女仆" }, "落落莓", "丘丘人", "蒙德"),
        new("罗莎莉亚", Array.Empty<string>(), "落落莓", "愚人众先遣队", "蒙德"),
        new("迪奥娜", Array.Empty<string>(), "嘟嘟莲", "丘丘人射手", "蒙德"),
        new("米卡", Array.Empty<string>(), "钩钩果", "愚人众先遣队", "蒙德"),
        // 璃月
        new("钟离", new[] { "岩神", "帝君", "摩拉克斯" }, "石珀", "史莱姆", "璃月"),
        new("魈", new[] { "降魔大圣" }, "清心", "史莱姆", "璃月"),
        new("甘雨", new[] { "椰羊" }, "清心", "骗骗花", "璃月"),
        new("胡桃", new[] { "堂主" }, "霓裳花", "骗骗花", "璃月"),
        new("刻晴", new[] { "阿晴" }, "石珀", "骗骗花", "璃月"),
        new("七七", Array.Empty<string>(), "琉璃袋", "丘丘萨满", "璃月"),
        new("达达利亚", new[] { "公子" }, "星螺", "愚人众先遣队", "璃月"),
        new("夜兰", new[] { "兰姐" }, "星螺", "愚人众先遣队", "璃月"),
        new("申鹤", Array.Empty<string>(), "清心", "骗骗花", "璃月"),
        new("白术", Array.Empty<string>(), "琉璃袋", "蕈兽", "璃月"),
        new("闲云", new[] { "留云借风真君" }, "清水玉", "丘丘萨满", "璃月"),
        new("香菱", Array.Empty<string>(), "绝云椒椒", "史莱姆", "璃月"),
        new("北斗", Array.Empty<string>(), "夜泊石", "盗宝团", "璃月"),
        new("凝光", Array.Empty<string>(), "琉璃百合", "愚人众先遣队", "璃月"),
        new("云堇", Array.Empty<string>(), "琉璃百合", "丘丘人", "璃月"),
        new("烟绯", Array.Empty<string>(), "夜泊石", "盗宝团", "璃月"),
        new("瑶瑶", Array.Empty<string>(), "绝云椒椒", "史莱姆", "璃月"),
        new("嘉明", Array.Empty<string>(), "星螺", "史莱姆", "璃月"),
        new("蓝砚", Array.Empty<string>(), "清水玉", "骗骗花", "璃月"),
        // 稻妻
        new("雷电将军", new[] { "雷神", "影", "将军" }, "天云草实", "野伏众", "稻妻"),
        new("神里绫华", new[] { "绫华", "神里", "白鹭公主" }, "绯樱绣球", "野伏众", "稻妻"),
        new("神里绫人", new[] { "绫人", "大舅哥" }, "绯樱绣球", "野伏众", "稻妻"),
        new("枫原万叶", new[] { "万叶", "叶天帝" }, "海灵芝", "盗宝团", "稻妻"),
        new("宵宫", Array.Empty<string>(), "鸣草", "丘丘萨满", "稻妻"),
        new("珊瑚宫心海", new[] { "心海" }, "珊瑚真珠", "飘浮灵", "稻妻"),
        new("荒泷一斗", new[] { "一斗" }, "鬼兜虫", "史莱姆", "稻妻"),
        new("八重神子", new[] { "神子", "狐狸" }, "海灵芝", "野伏众", "稻妻"),
        new("千织", Array.Empty<string>(), "血斛", "飘浮灵", "稻妻"),
        new("久岐忍", new[] { "阿忍" }, "鸣草", "飘浮灵", "稻妻"),
        new("九条裟罗", new[] { "九条" }, "血斛", "丘丘人", "稻妻"),
        new("五郎", Array.Empty<string>(), "珊瑚真珠", "飘浮灵", "稻妻"),
        new("托马", Array.Empty<string>(), "幽灯蕈", "盗宝团", "稻妻"),
        new("绮良良", new[] { "猫猫快递" }, "天云草实", "飘浮灵", "稻妻"),
        new("梦见月瑞希", new[] { "瑞希" }, "海灵芝", "野伏众", "稻妻"),
        // 须弥
        new("纳西妲", new[] { "草神", "小吉祥草王" }, "劫波莲", "蕈兽", "须弥"),
        new("艾尔海森", new[] { "海哥", "海森" }, "沙脂蛹", "镀金旅团", "须弥"),
        new("妮露", Array.Empty<string>(), "帕蒂沙兰", "蕈兽", "须弥"),
        new("赛诺", Array.Empty<string>(), "圣金虫", "丘丘萨满", "须弥"),
        new("流浪者", new[] { "散兵", "阿帽" }, "树王圣体菇", "野伏众", "须弥"),
        new("提纳里", new[] { "小提" }, "月莲", "蕈兽", "须弥"),
        new("迪希雅", Array.Empty<string>(), "沙脂蛹", "镀金旅团", "须弥"),
        new("柯莱", Array.Empty<string>(), "树王圣体菇", "丘丘人射手", "须弥"),
        new("珐露珊", new[] { "前辈" }, "赤念果", "镀金旅团", "须弥"),
        new("莱依拉", Array.Empty<string>(), "月莲", "丘丘萨满", "须弥"),
        new("赛索斯", Array.Empty<string>(), "万相石", "镀金旅团", "须弥"),
        // 枫丹
        new("芙宁娜", new[] { "水神", "芙芙" }, "湖光铃兰", "骗骗花", "枫丹"),
        new("那维莱特", new[] { "龙王", "水龙", "那维" }, "幽光星星", "原海异种", "枫丹"),
        new("阿蕾奇诺", new[] { "仆人", "父亲" }, "虹彩蔷薇", "愚人众先遣队", "枫丹"),
        new("克洛琳德", Array.Empty<string>(), "幽光星星", "原海异种", "枫丹"),
        new("娜维娅", new[] { "大小姐" }, "初露之源", "原海异种", "枫丹"),
        new("莱欧斯利", new[] { "典狱长" }, "子探测单元", "发条机关", "枫丹"),
        new("林尼", Array.Empty<string>(), "虹彩蔷薇", "愚人众先遣队", "枫丹"),
        new("希格雯", Array.Empty<string>(), "苍晶螺", "原海异种", "枫丹"),
        new("艾梅莉埃", new[] { "调香师" }, "湖光铃兰", "发条机关", "枫丹"),
        new("夏沃蕾", Array.Empty<string>(), "柔灯铃", "发条机关", "枫丹"),
        new("夏洛蒂", Array.Empty<string>(), "苍晶螺", "发条机关", "枫丹"),
        new("琳妮特", Array.Empty<string>(), "柔灯铃", "发条机关", "枫丹"),
        new("爱可菲", Array.Empty<string>(), "苍晶螺", "发条机关", "枫丹"),
        new("塔利雅", Array.Empty<string>(), "嘟嘟莲", "丘丘人射手", "蒙德"),
        new("法尔伽", new[] { "大团长" }, "钩钩果", "巡陆艇", "蒙德"),
        // 纳塔
        new("玛薇卡", new[] { "火神", "大姐头" }, "枯叶紫英", "部族龙形武士", "纳塔"),
        new("茜特菈莉", new[] { "奶奶", "黑曜石奶奶" }, "青蜜莓", "纳塔龙众", "纳塔"),
        new("希诺宁", Array.Empty<string>(), "灼灼彩菊", "部族龙形武士", "纳塔"),
        new("恰斯卡", Array.Empty<string>(), "枯叶紫英", "纳塔龙众", "纳塔"),
        new("基尼奇", Array.Empty<string>(), "肉龙掌", "纳塔龙众", "纳塔"),
        new("玛拉妮", Array.Empty<string>(), "浪沫羽鳃", "部族龙形武士", "纳塔"),
        new("瓦雷莎", Array.Empty<string>(), "云岩裂叶", "纳塔龙众", "纳塔"),
        new("欧洛伦", Array.Empty<string>(), "微光角菌", "纳塔龙众", "纳塔"),
        new("卡齐娜", Array.Empty<string>(), "青蜜莓", "部族龙形武士", "纳塔"),
        new("伊安珊", Array.Empty<string>(), "云岩裂叶", "部族龙形武士", "纳塔"),
        new("伊法", Array.Empty<string>(), "肉龙掌", "纳塔龙众", "纳塔"),
        // 挪德卡莱 / 至冬
        new("丝柯克", new[] { "师父" }, "云岩裂叶", "发条机关", "纳塔"),
        new("伊涅芙", Array.Empty<string>(), "月落银", "部族龙形武士", "挪德卡莱"),
        new("菈乌玛", Array.Empty<string>(), "月落银", "愚人众特辖队", "挪德卡莱"),
        new("菲林斯", new[] { "弗林斯" }, "霜盏花", "巡陆艇", "挪德卡莱"),
        new("爱诺", new[] { "艾诺" }, "便携轴承", "巡陆艇", "挪德卡莱"),
        new("奈芙尔", Array.Empty<string>(), "月落银", "愚人众特辖队", "挪德卡莱"),
        new("雅珂达", Array.Empty<string>(), "便携轴承", "巡陆艇", "挪德卡莱"),
        new("哥伦比娅", new[] { "少女" }, "冬凌草", "史莱姆", "挪德卡莱"),
        new("莉奈娅", Array.Empty<string>(), "空羽蛾", "愚人众特辖队", "蒙德"),
        new("尼可", Array.Empty<string>(), "凝月泪滴", "愚人众特辖队", "挪德卡莱"),
        new("叶洛亚", Array.Empty<string>(), "凝月泪滴", "愚人众特辖队", "挪德卡莱"),
        new("木偶", new[] { "桑多涅" }, "植绒草", "巡陆艇", "至冬"),
        new("阿罗夏", new[] { "Alyosha", "阿洛夏" }, "植绒草", "异种合成魔兽", "至冬"),
        new("薇斯纳", new[] { "Vesna" }, "金蕨", "异种合成魔兽", "至冬"),
        new("奥黛塔", new[] { "Odette" }, "霜仙花", "异种合成魔兽", "至冬"),
        new("米提亚", new[] { "Mitya" }, "析晶褶伞", "异种合成魔兽", "至冬"),
        new("沃雅妮莎", new[] { "Vodyanitsa" }, "霜仙花", "异种合成魔兽", "至冬")
    };

    private static readonly string[] BuildContextWords =
    {
        "养", "突破", "培养", "材料", "升级", "刷", "天赋", "全刷", "需要", "用啥", "要啥", "吃啥", "查"
    };

    public static IReadOnlyList<CharacterMaterialProfile> All => Profiles;

    public static CharacterMaterialProfile? TryMatchCharacter(string rawText, bool allowLooseAlias = true)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;
        string clean = rawText.Trim();
        bool hasBuildCtx = BuildContextWords.Any(w => clean.Contains(w, StringComparison.OrdinalIgnoreCase));

        // 1. 优先精确/包含正式角色名（最长优先）
        var byExactName = Profiles
            .Where(p => clean.Contains(p.Name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.Name.Length)
            .FirstOrDefault();
        if (byExactName != null) return byExactName;

        // 2. 外号匹配（Bug-16 守卫：单字外号或易冲突日常词在非宽松模式且无培养上下文时绝不误匹配！）
        foreach (var p in Profiles)
        {
            foreach (var alias in p.Aliases)
            {
                if (string.IsNullOrWhiteSpace(alias)) continue;
                bool isAmbiguousShort = alias.Length <= 1 || alias is "父亲" or "前辈" or "奶奶" or "师父" or "将军" or "公子" or "狐狸" or "大小姐";
                bool eq = string.Equals(clean, alias, StringComparison.OrdinalIgnoreCase);
                bool contains = clean.Contains(alias, StringComparison.OrdinalIgnoreCase);
                if (isAmbiguousShort)
                {
                    if ((eq || contains) && (allowLooseAlias || hasBuildCtx)) return p;
                }
                else if (eq || (contains && (allowLooseAlias || hasBuildCtx)))
                {
                    return p;
                }
            }
        }
        return null;
    }

    public static List<CharacterMaterialProfile> FindCharactersUsingMaterial(string materialName)
    {
        if (string.IsNullOrWhiteSpace(materialName)) return new();
        string q = materialName.Trim();
        return Profiles
            .Where(p => p.Specialty.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        q.Contains(p.Specialty, StringComparison.OrdinalIgnoreCase) ||
                        p.MonsterDrop.Contains(q, StringComparison.OrdinalIgnoreCase))
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }
}
