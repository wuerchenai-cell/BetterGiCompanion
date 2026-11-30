using System;
using System.Collections.Generic;
using Companion.Core.Accounts;
using Companion.Core.Knowledge;
using Companion.Core.Nlu;
using Companion.Core.Scheduling;
using Companion.Core.StateMachine;
using Xunit;

namespace Companion.Core.Tests;

/// <summary>
/// Layer 1 纯领域层全量单元测试：
/// 覆盖显式状态机、4 阶段 NLU 管道（含 30+ 真实口语、复合句与历史 Bug 陷阱语料）、冷却策略与角色材料守卫。
/// </summary>
public sealed class CoreDomainTests
{
    // ==================== 1. 显式有限状态机测试 ====================

    [Fact]
    public void StateReducer_StandbyReady_IsNotActivelyWorking_AndCanHotDispatch()
    {
        var phase = SessionStateReducer.ComputePhase(new SessionStateReducer.RawInputs(
            IsBgiRunning: true,
            IsSwitchingAccount: false,
            IsInNoAccountStandby: false,
            LogSaysPaused: false,
            LogSaysRunning: true,
            LogSaysStoppedByCancel: false,
            LogSaysSchedulerActive: true,
            LogSaysStandby: true,
            LogSaysGateStandby: false,
            RuntimeStateMode: "standby"));

        Assert.Equal(SessionRunPhase.StandbyReady, phase);

        var snap = new SessionSnapshot { IsBgiProcessRunning = true, Phase = phase };
        Assert.False(snap.IsActivelyWorking);
        Assert.True(snap.CanHotDispatchScheduler);
        Assert.False(snap.NeedsPauseDeadlockBreak);
    }

    [Fact]
    public void StateReducer_PausedTakesPrecedenceOverScheduler_RequiresDeadlockBreak()
    {
        var phase = SessionStateReducer.ComputePhase(new SessionStateReducer.RawInputs(
            IsBgiRunning: true,
            IsSwitchingAccount: false,
            IsInNoAccountStandby: false,
            LogSaysPaused: true,
            LogSaysRunning: true,
            LogSaysStoppedByCancel: false,
            LogSaysSchedulerActive: true,
            LogSaysStandby: false,
            LogSaysGateStandby: false,
            RuntimeStateMode: "running"));

        Assert.Equal(SessionRunPhase.Paused, phase);
        var snap = new SessionSnapshot { IsBgiProcessRunning = true, Phase = phase };
        Assert.True(snap.NeedsPauseDeadlockBreak);
        Assert.False(snap.IsActivelyWorking);
    }

    [Fact]
    public void StateReducer_SwitchingAccountAndNoAccountStandby_HaveHighestPriority()
    {
        var switching = SessionStateReducer.ComputePhase(new SessionStateReducer.RawInputs(
            true, true, false, false, true, false, true, false, false, "running"));
        Assert.Equal(SessionRunPhase.SwitchingAccount, switching);

        var noAcc = SessionStateReducer.ComputePhase(new SessionStateReducer.RawInputs(
            true, false, true, false, false, false, false, false, false, null));
        Assert.Equal(SessionRunPhase.NoAccountStandby, noAcc);

        var offline = SessionStateReducer.ComputePhase(new SessionStateReducer.RawInputs(
            false, false, false, false, true, false, true, false, false, "running"));
        Assert.Equal(SessionRunPhase.Offline, offline);
    }

    // ==================== 2. NLU 4 阶段自然语言管道测试（30+ 场景与陷阱全覆盖） ====================

    private static readonly string[] TestAliases = { "自己", "朋友", "大号", "小号" };

    [Theory]
    [InlineData("状态", IntentKind.Status)]
    [InlineData("截屏", IntentKind.Screenshot)]
    [InlineData("帮我看看现在画面", IntentKind.Screenshot)]
    [InlineData("暂停", IntentKind.Pause)]
    [InlineData("继续", IntentKind.Resume)]
    [InlineData("停止", IntentKind.Stop)]
    [InlineData("跑完这条就停", IntentKind.ArmPauseAfterCurrent)]
    [InlineData("下一段", IntentKind.SkipStage)]
    [InlineData("返回原任务", IntentKind.ResumeInterruptedStack)]
    [InlineData("撤回", IntentKind.UndoLastCommand)]
    [InlineData("清空队列", IntentKind.ClearQueue)]
    [InlineData("账号列表", IntentKind.ListAccounts)]
    [InlineData("空号待命", IntentKind.LogoutToNoAccountStandby)]
    [InlineData("我现在要玩游戏了", IntentKind.LogoutToNoAccountStandby)]
    [InlineData("我不玩了", IntentKind.EnterRestorePrimaryAccount)]
    [InlineData("换回我的号", IntentKind.EnterRestorePrimaryAccount)]
    [InlineData("现在用的是什么战斗方案", IntentKind.QueryCombatStrategy)]
    [InlineData("系统体检", IntentKind.RunHealthDiagnostics)]
    [InlineData("看看冷却", IntentKind.ListCooldowns)]
    [InlineData("重置冷却", IntentKind.ClearCooldown)]
    [InlineData("现在是谁的号", IntentKind.QueryAccountWho)]
    [InlineData("还要多久刷完", IntentKind.QueryEta)]
    [InlineData("启动一条龙", IntentKind.LaunchOneDragon)]
    public void NluPipeline_SingleIntents_ResolveAccurately(string input, IntentKind expected)
    {
        var report = IntentPipeline.Parse(input, TestAliases);
        Assert.Equal(expected, report.Primary.Kind);
    }

    [Fact]
    public void NluPipeline_SwitchAccountWithFarmAndPostPower_CompoundSentence()
    {
        var report = IntentPipeline.Parse("切号 朋友 刷 慕风蘑菇 30分钟，然后完后关机", TestAliases);
        Assert.Equal(2, report.Intents.Count);

        var first = report.Intents[0];
        Assert.Equal(IntentKind.SwitchAccount, first.Kind);
        Assert.Equal("朋友", first.Slots.PcTargetAccountQuery);
        Assert.Equal("慕风蘑菇", first.Slots.FarmTargetQuery);
        Assert.Equal(30, first.Slots.DurationMinutes);

        var second = report.Intents[1];
        Assert.Equal(IntentKind.SetPostPowerAction, second.Kind);
        Assert.Equal(PostCompletionPowerAction.Shutdown, second.Slots.PostPowerAction);
    }

    [Fact]
    public void NluPipeline_SwitchParty_ExtractsExactPartyName()
    {
        var report = IntentPipeline.Parse("帮我把队伍换成 妮露绽放队", TestAliases);
        Assert.Equal(IntentKind.SwitchParty, report.Primary.Kind);
        Assert.Equal("妮露绽放队", report.Primary.Slots.PartyName);
    }

    [Fact]
    public void NluPipeline_Bug15_Bug24_Bug26_RegressionTraps()
    {
        // Bug-24：刷完自动休眠/关机绝不误判为普通「停止」！
        var r1 = IntentPipeline.Parse("刷完休眠", TestAliases);
        Assert.Equal(IntentKind.SetPostPowerAction, r1.Primary.Kind);
        Assert.Equal(PostCompletionPowerAction.Hibernate, r1.Primary.Slots.PostPowerAction);

        var r2 = IntentPipeline.Parse("取消关机", TestAliases);
        Assert.Equal(IntentKind.SetPostPowerAction, r2.Primary.Kind);
        Assert.Equal(PostCompletionPowerAction.None, r2.Primary.Slots.PostPowerAction);

        // Bug-26：非确认态下不要把「好的/收到/1」乱执行
        var r3 = IntentPipeline.Parse("好的", TestAliases, hasFreshPendingContext: false);
        Assert.NotEqual(IntentKind.ConfirmPending, r3.Primary.Kind);

        var r4 = IntentPipeline.Parse("好的", TestAliases, hasFreshPendingContext: true);
        Assert.Equal(IntentKind.ConfirmPending, r4.Primary.Kind);

        // 冷却强刷确认
        var r5 = IntentPipeline.Parse("强刷", TestAliases, hasFreshPendingContext: true, hasPendingCooldownConfirm: true);
        Assert.Equal(IntentKind.ConfirmPending, r5.Primary.Kind);

        // 删除排队第 2 个 -> 0-based index = 1
        var r6 = IntentPipeline.Parse("删掉第2个排队", TestAliases);
        Assert.Equal(IntentKind.RemoveQueueAt, r6.Primary.Kind);
        Assert.Equal(1, r6.Primary.Slots.QueueRemoveIndex);

        // 定时暂停分钟提取
        var r7 = IntentPipeline.Parse("45分钟后停", TestAliases);
        Assert.Equal(IntentKind.SetTimerPause, r7.Primary.Kind);
        Assert.Equal(45, r7.Primary.Slots.TimerPauseMinutes);
    }

    [Fact]
    public void NluPipeline_FarmInterruptAndEnqueue_ExtractDurationAndCount()
    {
        var r1 = IntentPipeline.Parse("先插队刷 植绒草 25分钟", TestAliases);
        Assert.Equal(IntentKind.FarmInterrupt, r1.Primary.Kind);
        Assert.Equal("植绒草", r1.Primary.Slots.FarmTargetQuery);
        Assert.Equal(25, r1.Primary.Slots.DurationMinutes);

        var r2 = IntentPipeline.Parse("排队刷 钩钩果 20个", TestAliases);
        Assert.Equal(IntentKind.FarmEnqueue, r2.Primary.Kind);
        Assert.Equal("钩钩果", r2.Primary.Slots.FarmTargetQuery);
        Assert.Equal(20, r2.Primary.Slots.TargetCount);

        var r3 = IntentPipeline.Parse("自动秘境", TestAliases);
        Assert.Equal(IntentKind.FarmStart, r3.Primary.Kind);
        Assert.Equal("AutoDomain", r3.Primary.Slots.SoloTaskName);
    }

    // ==================== 3. 冷却策略与角色外号守卫测试 ====================

    [Fact]
    public void CooldownPolicy_Computes48hSpecialty_72hOre_And4AmDailyRefresh()
    {
        var doneAt = new DateTime(2026, 11, 26, 10, 0, 0);

        var specReady = CooldownPolicy.ComputeNextRefreshTime(doneAt, "特产", "慕风蘑菇");
        Assert.Equal(doneAt.AddHours(48), specReady);

        var oreReady = CooldownPolicy.ComputeNextRefreshTime(doneAt, "矿物", "萃凝晶");
        Assert.Equal(doneAt.AddHours(72), oreReady);

        var starSilverReady = CooldownPolicy.ComputeNextRefreshTime(doneAt, "", "星银矿石");
        Assert.Equal(doneAt.AddHours(72), starSilverReady);

        var mobReady = CooldownPolicy.ComputeNextRefreshTime(doneAt, "怪物", "遗迹守卫");
        Assert.Equal(new DateTime(2026, 11, 27, 4, 0, 0), mobReady);
    }

    [Fact]
    public void CharacterCatalog_Bug16_ShortAliasRequiresCultivationContext()
    {
        // 没有养成前缀时，单字/短外号「影」不应被宽松误判为雷电将军
        var strictMiss = CharacterMaterialCatalog.TryMatchCharacter("影", allowLooseAlias: false);
        Assert.Null(strictMiss);

        // 开启养成上下文时可正确识别
        var looseHit = CharacterMaterialCatalog.TryMatchCharacter("雷神", allowLooseAlias: true);
        Assert.NotNull(looseHit);
        Assert.Equal("雷电将军", looseHit!.Name);
    }

    // ==================== 4. 建项至今全部历史 NLU 陷阱与新抓高危 Bug 锁死测试 ====================

    [Fact]
    public void NluPipeline_FullHistoricalAuditRegression_Bug12_15_24_25_26_27_32_AndForMeTrap()
    {
        // 本轮新抓 P1 高危：口语「给我刷植绒草」绝不能把「给我」误解析成换号「自己」！
        var forMe = IntentPipeline.Parse("给我刷植绒草", TestAliases);
        Assert.Equal(IntentKind.FarmStart, forMe.Primary.Kind);
        Assert.Null(forMe.Primary.Slots.PcTargetAccountQuery);
        Assert.Equal("植绒草", forMe.Primary.Slots.FarmTargetQuery);

        // 明确「给朋友刷植绒草」才是切到朋友号并刷植绒草
        var forFriend = IntentPipeline.Parse("给朋友刷植绒草", TestAliases);
        Assert.Equal(IntentKind.SwitchAccount, forFriend.Primary.Kind);
        Assert.Equal("朋友", forFriend.Primary.Slots.PcTargetAccountQuery);
        Assert.Equal("植绒草", forFriend.Primary.Slots.FarmTargetQuery);

        // Bug-12 & Bug-27：早上 07:00 说「明天8点停」必须落在次日 08:00（距今 25 小时），绝不落在今天 08:00！
        var morningNow = new DateTime(2026, 11, 27, 7, 0, 0);
        var tmr = IntentPipeline.Parse("明天8点停", TestAliases, nowOverride: morningNow);
        Assert.Equal(IntentKind.SetTimerPause, tmr.Primary.Kind);
        Assert.Equal(new DateTime(2026, 11, 28, 8, 0, 0), tmr.Primary.Slots.StopAtClockTime);
        Assert.Equal(25 * 60, tmr.Primary.Slots.TimerPauseMinutes);

        // Bug-15 & Bug-25：「我要玩自己」「我要上朋友号」一律安全走空号待命，绝不抢号顶号！
        var playSelf = IntentPipeline.Parse("我要玩自己", TestAliases);
        Assert.Equal(IntentKind.LogoutToNoAccountStandby, playSelf.Primary.Kind);
        var playFriend = IntentPipeline.Parse("我要上朋友号", TestAliases);
        Assert.Equal(IntentKind.LogoutToNoAccountStandby, playFriend.Primary.Kind);

        // Bug-24：「空号是什么意思」不关游戏；「不要刷植绒草」不开刷！
        var askEmpty = IntentPipeline.Parse("空号是什么意思", TestAliases);
        Assert.Equal(IntentKind.Unknown, askEmpty.Primary.Kind);
        var dontFarm = IntentPipeline.Parse("不要刷植绒草", TestAliases);
        Assert.NotEqual(IntentKind.FarmStart, dontFarm.Primary.Kind);

        // Bug-26 & Bug-27：「切到植绒草」不当换号；「换队 一点红」保留「一点红」不改写成「1点红」！
        var switchMat = IntentPipeline.Parse("切到植绒草", TestAliases);
        Assert.NotEqual(IntentKind.SwitchAccount, switchMat.Primary.Kind);
        var partyRed = IntentPipeline.Parse("换队 一点红", TestAliases);
        Assert.Equal(IntentKind.SwitchParty, partyRed.Primary.Kind);
        Assert.Equal("一点红", partyRed.Primary.Slots.PartyName);

        // Bug-32：有冷却待确认时发「继续刷」依然是恢复暂停，绝不绕过冷却！
        var resumeSafe = IntentPipeline.Parse("继续刷", TestAliases, hasFreshPendingContext: true, hasPendingCooldownConfirm: true);
        Assert.Equal(IntentKind.Resume, resumeSafe.Primary.Kind);
    }

    [Fact]
    public void CharacterBuild_SnezhnayaAndNodKraiCharacters_AndUnlistedFallback()
    {
        // 1. 「养阿罗夏」「养 阿罗夏」「阿罗夏突破」精确匹配至冬角色阿罗夏 -> 植绒草 + 异种合成魔兽！
        var r1 = IntentPipeline.Parse("养阿罗夏", TestAliases);
        Assert.Equal(IntentKind.QueryCharacterBuild, r1.Primary.Kind);
        Assert.Equal("阿罗夏", r1.Primary.Slots.FarmTargetQuery);

        var r2 = IntentPipeline.Parse("养 阿罗夏", TestAliases);
        Assert.Equal(IntentKind.QueryCharacterBuild, r2.Primary.Kind);
        Assert.Equal("阿罗夏", r2.Primary.Slots.FarmTargetQuery);

        var prof = CharacterMaterialCatalog.TryMatchCharacter("阿罗夏");
        Assert.NotNull(prof);
        Assert.Equal("植绒草", prof!.Specialty);
        Assert.Equal("异种合成魔兽", prof.MonsterDrop);

        // 2. 其他至冬/挪德卡莱新角色均准确收录且角色列表无重复条目
        Assert.Equal("金蕨", CharacterMaterialCatalog.TryMatchCharacter("薇斯纳")?.Specialty);
        Assert.Equal("析晶褶伞", CharacterMaterialCatalog.TryMatchCharacter("米提亚")?.Specialty);
        Assert.Equal("霜仙花", CharacterMaterialCatalog.TryMatchCharacter("沃雅妮莎")?.Specialty);
        Assert.Equal("月落银", CharacterMaterialCatalog.TryMatchCharacter("奈芙尔")?.Specialty);
        Assert.Equal("冬凌草", CharacterMaterialCatalog.TryMatchCharacter("少女")?.Specialty);

        var dupNames = CharacterMaterialCatalog.All
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        Assert.Empty(dupNames);

        // 3. 未来未收录的新角色发「养 某某新角色」不再报 Unknown，而是进入 QueryCharacterBuild 给出友好指引！
        var unlisted = IntentPipeline.Parse("养 冰之女皇", TestAliases);
        Assert.Equal(IntentKind.QueryCharacterBuild, unlisted.Primary.Kind);
        Assert.Equal("冰之女皇", unlisted.Primary.Slots.FarmTargetQuery);
    }

    [Fact]
    public void SwitchParty_PunctuationAndQuotes_AreCleanlySanitized()
    {
        foreach (string input in new[]
        {
            "换队，妮露绽放队",
            "换队：妮露绽放队",
            "换队, 妮露绽放队！",
            "换队「妮露绽放队」",
            "切队到：妮露绽放队",
            "把队伍换成：妮露绽放队吧"
        })
        {
            var r = IntentPipeline.Parse(input, TestAliases);
            Assert.Equal(IntentKind.SwitchParty, r.Primary.Kind);
            Assert.Equal("妮露绽放队", r.Primary.Slots.PartyName);
        }

        Assert.Equal("一点红", SlotExtractor.SanitizePartyName("，一点红！"));
    }

    [Fact]
    public void SmartQqNlu_MultiTargets_DirectCharBuild_Browse_AndAutoReport()
    {
        // 1. 「指令集」「口令」「用法」均命中菜单
        foreach (string w in new[] { "指令集", "口令", "用法", "命令" })
            Assert.Equal(IntentKind.Menu, IntentPipeline.Parse(w, TestAliases).Primary.Kind);

        // 2. 一句多目标连刷（含独立限时/限量）
        var multi = IntentPipeline.Parse("先刷 水晶块 30分钟，再刷 植绒草 50个", TestAliases);
        Assert.Equal(IntentKind.FarmStart, multi.Primary.Kind);
        Assert.Equal(2, multi.Slots.MultiFarmTargets.Count);
        Assert.Equal("水晶块", multi.Slots.MultiFarmTargets[0].TargetQuery);
        Assert.Equal(30, multi.Slots.MultiFarmTargets[0].DurationMinutes);
        Assert.Equal("植绒草", multi.Slots.MultiFarmTargets[1].TargetQuery);
        Assert.Equal(50, multi.Slots.MultiFarmTargets[1].TargetCount);

        var andMulti = IntentPipeline.Parse("刷 慕风蘑菇 和 风车菊", TestAliases);
        Assert.Equal(IntentKind.FarmStart, andMulti.Primary.Kind);
        Assert.Equal(2, andMulti.Slots.MultiFarmTargets.Count);
        Assert.Equal("慕风蘑菇", andMulti.Slots.MultiFarmTargets[0].TargetQuery);
        Assert.Equal("风车菊", andMulti.Slots.MultiFarmTargets[1].TargetQuery);

        // 3. 「直接养 阿罗夏」一步直达标志
        var directBuild = IntentPipeline.Parse("直接养 阿罗夏", TestAliases);
        Assert.Equal(IntentKind.QueryCharacterBuild, directBuild.Primary.Kind);
        Assert.Equal("阿罗夏", directBuild.Slots.FarmTargetQuery);
        Assert.True(directBuild.Slots.AutoExecuteCharacterBuild);

        // 4. 浏览目录与定时播报
        var browse = IntentPipeline.Parse("列出 特产", TestAliases);
        Assert.Equal(IntentKind.BrowseCatalog, browse.Primary.Kind);
        Assert.Equal("特产", browse.Slots.FarmTargetQuery);

        var repOn = IntentPipeline.Parse("每25分钟汇报", TestAliases);
        Assert.Equal(IntentKind.SetAutoReport, repOn.Primary.Kind);
        Assert.Equal(25, repOn.Slots.AutoReportIntervalMinutes);

        var repOff = IntentPipeline.Parse("关闭定时汇报", TestAliases);
        Assert.Equal(IntentKind.SetAutoReport, repOff.Primary.Kind);
        Assert.Equal(0, repOff.Slots.AutoReportIntervalMinutes);
    }

    [Fact]
    public void V3_KnowledgeGraph_FuzzyMatcher_SixScenarioParties_AndNewIntents()
    {
        // 1. 混合中文模糊纠错（同音 + 编辑距离 + Bigram）
        Assert.True(Companion.Core.Knowledge.ChineseFuzzyMatcher.ComputeSimilarity("红林净土", "虹灵的净土") >= 0.65);
        Assert.True(Companion.Core.Knowledge.ChineseFuzzyMatcher.ComputeSimilarity("木峰磨姑", "慕风蘑菇") >= 0.70);

        // 2. 原神领域知识图谱：圣遗物俗称 + 天赋书星期轮换日历（含凌晨 4 点换日）+ 首领 + 地脉
        var (arlecDomain, _, _, _) = Companion.Core.Knowledge.GenshinKnowledgeGraph.ResolveDomain("仆人圣遗物");
        Assert.NotNull(arlecDomain);
        Assert.Equal("褪色的剧场", arlecDomain!.DomainName);

        var (monDomain, _, monOpen, _) = Companion.Core.Knowledge.GenshinKnowledgeGraph.ResolveDomain("公平", new DateTime(2026, 11, 30, 12, 0, 0)); // 周一中午
        Assert.NotNull(monDomain);
        Assert.True(monOpen);

        var (_, _, tueOpen, _) = Companion.Core.Knowledge.GenshinKnowledgeGraph.ResolveDomain("公平", new DateTime(2026, 12, 1, 12, 0, 0)); // 周二中午
        Assert.False(tueOpen);

        var (_, sunIdx, sunOpen, _) = Companion.Core.Knowledge.GenshinKnowledgeGraph.ResolveDomain("公平", new DateTime(2026, 12, 6, 12, 0, 0)); // 周日中午
        Assert.True(sunOpen);
        Assert.Equal(1, sunIdx);

        Assert.Equal("水形幻人", Companion.Core.Knowledge.GenshinKnowledgeGraph.ResolveBoss("水形幻人")?.BossName);
        Assert.Equal("藏金之花", Companion.Core.Knowledge.GenshinKnowledgeGraph.ResolveLeyLine("摩拉花")?.LeyLineType);
        Assert.Equal("启示之花", Companion.Core.Knowledge.GenshinKnowledgeGraph.ResolveLeyLine("经验花")?.LeyLineType);

        // 3. 分账号 6 场景队伍优雅继承链（秘境留空继承战斗队，首领留空继承秘境/战斗队，地脉自动带好感队）
        var pref = new Companion.Core.Contracts.AccountFarmPreference
        {
            MiningPartyName = "钟离挖矿队",
            CombatPartyName = "妮露绽放队",
            GatherPartyName = "草神采集队",
            DomainPartyName = "雷九万班",
            FriendshipPartyName = "好感蹭经验队"
        };
        var plan = new FarmPlan
        {
            Stages = new()
            {
                new FarmStage { TaskKind = FarmTaskKinds.AutoDomain, GroupName = "虹灵的净土", DomainName = "虹灵的净土" },
                new FarmStage { TaskKind = FarmTaskKinds.AutoBoss, GroupName = "水形幻人", BossName = "水形幻人" },
                new FarmStage { TaskKind = FarmTaskKinds.AutoLeyLine, GroupName = "地脉·摩拉", LeyLineType = "藏金之花" }
            }
        };
        StagePartyResolver.ApplyDefaultParties(plan, pref);
        Assert.Equal("雷九万班", plan.Stages[0].PartyName);
        Assert.Equal("雷九万班", plan.Stages[1].PartyName); // BossPartyName 留空自动继承 DomainPartyName
        Assert.Equal("妮露绽放队", plan.Stages[2].PartyName);
        Assert.Equal("好感蹭经验队", plan.Stages[2].FriendshipPartyName);

        // 4. v3.0.0 新指令解析（次数/把数、今日秘境、历练点、幽境危战、全号巡航叠加关机）
        var domCmd = IntentPipeline.Parse("打 4 把 虹灵的净土", TestAliases);
        Assert.Equal(IntentKind.FarmStart, domCmd.Primary.Kind);
        Assert.Equal(4, domCmd.Slots.TargetCount);
        Assert.Equal("虹灵的净土", domCmd.Slots.FarmTargetQuery);

        Assert.Equal(IntentKind.QueryTodayDomains, IntentPipeline.Parse("今日秘境", TestAliases).Primary.Kind);
        Assert.Equal(IntentKind.ClaimDailyRewards, IntentPipeline.Parse("领历练点", TestAliases).Primary.Kind);
        Assert.Equal(IntentKind.RunAutoStygian, IntentPipeline.Parse("打幽境危战", TestAliases).Primary.Kind);
        Assert.Equal(IntentKind.CancelMultiAccountAutopilot, IntentPipeline.Parse("取消巡航", TestAliases).Primary.Kind);

        var apCmd = IntentPipeline.Parse("全号清日常完后关机", TestAliases);
        Assert.Equal(IntentKind.StartMultiAccountAutopilot, apCmd.Primary.Kind);
        Assert.Equal(PostCompletionPowerAction.Shutdown, apCmd.Slots.PostPowerAction);
    }

    [Fact]
    public void V301_OrthogonalScheduleModes_EnqueueInterruptReplace_AcrossAllIntents()
    {
        // 1. 「排队养仆人」「排队 养 仆人」「刷完这个去养仆人」均精准解析为角色养成 + 排队模式 + 直接执行
        foreach (string phrase in new[] { "排队养仆人", "排队 养 仆人", "刷完这个去养仆人", "稍后养仆人" })
        {
            var r = IntentPipeline.Parse(phrase, TestAliases);
            Assert.Equal(IntentKind.QueryCharacterBuild, r.Primary.Kind);
            Assert.Equal(DispatchScheduleMode.Enqueue, r.Slots.ScheduleMode);
            Assert.True(r.Slots.AutoExecuteCharacterBuild);
            Assert.Equal("阿蕾奇诺", r.Slots.FarmTargetQuery);
        }

        // 2. 「插队 养 阿罗夏」
        var intChar = IntentPipeline.Parse("插队 养 阿罗夏", TestAliases);
        Assert.Equal(IntentKind.QueryCharacterBuild, intChar.Primary.Kind);
        Assert.Equal(DispatchScheduleMode.Interrupt, intChar.Slots.ScheduleMode);
        Assert.True(intChar.Slots.AutoExecuteCharacterBuild);
        Assert.Equal("阿罗夏", intChar.Slots.FarmTargetQuery);

        // 3. 「排队 领历练点」「排队 打 4 把 虹灵的净土」「改刷 慕风蘑菇」
        var enqClaim = IntentPipeline.Parse("排队 领历练点", TestAliases);
        Assert.Equal(IntentKind.ClaimDailyRewards, enqClaim.Primary.Kind);
        Assert.Equal(DispatchScheduleMode.Enqueue, enqClaim.Slots.ScheduleMode);

        var enqDom = IntentPipeline.Parse("排队 打 4 把 虹灵的净土", TestAliases);
        Assert.Equal(IntentKind.FarmEnqueue, enqDom.Primary.Kind);
        Assert.Equal(DispatchScheduleMode.Enqueue, enqDom.Slots.ScheduleMode);
        Assert.Equal(4, enqDom.Slots.TargetCount);
        Assert.Equal("虹灵的净土", enqDom.Slots.FarmTargetQuery);

        var repFarm = IntentPipeline.Parse("改刷 慕风蘑菇", TestAliases);
        Assert.Equal(IntentKind.FarmStart, repFarm.Primary.Kind);
        Assert.Equal(DispatchScheduleMode.ForceReplace, repFarm.Slots.ScheduleMode);
        Assert.Equal("慕风蘑菇", repFarm.Slots.FarmTargetQuery);

        // 4. 上下文待确认时回复「排队 / 插队 / 替换」
        var cEnq = IntentPipeline.Parse("排队", TestAliases, hasFreshPendingContext: true);
        Assert.Equal(IntentKind.ConfirmPending, cEnq.Primary.Kind);
        Assert.Equal(DispatchScheduleMode.Enqueue, cEnq.Slots.ScheduleMode);

        var cInt = IntentPipeline.Parse("插队", TestAliases, hasFreshPendingContext: true);
        Assert.Equal(IntentKind.ConfirmPending, cInt.Primary.Kind);
        Assert.Equal(DispatchScheduleMode.Interrupt, cInt.Slots.ScheduleMode);

        var cRep = IntentPipeline.Parse("替换", TestAliases, hasFreshPendingContext: true);
        Assert.Equal(IntentKind.ConfirmPending, cRep.Primary.Kind);
        Assert.Equal(DispatchScheduleMode.ForceReplace, cRep.Slots.ScheduleMode);

        // 5. 「刷完关机」绝不被误吞为排队前缀
        var pwr = IntentPipeline.Parse("刷完关机", TestAliases);
        Assert.Equal(IntentKind.SetPostPowerAction, pwr.Primary.Kind);
        Assert.Equal(PostCompletionPowerAction.Shutdown, pwr.Slots.PostPowerAction);
    }

    [Fact]
    public void V310_WeaponCatalog_WeaponDomainCalendar_AndOrthogonalIntents()
    {
        // 1. 武器突破秘境星期轮换日历（含凌晨 4 点换日 + 周日精准序号 1/2/3）
        var wedNoon = new DateTime(2026, 12, 2, 12, 0, 0); // 周三
        var monNoon = new DateTime(2026, 11, 30, 12, 0, 0); // 周一
        var sunNoon = new DateTime(2026, 12, 6, 12, 0, 0); // 周日
        var thuEarly = new DateTime(2026, 12, 3, 2, 30, 0); // 周四凌晨 2:30 -> 原神仍算周三！

        var (wDomOpen, _, isOpenWed, _) = GenshinKnowledgeGraph.ResolveDomain("无垢之海", wedNoon);
        Assert.NotNull(wDomOpen);
        Assert.Equal("深潮的余响", wDomOpen!.DomainName);
        Assert.True(isOpenWed);

        var (_, _, isOpenEarly, _) = GenshinKnowledgeGraph.ResolveDomain("无垢之海", thuEarly);
        Assert.True(isOpenEarly); // 凌晨 4 点前算周三，无垢之海依然开放！

        var (_, _, isOpenMon, monNote) = GenshinKnowledgeGraph.ResolveDomain("无垢之海", monNoon);
        Assert.False(isOpenMon);
        Assert.Contains("周三/周六/周日", monNote);

        var (_, sunIdxSea, isOpenSun, _) = GenshinKnowledgeGraph.ResolveDomain("无垢之海", sunNoon);
        Assert.True(isOpenSun);
        Assert.Equal(3, sunIdxSea);

        var (wInazuma, sunIdxInazuma, _, _) = GenshinKnowledgeGraph.ResolveDomain("远海夷地", sunNoon);
        Assert.NotNull(wInazuma);
        Assert.Equal("砂流之庭", wInazuma!.DomainName);
        Assert.Equal(1, sunIdxInazuma);

        string summaryWed = GenshinKnowledgeGraph.GetTodayOpenSummary(wedNoon);
        Assert.Contains("无垢之海", summaryWed);
        Assert.Contains("武器材料", summaryWed);

        // 2. 武器 vs 角色严格消歧 + 正交调度时机（绝不把「养 仆人专武」误认成养角色仆人！）
        var rWeaponQuery = IntentPipeline.Parse("养 仆人专武", TestAliases);
        Assert.Equal(IntentKind.QueryWeaponBuild, rWeaponQuery.Primary.Kind);
        Assert.Equal("赤月之形", rWeaponQuery.Slots.FarmTargetQuery);
        Assert.False(rWeaponQuery.Slots.AutoExecuteCharacterBuild);

        var rCharStillWorks = IntentPipeline.Parse("养 仆人", TestAliases);
        Assert.Equal(IntentKind.QueryCharacterBuild, rCharStillWorks.Primary.Kind);
        Assert.Equal("阿蕾奇诺", rCharStillWorks.Slots.FarmTargetQuery);

        foreach (string phrase in new[] { "排队养仆人专武", "排队 养 赤月之形", "刷完这个去养仆人专武" })
        {
            var rq = IntentPipeline.Parse(phrase, TestAliases);
            Assert.Equal(IntentKind.QueryWeaponBuild, rq.Primary.Kind);
            Assert.Equal(DispatchScheduleMode.Enqueue, rq.Slots.ScheduleMode);
            Assert.True(rq.Slots.AutoExecuteCharacterBuild);
            Assert.Equal("赤月之形", rq.Slots.FarmTargetQuery);
        }

        var rIntMist = IntentPipeline.Parse("插队 养 雾切", TestAliases);
        Assert.Equal(IntentKind.QueryWeaponBuild, rIntMist.Primary.Kind);
        Assert.Equal(DispatchScheduleMode.Interrupt, rIntMist.Slots.ScheduleMode);
        Assert.True(rIntMist.Slots.AutoExecuteCharacterBuild);
        Assert.Equal("雾切之回光", rIntMist.Slots.FarmTargetQuery);

        var rDirectHoma = IntentPipeline.Parse("直接养 护摩", TestAliases);
        Assert.Equal(IntentKind.QueryWeaponBuild, rDirectHoma.Primary.Kind);
        Assert.True(rDirectHoma.Slots.AutoExecuteCharacterBuild);
        Assert.Equal("护摩之杖", rDirectHoma.Slots.FarmTargetQuery);

        var rEnhanceCatch = IntentPipeline.Parse("强化 鱼叉", TestAliases);
        Assert.Equal(IntentKind.QueryWeaponBuild, rEnhanceCatch.Primary.Kind);
        Assert.Equal("渔获", rEnhanceCatch.Slots.FarmTargetQuery);

        Assert.Equal(IntentKind.QueryTodayDomains, IntentPipeline.Parse("今日武器本", TestAliases).Primary.Kind);
        Assert.Equal(IntentKind.BrowseCatalog, IntentPipeline.Parse("列出 武器", TestAliases).Primary.Kind);

        // 3. 武器素材反查
        var useGolem = WeaponMaterialCatalog.FindWeaponsUsingMaterial("魔像禁卫");
        Assert.Contains(useGolem, w => w.Name == "赤月之形");
    }

    [Fact]
    public void V311_SwitchAccountOrthogonalComposition_WithCharBuildWeaponBuildAndDomain()
    {
        // 1. 「换号 养阿罗夏」「换号养阿罗夏」「切号 朋友 养阿罗夏」「切朋友号 养 阿罗夏」全部一步精准解析！
        foreach (string p in new[] { "换号 养阿罗夏", "换号养阿罗夏", "换号 直接养 阿罗夏" })
        {
            var r = IntentPipeline.Parse(p, TestAliases);
            Assert.Equal(IntentKind.SwitchAccount, r.Primary.Kind);
            Assert.True(r.Slots.PcTargetSwitchOther);
            Assert.Equal("阿罗夏", r.Slots.SwitchAccountCharacterQuery);
        }

        foreach (string p in new[] { "切号 朋友 养阿罗夏", "切朋友号 养 阿罗夏", "给朋友号 养阿罗夏" })
        {
            var r = IntentPipeline.Parse(p, TestAliases);
            Assert.Equal(IntentKind.SwitchAccount, r.Primary.Kind);
            Assert.Equal("朋友", r.Slots.PcTargetAccountQuery);
            Assert.Equal("阿罗夏", r.Slots.SwitchAccountCharacterQuery);
        }

        // 2. 换号 + 养武器（「换号 养 仆人专武」「切朋友号 养雾切」）+ 叠加完后关机
        var rSwWp = IntentPipeline.Parse("换号 养 仆人专武 刷完关机", TestAliases);
        Assert.Equal(IntentKind.SwitchAccount, rSwWp.Primary.Kind);
        Assert.True(rSwWp.Slots.PcTargetSwitchOther);
        Assert.Equal("赤月之形", rSwWp.Slots.SwitchAccountWeaponQuery);
        Assert.Equal(PostCompletionPowerAction.Shutdown, rSwWp.Slots.PostPowerAction);

        var rFriendWp = IntentPipeline.Parse("切朋友号 养雾切", TestAliases);
        Assert.Equal(IntentKind.SwitchAccount, rFriendWp.Primary.Kind);
        Assert.Equal("朋友", rFriendWp.Slots.PcTargetAccountQuery);
        Assert.Equal("雾切之回光", rFriendWp.Slots.SwitchAccountWeaponQuery);

        // 3. 换号 + 秘境 / 普通材料
        var rSwDom = IntentPipeline.Parse("换号 刷 虹灵的净土 4次", TestAliases);
        Assert.Equal(IntentKind.SwitchAccount, rSwDom.Primary.Kind);
        Assert.True(rSwDom.Slots.PcTargetSwitchOther);
        Assert.Equal("虹灵的净土", rSwDom.Slots.FarmTargetQuery);
        Assert.Equal(4, rSwDom.Slots.TargetCount);

        // 4. 红线回归守卫：纯「换号」「我要上朋友号」「给我刷植绒草」绝不误判！
        var rPureSw = IntentPipeline.Parse("换号", TestAliases);
        Assert.Equal(IntentKind.SwitchAccount, rPureSw.Primary.Kind);
        Assert.True(rPureSw.Slots.PcTargetSwitchOther);
        Assert.Null(rPureSw.Slots.SwitchAccountActionText);

        var rSelfPlay = IntentPipeline.Parse("我要上朋友号", TestAliases);
        Assert.Equal(IntentKind.LogoutToNoAccountStandby, rSelfPlay.Primary.Kind);

        var rForMe = IntentPipeline.Parse("给我刷植绒草", TestAliases);
        Assert.Equal(IntentKind.FarmStart, rForMe.Primary.Kind);
        Assert.Null(rForMe.Slots.PcTargetAccountQuery);
    }

    [Fact]
    public void V320_QueryQueueIntents_AndEffectiveUpcomingGroups()
    {
        // 1. 各类查排队口语均精准识别为 QueryQueue
        foreach (string phrase in new[] { "队列", "查排队", "查队列", "排队状态", "排队列表", "后面刷什么", "还有什么任务", "排队" })
        {
            var r = IntentPipeline.Parse(phrase, TestAliases, hasFreshPendingContext: false);
            Assert.Equal(IntentKind.QueryQueue, r.Primary.Kind);
        }

        // 2. 有待确认上下文时发「排队」仍走防冲撞排队确认（绝不误改成查队列）
        var rConfirm = IntentPipeline.Parse("排队", TestAliases, hasFreshPendingContext: true);
        Assert.Equal(IntentKind.ConfirmPending, rConfirm.Primary.Kind);
        Assert.Equal(DispatchScheduleMode.Enqueue, rConfirm.Slots.ScheduleMode);

        // 3. EffectiveUpcomingGroups 0 延迟融合已入队与待生效热命令
        var snap = new SessionSnapshot
        {
            SchedulerQueuedGroups = new[] { "异种合成魔兽" },
            PendingEngineCommands = new[]
            {
                new PendingEngineCommand(101, "ENQUEUE", "排队接力：遗迹守卫", "17:25:00", new[] { "遗迹守卫" }),
                new PendingEngineCommand(102, "INTERRUPT", "插队优先：慕风蘑菇", "17:25:05", new[] { "慕风蘑菇" })
            }
        };
        var merged = snap.EffectiveUpcomingGroups;
        Assert.Equal(3, merged.Count);
        Assert.Contains("⚡慕风蘑菇 (待插队)", merged[0]);
        Assert.Equal("异种合成魔兽", merged[1]);
        Assert.Equal("遗迹守卫 (待生效)", merged[2]);
    }
}
