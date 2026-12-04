using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Companion.Core.Accounts;
using Companion.Core.Diagnostics;
using Companion.Core.Scheduling;
using Companion.Core.StateMachine;

namespace Companion.Core.Contracts;

/// <summary>
/// 分账号专属 6 场景刷图与队伍偏好（严格按 AccountKey 隔离，绝不串号！）：
/// 支持采矿、大世界战斗、特产采集、秘境副本、首领 BOSS 与地脉好感队（留空自动继承，零配置负担）。
/// </summary>
public sealed class AccountFarmPreference
{
    /// <summary>null=自动识别；true=有草神；false=无草神</summary>
    public bool? HasNahida { get; set; }
    /// <summary>挖矿 / 敲矿石任务自动切换的队伍名</summary>
    public string MiningPartyName { get; set; } = string.Empty;
    /// <summary>打怪 / 魔物 / 锄地任务自动切换的队伍名</summary>
    public string CombatPartyName { get; set; } = string.Empty;
    /// <summary>采集地方特产 / 植物任务自动切换的队伍名</summary>
    public string GatherPartyName { get; set; } = string.Empty;
    /// <summary>秘境副本（圣遗物/天赋/武器）主力队伍名（留空自动继承 CombatPartyName）</summary>
    public string DomainPartyName { get; set; } = string.Empty;
    /// <summary>40 体力首领 BOSS / 幽境危战攻坚队伍名（留空自动继承 DomainPartyName 或 CombatPartyName）</summary>
    public string BossPartyName { get; set; } = string.Empty;
    /// <summary>地脉花领奖自动切换的好感队伍名（选填）</summary>
    public string FriendshipPartyName { get; set; } = string.Empty;
    /// <summary>账号所属区服（CN / Asia / America / Europe / SAR；留空自动继承全局默认区服，用于按服务器时区计算凌晨 4 点日历）</summary>
    public string ServerRegion { get; set; } = string.Empty;

    public bool HasAnyPartyConfigured =>
        !string.IsNullOrWhiteSpace(MiningPartyName) ||
        !string.IsNullOrWhiteSpace(CombatPartyName) ||
        !string.IsNullOrWhiteSpace(GatherPartyName) ||
        !string.IsNullOrWhiteSpace(DomainPartyName) ||
        !string.IsNullOrWhiteSpace(BossPartyName) ||
        !string.IsNullOrWhiteSpace(FriendshipPartyName);
}

/// <summary>
/// 开源版本检查结果
/// </summary>
public sealed record UpdateCheckResult(
    bool CheckedSuccessfully,
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string DownloadUrl,
    string ReleaseNotes,
    string StatusMessage);

/// <summary>
/// 本地自带脚本与官方地图路线库现状快照
/// </summary>
public sealed record ScriptLibraryStatus(
    int AutoPathingCount,
    int AutoFightCount,
    int JsScriptCount,
    bool HasBundledScheduler,
    bool HasBundledCombatScripts)
{
    public bool NeedsPathingSync => AutoPathingCount < 20;
}

/// <summary>
/// 一键同步官方脚本与地图路线库结果
/// </summary>
public sealed record ScriptRepoSyncResult(
    bool Ok,
    int PathingFilesSynced,
    int CombatFilesSynced,
    int JsFilesSynced,
    string SourceName,
    string Message);

/// <summary>
/// 官方脚本与地图路线库一键检测/下载同步服务（解决新用户不知道去哪找脚本和路线的痛点）
/// </summary>
public interface IScriptRepoSyncService
{
    ScriptLibraryStatus InspectLibraryStatus(string bgiRoot);
    Task<ScriptRepoSyncResult> SyncOfficialRepositoryAsync(string bgiRoot, IProgress<string>? progress = null, CancellationToken ct = default);
}

/// <summary>
/// 启动版本自动检查服务端口（仅访问公开 GitHub Releases API，绝不上传任何个人数据）
/// </summary>
public interface IAppUpdateService
{
    string CurrentVersion { get; }
    Task<UpdateCheckResult> CheckForUpdateAsync(string? repoOwnerAndName = null, CancellationToken ct = default);
}

/// <summary>
/// 用户配置（100% 兼容旧版 hud_settings.json 全部字段名，无损继承！）
/// </summary>
public sealed class CompanionSettings
{
    public string BgiRootPath { get; set; } = string.Empty;
    public bool AttachToTarget { get; set; } = true;
    public bool OnlyLockGameWindow { get; set; } = true;
    public bool AutoExitWithBgi { get; set; } = true;
    public bool AutoLaunchBgiOnStart { get; set; } = true;
    public bool PinWhenMinimized { get; set; } = true;
    public bool ShowMiniOrbWhenMinimized { get; set; } = true;
    public bool EnableGlobalToggleHotkey { get; set; } = true;
    public bool OpenStudioOnStartup { get; set; } = false;

    // 100% 兼容旧版 hud_settings.json 锚点与自由定位字段（默认游戏左下安全区，不遮挡右上角按钮！）
    public double GameAnchorLeftRatio { get; set; } = 0.0104;
    public double GameAnchorBottomRatio { get; set; } = 0.723;
    public double BgiAnchorLeftRatio { get; set; } = 0.016;
    public double BgiAnchorBottomRatio { get; set; } = 0.975;
    public double FreeLeftDip { get; set; } = -1;
    public double FreeTopDip { get; set; } = -1;
    public double MiniOrbLeftDip { get; set; } = -1;
    public double MiniOrbTopDip { get; set; } = -1;
    public int TransparencyLevel { get; set; } = 0;

    public int CapsuleOpacityLevel { get; set; } = 0;
    public double CustomOffsetX { get; set; } = 12;
    public double CustomOffsetY { get; set; } = -12;
    public bool UseCustomOffset { get; set; } = false;
    public string TrackedLootName { get; set; } = string.Empty;
    public int TrackedLootTargetCount { get; set; } = 0;
    public bool PauseWhenTargetReached { get; set; } = false;
    public Dictionary<string, string> AccountAliases { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool EnableQqRemoteControl { get; set; } = true;
    public int QqAutoReportIntervalMinutes { get; set; } = 0;
    public bool QqProactiveAlertEnabled { get; set; } = true;
    public bool EnableCooldownGuard { get; set; } = true;
    public bool EnableNahidaBagSync { get; set; } = true;

    /// <summary>分账号专属偏好（Key = AccountKey，如 uid:&lt;账号标识&gt;）：记录每个号有无草神与挖矿/打怪/采花默认队伍</summary>
    public Dictionary<string, AccountFarmPreference> AccountPreferences { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>默认游戏区服（CN / Asia / America / Europe / SAR），用于基于 UTC 精准换算服务器日与秘境开放表</summary>
    public string DefaultServerRegion { get; set; } = "CN";
    /// <summary>可选：活动限时全开秘境的截止时间（设置后在此时间前跳过常规星期限制）</summary>
    public DateTime? DomainAllOpenUntil { get; set; }

    /// <summary>开源版启动自动检查最新版本开关（仅请求公开 Releases 接口，零隐私上传）</summary>
    public bool AutoCheckUpdateOnStartup { get; set; } = true;
    /// <summary>版本检查使用的 GitHub 仓库（owner/repo），开源维护者或用户可按需自定义</summary>
    public string UpdateRepoOwnerAndName { get; set; } = "wuerchenai-cell/BetterGiCompanion";

    public AccountFarmPreference GetOrCreateAccountPreference(string? accountKey)
    {
        AccountPreferences ??= new Dictionary<string, AccountFarmPreference>(StringComparer.OrdinalIgnoreCase);
        string key = string.IsNullOrWhiteSpace(accountKey) ? "default" : accountKey.Trim();
        if (!AccountPreferences.TryGetValue(key, out var pref) || pref == null)
        {
            pref = new AccountFarmPreference();
            AccountPreferences[key] = pref;
        }
        return pref;
    }

    public AccountFarmPreference? TryGetAccountPreference(string? accountKey)
    {
        if (AccountPreferences == null || string.IsNullOrWhiteSpace(accountKey)) return null;
        return AccountPreferences.TryGetValue(accountKey.Trim(), out var pref) ? pref : null;
    }

    public bool AiBrainEnabled { get; set; } = false;
    public string AiProviderPreset { get; set; } = "DeepSeek";
    public string AiApiBaseUrl { get; set; } = "https://api.deepseek.com/v1";
    public string AiModelName { get; set; } = "deepseek-chat";
    public string AiApiKey { get; set; } = string.Empty;
    /// <summary>启用云端 AI 时是否附带近期脱敏对话历史（关闭后仅发送当前状态摘要与本轮消息）</summary>
    public bool AiSendHistoryEnabled { get; set; } = true;
    /// <summary>向云端 AI 发送的最大历史消息条数（默认 6 条，范围 0~10）</summary>
    public int AiHistoryMaxMessages { get; set; } = 6;
    /// <summary>QQ 外发游戏截图时自动遮挡右下角 UID 水印区域（默认开启防泄露）</summary>
    public bool QqMaskScreenshotUid { get; set; } = true;
    /// <summary>是否允许在 QQ 群内直接回复截图（默认关闭：群内请求截图时改由私聊发给主人，群内仅回执）</summary>
    public bool QqAllowGroupScreenshots { get; set; } = false;
    /// <summary>是否启用 BetterGI 0.67.0+ 本机只读外部观测接口探测（默认关闭，显式配对后开启）</summary>
    public bool EnableBgiExternalAccessProbe { get; set; } = false;
    /// <summary>BetterGI 0.67.0+ 本机外部接口地址（默认仅限本机回环 http://127.0.0.1:5678）</summary>
    public string ExternalAccessBaseUrl { get; set; } = "http://127.0.0.1:5678";
    /// <summary>当老版 BetterGI 不支持参数化指定秘境时，是否允许降级为通用 AutoDomain（默认严格 false 防烧错本树脂）</summary>
    public bool AllowGenericDomainFallback { get; set; } = false;
}

/// <summary>
/// 本地静态敏感凭证加密端口（Windows 下由 CurrentUser DPAPI 实现，禁止以明文或可逆 Base64 落盘）
/// </summary>
public interface ISecretProtector
{
    bool IsProtectedValue(string? stored);
    string ProtectBytes(byte[] plainBytes);
    bool TryUnprotectBytes(string? stored, out byte[] plainBytes, out bool wasLegacyUnprotected);
    string ProtectString(string plainText);
    bool TryUnprotectString(string? stored, out string plainText, out bool wasLegacyUnprotected);
}

/// <summary>
/// BetterGI 底层 Windows 自动化驱动端口（隔离全部 Win32 / UIA / WTS / 进程操作）
/// </summary>
public interface IBgiAutomationDriver
{
    bool IsBgiProcessRunning();
    bool IsGenshinProcessRunning();
    bool TryGetActiveChildSessionId(bool preferChildHint, out uint childSessionId);

    Task<OperationResult> SendSuspendHotkeyAsync(string hotkey, string hotkeyType, bool isChildSession, IntPtr hudHwnd);
    Task<OperationResult> SendReliableCancelHotkeyAsync(SessionSnapshot currentState, IntPtr hudHwnd);

    Task<OperationResult<string>> TriggerGroupOrOneDragonAsync(string bgiRoot, bool isOneDragon, string targetName, bool preferChildSession);
    Task<bool> EnsureGenshinFocusedAsync(string bgiRoot, bool preferChildSession);

    Task<(bool HadGame, bool AllExited)> CloseGenshinProcessesSafelyAsync(int gracefulWaitMs = 3000);
    /// <summary>
    /// 按已确认的目标会话 ID（及可选精确 PID）关闭原神进程，严格禁止跨会话误杀其他桌面的游戏实例。
    /// </summary>
    Task<(bool HadGame, bool AllExited, string? AbortReason)> CloseScopedGenshinProcessesSafelyAsync(
        int? targetSessionId,
        int? targetProcessId = null,
        int gracefulWaitMs = 3000) =>
        CloseGenshinProcessesSafelyAsync(gracefulWaitMs).ContinueWith(t => (t.Result.HadGame, t.Result.AllExited, (string?)null));
    Task<OperationResult> LaunchBetterGiAsync(string bgiRoot);
    OperationResult ExecutePowerAction(PostCompletionPowerAction action);

    Task<(byte[]? JpegBytes, string Caption)> CaptureScreenshotAsync(IntPtr selfHudHwnd);
    Task<(byte[]? JpegBytes, string Caption)> CaptureScreenshotAsync(IntPtr selfHudHwnd, bool maskUidRegion) =>
        CaptureScreenshotAsync(selfHudHwnd);
    Task<string?> TryRecognizeScreenUidAsync(IntPtr selfHudHwnd);
}

/// <summary>
/// 调度引擎部署与热命令队列端口
/// </summary>
public interface ISchedulerEngineBridge
{
    string ScriptGroupName { get; }
    OperationResult EnsureEngineDeployed(string bgiRoot, bool forceOverwriteScript = false);
    OperationResult<bool> SaveAndDeployPlan(string bgiRoot, FarmPlan plan, Dictionary<string, object>? startupAction = null);
    OperationResult EnqueueCommand(string bgiRoot, Dictionary<string, object> command);
    OperationResult<(string QueueGeneration, long Seq)> EnqueueCommandDetailed(string bgiRoot, Dictionary<string, object> command)
    {
        var r = EnqueueCommand(bgiRoot, command);
        return r.Ok
            ? OperationResult<(string, long)>.Success((string.Empty, 0), r.Message, r.TraceId)
            : OperationResult<(string, long)>.Fail(r.Message, r.ErrorCode, r.TraceId);
    }
    OperationResult<string> UndoLastPendingCommand(string bgiRoot);
    SchedulerRuntimeState? ReadRuntimeState(string bgiRoot);
    IReadOnlyList<PendingEngineCommand> ReadPendingCommands(string bgiRoot, long lastHandledCmdSeq);
    IReadOnlyList<PendingEngineCommand> ReadPendingCommands(
        string bgiRoot,
        long lastHandledCmdSeq,
        string? runtimeQueueGeneration,
        IReadOnlyList<CommandAckRecord>? runtimeAcks = null) =>
        ReadPendingCommands(bgiRoot, lastHandledCmdSeq);
    void SaveSingleGroupBreakpoint(string bgiRoot, string groupName, int completedIdx);
    OperationResult ClearBreakpoints(string bgiRoot);
    (bool LinkedStartEnabled, bool AutoEnterEnabled) ReadLinkedStartStatus(string bgiRoot);
    OperationResult OptimizeFightFinishDetectConfig(string bgiRoot);
    OperationResult CreatePresetScriptGroup(string bgiRoot, string groupName, IReadOnlyList<string> jsScriptFolderNames);
}

/// <summary>
/// 全图鉴目标目录与配置组战斗策略透视端口
/// </summary>
public interface ITargetCatalogProvider
{
    IReadOnlyList<TargetOption> GetUnifiedTargets(string bgiRoot, bool forceRefresh = false);
    (TargetOption? ExactMatch, List<TargetOption> Candidates) ResolveTarget(string bgiRoot, string query);
    List<TargetOption> FilterByCategoryOrKeyword(string bgiRoot, string? filter);
    List<string> ResolveStageRoutes(string bgiRoot, FarmStage stage, bool preferNahidaRoutes = false);
    OperationResult CreateScriptGroupFromTarget(string bgiRoot, TargetOption entry, string? customName = null);
    IReadOnlyList<ScriptGroupStrategyInfo> InspectScriptGroupStrategies(string bgiRoot);
    IReadOnlyList<string> ListAvailableAutoFightStrategies(string bgiRoot);
    OperationResult UpdateScriptGroupCombatStrategy(string bgiRoot, string groupName, string newStrategyName, bool allowWhenBgiRunning = false);
    void InvalidateCache();
    /// <summary>跨端 10：资源同步或本地配置组变化后触发，供所有已打开界面与 QQ 菜单联动刷新</summary>
    event Action<string>? CatalogRefreshed { add { } remove { } }
}

/// <summary>
/// 跨端统一任务记录持久化端口（含持久化短号、崩溃重启对账与 QQ 消息幂等去重）
/// </summary>
public interface IOperationLedgerStore
{
    Operations.TrackedOperationRecord CreateOperation(
        string actionKind,
        string summary,
        Operations.OperationSessionContext session,
        string targetAccountKey,
        string targetAccountLabel,
        string targetInstance = "default",
        string? parentOperationId = null);

    Operations.TrackedOperationRecord? FindBySourceMessageId(string? sourceMessageId);
    Operations.TrackedOperationRecord? FindByIdOrNumber(string idOrNumber);
    Operations.TrackedOperationRecord? GetLatest(string? accountKey = null);
    IReadOnlyList<Operations.TrackedOperationRecord> GetRecent(int maxCount = 25);
    void Upsert(Operations.TrackedOperationRecord record);
}

/// <summary>
/// 宿主能力探测快照（官方 0.67.0 可选本机健康/版本/实时日志与 Pulonia 能力状态）
/// </summary>
public sealed record HostCapabilitySnapshot(
    bool ExternalAccessEnabled,
    bool ExternalHealthReachable,
    string HostVersion,
    int? HostProcessId,
    string InstanceRole,
    string ParamDomainCapability, // "Available" | "Disabled" | "Unverified"
    string LiveLogCapability,     // "Available" | "Disabled" | "Unverified"
    string PuloniaCapability,     // "Available" | "Disabled" | "Unverified"
    DateTime CheckedAtUtc,
    string SummaryNote);

/// <summary>
/// BetterGI 0.67.0+ 可选只读外部能力探测端口（未启用时零报错返回 Disabled）
/// </summary>
public interface IBetterGiExternalProbe
{
    Task<HostCapabilitySnapshot> ProbeCapabilitiesAsync(CompanionSettings settings, string bgiRoot, CancellationToken ct = default);
    Task<OperationResult<string>> TriggerPuloniaPlanAsync(string bgiRoot, string planId, CancellationToken ct = default);
}

/// <summary>
/// 多账号免密保险箱端口
/// </summary>
public interface IAccountVaultStore
{
    IReadOnlyList<SavedAccountProfile> GetProfiles();
    SavedAccountProfile? FindProfile(string query, IDictionary<string, string>? aliases = null);
    SavedAccountProfile? FindOtherProfile(string? currentAccountKey, string? currentUid, IDictionary<string, string>? aliases = null);
    SavedAccountProfile? GetProfileByIndex(int oneBasedIndex);
    OperationResult SaveCurrentRegistryProfile(string accountKey, string uid, string alias);
    OperationResult UpdateAlias(string selector, string newAlias, IDictionary<string, string>? settingsAliases = null);
    OperationResult ApplyProfileAndSwapProgress(string bgiRoot, string? fromAccountKey, SavedAccountProfile target);
    void ArchiveCurrentProgressFile(string bgiRoot, string accountKey);
    void SwapProgressFiles(string bgiRoot, string? fromAccountKey, string? toAccountKey);
    FarmPlan? SwapAccountSchedulePlan(string bgiRoot, string? fromAccountKey, string? toAccountKey);
}

/// <summary>
/// 冷却记忆持久化端口
/// </summary>
public interface ICooldownStore
{
    void RecordCompleted(string accountKey, string groupName, string category, DateTime? completedAt = null);
    (bool IsOnCooldown, DateTime? ReadyAt, string Reason) CheckCooldown(string accountKey, string groupName, string category);
    IReadOnlyList<ActiveCooldownItem> GetActiveCooldowns(string accountKey);
    bool ClearCooldown(string accountKey, string? groupName = null);
}

/// <summary>
/// L3 大模型 Agent 增强上下文（近 6 轮对话历史、当前账号 6 场景队伍、冷却状态、今日开放秘境与动态检索候选）
/// </summary>
public sealed record AiAgentContext(
    IReadOnlyList<(string Role, string Content)> RecentHistory,
    string TodayOpenDomainsSummary,
    string AccountPartiesSummary,
    IReadOnlyList<string> ActiveCooldownNames);

/// <summary>
/// AI 意图兜底客户端端口（可选 OpenAI 兼容大模型，支持多轮上下文规划与连通性检测）
/// </summary>
public interface IAiIntentClient
{
    Task<(IReadOnlyList<string> Commands, string? NaturalReply)> TryTranslateAsync(
        CompanionSettings settings,
        string userMessage,
        SessionSnapshot currentState,
        IReadOnlyList<string> sampleTargetNames,
        IReadOnlyList<string> accountLabels,
        CancellationToken ct = default,
        AiAgentContext? extraContext = null);

    Task<(bool Ok, string Message)> TestConnectionAsync(
        CompanionSettings settings,
        CancellationToken ct = default);
}

/// <summary>
/// 插件设置读写端口
/// </summary>
public interface ISettingsStore
{
    CompanionSettings Current { get; }
    void Save();
    OperationResult TrySave()
    {
        try { Save(); return OperationResult.Success("设置已保存"); }
        catch (Exception ex) { return OperationResult.Fail($"保存设置失败：{ex.Message}", "SETTINGS_SAVE_ERR"); }
    }
    string DataDirectory { get; }
}

/// <summary>
/// 实时状态快照源端口（封装增量日志流 + 多账号账本）
/// </summary>
public interface ISessionSnapshotSource
{
    bool IsAccountSwitchLocked { get; }

    SessionSnapshot ReadSnapshot(
        string bgiRoot,
        bool isBgiRunning,
        bool isGenshinRunning,
        bool isChildSessionActive,
        uint? childSessionId,
        bool isSwitchingAccount,
        bool isInNoAccountStandby,
        IDictionary<string, string> aliases);

    List<string> ConsumePendingAlerts();
    List<(string GroupName, DateTime CompletedAt, string? OwnerAccountKey)> ConsumeCompletedGroups();
    string? ConsumeAccountSwitchNotice();
    void ResetSessionBaseline(string bgiRoot);
    void LockExpectedAccountSwitch(string targetUid, TimeSpan duration);
    void ForceReportAccountUid(string uid, IDictionary<string, string> aliases);
    AccountDisplayInfo ManualSwitchAccount(string? newAlias, IDictionary<string, string> aliases);
    IReadOnlyList<AccountSliceRecord> GetTodaySlices();
}

/// <summary>
/// QQ 机器人分步绑定诊断结果（证据 3：区分缺宿主 / 缺应用资料 / 缺主人绑定 / 已就绪）
/// </summary>
public sealed record QqBindingDiagnostic(
    bool HasHostConfig,
    bool HasAppCredentials,
    bool HasOwnerOpenId,
    string StageCode,
    string Detail)
{
    public bool IsReadyToStart => string.Equals(StageCode, "ready", StringComparison.OrdinalIgnoreCase);

    public string Headline => StageCode switch
    {
        "missing_host" => "第 1 步未完成：尚未找到 BetterGI 安装目录",
        "missing_config" => "第 1 步未完成：尚未生成 BetterGI 配置文件（User\\config.json）",
        "missing_app" => "第 2 步未完成：缺少 QQ 机器人 AppID 或 AppSecret",
        "missing_owner" => "第 3 步未完成：已填应用凭据，但尚未绑定你的 QQ 主人 OpenID",
        "ready" => "QQ 凭据与主人绑定已就绪",
        _ => "正在检查 QQ 绑定状态"
    };

    public string NextActionText => Detail;
}

/// <summary>
/// 远程控制机器人网关端口（供 UI 控制与主动预警推送）
/// </summary>
public interface IRemoteBotGateway : IDisposable
{
    bool IsRunning { get; }
    bool IsConnected { get; }
    string BotName { get; }
    string StatusSummary { get; }
    string MenuSyncStatus { get; }
    int HandledCommandCount { get; }
    string LastCommandLog { get; }
    /// <summary>P2 出门前放心走：最近一次由主人手机发起并成功回执的往返时间与摘要（无真实回包时为 null）</summary>
    DateTime? LastOwnerRoundTripUtc => null;
    string LastOwnerRoundTripSummary => string.Empty;
    /// <summary>证据 3/4：分步记录“等待手机消息 → 已收到 → 回复已提交（或失败原因）”</summary>
    DateTime? LastOwnerMessageReceivedUtc => null;
    DateTime? LastOwnerReplySubmittedUtc => null;
    string LastOwnerReplyError => string.Empty;
    QqBindingDiagnostic InspectBindingReadiness() => new(false, false, false, "unknown", StatusSummary);

    event Action? StatusChanged;
    event Action<string>? RemoteCommandHandled;

    void Start();
    void Stop();
    Task<bool> SendProactiveMessageAsync(string content);
    Task<bool> SendProactiveImageAlertAsync(string content, byte[]? jpegBytes) => SendProactiveMessageAsync(content);
    /// <summary>跨端 09：分别返回文字与图片的平台受理结果，绝不用 textOk 代表整条图文结果</summary>
    async Task<(bool TextSubmitted, bool ImageSubmitted, string Detail)> SendProactiveImageAlertDetailedAsync(string content, byte[]? jpegBytes)
    {
        bool ok = await SendProactiveImageAlertAsync(content, jpegBytes).ConfigureAwait(false);
        return (ok, jpegBytes != null && jpegBytes.Length > 0 && ok, ok ? "已提交" : "提交失败");
    }
    Task<(bool Ok, string Message)> SyncRemoteMenusAsync(int? groupMenuPage = null, bool force = false, CancellationToken ct = default);
}
