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
    CancelMultiAccountAutopilot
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
