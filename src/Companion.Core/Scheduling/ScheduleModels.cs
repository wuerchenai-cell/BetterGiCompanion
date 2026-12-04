using System;
using System.Collections.Generic;
using System.Linq;

namespace Companion.Core.Scheduling;

/// <summary>
/// 跨层共享调度常量（避免在多个类散落硬编码配置组名称）
/// </summary>
public static class ScheduleConstants
{
    public const string SchedulerGroupName = "定时分段排班";
}

/// <summary>
/// 排班阶段任务类型（涵盖地图追踪、原生含JS配置组、独立JS脚本、参数化秘境/地脉/首领/幽境危战与历练点）
/// </summary>
public static class FarmTaskKinds
{
    public const string Pathing = "pathing";
    public const string Solo = "solo";
    public const string Inventory = "inventory";
    public const string JsScript = "js";
    public const string NativeGroup = "native_group";
    public const string AutoDomain = "auto_domain";
    public const string AutoLeyLine = "auto_leyline";
    public const string AutoBoss = "auto_boss";
    public const string AutoStygian = "auto_stygian";
    public const string ClaimDaily = "claim_daily";
}

/// <summary>
/// 单个排班阶段模型（100% 向后兼容旧版 hud_schedule_plan.json 字段名）
/// </summary>
public sealed class FarmStage
{
    /// <summary>每个排班阶段的稳定唯一标识（用于精确删除、状态跟踪与跨端去重，避免按动态索引误删）</summary>
    public string StageId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    /// <summary>关联的跨端任务操作号（与 TrackedOperationRecord.OperationId 对齐，供 JS 回执与目标结果反查）</summary>
    public string OperationId { get; set; } = string.Empty;
    public string GroupName { get; set; } = string.Empty;
    public string SourceKey { get; set; } = string.Empty;
    public int DurationMinutes { get; set; } = 0;
    public string TargetItemName { get; set; } = string.Empty;
    public int TargetItemCount { get; set; } = 0;
    /// <summary>目标判定模式："delta"(再采 N 个，默认) | "stock"(背包凑到 N 个) | "runs"(执行 N 次) | "routes"(跑完路线)</summary>
    public string GoalMode { get; set; } = "delta";
    public string PartyName { get; set; } = string.Empty;
    /// <summary>换队是否为本阶段硬前置（为 true 时换队失败即暂停本阶段，避免错队空跑或送死）</summary>
    public bool RequirePartySwitch { get; set; } = false;
    public int RouteCount { get; set; }
    public string TaskKind { get; set; } = FarmTaskKinds.Pathing;
    public string SoloTaskName { get; set; } = string.Empty;
    public List<string> InventoryItemNames { get; set; } = new();
    /// <summary>是否对该阶段显式启用草神扫码背包净增校准</summary>
    public bool EnableBagSync { get; set; } = false;

    // ==================== V9/V11 参数化秘境 / 地脉 / 首领 / JS 脚本扩展字段 ====================
    public string DomainName { get; set; } = string.Empty;
    /// <summary>指定秘境时是否强制要求宿主支持参数化秘境接口（默认 true，严禁老宿主无声降级为通用 AutoDomain 烧错本树脂！）</summary>
    public bool RequireExactDomain { get; set; } = true;
    /// <summary>仅当玩家显式同意「按 BetterGI 当前界面设置运行」时才允许降级通用秘境</summary>
    public bool AllowGenericDomainFallback { get; set; } = false;
    /// <summary>轮次上限（0 = 自动刷至原粹与浓缩树脂耗尽）</summary>
    public int RoundCount { get; set; } = 0;
    public int SundaySelectedValue { get; set; } = 0;
    public bool AutoArtifactSalvage { get; set; } = false;
    /// <summary>树脂安全红线：默认严格 false，严禁误烧脆弱树脂！</summary>
    public bool AllowFragileResin { get; set; } = false;
    public string LeyLineType { get; set; } = string.Empty;    // "藏金之花" | "启示之花"
    public string LeyLineCountry { get; set; } = string.Empty; // "蒙德" | "璃月" | "稻妻" | "须弥" | "枫丹" | "纳塔"
    public string FriendshipPartyName { get; set; } = string.Empty;
    public string BossName { get; set; } = string.Empty;
    public string JsFolderName { get; set; } = string.Empty;

    public string DurationDisplay
    {
        get
        {
            if (TaskKind is FarmTaskKinds.AutoDomain or FarmTaskKinds.AutoLeyLine or FarmTaskKinds.AutoBoss or FarmTaskKinds.AutoStygian)
                return RoundCount > 0 ? $"{RoundCount} 次" : "清完原粹/浓缩树脂";
            if (TaskKind is FarmTaskKinds.NativeGroup or FarmTaskKinds.JsScript)
                return "原生脚本执行";
            if (TaskKind == FarmTaskKinds.ClaimDaily)
                return "领取历练点奖励";
            return DurationMinutes > 0
                ? (DurationMinutes >= 60 && DurationMinutes % 60 == 0 ? $"{DurationMinutes / 60} 小时" : $"{DurationMinutes} 分钟")
                : (TargetItemCount > 0 ? $"目标 {TargetItemCount} 个" : "不限时刷完");
        }
    }

    public string StageMetaDisplay
    {
        get
        {
            string party = !string.IsNullOrWhiteSpace(PartyName) ? $" · 队伍：{PartyName}" : " · 自动配队";
            if (TaskKind == FarmTaskKinds.AutoLeyLine && !string.IsNullOrWhiteSpace(FriendshipPartyName))
                party += $" / 好感：{FriendshipPartyName}";
            return $"{DurationDisplay}{party}";
        }
    }
}

/// <summary>
/// 持久化排班计划（兼容旧版 hud_schedule_plan.json）
/// </summary>
public sealed class FarmPlan
{
    /// <summary>计划所属账号键（用于换号存档校验与防跨号串档，空字符串兼容旧版文件）</summary>
    public string OwnerAccountKey { get; set; } = string.Empty;
    public bool ResumeFromBreakpoint { get; set; } = true;
    public bool StandbyOnComplete { get; set; } = true;
    /// <summary>是否允许对含草神扫码（nahida_collect）的采集路线自动通过背包前后差值补录真实数量</summary>
    public bool EnableBagSync { get; set; } = true;
    /// <summary>当前账号是否优先使用草神（纳西妲）专属路线；false 时严格优先无草神通用路线，防止无草神小号卡住！</summary>
    public bool PreferNahidaRoutes { get; set; } = false;
    public List<FarmStage> Stages { get; set; } = new();
}

/// <summary>
/// 统一目标选项（涵盖用户已有 ScriptGroup + 全图鉴 AutoPathing 200+ 素材）
/// </summary>
public sealed class TargetOption
{
    public string GroupName { get; init; } = string.Empty;
    public string SourceKey { get; init; } = string.Empty;
    public string Category { get; init; } = "配置组";
    public string Region { get; init; } = string.Empty;
    public int EnabledPathingCount { get; init; }
    public IReadOnlyList<string> RouteRelativePaths { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> SearchAliases { get; init; } = Array.Empty<string>();
    /// <summary>可选展示副标题/配方摘要（仅用于列表显示，不参与模糊匹配以防串台）</summary>
    public string SubtitleHint { get; init; } = string.Empty;
    public bool IsCatalogEntry => SourceKey.StartsWith("catalog:", StringComparison.OrdinalIgnoreCase);
    public bool IsNativeScriptGroup => SourceKey.StartsWith("nativegroup:", StringComparison.OrdinalIgnoreCase);
    public bool IsJsScript => SourceKey.StartsWith("js:", StringComparison.OrdinalIgnoreCase);
    public bool IsDomainTarget => SourceKey.StartsWith("domain:", StringComparison.OrdinalIgnoreCase);
    public bool IsLeyLineTarget => SourceKey.StartsWith("leyline:", StringComparison.OrdinalIgnoreCase);
    public bool IsBossTarget => SourceKey.StartsWith("boss:", StringComparison.OrdinalIgnoreCase);
    public bool IsStygianTarget => SourceKey.StartsWith("stygian:", StringComparison.OrdinalIgnoreCase);
    public bool IsClaimDailyTarget => SourceKey.StartsWith("claim:", StringComparison.OrdinalIgnoreCase);
    public bool IsWeaponTarget => SourceKey.StartsWith("weapon:", StringComparison.OrdinalIgnoreCase);
    public bool IsUserScriptGroup => string.IsNullOrWhiteSpace(SourceKey) || IsNativeScriptGroup;

    public int EstimatedMinutes => Math.Max(1, (int)Math.Round(EnabledPathingCount * 0.9));
    public string SpeedBadge =>
        IsNativeScriptGroup || IsJsScript ? "JS" :
        IsWeaponTarget ? "武器" :
        IsDomainTarget ? "秘境" :
        IsLeyLineTarget ? "地脉" :
        IsBossTarget ? "首领" :
        IsStygianTarget || IsClaimDailyTarget ? "日常" :
        (EnabledPathingCount <= 12 ? "快" : (EnabledPathingCount <= 40 ? "中" : "慢"));

    public string DisplayText
    {
        get
        {
            if (IsNativeScriptGroup) return $"[原生含JS] {GroupName}（共{EnabledPathingCount}项 · 原生直启）";
            if (IsJsScript) return $"[JS脚本] {GroupName}";
            if (IsWeaponTarget)
            {
                string recipeHint = !string.IsNullOrWhiteSpace(SubtitleHint) ? $"（{SubtitleHint}）" : string.Empty;
                return $"[武器养成{(string.IsNullOrEmpty(Region) ? "" : "·" + Region)}] {GroupName}{recipeHint}";
            }
            if (IsDomainTarget)
            {
                string rewardHint = SearchAliases.Count > 0 ? $" · {SearchAliases[^1]}" : string.Empty;
                return $"[秘境{(string.IsNullOrEmpty(Region) ? "" : "·" + Region)}] {GroupName}{rewardHint}";
            }
            if (IsLeyLineTarget) return $"[地脉花] {GroupName}";
            if (IsBossTarget) return $"[首领{(string.IsNullOrEmpty(Region) ? "" : "·" + Region)}] {GroupName}";
            if (IsStygianTarget || IsClaimDailyTarget) return $"[日常托管] {GroupName}";
            if (!IsCatalogEntry) return $"[配置组] {GroupName}（{EnabledPathingCount}条 · 约{EstimatedMinutes}分）";
            return $"[{Category}{(string.IsNullOrEmpty(Region) ? "" : "·" + Region)}] {GroupName}（{EnabledPathingCount}条 · 约{EstimatedMinutes}分）";
        }
    }
    public override string ToString() => DisplayText;
}

/// <summary>
/// BetterGI 配置组与生效战斗策略透视信息（让战斗方案透明可见、一键诊断与切换）
/// </summary>
public sealed record ScriptGroupStrategyInfo(
    string GroupName,
    string FilePath,
    int EnabledProjectCount,
    string ConfiguredStrategyName,
    string GlobalStrategyName,
    bool IsAutoSelectStrategy,
    string BeforeDetectDelay,
    string CheckEndDelay,
    int FightTimeoutSeconds,
    bool FastCheckEnabled,
    bool HasDuplicateAuthorRoutes,
    string DuplicateAuthorSummary);

/// <summary>
/// 调度引擎 runtime_state.json 实时镜像
/// </summary>
public sealed class SchedulerRuntimeState
{
    public string UpdatedAt { get; set; } = string.Empty;
    public long UpdatedAtUtcMs { get; set; }
    public string EngineRunId { get; set; } = string.Empty;
    public string QueueGeneration { get; set; } = string.Empty;
    public string OwnerAccountKey { get; set; } = string.Empty;
    public string Mode { get; set; } = string.Empty;
    public string ActiveGroup { get; set; } = string.Empty;
    public string ActiveStageId { get; set; } = string.Empty;
    public string ActiveTaskKind { get; set; } = "pathing";
    public bool ActiveIsInterrupt { get; set; }
    public int ActiveDone { get; set; }
    public int ActiveTotal { get; set; }
    public int ActiveLimitMin { get; set; }
    public string ActiveTargetItem { get; set; } = string.Empty;
    public int ActiveTargetCount { get; set; }
    public int InterruptDepth { get; set; }
    public string SuspendedSummary { get; set; } = string.Empty;
    public List<string> SuspendedStack { get; set; } = new();
    public List<string> QueuedGroups { get; set; } = new();
    public List<string> QueuedStageIds { get; set; } = new();
    public List<string> ActiveTriggers { get; set; } = new();
    public bool StandbyOnComplete { get; set; } = true;
    public long LastHandledCmdSeq { get; set; }
    public List<CommandAckRecord> RecentCommandAcks { get; set; } = new();
    public List<GoalResultRecord> RecentGoalResults { get; set; } = new();
    public int EngineVersion { get; set; }
}

/// <summary>
/// 调度引擎对每条命令的执行回执（区分已应用、失败、被拒绝、已取代、无操作，并绑定队列代际与操作号）
/// </summary>
public sealed class CommandAckRecord
{
    public string QueueGeneration { get; set; } = string.Empty;
    public string OperationId { get; set; } = string.Empty;
    public string StageId { get; set; } = string.Empty;
    public long Seq { get; set; }
    public string Type { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty; // "applied" | "failed" | "rejected" | "noop" | "superseded"
    public string Reason { get; set; } = string.Empty;
    public string ObservedValue { get; set; } = string.Empty;
}

/// <summary>
/// 调度引擎对玩家目标的独立可核验结果（与“路线是否跑完”严格区分：achieved / partial / unverified / failed / cancelled）
/// </summary>
public sealed class GoalResultRecord
{
    public string OperationId { get; set; } = string.Empty;
    public string StageId { get; set; } = string.Empty;
    public string GroupName { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public string GoalMode { get; set; } = "delta"; // delta | stock | runs | routes
    public string Status { get; set; } = string.Empty; // achieved | partial | unverified | failed | cancelled
    public int? BaselineCount { get; set; }
    public int? FinalCount { get; set; }
    public int? GainedCount { get; set; }
    public int GoalCount { get; set; }
    public int CompletedRuns { get; set; }
    public int PlannedRuns { get; set; }
    public string Reason { get; set; } = string.Empty;
    public long UpdatedAtUtcMs { get; set; }
}

/// <summary>
/// 尚未被 BetterGI JS 调度引擎消费的待生效热命令（消除 1~3 分钟路由交界点盲区，QQ 与桌面实时可见！）
/// </summary>
public sealed record PendingEngineCommand(
    long Seq,
    string Type,
    string Summary,
    string CreatedAt,
    IReadOnlyList<string> StageNames,
    string TargetStageId = "",
    int TargetQueueIndex = -1,
    string QueueGeneration = "",
    string OperationId = "");

/// <summary>
/// 场景化一键工作流预设定义（如武器升级魔矿一条龙、清体力速刷等）
/// </summary>
public sealed record WorkflowPreset(
    string Id,
    string Title,
    string Subtitle,
    string Category,
    string RecommendedPartyHint,
    IReadOnlyList<string> TargetQueries,
    bool CreateNativeScriptGroup = false,
    IReadOnlyList<string>? NativeJsScripts = null);

public static class BuiltInWorkflowPresets
{
    public static IReadOnlyList<WorkflowPreset> All { get; } = new List<WorkflowPreset>
    {
        new(
            Id: "fast_ore_run",
            Title: "高产矿石采集（萃凝晶 + 水晶块）",
            Subtitle: "连续采集萃凝晶与水晶块，自动记录 72 小时刷新冷却并切换至采矿队伍",
            Category: "武器素材",
            RecommendedPartyHint: "需编入钟离或任意双手剑角色（建议于「队伍与战斗策略」中配置采矿队）",
            TargetQueries: new[] { "萃凝晶", "水晶块" }),
        new(
            Id: "daily_resin_domain",
            Title: "自动秘境（清理树脂）",
            Subtitle: "调用 BetterGI 原生自动秘境任务，完成后进入待命状态，无外部脚本依赖",
            Category: "内置任务",
            RecommendedPartyHint: "建议配置「战斗 / 秘境队伍」，启动前自动切换",
            TargetQueries: new[] { "solo:AutoDomain" }),
        new(
            Id: "auto_wood_farm",
            Title: "自动伐木（尘歌壶建材）",
            Subtitle: "调用 BetterGI 原生自动伐木任务，无外部脚本依赖",
            Category: "内置任务",
            RecommendedPartyHint: "需装备小道具「王树瑞佑」",
            TargetQueries: new[] { "solo:AutoWood" }),
        new(
            Id: "auto_fishing_farm",
            Title: "自动钓鱼",
            Subtitle: "调用 BetterGI 原生自动钓鱼任务，无外部脚本依赖",
            Category: "内置任务",
            RecommendedPartyHint: "角色位于任意钓鱼点附近即可启动",
            TargetQueries: new[] { "solo:AutoFishing" })
    };
}

/// <summary>
/// BetterGI 挖矿与岩石采集配队顾问（对齐 BetterGI 官方 MiningHandler.cs 22 名白名单角色）：
/// 当玩家准备挖矿/采石珀/夜泊石/电气水晶时，自动校验当前队伍是否带了能敲碎岩石的角色，彻底杜绝角色在矿石旁干站发呆！
/// </summary>
public static class MiningPartyAdvisor
{
    public static readonly HashSet<string> SupportedMiningCharacters = new(StringComparer.OrdinalIgnoreCase)
    {
        "钟离", "雷泽", "坎蒂丝", "凝光", "莉奈娅",
        "诺艾尔", "迪希雅", "玛薇卡", "娜维娅", "迪卢克", "荒泷一斗",
        "优菈", "重云", "北斗", "辛焱", "早柚", "多莉", "卡维", "嘉明", "菲米尼", "基尼奇", "爱诺"
    };

    private static readonly string[] RockMiningKeywords =
    {
        "水晶块", "白铁块", "铁块", "魔晶矿", "星银矿", "紫晶块", "萃凝晶", "虹滴晶",
        "石珀", "夜泊石", "矿", "矿石"
    };

    public static bool IsElectricalCrystalTarget(string? groupName, string? sourceKey)
    {
        string text = $"{groupName} {sourceKey}";
        return text.Contains("电气水晶", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsRockMiningTarget(string? groupName, string? sourceKey)
    {
        string text = $"{groupName} {sourceKey}";
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (text.Contains("矿物", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (string kw in RockMiningKeywords)
        {
            if (text.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static string? GetTargetHint(string? groupName, string? sourceKey)
    {
        if (IsElectricalCrystalTarget(groupName, sourceKey))
            return "采集电气水晶需要队伍里带【火元素角色】（如香菱、班尼特、安柏、迪卢克等）把紫晶壳烧开，否则捡不到！";
        if (IsRockMiningTarget(groupName, sourceKey))
            return "挖矿需要当前 4 人队里带至少 1 位【钟离 / 雷泽 / 凝光 / 诺艾尔等任意双手剑角色】，否则 BetterGI 不会敲矿石（只会站在石头旁边发呆）！";
        return null;
    }

    public static string? GetDispatchAdvisory(FarmPlan? plan, string? detectedPartyMembers)
    {
        if (plan?.Stages == null || plan.Stages.Count == 0) return null;

        bool hasElec = plan.Stages.Any(s => IsElectricalCrystalTarget(s.GroupName, s.SourceKey));
        bool hasMining = plan.Stages.Any(s => IsRockMiningTarget(s.GroupName, s.SourceKey));
        if (!hasMining && !hasElec) return null;

        if (hasElec && !hasMining)
            return "提示：采集电气水晶请确保队里带了【火元素角色】（如香菱、班尼特、安柏等），否则打不开晶壳。";

        if (!string.IsNullOrWhiteSpace(detectedPartyMembers))
        {
            var members = detectedPartyMembers
                .Split(new[] { ',', '，', '、', ' ', '/', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            bool hasMiner = members.Any(m => SupportedMiningCharacters.Contains(m));
            if (hasMiner) return null; // 当前队伍已有挖矿角色，零打扰！

            return $"挖矿必看提醒：当前队伍（{detectedPartyMembers}）里没有能敲矿的角色！BetterGI 不会用单手剑/法器/弓箭打石头，请在游戏里编入【钟离 / 雷泽 / 凝光 / 诺艾尔（新手白送）等任意双手剑角色】后再刷！";
        }

        return "挖矿小贴士：请确保游戏当前 4 人队里带了【钟离 / 雷泽 / 凝光 / 诺艾尔等任意双手剑角色】，BetterGI 才会自动敲碎矿石。";
    }
}

/// <summary>
/// 草神（纳西妲）扫码采集背包净增校准助手：
/// BetterGI 的纳西妲长按 E 隔空采集植物不触发 F 键交互日志；本助手自动识别含 nahida_collect 动作的路线或草神特产采集任务，
/// 为调度引擎提供干净的背包盘点物品名，实现零虚报、零重复累加的真实差额补录。
/// </summary>
public static class NahidaBagSyncAdvisor
{
    private static readonly string[] NonPlantExcludeKeywords =
    {
        "矿", "水晶", "白铁", "铁块", "魔晶", "星银", "紫晶", "萃凝晶", "虹滴晶", "石珀", "夜泊石",
        "怪物", "锄地", "精英", "禽肉", "兽肉", "冷鲜肉", "神秘的肉", "鱼肉", "螃蟹", "鳗肉",
        "晶蝶", "蝴蝶", "青蛙", "蜥蜴", "鳅鳅", "萤火虫", "圣金虫", "鬼兜虫", "苍晶螺", "幽光星星",
        "海灵芝", "赤念果", "绯樱绣球", "定时分段排班", "一条龙", "全收集", "测试"
    };

    private static readonly string[] PlantSourceKeywords =
    {
        "地方特产", "食材与炼金", "食材", "植物", "采集物", "花", "蘑菇", "莲", "莓", "果", "草"
    };

    public static bool HasNahidaInParty(string? detectedPartyMembers)
    {
        if (string.IsNullOrWhiteSpace(detectedPartyMembers)) return false;
        return detectedPartyMembers.Contains("纳西妲", StringComparison.OrdinalIgnoreCase)
            || detectedPartyMembers.Contains("Nahida", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断是否为适合草神扫码的植物/特产采集阶段（用于队里有草神且路线本身未显式标 nahida_collect 时的兜底判断）
    /// </summary>
    public static bool IsPlantCollectStage(FarmStage? stage)
    {
        if (stage == null) return false;
        string kind = string.IsNullOrWhiteSpace(stage.TaskKind) ? FarmTaskKinds.Pathing : stage.TaskKind.Trim().ToLowerInvariant();
        if (kind != FarmTaskKinds.Pathing) return false;

        string text = $"{stage.SourceKey} {stage.GroupName}";
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (string ex in NonPlantExcludeKeywords)
        {
            if (text.Contains(ex, StringComparison.OrdinalIgnoreCase)) return false;
        }
        foreach (string kw in PlantSourceKeywords)
        {
            if (text.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// 可由基础设施层在启动时注入的路线文件读取器：(bgiRoot, relativeRoutePath) => fileTextOrNull。
    /// Core 层本身不直接调用 System.IO.File / Directory，确保纯领域模型零磁盘 IO 依赖（F01）。
    /// </summary>
    public static Func<string, string, string?>? RouteContentReader { get; set; }

    /// <summary>
    /// 纯内存检查：判定路线文本集合是否包含 BetterGI 纳西妲扫码动作（"nahida_collect"）。
    /// </summary>
    public static bool RoutesContainNahidaCollect(IEnumerable<string>? routeJsonContents)
    {
        if (routeJsonContents == null) return false;
        foreach (string content in routeJsonContents)
        {
            if (!string.IsNullOrWhiteSpace(content) &&
                content.Contains("nahida_collect", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 通过注入的路线内容读取器扫描阶段路线是否包含 BetterGI 纳西妲扫码动作（"nahida_collect"），命中首条立即返回 true。
    /// </summary>
    public static bool RoutesContainNahidaCollect(
        string? bgiRoot,
        IEnumerable<string>? routes,
        Func<string, string, string?>? routeContentReader = null)
    {
        if (string.IsNullOrWhiteSpace(bgiRoot) || routes == null) return false;
        var reader = routeContentReader ?? RouteContentReader;
        if (reader == null) return false;

        foreach (string rel in routes)
        {
            if (string.IsNullOrWhiteSpace(rel)) continue;
            try
            {
                string? content = reader(bgiRoot, rel);
                if (!string.IsNullOrWhiteSpace(content) &&
                    content.Contains("nahida_collect", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                // 单条路线读取异常时安全跳过，不影响主流程
            }
        }
        return false;
    }

    /// <summary>
    /// 解析该阶段用于背包净增校准的干净物品名；若不应启用则返回空字符串。
    /// </summary>
    public static string ResolveBagSyncItemName(
        string? bgiRoot,
        FarmStage? stage,
        IEnumerable<string>? routes,
        bool enableBagSync,
        string? detectedPartyMembers = null,
        Func<string, string, string?>? routeContentReader = null)
    {
        if (!enableBagSync || stage == null) return string.Empty;
        string kind = string.IsNullOrWhiteSpace(stage.TaskKind) ? FarmTaskKinds.Pathing : stage.TaskKind.Trim().ToLowerInvariant();
        if (kind != FarmTaskKinds.Pathing) return string.Empty;

        bool routeHasNahida = RoutesContainNahidaCollect(bgiRoot, routes, routeContentReader);
        bool partyPlantMatch = HasNahidaInParty(detectedPartyMembers) && IsPlantCollectStage(stage);
        if (!stage.EnableBagSync && !routeHasNahida && !partyPlantMatch)
            return string.Empty;

        string rawName = !string.IsNullOrWhiteSpace(stage.TargetItemName)
            ? stage.TargetItemName.Trim()
            : ExtractCleanItemName(stage.GroupName);

        if (string.IsNullOrWhiteSpace(rawName)) return string.Empty;
        if (rawName is ScheduleConstants.SchedulerGroupName or "一条龙" or "锄地" or "全收集" or "怪物" or "矿物")
            return string.Empty;

        return rawName;
    }

    private static string ExtractCleanItemName(string? groupName)
    {
        if (string.IsNullOrWhiteSpace(groupName)) return string.Empty;
        string s = groupName.Trim();
        // 去掉括号备注或作者后缀，例如「琉璃袋(草神)」「清心（纳西妲）」「霓裳花@作者」-> 纯净物品名
        int cut = s.IndexOfAny(new[] { '(', '（', '@', '[', '【' });
        if (cut > 0) s = s[..cut].Trim();
        int dashIdx = s.IndexOf('-', StringComparison.Ordinal);
        if (dashIdx > 0)
        {
            string left = s[..dashIdx].Trim();
            if (left.Length >= 2) s = left;
        }
        return s.Trim();
    }
}

/// <summary>
/// 任务阶段自动换队解析器：
/// 根据每个阶段是「挖矿」「打怪/秘境」还是「采特产/植物」，自动套用当前账号配置的对应队伍名，
/// 彻底解决连刷挖矿+打怪+采花时队伍不匹配的问题！
/// </summary>
public static class StagePartyResolver
{
    public enum StageRole
    {
        Unknown,
        Mining,
        Combat,
        Gather,
        Domain,
        Boss
    }

    private static readonly string[] CombatKeywords =
    {
        "敌人与魔物", "怪物", "锄地", "精英", "小怪", "秘境", "地脉", "讨伐",
        "丘丘", "遗迹", "史莱姆", "骗骗花", "愚人众", "盗宝团", "野伏众", "海乱鬼",
        "发条机关", "纳塔龙众", "深渊法师", "镀金旅团", "蕈兽", "原海异种", "飘浮灵",
        "债务处理人", "萤术士", "武士", "巡陆艇", "大灵", "魔像", "龙蜥", "圣骸兽", "AutoDomain"
    };

    public static StageRole ClassifyStage(FarmStage? stage)
    {
        if (stage == null) return StageRole.Unknown;
        string kind = string.IsNullOrWhiteSpace(stage.TaskKind) ? FarmTaskKinds.Pathing : stage.TaskKind.Trim().ToLowerInvariant();
        if (kind is FarmTaskKinds.Inventory or FarmTaskKinds.ClaimDaily or FarmTaskKinds.NativeGroup or FarmTaskKinds.JsScript)
            return StageRole.Unknown;
        if (kind == FarmTaskKinds.AutoDomain) return StageRole.Domain;
        if (kind is FarmTaskKinds.AutoBoss or FarmTaskKinds.AutoStygian) return StageRole.Boss;
        if (kind == FarmTaskKinds.AutoLeyLine) return StageRole.Combat;
        if (kind == FarmTaskKinds.Solo)
        {
            if (string.Equals(stage.SoloTaskName, "AutoDomain", StringComparison.OrdinalIgnoreCase)) return StageRole.Domain;
            if (string.Equals(stage.SoloTaskName, "AutoBoss", StringComparison.OrdinalIgnoreCase)) return StageRole.Boss;
            if (string.Equals(stage.SoloTaskName, "AutoLeyLineOutcrop", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(stage.SoloTaskName, "AutoFight", StringComparison.OrdinalIgnoreCase))
            {
                return StageRole.Combat;
            }
            return StageRole.Unknown;
        }

        if (MiningPartyAdvisor.IsRockMiningTarget(stage.GroupName, stage.SourceKey))
            return StageRole.Mining;

        string text = $"{stage.SourceKey} {stage.GroupName}";
        foreach (string kw in CombatKeywords)
        {
            if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return StageRole.Combat;
        }

        if (text.Contains("地方特产", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("食材", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("采集", StringComparison.OrdinalIgnoreCase) ||
            NahidaBagSyncAdvisor.IsPlantCollectStage(stage) ||
            CharacterMaterialCatalog.All.Any(c => string.Equals(c.Specialty, stage.GroupName, StringComparison.OrdinalIgnoreCase)))
        {
            return StageRole.Gather;
        }

        return StageRole.Unknown;
    }

    /// <summary>
    /// 为未手动指定队伍的阶段自动匹配 6 场景本号默认队伍（支持优雅继承：秘境队为空回退战斗队，首领队为空回退秘境/战斗队！）
    /// </summary>
    public static string ResolveDefaultParty(FarmStage? stage, Contracts.AccountFarmPreference? pref)
    {
        if (stage == null || pref == null) return string.Empty;
        if (!string.IsNullOrWhiteSpace(stage.PartyName)) return stage.PartyName.Trim();

        string combat = (pref.CombatPartyName ?? string.Empty).Trim();
        string domain = !string.IsNullOrWhiteSpace(pref.DomainPartyName) ? pref.DomainPartyName.Trim() : combat;
        string boss = !string.IsNullOrWhiteSpace(pref.BossPartyName) ? pref.BossPartyName.Trim() : domain;

        return ClassifyStage(stage) switch
        {
            StageRole.Mining => (pref.MiningPartyName ?? string.Empty).Trim(),
            StageRole.Combat => combat,
            StageRole.Gather => (pref.GatherPartyName ?? string.Empty).Trim(),
            StageRole.Domain => domain,
            StageRole.Boss => boss,
            _ => string.Empty
        };
    }

    /// <summary>
    /// 批量给计划中的所有未填队伍阶段补齐 6 场景默认队伍（地脉花同时自动补齐好感队！）
    /// </summary>
    public static List<(string GroupName, string PartyName, StageRole Role)> ApplyDefaultParties(FarmPlan? plan, Contracts.AccountFarmPreference? pref)
    {
        var applied = new List<(string, string, StageRole)>();
        if (plan?.Stages == null || pref == null) return applied;

        foreach (var stage in plan.Stages)
        {
            if (stage.TaskKind == FarmTaskKinds.AutoLeyLine &&
                string.IsNullOrWhiteSpace(stage.FriendshipPartyName) &&
                !string.IsNullOrWhiteSpace(pref.FriendshipPartyName))
            {
                stage.FriendshipPartyName = pref.FriendshipPartyName.Trim();
            }

            if (!string.IsNullOrWhiteSpace(stage.PartyName)) continue;
            var role = ClassifyStage(stage);
            string resolved = ResolveDefaultParty(stage, pref);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                stage.PartyName = resolved;
                applied.Add((stage.GroupName, resolved, role));
            }
        }
        return applied;
    }
}
