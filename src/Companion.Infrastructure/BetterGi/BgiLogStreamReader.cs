using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Companion.Core.Accounts;
using Companion.Core.Contracts;
using Companion.Core.Scheduling;
using Companion.Core.StateMachine;
using Companion.Infrastructure.Accounts;

namespace Companion.Infrastructure.BetterGi;

/// <summary>
/// 增量 BetterGI 日志流解析器：
/// O(1) 增量读 + 跨 0 点续读昨日日志 + 穿透 BetterGI 吞异常真假完成裁判 + 实时捕获战斗方案与焦点错位 + 通过 SessionStateReducer 输出唯一显式状态！
/// </summary>
public sealed partial class BgiLogStreamReader
{
    private sealed record PickupEvent(int LineIndex, string ItemName, DateTime? Timestamp, bool IsChest, int Count = 1, bool IsBagSync = false);

    private sealed class MutableGroupRun
    {
        public string GroupName { get; set; } = string.Empty;
        public int StartLine { get; set; }
        public DateTime? StartTime { get; set; }
        public DateTime? EndTime { get; set; }
        public int CompletedScripts { get; set; }
        public int TotalScripts { get; set; }
        public bool IsFinished { get; set; }
        public double TotalDurationSeconds { get; set; }
    }

    [GeneratedRegex(@"^\[(\d{2}:\d{2}:\d{2}\.\d{3})\]", RegexOptions.Compiled)]
    private static partial Regex LogHeaderRegex();

    [GeneratedRegex(@"配置组\s+""([^""]+)""\s+加载完成，共(\d+)个脚本", RegexOptions.Compiled)]
    private static partial Regex GroupLoadedRegex();

    [GeneratedRegex(@"配置组\s+""([^""]+)""\s+执行结束", RegexOptions.Compiled)]
    private static partial Regex GroupEndedRegex();

    [GeneratedRegex(@"开始执行地图追踪任务:\s*""([^""]+)""", RegexOptions.Compiled)]
    private static partial Regex PathingStartRegex();

    [GeneratedRegex(@"开始执行JS脚本:\s*""([^""]+)""", RegexOptions.Compiled)]
    private static partial Regex JsStartRegex();

    [GeneratedRegex(@"脚本执行结束:\s*""([^""]+)"",\s*耗时:\s*(?:(\d+)分)?([\d.]+)秒", RegexOptions.Compiled)]
    private static partial Regex TaskEndRegex();

    [GeneratedRegex(@"交互或拾取[：:]\s*""([^""]+)""", RegexOptions.Compiled)]
    private static partial Regex PickupRegex();

    [GeneratedRegex(@"识别到的队伍角色:\s*""([^""]+)""", RegexOptions.Compiled)]
    private static partial Regex PartyMembersRegex();

    [GeneratedRegex(@"匹配到战斗脚本[：:]\s*""([^""]+)""", RegexOptions.Compiled)]
    private static partial Regex CombatStrategyRegex();

    [GeneratedRegex(@"当前获取焦点的窗口为:\s*([^，,\r\n]+)，不是原神，暂停", RegexOptions.Compiled)]
    private static partial Regex FocusMismatchRegex();

    [GeneratedRegex(@"\[HUD_SCHEDULER\]\s+STAGE\s+(\d+)/(\d+)\s+GROUP=""([^""]+)""\s+LIMIT_MIN=(\d+)\s+ROUTES=(\d+)\s+OFFSET=(\d+)\s+NEXT=""([^""]*)""", RegexOptions.Compiled)]
    private static partial Regex SchedulerStageRegex();

    [GeneratedRegex(@"\[HUD_SCHEDULER\]\s+ROUTE\s+(\d+)/(\d+)\s+GROUP=""([^""]+)""", RegexOptions.Compiled)]
    private static partial Regex SchedulerRouteRegex();

    [GeneratedRegex(@"\[HUD_SCHEDULER\]\s+GROUP_COMPLETED\s+GROUP=""([^""]+)""", RegexOptions.Compiled)]
    private static partial Regex SchedulerGroupCompletedRegex();

    [GeneratedRegex(@"\[HUD_SCHEDULER\]\s+GROUP_INCOMPLETE\s+GROUP=""([^""]+)""", RegexOptions.Compiled)]
    private static partial Regex SchedulerGroupIncompleteRegex();

    [GeneratedRegex(@"\[HUD_SCHEDULER\]\s+STANDBY\b.*?REASON=""([^""]*)""", RegexOptions.Compiled)]
    private static partial Regex SchedulerStandbyReasonRegex();

    [GeneratedRegex(@"\[HUD_SCHEDULER\]\s+INTERRUPT_PUSH\s+NEW=""([^""]+)""\s+SUSPENDED=""([^""]+)""\s+DEPTH=(\d+)", RegexOptions.Compiled)]
    private static partial Regex SchedulerInterruptPushRegex();

    [GeneratedRegex(@"\[HUD_SCHEDULER\]\s+INTERRUPT_POP\s+RESUMING=""([^""]+)""\s+NEXT_IDX=(\d+)\s+REM_MIN=(\d+)\s+DEPTH=(\d+)", RegexOptions.Compiled)]
    private static partial Regex SchedulerInterruptPopRegex();

    [GeneratedRegex(@"\[HUD_SCHEDULER\]\s+INVENTORY_DONE\s+SUMMARY=""([^""]*)""", RegexOptions.Compiled)]
    private static partial Regex SchedulerInventoryDoneRegex();

    [GeneratedRegex(@"\[HUD_SCHEDULER\]\s+SOLO_DONE\s+NAME=""([^""]+)""\s+STATUS=""([^""]*)""", RegexOptions.Compiled)]
    private static partial Regex SchedulerSoloDoneRegex();

    [GeneratedRegex(@"\[HUD_SCHEDULER\]\s+ACCOUNT_READY\s+LABEL=""([^""]*)""", RegexOptions.Compiled)]
    private static partial Regex SchedulerAccountReadyRegex();

    [GeneratedRegex(@"\[HUD_SCHEDULER\]\s+BAG_SYNC\s+ITEM=""([^""]+)""\s+BEFORE=(\d+)\s+AFTER=(\d+)\s+GAINED=(\d+)", RegexOptions.Compiled)]
    private static partial Regex SchedulerBagSyncRegex();

    [GeneratedRegex(@"\[HUD_SCHEDULER\]\s+TASK_REWARDS\s+KIND=""([^""]*)""\s+GROUP=""([^""]*)""\s+DATA=(\{.+\})", RegexOptions.Compiled)]
    private static partial Regex SchedulerTaskRewardsRegex();

    [GeneratedRegex(@"\[HUD_SCHEDULER\]\s+PARTY_SWITCHED\s+NAME=""([^""]+)""\s+OK=([01])", RegexOptions.Compiled)]
    private static partial Regex SchedulerPartySwitchedRegex();

    private readonly ISchedulerEngineBridge _bridge;
    private readonly ItemAssetCatalog? _itemAssets;

    // 增量文件指针与指纹
    private string _cachedLogPath = string.Empty;
    private long _cachedByteOffset;
    private DateTime _cachedWriteUtc = DateTime.MinValue;
    private byte[] _headFingerprint = Array.Empty<byte>();
    private int _lineCount;
    private int _sessionBaselineLine = -1;
    private DateTime? _sessionBaselineTime;
    private bool _isHistoricalLoad;

    // 解析出的事件缓存
    private readonly List<PickupEvent> _pickups = new();
    private readonly List<int> _nahidaScanLines = new();
    private readonly Dictionary<string, int> _stageLogPickedCount = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _stageBagSupplementedCount = new(StringComparer.Ordinal);
    private readonly List<DateTime> _stuckTimes = new();
    private readonly List<MutableGroupRun> _groupRuns = new();
    private readonly List<RouteIssueEntry> _routeIssues = new();
    private readonly List<string> _pendingAlerts = new();
    private readonly List<(string GroupName, DateTime CompletedAt, int LineIndex)> _pendingCompletedGroups = new();

    // 状态追踪字段（只向 SessionStateReducer 喂事实，不再自己胡乱拼 Status！）
    private DateTime? _lastParsedTime;
    private bool _logIsChildSession;
    private bool _logSaysRunning;
    private bool _logSaysPaused;
    private bool _logSaysStoppedByCancel;
    private bool _logSaysSchedulerActive;
    private bool _logSaysStandby;
    private bool _logSaysGateStandby;

    private string _groupName = "未检测到活动配置组";
    private string _currentTaskName = "--";
    private string _liveActionBadge = string.Empty;
    private string _activeCombatStrategy = string.Empty;
    private string _detectedPartyMembers = string.Empty;
    private int _loadedTaskCount;
    private int _thisRunCompleted;
    private int _thisRunSuccessCount;
    private int _thisRunIncompleteCount;
    private bool _lastRunWasIncomplete;
    private bool _lastRunWasCancelled;
    private string _lastIncompleteReason = string.Empty;
    private DateTime? _sessionStartTime;
    private DateTime? _sessionEndTime;
    private DateTime? _lastActivityTime;
    private DateTime? _pauseBeganAt;
    private double _pausedTotalSeconds;
    private int _sessionFightCount;
    private int _sessionDeathCount;
    private DateTime? _lastDeathAt;
    private int _fightDetectOk;
    private int _fightDetectFail;
    private int _fightTimeout;

    // 排班上下文与穿透报错裁判
    private int _schedStageIdx;
    private int _schedTotalStages;
    private string _schedGroup = string.Empty;
    private int _schedLimitMin;
    private DateTime? _schedStageStartTime;
    private string _schedNextHint = string.Empty;
    private int _schedDone;
    private int _schedTotal;
    private bool _schedIsInterrupt;
    private int _schedInterruptDepth;
    private string _schedSuspendedSummary = string.Empty;
    private int _stageRouteErrorCount;
    private string _stageLastErrorReason = string.Empty;
    private int _consecutiveFocusMismatch;
    private string _focusBlocker = string.Empty;
    private bool _curTaskCancelledOrIncomplete;
    private bool _groupCancelRequested;

    private bool _logFileJustRotated;

    public int CurrentLogLineCount => _lineCount;

    public BgiLogStreamReader(ISchedulerEngineBridge bridge, ItemAssetCatalog? itemAssets = null)
    {
        _bridge = bridge;
        _itemAssets = itemAssets;
    }

    public List<string> ConsumePendingAlerts()
    {
        var list = new List<string>(_pendingAlerts);
        _pendingAlerts.Clear();
        return list;
    }

    public List<(string GroupName, DateTime CompletedAt, int LineIndex)> ConsumeCompletedGroups()
    {
        var list = new List<(string, DateTime, int)>(_pendingCompletedGroups);
        _pendingCompletedGroups.Clear();
        return list;
    }

    public void ResetSessionBaseline(string bgiRoot)
    {
        SyncIncrementalLog(GetTodayLogPath(bgiRoot));
        _sessionBaselineLine = _lineCount;
        _sessionBaselineTime = DateTime.Now;
        _sessionFightCount = 0;
        _sessionDeathCount = 0;
    }

    public SessionSnapshot ReadSnapshot(
        string bgiRoot,
        bool isBgiRunning,
        bool isGenshinRunning,
        bool isChildSessionActive,
        uint? childSessionId,
        bool isSwitchingAccount,
        bool isInNoAccountStandby,
        AccountLedgerStore? ledger,
        IDictionary<string, string>? aliases)
    {
        SyncIncrementalLog(GetTodayLogPath(bgiRoot));

        AccountDisplayInfo curAcc = new();
        IReadOnlyList<AccountSliceRecord> todaySlices = Array.Empty<AccountSliceRecord>();
        if (ledger != null)
        {
            if (_logFileJustRotated)
            {
                _logFileJustRotated = false;
                ledger.OnLogFileRotated(_lineCount);
            }
            (curAcc, _) = ledger.SyncAccount(_lineCount, aliases ?? new Dictionary<string, string>());
            todaySlices = ledger.GetTodaySlices();
        }

        var rawRt = _logSaysSchedulerActive ? _bridge.ReadRuntimeState(bgiRoot) : null;
        // A08 修复：校验 runtime_state.json 鲜度（超 20 分钟无更新且非待命态视为陈旧镜像，避免重启复用过期状态）
        bool rtIsStale = false;
        if (rawRt != null && rawRt.UpdatedAtUtcMs > 0)
        {
            long ageMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - rawRt.UpdatedAtUtcMs;
            string modeLow = (rawRt.Mode ?? string.Empty).Trim().ToLowerInvariant();
            bool isStandbyMode = modeLow is "standby" or "gate_standby";
            if (!isStandbyMode && ageMs > 20 * 60 * 1000)
            {
                rtIsStale = true;
            }
        }
        var rt = rtIsStale ? null : rawRt;
        var phase = SessionStateReducer.ComputePhase(new SessionStateReducer.RawInputs(
            isBgiRunning,
            isSwitchingAccount,
            isInNoAccountStandby,
            _logSaysPaused,
            _logSaysRunning,
            _logSaysStoppedByCancel,
            _logSaysSchedulerActive,
            _logSaysStandby,
            _logSaysGateStandby,
            rt?.Mode));

        bool isActivelyWorking = phase is SessionRunPhase.RunningNormalGroup or SessionRunPhase.RunningScheduler;
        bool isSchedPhase = phase is SessionRunPhase.RunningScheduler or SessionRunPhase.StandbyReady or SessionRunPhase.GateStandby;
        bool rtActiveForQueue = rt != null && !string.Equals(rt.Mode, "cancelled", StringComparison.OrdinalIgnoreCase) && !string.Equals(rt.Mode, "done", StringComparison.OrdinalIgnoreCase);
        bool showSchedQueue = isSchedPhase || (phase == SessionRunPhase.Paused && _logSaysSchedulerActive && rtActiveForQueue);
        IReadOnlyList<PendingEngineCommand> pendingCmds = showSchedQueue && _bridge != null
            ? _bridge.ReadPendingCommands(bgiRoot, rt?.LastHandledCmdSeq ?? 0, rt?.QueueGeneration, rt?.RecentCommandAcks)
            : Array.Empty<PendingEngineCommand>();

        // 停滞秒数与卡死次数严格受显式状态机约束：非作业态（如 StandbyReady / GateStandby / Paused）一律归零！
        double stallSeconds = isActivelyWorking && _lastActivityTime.HasValue
            ? Math.Max(0, (DateTime.Now - _lastActivityTime.Value).TotalSeconds)
            : 0;
        DateTime stuckCutoff = DateTime.Now.AddMinutes(-3);
        int recentStuck = isActivelyWorking ? _stuckTimes.Count(t => t >= stuckCutoff) : 0;

        int totalTasks = isSchedPhase && _schedTotal > 0 ? _schedTotal : _loadedTaskCount;
        int completedTasks = isSchedPhase && _schedTotal > 0
            ? Math.Clamp(_schedDone, 0, _schedTotal)
            : _thisRunCompleted;
        string displayGroup = isSchedPhase && !string.IsNullOrWhiteSpace(_schedGroup) ? _schedGroup : _groupName;

        // 拾取分账聚合（本次 / 本号今日 / 全号今日）
        int sessionMinLine = _sessionBaselineLine >= 0 ? _sessionBaselineLine : (_groupRuns.LastOrDefault()?.StartLine ?? 0);
        var sessDict = new Dictionary<string, int>(StringComparer.Ordinal);
        var accDict = new Dictionary<string, int>(StringComparer.Ordinal);
        var allDict = new Dictionary<string, int>(StringComparer.Ordinal);
        int sessChests = 0;
        int sessNahidaBonus = 0;

        foreach (var ev in _pickups)
        {
            allDict[ev.ItemName] = allDict.TryGetValue(ev.ItemName, out int ac) ? ac + ev.Count : ev.Count;
            var owner = todaySlices.Count > 0 ? ledger?.ResolveSliceForLine(ev.LineIndex, todaySlices) : null;
            if (owner == null || string.Equals(owner.AccountKey, curAcc.AccountKey, StringComparison.OrdinalIgnoreCase))
            {
                accDict[ev.ItemName] = accDict.TryGetValue(ev.ItemName, out int c) ? c + ev.Count : ev.Count;
            }
            if (ev.LineIndex >= sessionMinLine)
            {
                sessDict[ev.ItemName] = sessDict.TryGetValue(ev.ItemName, out int sc) ? sc + ev.Count : ev.Count;
                if (ev.IsChest) sessChests += ev.Count;
                if (ev.IsBagSync) sessNahidaBonus += ev.Count;
            }
        }
        int sessNahidaScans = _nahidaScanLines.Count(l => l >= sessionMinLine);

        _itemAssets?.EnsureLoaded(bgiRoot);
        var sessLoot = sessDict.OrderByDescending(kv => kv.Value)
            .Select(kv => _itemAssets != null ? _itemAssets.CreateLootEntry(kv.Key, kv.Value) : new LootEntry(kv.Key, kv.Value))
            .ToList();
        var accLoot = accDict.OrderByDescending(kv => kv.Value)
            .Select(kv => _itemAssets != null ? _itemAssets.CreateLootEntry(kv.Key, kv.Value) : new LootEntry(kv.Key, kv.Value))
            .ToList();
        var allLoot = allDict.OrderByDescending(kv => kv.Value)
            .Select(kv => _itemAssets != null ? _itemAssets.CreateLootEntry(kv.Key, kv.Value) : new LootEntry(kv.Key, kv.Value))
            .ToList();
        var sessSeries = _itemAssets != null ? _itemAssets.ComputeSeriesSummaries(sessDict) : new List<MaterialSeriesSummary>();
        var accSeries = _itemAssets != null ? _itemAssets.ComputeSeriesSummaries(accDict) : new List<MaterialSeriesSummary>();
        int sessTotal = sessDict.Values.Sum();

        DateTime elapsedEnd = isActivelyWorking ? DateTime.Now : (_sessionEndTime ?? _lastActivityTime ?? DateTime.Now);
        double elapsedSec = _sessionStartTime.HasValue
            ? Math.Max(0, (elapsedEnd - _sessionStartTime.Value).TotalSeconds - _pausedTotalSeconds)
            : 0;
        double? etaMin = null;
        if (isActivelyWorking && totalTasks > 0 && _thisRunCompleted >= 1 && completedTasks < totalTasks && elapsedSec > 5)
        {
            etaMin = (elapsedSec / 60.0 / _thisRunCompleted) * (totalTasks - completedTasks);
        }

        double rateHrs = _sessionBaselineTime.HasValue
            ? Math.Max(0, (elapsedEnd - _sessionBaselineTime.Value).TotalHours)
            : elapsedSec / 3600.0;
        double itemsPerHour = sessTotal > 0 && rateHrs >= 0.005 ? sessTotal / rateHrs : 0;

        var (suspendKey, suspendType, cancelKey, cancelType) = ReadHotkeyConfig(bgiRoot);

        return new SessionSnapshot
        {
            BgiRootPath = bgiRoot,
            IsBgiProcessRunning = isBgiRunning,
            IsGenshinProcessRunning = isGenshinRunning,
            IsChildSession = isChildSessionActive || _logIsChildSession,
            ChildSessionId = childSessionId,
            Phase = phase,
            GroupName = displayGroup,
            CurrentTaskName = _currentTaskName,
            LiveActionBadge = phase == SessionRunPhase.StandbyReady ? "原地待命" : _liveActionBadge,
            ActiveCombatStrategyName = _activeCombatStrategy,
            DetectedPartyMembers = _detectedPartyMembers,
            TotalTasks = totalTasks,
            CompletedTasks = completedTasks,
            ThisRunCompletedCount = _thisRunCompleted,
            SuccessCount = _thisRunSuccessCount,
            IncompleteCount = _thisRunIncompleteCount,
            LastRunWasIncomplete = _lastRunWasIncomplete,
            LastRunWasCancelled = _lastRunWasCancelled,
            LastIncompleteReason = _lastIncompleteReason,
            SchedulerStageIndex = _schedStageIdx,
            SchedulerTotalStages = _schedTotalStages,
            SchedulerStageGroup = _schedGroup,
            SchedulerLimitMinutes = _schedLimitMin,
            SchedulerStageStartTime = _schedStageStartTime,
            SchedulerNextHint = _schedNextHint,
            SchedulerIsInterrupted = showSchedQueue && (_schedIsInterrupt || (rt?.ActiveIsInterrupt ?? false)),
            SchedulerInterruptDepth = showSchedQueue ? Math.Max(_schedInterruptDepth, rt?.InterruptDepth ?? 0) : 0,
            SchedulerSuspendedSummary = showSchedQueue ? (!string.IsNullOrWhiteSpace(rt?.SuspendedSummary) ? rt!.SuspendedSummary : _schedSuspendedSummary) : string.Empty,
            SchedulerSuspendedStack = showSchedQueue && rt?.SuspendedStack != null ? rt.SuspendedStack : Array.Empty<string>(),
            SchedulerQueuedGroups = showSchedQueue && rt?.QueuedGroups != null ? rt.QueuedGroups : Array.Empty<string>(),
            SchedulerQueuedStageIds = showSchedQueue && rt?.QueuedStageIds != null ? rt.QueuedStageIds : Array.Empty<string>(),
            EngineRunId = rt?.EngineRunId ?? string.Empty,
            QueueGeneration = rt?.QueueGeneration ?? string.Empty,
            ActiveStageId = rt?.ActiveStageId ?? string.Empty,
            IsRuntimeMirrorStale = rtIsStale,
            PendingEngineCommands = pendingCmds,
            RecentCommandAcks = rt?.RecentCommandAcks ?? new List<CommandAckRecord>(),
            RecentGoalResults = rt?.RecentGoalResults ?? new List<GoalResultRecord>(),
            ActiveTriggers = rt?.ActiveTriggers ?? new List<string>(),
            SessionStartTime = _sessionStartTime,
            LastActivityTime = _lastActivityTime,
            EffectiveElapsedSeconds = elapsedSec,
            PausedTotalSeconds = _pausedTotalSeconds,
            StallSeconds = stallSeconds,
            RecentStuckRecoveries = recentStuck,
            ConsecutiveFocusMismatchCount = isActivelyWorking ? _consecutiveFocusMismatch : 0,
            FocusBlockingWindowName = isActivelyWorking ? _focusBlocker : string.Empty,
            EstimatedRemainingMinutes = etaMin,
            ItemsPerHour = itemsPerHour,
            SessionChestCount = sessChests,
            SessionFightCount = _sessionFightCount,
            SessionDeathCount = _sessionDeathCount,
            SessionNahidaBonusCount = sessNahidaBonus,
            SessionNahidaScanCount = sessNahidaScans,
            TodayFightDetectSuccessCount = _fightDetectOk,
            TodayFightDetectFailCount = _fightDetectFail,
            TodayFightTimeoutCount = _fightTimeout,
            CurrentAccount = curAcc,
            SessionLoot = sessLoot,
            SessionTotalLootCount = sessTotal,
            SessionSeriesSummaries = sessSeries,
            AccountTodayLoot = accLoot,
            AccountTodayTotalLootCount = accDict.Values.Sum(),
            AccountTodaySeriesSummaries = accSeries,
            TodayLoot = allLoot,
            TodayTotalLootCount = allDict.Values.Sum(),
            TodayGroupRuns = _groupRuns.Select(r => new GroupRunRecord(
                r.GroupName, curAcc.AccountKey, r.StartTime, r.EndTime, r.CompletedScripts, r.TotalScripts, r.IsFinished, r.TotalDurationSeconds)).ToList(),
            RouteIssues = _routeIssues
                .GroupBy(i => (i.ScriptName, i.Reason), new IssueKeyComparer())
                .Select(g => new RouteIssueEntry(g.Key.ScriptName, g.Last().FolderPath, g.Key.Reason, g.Sum(x => x.Count)))
                .OrderByDescending(x => x.Count)
                .Take(40)
                .ToList(),
            SuspendHotkey = suspendKey,
            SuspendHotkeyType = suspendType,
            CancelHotkey = cancelKey,
            CancelHotkeyType = cancelType,
            LogLineCount = _lineCount
        };
    }

    public static string GetTodayLogPath(string bgiRoot) =>
        Path.Combine(bgiRoot, "log", $"better-genshin-impact{DateTime.Now:yyyyMMdd}.log");

    private bool SyncIncrementalLog(string logPath)
    {
        // A08 修复：跨 0 点当天日志未生成时，先继续跟读已缓存昨日日志；若是跨午夜冷启动无缓存，自动回溯查找昨日有效日志！
        if (!File.Exists(logPath))
        {
            if (!string.IsNullOrEmpty(_cachedLogPath) && File.Exists(_cachedLogPath))
            {
                logPath = _cachedLogPath;
            }
            else
            {
                string? logDir = Path.GetDirectoryName(logPath);
                string yestPath = string.IsNullOrWhiteSpace(logDir)
                    ? string.Empty
                    : Path.Combine(logDir, $"better-genshin-impact{DateTime.Now.AddDays(-1):yyyyMMdd}.log");
                if (!string.IsNullOrWhiteSpace(yestPath) && File.Exists(yestPath))
                    logPath = yestPath;
                else
                    return false;
            }
        }

        if (!string.IsNullOrEmpty(_cachedLogPath) &&
            !string.Equals(_cachedLogPath, logPath, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(_cachedLogPath))
        {
            try
            {
                if (new FileInfo(_cachedLogPath).Length > _cachedByteOffset)
                    SyncIncrementalLog(_cachedLogPath);
            }
            catch { }
        }

        try
        {
            var fi = new FileInfo(logPath);
            long len = fi.Length;
            DateTime wt = fi.LastWriteTimeUtc;
            bool same = string.Equals(_cachedLogPath, logPath, StringComparison.OrdinalIgnoreCase);
            if (same && len == _cachedByteOffset && wt == _cachedWriteUtc) return false;

            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bool needReset = !same || len < _cachedByteOffset;
            if (!needReset && _headFingerprint.Length > 0 && len >= _headFingerprint.Length)
            {
                byte[] probe = new byte[_headFingerprint.Length];
                if (fs.Read(probe, 0, probe.Length) != probe.Length || !probe.AsSpan().SequenceEqual(_headFingerprint))
                    needReset = true;
            }

            if (needReset)
            {
                bool hadPrevFile = !string.IsNullOrEmpty(_cachedLogPath);
                // V2-Bug-01 修复：跨日切换新日志文件时，必须保留刚才递归补读昨日文件尾产出的待消费完成事件与警报！
                ResetCache(preservePendingEvents: hadPrevFile);
                _cachedLogPath = logPath;
                if (hadPrevFile) _logFileJustRotated = true;
            }

            if (_headFingerprint.Length == 0 && len > 0)
            {
                int hl = (int)Math.Min(64, len);
                _headFingerprint = new byte[hl];
                fs.Seek(0, SeekOrigin.Begin);
                int r = fs.Read(_headFingerprint, 0, hl);
                if (r < hl) Array.Resize(ref _headFingerprint, r);
            }

            long toRead = len - _cachedByteOffset;
            if (toRead <= 0) return false;

            byte[] buf = new byte[toRead];
            fs.Seek(_cachedByteOffset, SeekOrigin.Begin);
            int total = 0;
            while (total < buf.Length)
            {
                int n = fs.Read(buf, total, buf.Length - total);
                if (n <= 0) break;
                total += n;
            }
            if (total == 0) return false;

            int lastNl = Array.LastIndexOf(buf, (byte)'\n', total - 1);
            int procBytes;
            if (lastNl == total - 1)
            {
                procBytes = total;
            }
            else if (lastNl >= 0)
            {
                // 若尾行不是 \n 结尾，但尾行本身包含完整日志时间戳前缀 '[' ... ']'，直接完整读取不丢最后一行！
                int tailLen = total - (lastNl + 1);
                bool tailLooksComplete = tailLen >= 12 && buf[lastNl + 1] == (byte)'[';
                procBytes = (tailLooksComplete || (DateTime.UtcNow - wt).TotalSeconds > 1.0) ? total : lastNl + 1;
            }
            else
            {
                bool lineLooksComplete = total >= 12 && buf[0] == (byte)'[';
                procBytes = (lineLooksComplete || (total < 4096 && (DateTime.UtcNow - wt).TotalSeconds > 1.0)) ? total : 0;
            }
            if (procBytes == 0) return false;

            _cachedByteOffset += procBytes;
            _cachedWriteUtc = wt;

            // 从实际打开的日志文件名提取真实日期（Bug-23 修复：00:02 续读昨日日志时绝不把 23:55 错拼成明天！）
            DateTime logFileDate = ExtractDateFromLogPath(logPath);
            _isHistoricalLoad = needReset;
            using var sr = new StringReader(Encoding.UTF8.GetString(buf, 0, procBytes));
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                ProcessLine(_lineCount++, line, logFileDate);
            }
            _isHistoricalLoad = false;
            return true;
        }
        catch { return false; }
    }

    private void ProcessLine(int idx, string line, DateTime today)
    {
        var hdr = LogHeaderRegex().Match(line);
        if (hdr.Success && TimeSpan.TryParseExact(hdr.Groups[1].Value, @"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture, out var ts))
        {
            _lastParsedTime = today.Add(ts);
        }
        if (line.Contains("[ChildSession:", StringComparison.Ordinal)) _logIsChildSession = true;

        // 0. 调度器协议事件
        if (line.Contains("[HUD_SCHEDULER]", StringComparison.Ordinal))
        {
            ProcessSchedulerMarker(line, idx);
            return;
        }

        // 1. 配置组开始
        var gm = GroupLoadedRegex().Match(line);
        if (gm.Success)
        {
            _logSaysSchedulerActive = false;
            _logSaysStandby = false;
            _logSaysGateStandby = false;
            _logSaysRunning = true;
            _logSaysPaused = false;
            _logSaysStoppedByCancel = false;
            _curTaskCancelledOrIncomplete = false;
            _groupCancelRequested = false;
            _stageRouteErrorCount = 0;
            _stageLastErrorReason = string.Empty;
            _consecutiveFocusMismatch = 0;
            _focusBlocker = string.Empty;

            _groupName = gm.Groups[1].Value;
            int.TryParse(gm.Groups[2].Value, out _loadedTaskCount);
            _thisRunCompleted = 0;
            _thisRunSuccessCount = 0;
            _thisRunIncompleteCount = 0;
            _lastRunWasIncomplete = false;
            _lastRunWasCancelled = false;
            _lastIncompleteReason = string.Empty;
            _currentTaskName = "--";
            _liveActionBadge = "准备中";
            _sessionStartTime = _lastParsedTime;
            _sessionEndTime = null;
            _lastActivityTime = _lastParsedTime;
            _pauseBeganAt = null;
            _pausedTotalSeconds = 0;
            _sessionFightCount = 0;
            _sessionDeathCount = 0;
            _groupRuns.Add(new MutableGroupRun { GroupName = _groupName, StartLine = idx, StartTime = _lastParsedTime, TotalScripts = _loadedTaskCount });
            return;
        }

        // 2. 路线 / JS 启动
        var pm = PathingStartRegex().Match(line);
        if (pm.Success)
        {
            ClosePause();
            _currentTaskName = pm.Groups[1].Value;
            _curTaskCancelledOrIncomplete = false;
            _consecutiveFocusMismatch = 0;
            _focusBlocker = string.Empty;
            _logSaysRunning = true;
            _logSaysPaused = false;
            _liveActionBadge = "跑图中";
            _lastActivityTime = _lastParsedTime;
            return;
        }

        var jsm = JsStartRegex().Match(line);
        if (jsm.Success)
        {
            ClosePause();
            _currentTaskName = $"[JS] {jsm.Groups[1].Value}";
            _logSaysRunning = true;
            _logSaysPaused = false;
            _liveActionBadge = "脚本运行";
            _lastActivityTime = _lastParsedTime;
            return;
        }

        // 3. 焦点错位、F10 取消、BetterGI 吞异常捕获
        var focusM = FocusMismatchRegex().Match(line);
        if (focusM.Success)
        {
            _consecutiveFocusMismatch++;
            _focusBlocker = focusM.Groups[1].Value.Trim();
            _liveActionBadge = $"失焦({_focusBlocker})";
            return;
        }

        if (line.Contains("检测到您配置的停止快捷键", StringComparison.Ordinal))
        {
            _curTaskCancelledOrIncomplete = true;
            _groupCancelRequested = true;
            _consecutiveFocusMismatch = 0;
            _focusBlocker = string.Empty;
            // 故意保留 _logSaysPaused：若处于 F9 暂停死锁态，让 StateMachine 继续报告 Paused 以触发 F10→F9→F10 破锁！
            return;
        }

        if (line.Contains("此追踪脚本未正常走完", StringComparison.Ordinal))
        {
            _curTaskCancelledOrIncomplete = true;
            if (_logSaysSchedulerActive && !_groupCancelRequested)
            {
                _stageRouteErrorCount++;
                if (string.IsNullOrEmpty(_stageLastErrorReason)) _stageLastErrorReason = "追踪路线未正常走完";
            }
            _routeIssues.Add(new RouteIssueEntry(_currentTaskName, _groupName, "未正常走完", 1));
            return;
        }

        if (line.Contains("执行地图追踪时候发生错误:", StringComparison.Ordinal) ||
            line.Contains("此路线出现3次卡死，重试一次路线或放弃此路线", StringComparison.Ordinal) ||
            line.Contains("此路径存在纳西妲收集动作", StringComparison.Ordinal) ||
            line.Contains("队伍中没有纳西妲角色", StringComparison.Ordinal) ||
            line.Contains("无法执行此路径", StringComparison.Ordinal))
        {
            _curTaskCancelledOrIncomplete = true;
            _consecutiveFocusMismatch = 0;
            _focusBlocker = string.Empty;
            string detail = line.Trim();
            int markerIdx = line.IndexOf("发生错误:", StringComparison.Ordinal);
            if (markerIdx >= 0)
            {
                detail = line[(markerIdx + "发生错误:".Length)..].Trim().Trim('"');
            }
            else if (line.Contains("此路线出现3次卡死", StringComparison.Ordinal))
            {
                detail = "此路线连续3次卡死放弃";
            }
            else if (line.Contains("纳西妲", StringComparison.Ordinal))
            {
                detail = "路径需要纳西妲收集动作，但当前队伍缺少纳西妲无法执行";
            }
            else if (line.Contains("无法执行此路径", StringComparison.Ordinal))
            {
                detail = "条件不满足，无法执行此路径";
            }
            if (_logSaysSchedulerActive)
            {
                _stageRouteErrorCount++;
                if (!string.IsNullOrWhiteSpace(detail)) _stageLastErrorReason = detail;
            }
            _routeIssues.Add(new RouteIssueEntry(_currentTaskName, _groupName, detail, 1));
            return;
        }

        // 4. 脚本结束（被 F10 打断或未正常走完的不计入已完成条数！）
        var endM = TaskEndRegex().Match(line);
        if (endM.Success)
        {
            ClosePause();
            bool clean = !_curTaskCancelledOrIncomplete;
            _curTaskCancelledOrIncomplete = false;
            _consecutiveFocusMismatch = 0;
            _focusBlocker = string.Empty;
            if (clean)
            {
                _thisRunCompleted++;
                _thisRunSuccessCount++;
            }
            else
            {
                _thisRunIncompleteCount++;
            }
            _lastActivityTime = _lastParsedTime;
            _liveActionBadge = clean ? "切图中" : "已中止";
            if (_groupRuns.Count > 0)
            {
                var r = _groupRuns[^1];
                if (clean) r.CompletedScripts++;
                r.EndTime = _lastParsedTime;
            }
            return;
        }

        // 5. 暂停 / 恢复 / 配置组结束 / 退出
        if (line.Contains("快捷键触发暂停，等待解除", StringComparison.Ordinal))
        {
            _logSaysPaused = true;
            _liveActionBadge = "已暂停(F9)";
            _pauseBeganAt ??= _lastParsedTime;
            _lastActivityTime = _lastParsedTime;
            return;
        }
        if (line.Contains("暂停已经解除", StringComparison.Ordinal))
        {
            ClosePause();
            _logSaysPaused = false;
            _logSaysRunning = true;
            _liveActionBadge = "已恢复";
            _lastActivityTime = _lastParsedTime;
            return;
        }
        if (GroupEndedRegex().IsMatch(line))
        {
            ClosePause();
            bool cancelled = _groupCancelRequested;
            _groupCancelRequested = false;
            _curTaskCancelledOrIncomplete = false;
            _logSaysRunning = false;
            _logSaysPaused = false;
            _logSaysSchedulerActive = false;
            _logSaysStandby = false;
            _logSaysGateStandby = false;
            _logSaysStoppedByCancel = cancelled;
            _sessionEndTime = _lastParsedTime ?? DateTime.Now;
            _consecutiveFocusMismatch = 0;
            _focusBlocker = string.Empty;
            _liveActionBadge = string.Empty;
            bool incomplete = cancelled || _thisRunIncompleteCount > 0 || (_loadedTaskCount > 0 && _thisRunSuccessCount < _loadedTaskCount);
            _lastRunWasIncomplete = incomplete;
            _lastRunWasCancelled = cancelled;
            if (cancelled)
                _lastIncompleteReason = $"已中止 ({_thisRunSuccessCount}/{Math.Max(1, _loadedTaskCount)})";
            else if (_thisRunIncompleteCount > 0)
                _lastIncompleteReason = $"{_thisRunIncompleteCount} 条未正常走完 ({_thisRunSuccessCount}/{Math.Max(1, _loadedTaskCount)})";
            else if (_loadedTaskCount > 0 && _thisRunSuccessCount < _loadedTaskCount)
                _lastIncompleteReason = $"仅跑完 {_thisRunSuccessCount}/{_loadedTaskCount} 条";
            else
                _lastIncompleteReason = string.Empty;

            if (_groupRuns.Count > 0)
            {
                _groupRuns[^1].IsFinished = !incomplete;
                _groupRuns[^1].EndTime = _lastParsedTime;
            }
            return;
        }
        if (line.Contains("游戏已退出", StringComparison.Ordinal) || line.Contains("主窗体退出", StringComparison.Ordinal))
        {
            ClosePause();
            _logSaysRunning = false;
            _logSaysPaused = false;
            _logSaysSchedulerActive = false;
            _logSaysStandby = false;
            _logSaysGateStandby = false;
            _consecutiveFocusMismatch = 0;
            return;
        }

        // 6. 战斗方案、队伍、脱战健康、拾取、卡死与阵亡
        // 实机 Bug #2 修复：一旦 BetterGI 原生打印“切换队伍成功/已切换到”，立即清空旧阵容缓存，防止拿 50 分钟前的旧阵容误报“没有诺艾尔”
        if (line.Contains("切换队伍成功", StringComparison.Ordinal) ||
            line.Contains("队伍切换成功", StringComparison.Ordinal))
        {
            _detectedPartyMembers = string.Empty;
            _lastActivityTime = _lastParsedTime;
        }
        var partyM = PartyMembersRegex().Match(line);
        if (partyM.Success)
        {
            _detectedPartyMembers = partyM.Groups[1].Value.Trim();
            _sessionFightCount++;
            return;
        }
        var stratM = CombatStrategyRegex().Match(line);
        if (stratM.Success)
        {
            _activeCombatStrategy = stratM.Groups[1].Value.Trim();
            _liveActionBadge = "自动战斗";
            _lastActivityTime = _lastParsedTime;
            return;
        }
        if (line.Contains("未识别到战斗结束", StringComparison.Ordinal)) _fightDetectFail++;
        else if (line.Contains("识别到战斗结束", StringComparison.Ordinal)) _fightDetectOk++;
        else if (line.Contains("战斗超时结束", StringComparison.Ordinal)) _fightTimeout++;

        if (line.Contains("疑似卡死，尝试脱离", StringComparison.Ordinal))
        {
            if (_lastParsedTime.HasValue) _stuckTimes.Add(_lastParsedTime.Value);
            _liveActionBadge = "脱离卡死";
            _lastActivityTime = _lastParsedTime;
            return;
        }
        if (line.Contains("检测到复苏界面", StringComparison.Ordinal))
        {
            // 实机 Bug #6 修复：BetterGI 在战斗中与传七天神像复苏后常在 15 秒内连续打印 2 次“检测到复苏界面”，做 30 秒防重时间窗去重！
            DateTime deathTs = _lastParsedTime ?? DateTime.Now;
            if (_lastDeathAt.HasValue && Math.Abs((deathTs - _lastDeathAt.Value).TotalSeconds) < 30.0)
            {
                _lastActivityTime = _lastParsedTime;
                return;
            }
            _lastDeathAt = deathTs;
            _sessionDeathCount++;
            _routeIssues.Add(new RouteIssueEntry(_currentTaskName, _groupName, "角色阵亡", 1));
            _lastActivityTime = _lastParsedTime;
            return;
        }

        if (line.Contains("执行 纳西妲 长按E转圈拾取", StringComparison.Ordinal) ||
            line.Contains("纳西妲 长按E", StringComparison.Ordinal))
        {
            _nahidaScanLines.Add(idx);
            _liveActionBadge = "草神扫码";
            _lastActivityTime = _lastParsedTime;
            return;
        }

        var pickM = PickupRegex().Match(line);
        if (pickM.Success)
        {
            string item = pickM.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(item))
            {
                bool chest = item.Contains("宝箱", StringComparison.Ordinal);
                _pickups.Add(new PickupEvent(idx, item, _lastParsedTime, chest, Count: 1, IsBagSync: false));
                _stageLogPickedCount[item] = _stageLogPickedCount.TryGetValue(item, out int curPicked) ? curPicked + 1 : 1;
                _lastActivityTime = _lastParsedTime;
            }
            return;
        }

        if (line.Contains("到达路径点", StringComparison.Ordinal) ||
            line.Contains("粗略接近", StringComparison.Ordinal) ||
            line.Contains("传送完成", StringComparison.Ordinal))
        {
            _consecutiveFocusMismatch = 0;
            _focusBlocker = string.Empty;
            _liveActionBadge = "跑图中";
            _lastActivityTime = _lastParsedTime;
        }
    }

    private void ProcessSchedulerMarker(string line, int lineIndex)
    {
        var sm = SchedulerStageRegex().Match(line);
        if (sm.Success)
        {
            _logSaysSchedulerActive = true;
            _logSaysRunning = true;
            _logSaysStandby = false;
            _logSaysGateStandby = false;
            _logSaysPaused = false;
            _lastRunWasCancelled = false;
            int.TryParse(sm.Groups[1].Value, out _schedStageIdx);
            int.TryParse(sm.Groups[2].Value, out _schedTotalStages);
            _schedGroup = sm.Groups[3].Value;
            int.TryParse(sm.Groups[4].Value, out _schedLimitMin);
            int.TryParse(sm.Groups[5].Value, out _schedTotal);
            int.TryParse(sm.Groups[6].Value, out _schedDone);
            _schedNextHint = sm.Groups[7].Value;
            _schedIsInterrupt = line.Contains("INTERRUPT=1", StringComparison.Ordinal);
            _schedStageStartTime = _lastParsedTime ?? DateTime.Now;
            _stageRouteErrorCount = 0;
            _stageLastErrorReason = string.Empty;
            _stageLogPickedCount.Clear();
            _stageBagSupplementedCount.Clear();
            _consecutiveFocusMismatch = 0;
            _focusBlocker = string.Empty;
            _lastActivityTime = _lastParsedTime;
            return;
        }

        // V9 秘境 / 地脉 / 首领掉落回执统一入账（与大世界拾取共同汇入本次与本号今日账本）
        var rewM = SchedulerTaskRewardsRegex().Match(line);
        if (rewM.Success)
        {
            string jsonData = rewM.Groups[3].Value.Trim();
            try
            {
                using var doc = JsonDocument.Parse(jsonData);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (!string.IsNullOrWhiteSpace(prop.Name) && prop.Value.TryGetInt32(out int cnt) && cnt > 0)
                        {
                            _pickups.Add(new PickupEvent(lineIndex, prop.Name.Trim(), _lastParsedTime, IsChest: false, Count: cnt, IsBagSync: false));
                        }
                    }
                }
                _lastActivityTime = _lastParsedTime;
            }
            catch { }
            return;
        }

        // V8 草神（纳西妲）扫码采集背包真实净增差额补录（严格去重：只补「背包真实净增 - F键已统计 - 本阶段已补录」！）
        var bagM = SchedulerBagSyncRegex().Match(line);
        if (bagM.Success)
        {
            string item = bagM.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(item) && int.TryParse(bagM.Groups[4].Value, out int gained) && gained > 0)
            {
                int logPicked = _stageLogPickedCount.TryGetValue(item, out int lp) ? lp : 0;
                int alreadySupp = _stageBagSupplementedCount.TryGetValue(item, out int sp) ? sp : 0;
                int delta = gained - (logPicked + alreadySupp);
                if (delta > 0)
                {
                    _pickups.Add(new PickupEvent(lineIndex, item, _lastParsedTime, IsChest: false, Count: delta, IsBagSync: true));
                    _stageBagSupplementedCount[item] = alreadySupp + delta;
                }
                _lastActivityTime = _lastParsedTime;
            }
            return;
        }

        var rm = SchedulerRouteRegex().Match(line);
        if (rm.Success)
        {
            _logSaysSchedulerActive = true;
            _logSaysRunning = true;
            _logSaysStandby = false;
            if (int.TryParse(rm.Groups[1].Value, out int r1)) _schedDone = Math.Max(0, r1 - 1);
            int.TryParse(rm.Groups[2].Value, out _schedTotal);
            _schedGroup = rm.Groups[3].Value;
            _lastActivityTime = _lastParsedTime;
            return;
        }

        var compM = SchedulerGroupCompletedRegex().Match(line);
        if (compM.Success)
        {
            string g = compM.Groups[1].Value;
            // 严苛真假完成铁闸：只要本阶段存在任何 1 条路线报错/未正常走完/超时，一律一票否决“刷完”判定，绝不误报跑完且绝不锁冷却！
            if (_stageRouteErrorCount > 0)
            {
                _lastRunWasIncomplete = true;
                string r = string.IsNullOrWhiteSpace(_stageLastErrorReason) ? "存在失败/未走完路线" : _stageLastErrorReason;
                _lastIncompleteReason = $"{_stageRouteErrorCount}/{Math.Max(1, _schedTotal)} 条异常({r})";
                if (!_isHistoricalLoad)
                {
                    _pendingAlerts.Add($"⚠️【{g}】并未完整刷完：有 {_stageRouteErrorCount}/{Math.Max(1, _schedTotal)} 条路线异常（{r}），已一票否决“刷完”判定且未计入冷却！");
                }
                return;
            }
            // V2-Bug-10 修复：全部路线真实完成且未被否决时，将 _schedDone 抬到 _schedTotal，杜绝完成瞬间仍显示 (N-1)/N！
            if (_schedTotal > 0) _schedDone = _schedTotal;
            _lastRunWasIncomplete = false;
            _lastIncompleteReason = string.Empty;
            // 严防 CD 串号：仅记录实时产生的完成事件并绑定日志行号，绝不在历史日志回放（如程序重启或换号后重读）时把旧号的完成记录误记给当前账号！
            if (!_isHistoricalLoad)
            {
                _pendingCompletedGroups.Add((g, _lastParsedTime ?? DateTime.Now, lineIndex));
            }
            return;
        }

        var partySwM = SchedulerPartySwitchedRegex().Match(line);
        if (partySwM.Success)
        {
            string pName = partySwM.Groups[1].Value;
            bool ok = partySwM.Groups[2].Value == "1";
            if (ok)
            {
                // 实机 Bug #2 修复：热换队成功后清空旧队伍成员缓存，等待新队进战后自动刷新
                _detectedPartyMembers = string.Empty;
            }
            if (!_isHistoricalLoad)
            {
                _pendingAlerts.Add(ok
                    ? $"🛡 已自动切换到队伍【{pName}】！"
                    : $"⚠️ 自动切队【{pName}】未成功（请确认游戏里的队伍名称完全一致且不在联机/战斗中）。");
            }
            _lastActivityTime = _lastParsedTime;
            return;
        }

        var incompM = SchedulerGroupIncompleteRegex().Match(line);
        if (incompM.Success)
        {
            _lastRunWasIncomplete = true;
            _lastIncompleteReason = "存在失败路线，断点已保留";
            if (!_isHistoricalLoad)
                _pendingAlerts.Add($"⚠️【{incompM.Groups[1].Value}】存在失败路线未刷完，已保留断点且未计入冷却。");
            return;
        }

        var pushM = SchedulerInterruptPushRegex().Match(line);
        if (pushM.Success)
        {
            _schedIsInterrupt = true;
            _schedSuspendedSummary = pushM.Groups[2].Value;
            int.TryParse(pushM.Groups[3].Value, out _schedInterruptDepth);
            if (!_isHistoricalLoad) _pendingAlerts.Add($"⚡ 插队生效：已冻结【{_schedSuspendedSummary}】，优先开刷【{pushM.Groups[1].Value}】！");
            return;
        }

        var popM = SchedulerInterruptPopRegex().Match(line);
        if (popM.Success)
        {
            int.TryParse(popM.Groups[4].Value, out _schedInterruptDepth);
            _schedIsInterrupt = _schedInterruptDepth > 0;
            if (_schedInterruptDepth == 0) _schedSuspendedSummary = string.Empty;
            if (!_isHistoricalLoad) _pendingAlerts.Add($"✅ 插队完成，已自动弹栈恢复原任务【{popM.Groups[1].Value}】！");
            return;
        }

        var invM = SchedulerInventoryDoneRegex().Match(line);
        if (invM.Success)
        {
            if (!_isHistoricalLoad) _pendingAlerts.Add($"🎒 背包盘点完成：{invM.Groups[1].Value}");
            return;
        }

        var soloM = SchedulerSoloDoneRegex().Match(line);
        if (soloM.Success)
        {
            if (!_isHistoricalLoad) _pendingAlerts.Add($"✅ 独立任务【{soloM.Groups[1].Value}】结束：{soloM.Groups[2].Value}");
            return;
        }

        var accM = SchedulerAccountReadyRegex().Match(line);
        if (accM.Success)
        {
            if (!_isHistoricalLoad) _pendingAlerts.Add($"✅ 已免密进入账号【{accM.Groups[1].Value}】大世界，随时发指令开刷！");
            return;
        }

        // 先精确判定 ALL_DONE / CANCELLED（Bug-04 + 实机 Bug #4）
        if (line.Contains("[HUD_SCHEDULER] ALL_DONE", StringComparison.Ordinal) ||
            line.Contains("[HUD_SCHEDULER] CANCELLED", StringComparison.Ordinal))
        {
            bool isCancel = line.Contains("[HUD_SCHEDULER] CANCELLED", StringComparison.Ordinal);
            _lastRunWasCancelled = isCancel;
            if (isCancel)
            {
                _logSaysStoppedByCancel = true;
                _lastRunWasIncomplete = true;
                _lastIncompleteReason = "已按指令停止";
            }
            _logSaysSchedulerActive = false;
            _logSaysStandby = false;
            _logSaysGateStandby = false;
            _logSaysRunning = false;
            _sessionEndTime = _lastParsedTime ?? DateTime.Now;
            _schedIsInterrupt = false;
            _schedInterruptDepth = 0;
            _schedSuspendedSummary = string.Empty;
            return;
        }

        if (line.Contains("[HUD_SCHEDULER] TARGET_REACHED", StringComparison.Ordinal))
        {
            if (!_isHistoricalLoad) _pendingAlerts.Add($"🎯 排班件数目标已达标，已自动提前结束当前阶段！");
            return;
        }

        if (line.Contains("[HUD_SCHEDULER] GATE_LOGOUT_FAILED", StringComparison.Ordinal))
        {
            if (!_isHistoricalLoad) _pendingAlerts.Add($"⚠️ 退回登录大门失败，已中止进入大门待命，请发「截屏」检查画面。");
            return;
        }

        if (line.Contains("[HUD_SCHEDULER] GATE_ENTER_FAILED", StringComparison.Ordinal))
        {
            if (!_isHistoricalLoad) _pendingAlerts.Add($"⚠️ 从登录大门自动进游戏暂未成功，将在大门待命中持续重试，可发「截屏」确认画面。");
            return;
        }

        if (line.Contains("[HUD_SCHEDULER] INTERRUPTED_SESSION_RESTORED", StringComparison.Ordinal))
        {
            if (!_isHistoricalLoad) _pendingAlerts.Add($"🔄 已自动恢复上次 F10 中断前挂起的任务栈与待执行队列！");
            return;
        }

        if (line.Contains("[HUD_SCHEDULER] GATE_STANDBY", StringComparison.Ordinal))
        {
            _logSaysSchedulerActive = true;
            _logSaysGateStandby = true;
            _logSaysStandby = true;
            _sessionEndTime = _lastParsedTime ?? DateTime.Now;
            return;
        }

        if (line.Contains("[HUD_SCHEDULER] GATE_ENTERED", StringComparison.Ordinal))
        {
            _logSaysGateStandby = false;
            _logSaysStandby = false;
            return;
        }

        if (line.Contains("[HUD_SCHEDULER] STANDBY", StringComparison.Ordinal))
        {
            _logSaysSchedulerActive = true;
            _logSaysStandby = true;
            _logSaysGateStandby = false;
            _sessionEndTime = _lastParsedTime ?? DateTime.Now;
            _schedIsInterrupt = false;
            _schedInterruptDepth = 0;
            _schedSuspendedSummary = string.Empty;
            _consecutiveFocusMismatch = 0;
            _focusBlocker = string.Empty;

            var rmReason = SchedulerStandbyReasonRegex().Match(line);
            string reason = rmReason.Success ? rmReason.Groups[1].Value.Trim().ToUpperInvariant() : string.Empty;
            if (!_isHistoricalLoad)
            {
                if (reason == "ACCOUNT_READY") { }
                else if (reason == "PARTY_SWITCHED") _pendingAlerts.Add("🛡 队伍切换已完成，当前处于原地待命（随时发指令开刷）。");
                else if (reason == "PARTY_SWITCH_FAILED")
                {
                    // 实机 Bug #5 修复：切队失败时前面已有 PARTY_SWITCHED OK=0 失败告警，绝不再误发“队伍切换已完成”
                }
                else if (reason == "IDLE")
                {
                    _pendingAlerts.Add("💤 已进入原地待命，随时发「刷 xxx」即可热唤醒。");
                }
                else
                {
                    // P0-2 单一裁判收口：COMPLETED / PARTIAL / UNVERIFIED / FAILED 等任务收尾由 SessionMonitorService
                    // 基于整单多阶段木桶聚合结果统一且仅发出 1 条带精确 OperationId 的结论报告，彻底消除日志层盲报“全部排班任务已刷完”导致双发冲突！
                }
            }
        }
    }

    public static DateTime ExtractDateFromLogPath(string logPath)
    {
        try
        {
            string fn = Path.GetFileNameWithoutExtension(logPath);
            var m = Regex.Match(fn, @"(\d{8})$");
            if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                return d.Date;
            }
        }
        catch { }
        return DateTime.Today;
    }

    private void ClosePause()
    {
        if (_pauseBeganAt.HasValue && _lastParsedTime.HasValue)
        {
            double d = (_lastParsedTime.Value - _pauseBeganAt.Value).TotalSeconds;
            if (d > 0) _pausedTotalSeconds += d;
        }
        _pauseBeganAt = null;
    }

    private static (string SuspendKey, string SuspendType, string CancelKey, string CancelType) ReadHotkeyConfig(string bgiRoot)
    {
        try
        {
            string p = Path.Combine(bgiRoot, "User", "config.json");
            if (!File.Exists(p)) return ("", "", "", "");
            using var doc = JsonDocument.Parse(File.ReadAllText(p, Encoding.UTF8));
            if (!doc.RootElement.TryGetProperty("hotKeyConfig", out var hk)) return ("", "", "", "");
            return (
                hk.TryGetProperty("suspendHotkey", out var s) ? (s.GetString() ?? "") : "",
                hk.TryGetProperty("suspendHotkeyType", out var st) ? (st.GetString() ?? "") : "",
                hk.TryGetProperty("cancelTaskHotkey", out var c) ? (c.GetString() ?? "") : "",
                hk.TryGetProperty("cancelTaskHotkeyType", out var ct) ? (ct.GetString() ?? "") : "");
        }
        catch { return ("", "", "", ""); }
    }

    private void ResetCache(bool preservePendingEvents = false)
    {
        _cachedLogPath = string.Empty;
        _cachedByteOffset = 0;
        _cachedWriteUtc = DateTime.MinValue;
        _headFingerprint = Array.Empty<byte>();
        _lineCount = 0;
        _pickups.Clear();
        _nahidaScanLines.Clear();
        _stageLogPickedCount.Clear();
        _stageBagSupplementedCount.Clear();
        _stuckTimes.Clear();
        _groupRuns.Clear();
        _routeIssues.Clear();
        if (!preservePendingEvents)
        {
            _pendingAlerts.Clear();
            _pendingCompletedGroups.Clear();
        }
        _logIsChildSession = false;
        _logSaysRunning = false;
        _logSaysPaused = false;
        _logSaysStoppedByCancel = false;
        _logSaysSchedulerActive = false;
        _logSaysStandby = false;
        _logSaysGateStandby = false;
        _stageRouteErrorCount = 0;
        _stageLastErrorReason = string.Empty;
        _consecutiveFocusMismatch = 0;
        _focusBlocker = string.Empty;
        _curTaskCancelledOrIncomplete = false;
        _groupCancelRequested = false;
        _thisRunCompleted = 0;
        _thisRunSuccessCount = 0;
        _thisRunIncompleteCount = 0;
        _lastRunWasIncomplete = false;
        _lastRunWasCancelled = false;
        _lastIncompleteReason = string.Empty;
        _loadedTaskCount = 0;
        _sessionStartTime = null;
        _sessionEndTime = null;
        _sessionFightCount = 0;
        _sessionDeathCount = 0;
        _lastDeathAt = null;
        _fightDetectOk = 0;
        _fightDetectFail = 0;
        _fightTimeout = 0;
    }

    private sealed class IssueKeyComparer : IEqualityComparer<(string ScriptName, string Reason)>
    {
        public bool Equals((string ScriptName, string Reason) x, (string ScriptName, string Reason) y) =>
            string.Equals(x.ScriptName, y.ScriptName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Reason, y.Reason, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string ScriptName, string Reason) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ScriptName ?? string.Empty),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Reason ?? string.Empty));
    }
}
