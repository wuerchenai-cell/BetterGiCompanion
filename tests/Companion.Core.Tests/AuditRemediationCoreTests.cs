using System;
using System.Collections.Generic;
using System.Linq;
using Companion.Core.Diagnostics;
using Companion.Core.Knowledge;
using Companion.Core.Nlu;
using Companion.Core.Scheduling;
using Companion.Core.StateMachine;
using Xunit;

namespace Companion.Core.Tests;

/// <summary>
/// BetterGI Companion v3.2.1 源码审查 33 项根治 —— Core 层硬核边界回归测试（G01）：
/// 覆盖 A01 否定拦截 20 条对抗语料、E02 AI 权限白名单矩阵、D01/D02/D03 全量 21 把武器与 8 位角色勘误及跨区服日历、E03 脱敏、F01/F02/H02 能力目录与零文件 IO。
/// </summary>
public sealed class AuditRemediationCoreTests
{
    private static readonly string[] EmptyAliases = Array.Empty<string>();

    // ==================== 1. A01 否定作用域拦截与对抗语料回归 ====================
    [Theory]
    [InlineData("不要全号清日常")]
    [InlineData("别全号清体力")]
    [InlineData("不要刷植绒草")]
    [InlineData("别养仆人")]
    [InlineData("不要换号")]
    [InlineData("别给我刷完关机")]
    [InlineData("不要刷植绒草，刷完关机")]
    [InlineData("千万别清冷却")]
    [InlineData("不用一条龙了")]
    [InlineData("先不要切号去朋友那")]
    public void A01_NegatedCommands_AlwaysProduceNegatedAction_NeverTriggerDestructiveIntents(string rawInput)
    {
        var report = IntentPipeline.Parse(rawInput, new[] { "朋友", "小号" });

        Assert.Single(report.Intents);
        Assert.Equal(IntentKind.NegatedAction, report.Intents[0].Kind);
        Assert.DoesNotContain(report.Intents, i => i.Kind is IntentKind.StartMultiAccountAutopilot
            or IntentKind.SetPostPowerAction
            or IntentKind.SwitchAccount
            or IntentKind.FarmStart
            or IntentKind.FarmEnqueue
            or IntentKind.FarmInterrupt
            or IntentKind.QueryCharacterBuild
            or IntentKind.QueryWeaponBuild
            or IntentKind.ClearCooldown
            or IntentKind.LaunchOneDragon);
    }

    [Fact]
    public void A01_LegitimateCancelAndReplacementPhrases_RemainFunctional()
    {
        var cancelShutdown = IntentPipeline.Parse("取消关机", EmptyAliases);
        Assert.Contains(cancelShutdown.Intents, i => i.Kind == IntentKind.SetPostPowerAction && i.Slots.PostPowerAction == PostCompletionPowerAction.None);

        var cancelAutopilot = IntentPipeline.Parse("取消巡航", EmptyAliases);
        Assert.Contains(cancelAutopilot.Intents, i => i.Kind == IntentKind.CancelMultiAccountAutopilot);

        var stopNow = IntentPipeline.Parse("不刷了", EmptyAliases);
        Assert.Contains(stopNow.Intents, i => i.Kind == IntentKind.Stop);

        var replaceBrush = IntentPipeline.Parse("别刷了，改刷慕风蘑菇", EmptyAliases);
        Assert.Contains(replaceBrush.Intents, i => i.Kind == IntentKind.FarmStart && (i.Slots.FarmTargetQuery ?? "").Contains("慕风蘑菇"));
        Assert.DoesNotContain(replaceBrush.Intents, i => i.Kind == IntentKind.NegatedAction);
    }

    // ==================== 2. E02 AI 执行权限白名单与禁止自我确认 ====================
    [Fact]
    public void E02_AiExecutionPolicy_EnforcesReadOnlyWhitelist_AndBlocksMetaConfirmation()
    {
        Assert.True(AiExecutionPolicy.IsReadOnlyAllowedForAi(new ParsedIntent(IntentKind.Status, 1.0, "test", new ExtractedSlots())));
        Assert.True(AiExecutionPolicy.IsReadOnlyAllowedForAi(new ParsedIntent(IntentKind.QueryQueue, 1.0, "test", new ExtractedSlots())));
        Assert.True(AiExecutionPolicy.IsReadOnlyAllowedForAi(new ParsedIntent(IntentKind.QueryTodayDomains, 1.0, "test", new ExtractedSlots())));
        Assert.True(AiExecutionPolicy.IsReadOnlyAllowedForAi(new ParsedIntent(IntentKind.QueryWeaponBuild, 1.0, "test", new ExtractedSlots { AutoExecuteCharacterBuild = false })));

        // 带自动执行或正交排队的养成绝不归为只读
        Assert.False(AiExecutionPolicy.IsReadOnlyAllowedForAi(new ParsedIntent(IntentKind.QueryWeaponBuild, 1.0, "test", new ExtractedSlots { AutoExecuteCharacterBuild = true })));
        Assert.False(AiExecutionPolicy.IsReadOnlyAllowedForAi(new ParsedIntent(IntentKind.QueryCharacterBuild, 1.0, "test", new ExtractedSlots { ScheduleMode = DispatchScheduleMode.Enqueue })));

        // 一切写操作和高危动作严禁自动放行
        foreach (var writeKind in new[]
        {
            IntentKind.SwitchAccount, IntentKind.StartMultiAccountAutopilot, IntentKind.SetPostPowerAction,
            IntentKind.ClearCooldown, IntentKind.FarmStart, IntentKind.FarmEnqueue, IntentKind.Stop,
            IntentKind.LaunchOneDragon, IntentKind.SwitchParty, IntentKind.SetTimerPause
        })
        {
            Assert.False(AiExecutionPolicy.IsReadOnlyAllowedForAi(new ParsedIntent(writeKind, 1.0, "test", new ExtractedSlots())));
        }

        // 元确认指令永久禁止由模型输出
        Assert.True(AiExecutionPolicy.IsForbiddenMetaIntent(IntentKind.ConfirmPending));
        Assert.True(AiExecutionPolicy.IsForbiddenMetaIntent(IntentKind.CancelPending));
        Assert.True(AiExecutionPolicy.IsForbiddenMetaIntent(IntentKind.SelectCandidateNumber));
        Assert.True(AiExecutionPolicy.IsForbiddenMetaIntent(IntentKind.NegatedAction));
    }

    // ==================== 3. D01 全量 21 把修正武器 + 77 把总数 + 特殊说明回归 ====================
    [Fact]
    public void D01_WeaponCatalog_HasExact77Weapons_AndAll21CorrectedEntriesMatchTruth()
    {
        Assert.Equal(77, WeaponMaterialCatalog.All.Count);

        var expected21 = new (string Name, string Book, string Elite, string Common)[]
        {
            ("焚曜千阳", "贡祭炽心", "秘源机兵", "纳塔龙众"),
            ("岩峰巡歌", "神合秘烟", "秘源机兵", "纳塔龙众"),
            ("山王长牙", "谵妄圣主", "熔岩游像", "部族龙形武士"),
            ("冲浪时光", "贡祭炽心", "大灵显化身", "纳塔龙众"),
            ("星鹫赤羽", "神合秘烟", "深邃拟覆叶", "部族龙形武士"),
            ("香韵奏者", "纯圣露滴", "浊水幻灵", "原海异种"),
            ("苍耀", "神合秘烟", "深邃拟覆叶", "部族龙形武士"),
            ("万世流涌大典", "纯圣露滴", "隙境原体", "发条机关"),
            ("有乐御簾切", "远海夷地", "遗迹机兵", "野伏众"),
            ("金流监督", "无垢之海", "愚人众风役人", "原海异种"),
            ("最初的大魔术", "悠古弦音", "浊水幻灵", "原海异种"),
            ("白雨心弦", "纯圣露滴", "玄文兽", "原海异种"),
            ("赤沙之杖", "绿洲花园", "遗迹龙兽", "蕈兽"),
            ("磐岩结绿", "雾海云间", "萤术士", "盗宝团"),
            ("天空之脊", "狮牙斗士", "遗迹守卫", "丘丘萨满"),
            ("天空之卷", "凛风奔狼", "深渊法师", "丘丘人射手"),
            ("西风猎弓", "狮牙斗士", "遗迹守卫", "骗骗花"),
            ("匣里灭辰", "雾海云间", "萤术士", "丘丘萨满"),
            ("决斗之枪", "凛风奔狼", "深渊法师", "骗骗花"),
            ("灰河渡手", "悠古弦音", "浊水幻灵", "原海异种"),
            ("息燧之笛", "贡祭炽心", "魔像禁卫", "纳塔龙众"),
        };

        foreach (var (name, book, elite, common) in expected21)
        {
            var w = WeaponMaterialCatalog.TryMatchWeapon(name);
            Assert.NotNull(w);
            Assert.Equal(name, w!.Name);
            Assert.Equal(book, w.DomainBook);
            Assert.Equal(elite, w.EliteMonster);
            Assert.Equal(common, w.CommonMonster);
        }

        // 4 把特殊机制武器必须带明确提示说明
        foreach (string specialName in new[] { "图莱杜拉的回忆", "猎人之径", "松籁响起之时", "流浪乐章" })
        {
            var w = WeaponMaterialCatalog.TryMatchWeapon(specialName);
            Assert.NotNull(w);
            Assert.False(string.IsNullOrWhiteSpace(w!.SpecialNote), $"{specialName} 应包含 SpecialNote 提示");
        }
    }

    // ==================== 4. D02 全量 8 位修正角色材料真值回归 ====================
    [Fact]
    public void D02_CharacterCatalog_All8CorrectedCharactersMatchTruth()
    {
        var expected8 = new (string Name, string Specialty, string Monster)[]
        {
            ("希格雯", "海露花", "原海异种"),
            ("伊安珊", "琉鳞石", "部族龙形武士"),
            ("伊涅芙", "微光角菌", "部族龙形武士"),
            ("尼可", "松珀香", "愚人众特辖队"),
            ("叶洛亚", "松珀香", "巡陆艇"),
            ("木偶", "子探测单元", "巡陆艇"),
            ("薇斯纳", "金蕨", "肌生晶石的妖精"),
            ("奥黛塔", "霜仙花", "肌生晶石的妖精"),
        };

        foreach (var (name, spec, monster) in expected8)
        {
            var c = CharacterMaterialCatalog.TryMatchCharacter(name);
            Assert.NotNull(c);
            Assert.Equal(spec, c!.Specialty);
            Assert.Equal(monster, c.MonsterDrop);
        }
    }

    // ==================== 5. D03 字形、4 新秘境日历、跨区服 UTC 04:00 换日与限时全开 ====================
    [Fact]
    public void D03_KnowledgeGraph_TyposFixed_FourNewDomains_ServerRegionDay_AndAllOpen()
    {
        // 字形修正 + 旧错字兼容
        Assert.Contains(GenshinKnowledgeGraph.BookSchedules, b => b.MaterialBook == "焚燔");
        Assert.DoesNotContain(GenshinKnowledgeGraph.BookSchedules, b => b.MaterialBook == "焚播");
        Assert.Equal("蕴火的幽墟", GenshinKnowledgeGraph.ResolveDomain("焚燔").Entry?.DomainName);
        Assert.Equal("蕴火的幽墟", GenshinKnowledgeGraph.ResolveDomain("焚播").Entry?.DomainName);
        Assert.Equal("菫色之庭", GenshinKnowledgeGraph.ResolveDomain("浮世").Entry?.DomainName);

        // 4 个新增秘境（天赋 + 武器 + 圣遗物）全量入账
        Assert.Equal("无光的深都", GenshinKnowledgeGraph.ResolveDomain("月光").Entry?.DomainName);
        Assert.Equal("无光的深都", GenshinKnowledgeGraph.ResolveDomain("乐园").Entry?.DomainName);
        Assert.Equal("无光的深都", GenshinKnowledgeGraph.ResolveDomain("浪迹").Entry?.DomainName);
        Assert.Equal("失落的月庭", GenshinKnowledgeGraph.ResolveDomain("奇巧秘器").Entry?.DomainName);
        Assert.Equal("失落的月庭", GenshinKnowledgeGraph.ResolveDomain("长夜燧火").Entry?.DomainName);
        Assert.Equal("失落的月庭", GenshinKnowledgeGraph.ResolveDomain("终北遗嗣").Entry?.DomainName);
        Assert.Equal("荒坠的圣迹", GenshinKnowledgeGraph.ResolveDomain("荒坠的圣迹").Entry?.DomainName);
        Assert.Equal("妄念的创痕", GenshinKnowledgeGraph.ResolveDomain("妄念的创痕").Entry?.DomainName);

        // 跨区服 04:00 换日：2026-04-06 20:30 UTC
        // 国服 UTC+8 = 2026-04-07 04:30 -> 游戏日已跨入周二 (2026-04-07)
        // 美服 UTC-5 = 2026-04-06 15:30 -> 游戏日仍在周一 (2026-04-06)
        var utcMoment = new DateTime(2026, 4, 6, 20, 30, 0, DateTimeKind.Utc);
        var cnDay = GenshinKnowledgeGraph.ComputeServerGameDay("CN", utcMoment);
        var naDay = GenshinKnowledgeGraph.ComputeServerGameDay("NA", utcMoment);
        Assert.Equal(DayOfWeek.Tuesday, cnDay.DayOfWeek);
        Assert.Equal(DayOfWeek.Monday, naDay.DayOfWeek);

        // 限时全开开关生效
        string allOpenText = GenshinKnowledgeGraph.GetTodayOpenSummary(utcMoment, "CN", isAllDomainsOpenEvent: true);
        Assert.Contains("全开", allOpenText);
        var freeRes = GenshinKnowledgeGraph.ResolveDomain("自由", utcMoment, "CN", isAllDomainsOpenEvent: true);
        Assert.True(freeRes.IsOpenToday);
    }

    // ==================== 6. E03 脱敏 + F01 零文件 IO + F02/H02 统一版本与手机分页菜单 ====================
    [Fact]
    public void E03_F01_F02_H02_Sanitizer_Capabilities_AndPureNahidaCheck()
    {
        string raw = @"uid:100123456 路径 C:\Users\Alice\Games\BetterGI 密钥 sk-abcdef123456789012345678 DPAPI:v1:AAAA==";
        string sanitized = PrivacySanitizer.SanitizeForDiagnostics(raw);
        Assert.DoesNotContain("100123456", sanitized);
        Assert.DoesNotContain(@"C:\Users\Alice", sanitized);
        Assert.DoesNotContain("sk-abcdef", sanitized);
        Assert.DoesNotContain("DPAPI:v1:AAAA==", sanitized);

        // F01 Core 层纯内存判断草神扫码路线（零文件 IO）
        Assert.True(NahidaBagSyncAdvisor.RoutesContainNahidaCollect(new[] { "{\"actions\":[{\"action\":\"nahida_collect\"}]}" }));
        Assert.False(NahidaBagSyncAdvisor.RoutesContainNahidaCollect(new[] { "{\"actions\":[{\"action\":\"fight\"}]}" }));

        // F02 + H02 统一版本号与手机 3 页精简菜单
        string ver = AppMetadata.DisplayVersion;
        Assert.StartsWith("v3.3", ver);
        string p1 = CompanionCapabilities.BuildCompactMobileMenu(1);
        string p2 = CompanionCapabilities.BuildCompactMobileMenu(2);
        string p3 = CompanionCapabilities.BuildCompactMobileMenu(3);
        string full = CompanionCapabilities.BuildFullHelpGuide();
        Assert.Contains(ver, p1);
        Assert.Contains("第 1/3 页", p1);
        Assert.Contains("第 2/3 页", p2);
        Assert.Contains("第 3/3 页", p3);
        Assert.Contains(ver, full);
        Assert.True(p1.Split('\n').Length <= 15, "手机端单页菜单行数应控制在 15 行以内防刷屏");
    }
}
