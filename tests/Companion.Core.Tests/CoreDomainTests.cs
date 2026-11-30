using System;
using System.Collections.Generic;
using Companion.Core.Accounts;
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
}
