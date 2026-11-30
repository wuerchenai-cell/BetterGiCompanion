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

    /// <summary>分账号专属偏好（Key = AccountKey，如 uid:100000001）：记录每个号有无草神与挖矿/打怪/采花默认队伍</summary>
    public Dictionary<string, AccountFarmPreference> AccountPreferences { get; set; } = new(StringComparer.OrdinalIgnoreCase);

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
    Task<OperationResult> LaunchBetterGiAsync(string bgiRoot);
    OperationResult ExecutePowerAction(PostCompletionPowerAction action);

    Task<(byte[]? JpegBytes, string Caption)> CaptureScreenshotAsync(IntPtr selfHudHwnd);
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
    OperationResult<string> UndoLastPendingCommand(string bgiRoot);
    SchedulerRuntimeState? ReadRuntimeState(string bgiRoot);
    IReadOnlyList<PendingEngineCommand> ReadPendingCommands(string bgiRoot, long lastHandledCmdSeq);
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

    event Action? StatusChanged;
    event Action<string>? RemoteCommandHandled;

    void Start();
    void Stop();
    Task<bool> SendProactiveMessageAsync(string content);
    Task<bool> SendProactiveImageAlertAsync(string content, byte[]? jpegBytes) => SendProactiveMessageAsync(content);
    Task<(bool Ok, string Message)> SyncRemoteMenusAsync(int? groupMenuPage = null, bool force = false, CancellationToken ct = default);
}
