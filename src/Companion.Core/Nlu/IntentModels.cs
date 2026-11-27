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
    QueryWhoUsesMaterial,
    ListCooldowns,
    ClearCooldown,
    QueryCombatStrategy,
    RunHealthDiagnostics,
    BrowseCatalog,
    RemoveQueueAt,
    ClearQueue,
    QueryAccountWho,
    QueryEta,
    QuerySingleLootCount,
    ConfirmPending,
    CancelPending,
    SelectCandidateNumber
}

/// <summary>
/// 阶段 2 抽取出的结构化实体槽位（全部透明展示在主控台「指令沙盒」中，排查零黑盒）
/// </summary>
public sealed class ExtractedSlots
{
    public string RawInput { get; set; } = string.Empty;
    public string NormalizedText { get; set; } = string.Empty;

    public bool IsConceptQuestion { get; set; }
    public bool HasNegationBeforeAction { get; set; }
    public bool WantStatus { get; set; }
    public bool WantScreenshot { get; set; }

    /// <summary>明确指明让电脑切换去刷的目标账号（如“切朋友号”“你刷另一个” -> 必须带电脑指向词才算，杜绝顶号！）</summary>
    public string? PcTargetAccountQuery { get; set; }
    public bool PcTargetSwitchOther { get; set; }

    /// <summary>用户自己准备在手机上玩的账号（绝不让电脑登录该号！）</summary>
    public bool UserWantsToPlaySelf { get; set; }
    public bool UserWantsStandbyNoAccount { get; set; }
    public bool UserFinishedPlaying { get; set; }

    public int DurationMinutes { get; set; }
    public int TargetCount { get; set; }
    public int? TimerPauseMinutes { get; set; }
    public DateTime? StopAtClockTime { get; set; }
    public PostCompletionPowerAction? PostPowerAction { get; set; }

    public string? PartyName { get; set; }
    public string? SoloTaskName { get; set; }
    public string? SoloDisplayName { get; set; }
    public string? OneDragonConfig { get; set; }
    public string? FarmTargetQuery { get; set; }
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
