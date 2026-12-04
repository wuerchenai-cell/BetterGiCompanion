using System;
using System.Collections.Generic;
using Companion.Core.StateMachine;

namespace Companion.Core.Nlu;

public enum IntentKind
{
    Unknown = 0,
    Menu,
    Status,
    Screenshot,
    Pause,
    Resume,
    Stop,
    ArmPauseAfterCurrent,
    SkipStage,
    ResumeInterruptedStack,
    UndoLastCommand,
    SwitchParty,
    SetTimerPause,
    SetPostPowerAction,
    SetAutoReport,
    ListAccounts,
    SaveAccountAlias,
    LogoutToNoAccountStandby,
    EnterRestorePrimaryAccount,
    SwitchAccount,
    FarmStart,
    FarmInterrupt,
    FarmEnqueue,
    LaunchOneDragon,
    CheckInventory,
    QueryCharacterBuild,
    QueryWeaponBuild,
    QueryWhoUsesMaterial,
    ListCooldowns,
    ClearCooldown,
    QueryCombatStrategy,
    RunHealthDiagnostics,
    BrowseCatalog,
    QueryQueue,
    RemoveQueueAt,
    ClearQueue,
    QueryAccountWho,
    QueryEta,
    QuerySingleLootCount,
    ConfirmPending,
    CancelPending,
    SelectCandidateNumber,
    QueryTodayDomains,
    ClaimDailyRewards,
    RunAutoStygian,
    StartMultiAccountAutopilot,
    CancelMultiAccountAutopilot,
    /// <summary>查询最近一条或指定短号（#N）的可核验任务卡与目标完成度</summary>
    QueryRecentOperation,
    /// <summary>P0 授权门禁：仅咨询、评估影响、先出方案或等待用户点头确认（绝不自动写计划/排队/启动！）</summary>
    ConsultDelegationPlan,
    /// <summary>P1 中途改单：修改已有草案或已排班多段委托中的第 N 项参数（如“第二项只采 2 个，其他都按原来的”）</summary>
    ModifyDelegationStage,
    /// <summary>证据 5：首次私聊打招呼与新手第一步引导（如“你好，我第一次用”“我现在能干什么？”）</summary>
    GreetingOrOnboarding,
    /// <summary>证据 8：追问刚刚的改单是否已被引擎确认生效（如“改好了没？”“第二项改了吗？”）</summary>
    QueryModifyStatus,
    /// <summary>证据 9：约定某张单据完成后私聊发结果（如“做完把结果发给我”“只发这单”）</summary>
    SubscribeOperationResult,
    /// <summary>证据 9：基于原单未达成差额一键补采（如“补剩下 1 个”“补采差额”，绝不重刷已达标项）</summary>
    ResumeOperationShortfall,
    /// <summary>用户明确发出否定/禁止指令（如“不要全号清日常”“不要刷植绒草”“不要换号”），零写端口调用且绝不进入 AI 兜底</summary>
    NegatedAction
}

/// <summary>
/// E02 安全策略：AI 大模型翻译输出的执行权限白名单与高危拦截规则（单一数据源）。
/// 默认仅允许自动执行无副作用的只读查询；任何写操作、偏好修改与高危动作必须经主人独立上下文亲自确认；严禁模型自我确认。
/// </summary>
public static class AiExecutionPolicy
{
    public static bool IsForbiddenMetaIntent(IntentKind kind) =>
        kind is IntentKind.ConfirmPending
            or IntentKind.CancelPending
            or IntentKind.SelectCandidateNumber
            or IntentKind.NegatedAction
            or IntentKind.Unknown;

    public static bool IsReadOnlyAllowedForAi(ParsedIntent intent)
    {
        if (intent == null) return false;
        return intent.Kind switch
        {
            IntentKind.Status
            or IntentKind.Menu
            or IntentKind.Screenshot
            or IntentKind.ListAccounts
            or IntentKind.ListCooldowns
            or IntentKind.QueryCombatStrategy
            or IntentKind.RunHealthDiagnostics
            or IntentKind.BrowseCatalog
            or IntentKind.QueryQueue
            or IntentKind.QueryAccountWho
            or IntentKind.QueryEta
            or IntentKind.QuerySingleLootCount
            or IntentKind.QueryTodayDomains
            or IntentKind.QueryWhoUsesMaterial
            or IntentKind.QueryRecentOperation
            or IntentKind.ConsultDelegationPlan
            or IntentKind.GreetingOrOnboarding
            or IntentKind.QueryModifyStatus
            or IntentKind.SubscribeOperationResult => true,
            IntentKind.QueryCharacterBuild => !intent.Slots.AutoExecuteCharacterBuild && intent.Slots.ScheduleMode == DispatchScheduleMode.Default,
            IntentKind.QueryWeaponBuild => !intent.Slots.AutoExecuteCharacterBuild && intent.Slots.ScheduleMode == DispatchScheduleMode.Default,
            _ => false
        };
    }

    public static bool IsHighImpactIntent(IntentKind kind) =>
        kind is IntentKind.SwitchAccount
            or IntentKind.EnterRestorePrimaryAccount
            or IntentKind.LogoutToNoAccountStandby
            or IntentKind.StartMultiAccountAutopilot
            or IntentKind.SetPostPowerAction
            or IntentKind.ClearCooldown
            or IntentKind.Stop
            or IntentKind.ClearQueue
            or IntentKind.LaunchOneDragon;

    public static string DescribeRiskTag(IntentKind kind) =>
        IsHighImpactIntent(kind) ? "高风险" : "写操作";
}

/// <summary>
/// 调度执行时机模式（与具体业务意图正交解耦：支持「排队/插队/替换 × 养角色/秘境/地脉/首领/材料/历练点」任意组合！）
/// </summary>
public enum DispatchScheduleMode
{
    Default = 0,
    Enqueue = 1,
    Interrupt = 2,
    ForceReplace = 3
}

/// <summary>
/// 多目标连刷中的单个阶段槽位（如「先刷水晶块30分钟，再刷慕风蘑菇50个」）
/// </summary>
public sealed record FarmTargetSegment(string TargetQuery, int DurationMinutes = 0, int TargetCount = 0);

/// <summary>
/// 阶段 2 抽取出的结构化实体槽位（全部透明展示在主控台「指令沙盒」中，排查零黑盒）
/// </summary>
public sealed class ExtractedSlots
{
    public string RawInput { get; set; } = string.Empty;
    public string NormalizedText { get; set; } = string.Empty;
    /// <summary>正交抽取的调度执行时机（默认 / 排队接力 / 插队优先 / 强制替换）</summary>
    public DispatchScheduleMode ScheduleMode { get; set; } = DispatchScheduleMode.Default;
    /// <summary>剥离「排队/插队/替换/刷完这个再」等调度时机前缀后的核心业务文本</summary>
    public string CoreActionText { get; set; } = string.Empty;

    public bool IsConceptQuestion { get; set; }
    public bool HasNegationBeforeAction { get; set; }
    /// <summary>实机 Bug #7 守卫：长段反馈/吐槽/Bug 记录（如“第一个bug 第一次执行的时候不换队…”），严禁误触发刷图！</summary>
    public bool IsLongFeedbackOrNote { get; set; }
    /// <summary>P0 授权门禁：句子明确表达“先看看/替我想想/我点头再开始/等我到家自己点/我只是在问”，必须停在方案咨询，零副作用！</summary>
    public bool RequiresUserApproval { get; set; }
    /// <summary>P0 咨询评估标志：询问后果/可行性/给建议（如“会不会打断电脑上的事”“看看今天能做什么”）</summary>
    public bool IsAdvisoryOrConsultation { get; set; }
    /// <summary>委托边界约束：明确要求“别换号/不换号”</summary>
    public bool ConstraintNoAccountSwitch { get; set; }
    /// <summary>委托边界约束：明确要求“别打断现在这趟/不打断当前任务”</summary>
    public bool ConstraintDoNotInterruptCurrent { get; set; }
    /// <summary>条件存量诉求（如“有没有 8 个，够了就不用出门，不够再采”），应按 TargetStock 处理而非当查背包物品名</summary>
    public bool IsConditionalStockCheck { get; set; }
    /// <summary>P1 中途改单：要修改的阶段 1-based 序号（如“第二项”=2）</summary>
    public int? ModifyStageIndex { get; set; }
    /// <summary>跨端 11 生产入口：前置任务全阶段达标后自动接力启动的原生配置组名或 Pulonia 计划 ID</summary>
    public string? FollowUpNativeGroup { get; set; }
    public bool FollowUpIsPulonia { get; set; }
    /// <summary>证据 6：当定时汇报出现在多目标/刷取长句中或带“单子跑着的时候/这单/本单”限定词时，仅作用于本单而不改全局设置</summary>
    public bool AutoReportScopeCurrentTaskOnly { get; set; }
    /// <summary>证据 9：玩家在运行中或下单句中要求“做完把结果发给我”</summary>
    public bool NotifyOnCompleteRequested { get; set; }
    public bool WantStatus { get; set; }
    public bool WantScreenshot { get; set; }

    /// <summary>明确指明让电脑切换去刷的目标账号（如“切朋友号”“你刷另一个” -> 必须带电脑指向词才算，杜绝顶号！）</summary>
    public string? PcTargetAccountQuery { get; set; }
    public bool PcTargetSwitchOther { get; set; }
    /// <summary>剥离「换号 / 切号 朋友 / 给朋友号」后的附带业务子句（用于支持「换号 养阿罗夏」「切朋友号 养仆人专武」「换号 刷 虹灵的净土 4次」一步直达！）</summary>
    public string? SwitchAccountActionText { get; set; }
    /// <summary>换号附带一步直达的角色养成目标</summary>
    public string? SwitchAccountCharacterQuery { get; set; }
    /// <summary>换号附带一步直达的武器养成目标</summary>
    public string? SwitchAccountWeaponQuery { get; set; }

    /// <summary>用户自己准备在手机上玩的账号（绝不让电脑登录该号！）</summary>
    public bool UserWantsToPlaySelf { get; set; }
    public bool UserWantsStandbyNoAccount { get; set; }
    public bool UserFinishedPlaying { get; set; }

    public int DurationMinutes { get; set; }
    public int TargetCount { get; set; }
    /// <summary>目标计数语义（区分“再采 5 个”=DeltaCount 与“背包凑到 5 个”=TargetStock）</summary>
    public Operations.OperationGoalMode GoalMode { get; set; } = Operations.OperationGoalMode.RoutesOnly;
    /// <summary>查询指定任务短号（如发「#27」或「查 #27」）</summary>
    public int? QueryOperationNumber { get; set; }
    public int? TimerPauseMinutes { get; set; }
    public DateTime? StopAtClockTime { get; set; }
    public PostCompletionPowerAction? PostPowerAction { get; set; }
    /// <summary>手机远程设定的定时进度播报间隔（分钟；0 表示关闭）</summary>
    public int? AutoReportIntervalMinutes { get; set; }
    /// <summary>是否一步直达执行角色养成材料连刷（如「直接养 阿罗夏」「给阿罗夏刷材料」）</summary>
    public bool AutoExecuteCharacterBuild { get; set; }

    public string? PartyName { get; set; }
    public string? SoloTaskName { get; set; }
    public string? SoloDisplayName { get; set; }
    public string? OneDragonConfig { get; set; }
    public string? FarmTargetQuery { get; set; }
    /// <summary>地脉花指定国家（如蒙德/璃月/稻妻/须弥/枫丹/纳塔）</summary>
    public string? LeyLineCountry { get; set; }
    /// <summary>多账号全自动巡航模式（一条龙 / 清体力秘境 / 清体力地脉）</summary>
    public string? AutopilotMode { get; set; }
    /// <summary>一句多目标连刷拆分结果（当包含 2 个及以上目标时填充）</summary>
    public List<FarmTargetSegment> MultiFarmTargets { get; set; } = new();
    public string? AliasSelector { get; set; }
    public string? AliasNewName { get; set; }
    public int? QueueRemoveIndex { get; set; }
    public int? SelectedCandidateNumber { get; set; }
}

/// <summary>
/// 单个解析出的结构化意图
/// </summary>
public sealed record ParsedIntent(
    IntentKind Kind,
    double Confidence,
    string RuleMatched,
    ExtractedSlots Slots);

/// <summary>
/// 完整 NLU 管道诊断报告（支持单意图与复合多意图，如“给朋友号刷半小时植绒草，刷完关机”一次拆出全部动作）
/// </summary>
public sealed record NluResolutionReport(
    string RawInput,
    string NormalizedText,
    ExtractedSlots Slots,
    IReadOnlyList<ParsedIntent> Intents,
    string ExplainSummary)
{
    public ParsedIntent Primary => Intents.Count > 0
        ? Intents[0]
        : new ParsedIntent(IntentKind.Unknown, 0, "None", Slots);
}
