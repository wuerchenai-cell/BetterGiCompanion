using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Companion.Application.Orchestration;
using Companion.Core.Contracts;
using Companion.Core.Knowledge;
using Companion.Core.Operations;
using Companion.Core.Scheduling;

namespace Companion.Desktop.ViewModels;

/// <summary>
/// 页面 2：排班编排与战斗方案透视 ViewModel（含全图鉴 200+ 搜索、一键「武器魔矿一条龙」预设与各配置组 AutoFight 策略修改！）
/// </summary>
public sealed partial class SchedulerViewModel : ObservableObject
{
    private readonly CommandOrchestrator _orchestrator;
    private readonly ITargetCatalogProvider _catalog;
    private readonly ISchedulerEngineBridge _bridge;
    private readonly IScriptRepoSyncService _scriptSync;
    private readonly ISettingsStore _settings;
    private readonly Func<string> _bgiRootResolver;

    private List<TargetOption> _allTargets = new();
    private bool _planLoadedOnce;
    private DateTime _lastLoadedPlanWriteUtc = DateTime.MinValue;
    private bool _hasLocalDraftEdits;
    // 跨端 05：分账号草稿隔离，切号时先封存旧号草稿再恢复目标号草稿，绝不把 A 号未发送草稿混到 B 号！
    private readonly Dictionary<string, List<FarmStage>> _draftsByAccount = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _dirtyByAccount = new(StringComparer.OrdinalIgnoreCase);
    private string _lastPrefFp = string.Empty;
    private string _lastLiveQueueFp = string.Empty;
    private string _lastPendingCmdFp = string.Empty;

    [ObservableProperty] private string _searchKeyword = string.Empty;
    [ObservableProperty] private string _selectedCategory = "全部";
    [ObservableProperty] private TargetOption? _selectedTarget;
    [ObservableProperty] private int _stageDurationMinutes;
    [ObservableProperty] private int _stageTargetCount;
    [ObservableProperty] private string _stagePartyName = string.Empty;
    [ObservableProperty] private bool _resumeFromBreakpoint = true;
    [ObservableProperty] private bool _standbyOnComplete = true;
    /// <summary>跨端 11 桌面受控原生接力：留空或「不接力」时关闭；选择某原生含 JS 配置组后仅当全阶段达标自动接力！</summary>
    [ObservableProperty] private string _selectedFollowUpNativeTarget = "不接力";
    public ObservableCollection<string> AvailableFollowUpTargets { get; } = new() { "不接力" };

    [ObservableProperty] private ScriptGroupStrategyInfo? _selectedStrategyGroup;
    [ObservableProperty] private string _selectedCombatStrategyName = "根据队伍自动选择";
    [ObservableProperty] private string _feedbackMessage = string.Empty;
    [ObservableProperty] private bool _hasFeedback;
    [ObservableProperty] private string _targetMiningHint = string.Empty;
    [ObservableProperty] private bool _hasTargetMiningHint;

    // 软件自带脚本 & 官方路线库一键装齐状态
    [ObservableProperty] private bool _needsScriptRepoSync;
    [ObservableProperty] private bool _isSyncingScriptRepo;
    [ObservableProperty] private string _syncScriptRepoBtnText = "同步脚本库";
    [ObservableProperty] private string _scriptRepoStatusBadge = string.Empty;

    // 顶部 3 切页分段导航（0=排班队列, 1=预设方案, 2=队伍与策略）
    [ObservableProperty] private int _selectedSubTab;
    public bool IsSubTab0 => SelectedSubTab == 0;
    public bool IsSubTab1 => SelectedSubTab == 1;
    public bool IsSubTab2 => SelectedSubTab == 2;

    partial void OnSelectedSubTabChanged(int value)
    {
        OnPropertyChanged(nameof(IsSubTab0));
        OnPropertyChanged(nameof(IsSubTab1));
        OnPropertyChanged(nameof(IsSubTab2));
    }

    [RelayCommand]
    private void SelectSubTab(string indexStr)
    {
        if (int.TryParse(indexStr, out int idx)) SelectedSubTab = Math.Clamp(idx, 0, 2);
    }

    [RelayCommand]
    private void MoveStageUp(FarmStage? stage)
    {
        if (stage == null) return;
        int idx = PlannedStages.IndexOf(stage);
        if (idx > 0) PlannedStages.Move(idx, idx - 1);
    }

    [RelayCommand]
    private void MoveStageDown(FarmStage? stage)
    {
        if (stage == null) return;
        int idx = PlannedStages.IndexOf(stage);
        if (idx >= 0 && idx < PlannedStages.Count - 1) PlannedStages.Move(idx, idx + 1);
    }

    // 当前账号专属 6 场景队伍与草神偏好（严格按号隔离 + 留空自动优雅继承！）
    private string _boundAccountKey = string.Empty;
    [ObservableProperty] private string _currentAccountPrefTitle = "正在配置：当前账号";
    [ObservableProperty] private bool _accountHasNahida;
    [ObservableProperty] private string _accountMiningParty = string.Empty;
    [ObservableProperty] private string _accountCombatParty = string.Empty;
    [ObservableProperty] private string _accountGatherParty = string.Empty;
    [ObservableProperty] private string _accountDomainParty = string.Empty;
    [ObservableProperty] private string _accountBossParty = string.Empty;
    [ObservableProperty] private string _accountFriendshipParty = string.Empty;
    [ObservableProperty] private string _accountPrefActiveSummary = "未配置自动切队（可在「队伍与战斗策略」中设置）";

    public IReadOnlyList<string> Categories { get; } = new[]
    {
        "全部", "配置组", "武器养成", "秘境副本", "地脉与首领", "JS脚本", "地方特产", "敌人与魔物", "矿物", "食材与炼金", "锄地专区"
    };
    public IReadOnlyList<WorkflowPreset> Presets => BuiltInWorkflowPresets.All;

    // 当前引擎实时执行与排队白盒状态（0 延迟同步 QQ 远程指令与 BetterGI 运行态！）
    [ObservableProperty] private bool _hasLiveEnginePanel;
    [ObservableProperty] private bool _isLiveUnifiedQueueMode;
    [ObservableProperty] private bool _showDraftEditorWhileLive;
    [ObservableProperty] private string _liveActiveTaskSummary = string.Empty;
    [ObservableProperty] private bool _hasLiveQueueItems;
    [ObservableProperty] private bool _hasLivePendingCommands;
    [ObservableProperty] private bool _hasLiveSuspendedStack;
    [ObservableProperty] private string _liveSuspendedText = string.Empty;

    /// <summary>电脑与手机合并为单一队列：引擎热态默认直接展示实时同步队列，彻底消除双队列分裂</summary>
    public bool ShowLiveQueueMainView => IsLiveUnifiedQueueMode && !ShowDraftEditorWhileLive;
    public bool ShowDraftQueueMainView => !IsLiveUnifiedQueueMode || ShowDraftEditorWhileLive;
    public bool ShowLiveQueueEmptyHint => ShowLiveQueueMainView && !HasLiveQueueItems && !HasLivePendingCommands;
    public string UnifiedQueueSectionTitle => ShowLiveQueueMainView
        ? "2. 统一执行队列（手机与电脑同步）"
        : (IsLiveUnifiedQueueMode ? "2. 重编新排班（启动后替换当前队列）" : "2. 排班执行队列");
    public string AddQueueButtonText => ShowLiveQueueMainView ? "加入当前队列" : "加入队列";
    public string ToggleDraftModeButtonText => ShowDraftEditorWhileLive ? "返回实时队列" : "重编新排班";

    partial void OnIsLiveUnifiedQueueModeChanged(bool value)
    {
        if (!value) ShowDraftEditorWhileLive = false;
        RaiseUnifiedQueueViewProps();
    }

    partial void OnShowDraftEditorWhileLiveChanged(bool value) => RaiseUnifiedQueueViewProps();
    partial void OnHasLiveQueueItemsChanged(bool value) => OnPropertyChanged(nameof(ShowLiveQueueEmptyHint));
    partial void OnHasLivePendingCommandsChanged(bool value) => OnPropertyChanged(nameof(ShowLiveQueueEmptyHint));

    private void RaiseUnifiedQueueViewProps()
    {
        OnPropertyChanged(nameof(ShowLiveQueueMainView));
        OnPropertyChanged(nameof(ShowDraftQueueMainView));
        OnPropertyChanged(nameof(ShowLiveQueueEmptyHint));
        OnPropertyChanged(nameof(UnifiedQueueSectionTitle));
        OnPropertyChanged(nameof(AddQueueButtonText));
        OnPropertyChanged(nameof(ToggleDraftModeButtonText));
    }

    [RelayCommand]
    private void ToggleDraftEditorWhileLive()
    {
        ShowDraftEditorWhileLive = !ShowDraftEditorWhileLive;
    }

    public ObservableCollection<TargetOption> FilteredTargets { get; } = new();
    public ObservableCollection<FarmStage> PlannedStages { get; } = new();
    public ObservableCollection<LiveQueueItemView> LiveQueuedItems { get; } = new();
    public ObservableCollection<PendingEngineCommand> LivePendingCommands { get; } = new();
    public ObservableCollection<ScriptGroupStrategyInfo> GroupStrategies { get; } = new();
    public ObservableCollection<string> AvailableCombatStrategies { get; } = new();

    public SchedulerViewModel(
        CommandOrchestrator orchestrator,
        ITargetCatalogProvider catalog,
        ISchedulerEngineBridge bridge,
        IScriptRepoSyncService scriptSync,
        ISettingsStore settings,
        Func<string> bgiRootResolver)
    {
        _orchestrator = orchestrator;
        _catalog = catalog;
        _bridge = bridge;
        _scriptSync = scriptSync;
        _settings = settings;
        _bgiRootResolver = bgiRootResolver;

        // 跨端 10：订阅目录变更，同步脚本库或建组后自动刷新目标清单与策略列表
        _catalog.CatalogRefreshed += OnCatalogRefreshed;
    }

    private void OnCatalogRefreshed(string _)
    {
        var disp = System.Windows.Application.Current?.Dispatcher;
        if (disp != null && !disp.CheckAccess())
        {
            disp.BeginInvoke(() => RefreshCatalogAndStrategies(force: false));
        }
        else
        {
            RefreshCatalogAndStrategies(force: false);
        }
    }

    partial void OnSearchKeywordChanged(string value) => ApplyFilter();
    partial void OnSelectedCategoryChanged(string value)
    {
        ApplyFilter();
        UpdateMiningHint();
    }

    partial void OnSelectedTargetChanged(TargetOption? value) => UpdateMiningHint();

    private void UpdateMiningHint()
    {
        if (SelectedTarget != null && SelectedTarget.IsWeaponTarget)
        {
            var wp = WeaponMaterialCatalog.TryMatchWeapon(SelectedTarget.GroupName);
            if (wp != null)
            {
                // 跨端 07：桌面武器预览与 QQ 直接执行、带任务换号共用同一套目标账号区服/活动全开判定！
                string accKey = _orchestrator.CurrentSnapshot.CurrentAccount.AccountKey;
                var pref = _settings.Current.TryGetAccountPreference(accKey);
                string region = !string.IsNullOrWhiteSpace(pref?.ServerRegion)
                    ? pref!.ServerRegion
                    : (string.IsNullOrWhiteSpace(_settings.Current.DefaultServerRegion) ? "CN" : _settings.Current.DefaultServerRegion);
                bool allOpen = _settings.Current.DomainAllOpenUntil.HasValue && _settings.Current.DomainAllOpenUntil.Value > DateTime.Now;
                var (dom, _, openToday, schedNote) = GenshinKnowledgeGraph.ResolveDomain(wp.DomainBook, serverRegion: region, isAllDomainsOpenEvent: allOpen);
                string domTitle = dom != null ? $"{dom.DomainName}·{wp.DomainBook}" : wp.DomainBook;
                TargetMiningHint = openToday
                    ? $"武器养成【{wp.Name}】（{region}服）：今日武器秘境「{domTitle}」开放，点击「立即执行」或「加入队列」将自动展开为「武器秘境清体力（严守脆弱树脂保护）→ {wp.EliteMonster} → {wp.CommonMonster}」全套排班。"
                    : $"武器养成【{wp.Name}】（{region}服）：武器秘境「{domTitle}」今日未开放（{schedNote}），将自动编排大世界「{wp.EliteMonster} → {wp.CommonMonster}」。";
                HasTargetMiningHint = true;
                return;
            }
        }

        string? hint = SelectedTarget != null
            ? MiningPartyAdvisor.GetTargetHint(SelectedTarget.GroupName, SelectedTarget.SourceKey)
            : (SelectedCategory == "矿物" ? MiningPartyAdvisor.GetTargetHint("矿物", "矿物") : null);
        TargetMiningHint = hint ?? string.Empty;
        HasTargetMiningHint = !string.IsNullOrWhiteSpace(hint);
    }

    partial void OnSelectedStrategyGroupChanged(ScriptGroupStrategyInfo? value)
    {
        if (value != null && !string.IsNullOrWhiteSpace(value.ConfiguredStrategyName))
        {
            SelectedCombatStrategyName = value.ConfiguredStrategyName;
        }
    }

    public void RefreshCatalogAndStrategies(bool force = false)
    {
        string bgiRoot = _bgiRootResolver();
        string? prevTargetKey = SelectedTarget?.SourceKey;
        string? prevGroupName = SelectedStrategyGroup?.GroupName;

        _allTargets = _catalog.GetUnifiedTargets(bgiRoot, force).ToList();
        ApplyFilter();
        if (!string.IsNullOrWhiteSpace(prevTargetKey))
            SelectedTarget = FilteredTargets.FirstOrDefault(t => string.Equals(t.SourceKey, prevTargetKey, StringComparison.OrdinalIgnoreCase));

        GroupStrategies.Clear();
        foreach (var st in _catalog.InspectScriptGroupStrategies(bgiRoot))
            GroupStrategies.Add(st);
        if (!string.IsNullOrWhiteSpace(prevGroupName))
            SelectedStrategyGroup = GroupStrategies.FirstOrDefault(g => string.Equals(g.GroupName, prevGroupName, StringComparison.OrdinalIgnoreCase));

        AvailableCombatStrategies.Clear();
        foreach (var name in _catalog.ListAvailableAutoFightStrategies(bgiRoot))
            AvailableCombatStrategies.Add(name);

        // 跨端 11：同步可选的受控原生接力目标列表（含本机原生含 JS 配置组）
        string prevFollowUp = SelectedFollowUpNativeTarget;
        AvailableFollowUpTargets.Clear();
        AvailableFollowUpTargets.Add("不接力");
        foreach (var ng in _allTargets.Where(t => t.IsNativeScriptGroup).Select(t => t.GroupName).Distinct(StringComparer.OrdinalIgnoreCase))
            AvailableFollowUpTargets.Add(ng);
        SelectedFollowUpNativeTarget = AvailableFollowUpTargets.Contains(prevFollowUp) ? prevFollowUp : "不接力";

        if (!_planLoadedOnce || force)
        {
            _planLoadedOnce = true;
            LoadSavedPlanIfPresent();
        }

        var lib = _scriptSync.InspectLibraryStatus(bgiRoot);
        NeedsScriptRepoSync = lib.NeedsPathingSync;
        ScriptRepoStatusBadge = lib.NeedsPathingSync
            ? $"当前仅 {lib.AutoPathingCount} 条地图路线（点右侧按钮即可一键自动下载官方全套路线与脚本）"
            : $"脚本库就绪：{lib.AutoPathingCount} 条地图路线 · {lib.AutoFightCount} 套战斗策略（含自带通用脚本）";

        SyncCurrentAccountPreference(force: true);
    }

    public void UpdateFromSnapshot(Companion.Core.StateMachine.SessionSnapshot s)
    {
        UpdateCurrentAccount(s.CurrentAccount);

        // 1. 同步引擎实时执行任务、已生效后续排队、插队冻结与刚下发待生效热命令（QQ 指令 0.75s 内直达本页！）
        string liveQfp = string.Join("|", s.SchedulerQueuedGroups) + "##" + string.Join("|", s.SchedulerQueuedStageIds);
        if (!string.Equals(liveQfp, _lastLiveQueueFp, StringComparison.Ordinal))
        {
            _lastLiveQueueFp = liveQfp;
            LiveQueuedItems.Clear();
            for (int i = 0; i < s.SchedulerQueuedGroups.Count; i++)
            {
                string sid = i < s.SchedulerQueuedStageIds.Count ? s.SchedulerQueuedStageIds[i] : string.Empty;
                LiveQueuedItems.Add(new LiveQueueItemView(i, $"#{i + 1}", s.SchedulerQueuedGroups[i], sid));
            }
        }
        HasLiveQueueItems = LiveQueuedItems.Count > 0;

        string pendFp = string.Join("|", s.PendingEngineCommands.Select(c => $"{c.Seq}:{c.Summary}"));
        if (!string.Equals(pendFp, _lastPendingCmdFp, StringComparison.Ordinal))
        {
            _lastPendingCmdFp = pendFp;
            LivePendingCommands.Clear();
            foreach (var c in s.PendingEngineCommands) LivePendingCommands.Add(c);
        }
        HasLivePendingCommands = LivePendingCommands.Count > 0;

        HasLiveSuspendedStack = s.SchedulerSuspendedStack.Count > 0 || (s.SchedulerIsInterrupted && !string.IsNullOrWhiteSpace(s.SchedulerSuspendedSummary));
        LiveSuspendedText = s.SchedulerSuspendedStack.Count > 0
            ? string.Join(" → ", s.SchedulerSuspendedStack)
            : s.SchedulerSuspendedSummary;

        if (s.IsActivelyWorking)
        {
            string prog = s.TotalTasks > 0 ? $"（{s.CompletedTasks}/{s.TotalTasks}）" : string.Empty;
            LiveActiveTaskSummary = $"正在执行：{s.GroupName}{prog}";
        }
        else
        {
            LiveActiveTaskSummary = $"当前状态：{s.PhaseDisplayName}";
        }
        HasLiveEnginePanel = s.IsActivelyWorking || HasLiveQueueItems || HasLivePendingCommands || HasLiveSuspendedStack;
        IsLiveUnifiedQueueMode = s.CanHotDispatchScheduler || HasLiveEnginePanel;

        // 2. 监听 QQ 端或换号对本号 6 场景队伍/草神偏好的实时改动，自动刷新摘要与配置！
        string key = string.IsNullOrWhiteSpace(s.CurrentAccount.AccountKey) ? "default" : s.CurrentAccount.AccountKey;
        var pref = _settings.Current.TryGetAccountPreference(key);
        string prefFp = $"{key}|{pref?.HasNahida}|{pref?.MiningPartyName}|{pref?.CombatPartyName}|{pref?.GatherPartyName}|{pref?.DomainPartyName}|{pref?.BossPartyName}|{pref?.FriendshipPartyName}";
        if (!string.Equals(prefFp, _lastPrefFp, StringComparison.Ordinal))
        {
            _lastPrefFp = prefFp;
            SyncCurrentAccountPreference(force: true);
        }

        // 3. 若磁盘 hud_schedule_plan.json 被 QQ 远程指令或换号更新（且用户没有未启动的本地手动草稿改动），自动同步右侧队列！
        try
        {
            string planPath = Path.Combine(_settings.DataDirectory, "hud_schedule_plan.json");
            if (File.Exists(planPath))
            {
                DateTime wt = File.GetLastWriteTimeUtc(planPath);
                if (wt > _lastLoadedPlanWriteUtc && !_hasLocalDraftEdits)
                {
                    LoadSavedPlanIfPresent();
                }
            }
        }
        catch { }
    }

    public void UpdateCurrentAccount(Companion.Core.Accounts.AccountDisplayInfo account)
    {
        string key = string.IsNullOrWhiteSpace(account.AccountKey) ? "default" : account.AccountKey;
        string title = string.IsNullOrWhiteSpace(account.MaskedUid)
            ? $"当前账号：{account.DisplayLabel}"
            : $"当前账号：{account.DisplayLabel} ({account.MaskedUid})";
        if (!string.Equals(CurrentAccountPrefTitle, title, StringComparison.Ordinal))
            CurrentAccountPrefTitle = title;

        if (!string.Equals(_boundAccountKey, key, StringComparison.OrdinalIgnoreCase))
        {
            // 跨端 05：切号时先把旧号正在编辑的排班草稿封存至旧号字典，再切换到目标号的草稿并清空旧替换确认！
            if (!string.IsNullOrWhiteSpace(_boundAccountKey))
            {
                _draftsByAccount[_boundAccountKey] = PlannedStages.ToList();
                _dirtyByAccount[_boundAccountKey] = _hasLocalDraftEdits;
            }
            _pendingReplaceConfirmKey = string.Empty;
            _pendingReplaceConfirmAt = DateTime.MinValue;

            SyncCurrentAccountPreference(force: true);

            if (_draftsByAccount.TryGetValue(key, out var restoredDraft))
            {
                PlannedStages.Clear();
                foreach (var st in restoredDraft) PlannedStages.Add(st);
                _hasLocalDraftEdits = _dirtyByAccount.TryGetValue(key, out bool wasDirty) && wasDirty;
            }
            else
            {
                _hasLocalDraftEdits = false;
                PlannedStages.Clear();
                LoadSavedPlanIfPresent();
            }
            UpdateMiningHint();
        }
    }

    public void SyncCurrentAccountPreference(bool force = false)
    {
        var acc = _orchestrator.CurrentSnapshot.CurrentAccount;
        string key = string.IsNullOrWhiteSpace(acc.AccountKey) ? "default" : acc.AccountKey;
        if (!force && string.Equals(_boundAccountKey, key, StringComparison.OrdinalIgnoreCase)) return;

        _boundAccountKey = key;
        CurrentAccountPrefTitle = string.IsNullOrWhiteSpace(acc.MaskedUid)
            ? $"当前账号：{acc.DisplayLabel}"
            : $"当前账号：{acc.DisplayLabel} ({acc.MaskedUid})";

        var pref = _settings.Current.TryGetAccountPreference(key);
        AccountHasNahida = pref?.HasNahida ?? NahidaBagSyncAdvisor.HasNahidaInParty(_orchestrator.CurrentSnapshot.DetectedPartyMembers);
        AccountMiningParty = pref?.MiningPartyName ?? string.Empty;
        AccountCombatParty = pref?.CombatPartyName ?? string.Empty;
        AccountGatherParty = pref?.GatherPartyName ?? string.Empty;
        AccountDomainParty = pref?.DomainPartyName ?? string.Empty;
        AccountBossParty = pref?.BossPartyName ?? string.Empty;
        AccountFriendshipParty = pref?.FriendshipPartyName ?? string.Empty;
        RebuildAccountPrefSummary(acc.DisplayLabel, pref);
    }

    private void RebuildAccountPrefSummary(string accountLabel, AccountFarmPreference? pref)
    {
        bool hasNahida = pref?.HasNahida ?? NahidaBagSyncAdvisor.HasNahidaInParty(_orchestrator.CurrentSnapshot.DetectedPartyMembers);
        string nahidaText = hasNahida ? "有草神" : "无草神";
        var parts = new List<string> { nahidaText };
        if (!string.IsNullOrWhiteSpace(pref?.MiningPartyName)) parts.Add($"采矿:{pref.MiningPartyName}");
        if (!string.IsNullOrWhiteSpace(pref?.CombatPartyName)) parts.Add($"战斗:{pref.CombatPartyName}");
        if (!string.IsNullOrWhiteSpace(pref?.GatherPartyName)) parts.Add($"采集:{pref.GatherPartyName}");
        if (!string.IsNullOrWhiteSpace(pref?.DomainPartyName)) parts.Add($"秘境:{pref.DomainPartyName}");
        if (!string.IsNullOrWhiteSpace(pref?.BossPartyName)) parts.Add($"首领:{pref.BossPartyName}");
        if (!string.IsNullOrWhiteSpace(pref?.FriendshipPartyName)) parts.Add($"好感:{pref.FriendshipPartyName}");
        if (parts.Count == 1) parts.Add("保持当前队伍");
        AccountPrefActiveSummary = $"{accountLabel}：{string.Join(" · ", parts)}";
    }

    [RelayCommand]
    private void SaveCurrentAccountPreference()
    {
        var acc = _orchestrator.CurrentSnapshot.CurrentAccount;
        string key = string.IsNullOrWhiteSpace(acc.AccountKey) ? "default" : acc.AccountKey;
        var pref = _settings.Current.GetOrCreateAccountPreference(key);
        pref.HasNahida = AccountHasNahida;
        pref.MiningPartyName = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(AccountMiningParty);
        pref.CombatPartyName = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(AccountCombatParty);
        pref.GatherPartyName = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(AccountGatherParty);
        pref.DomainPartyName = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(AccountDomainParty);
        pref.BossPartyName = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(AccountBossParty);
        pref.FriendshipPartyName = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(AccountFriendshipParty);
        AccountMiningParty = pref.MiningPartyName;
        AccountCombatParty = pref.CombatPartyName;
        AccountGatherParty = pref.GatherPartyName;
        AccountDomainParty = pref.DomainPartyName;
        AccountBossParty = pref.BossPartyName;
        AccountFriendshipParty = pref.FriendshipPartyName;
        _settings.Save();
        RebuildAccountPrefSummary(acc.DisplayLabel, pref);
        Notify($"已保存账号【{acc.DisplayLabel}】的 6 场景队伍与草神路线配置（仅对该账号生效）。");
    }

    private void LoadSavedPlanIfPresent()
    {
        try
        {
            string planPath = Path.Combine(_settings.DataDirectory, "hud_schedule_plan.json");
            if (!File.Exists(planPath)) return;
            _lastLoadedPlanWriteUtc = File.GetLastWriteTimeUtc(planPath);
            var plan = JsonSerializer.Deserialize<FarmPlan>(File.ReadAllText(planPath, Encoding.UTF8));
            if (plan == null) return;
            ResumeFromBreakpoint = plan.ResumeFromBreakpoint;
            StandbyOnComplete = plan.StandbyOnComplete;
            PlannedStages.Clear();
            foreach (var st in plan.Stages) PlannedStages.Add(st);
            _hasLocalDraftEdits = false;
        }
        catch { }
    }

    [RelayCommand]
    private void RemoveLiveQueueItem(LiveQueueItemView? item)
    {
        if (item == null) return;
        Notify(_orchestrator.RemoveQueueAt(item.Index, item.StageId).Message);
    }

    [RelayCommand]
    private void ClearLiveQueue() => Notify(_orchestrator.ClearQueue().Message);

    [RelayCommand]
    private void UndoLastPendingEngineCommand() => Notify(_orchestrator.UndoLastCommand().Message);

    [RelayCommand]
    private void ReloadPlanFromDisk()
    {
        _hasLocalDraftEdits = false;
        LoadSavedPlanIfPresent();
        Notify("已从当前最新排班同步右侧列表。");
    }

    private void ApplyFilter()
    {
        FilteredTargets.Clear();
        string kw = (SearchKeyword ?? string.Empty).Trim();
        IEnumerable<TargetOption> query = _allTargets;

        if (SelectedCategory == "配置组")
            query = query.Where(t => t.IsUserScriptGroup);
        else if (SelectedCategory == "JS脚本")
            query = query.Where(t => t.IsJsScript || t.IsNativeScriptGroup);
        else if (SelectedCategory != "全部")
            query = query.Where(t => t.Category.Contains(SelectedCategory, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrEmpty(kw))
        {
            query = query.Where(t =>
                t.GroupName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                t.Region.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                t.Category.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                t.SearchAliases.Any(a => a.Contains(kw, StringComparison.OrdinalIgnoreCase)));
        }

        foreach (var item in query.Take(120)) FilteredTargets.Add(item);
    }

    private void Notify(string msg)
    {
        FeedbackMessage = msg;
        HasFeedback = !string.IsNullOrWhiteSpace(msg);
    }

    [RelayCommand]
    private void RefreshAll()
    {
        RefreshCatalogAndStrategies(force: true);
        Notify($"已刷新全图鉴 {_allTargets.Count} 个目标与 {GroupStrategies.Count} 个配置组战斗策略。");
    }

    [RelayCommand]
    private async Task StartSelectedImmediatelyAsync()
    {
        if (SelectedTarget == null) { Notify("请先在左侧列表选择一个目标。"); return; }

        if (SelectedTarget.IsWeaponTarget)
        {
            var wp = WeaponMaterialCatalog.TryMatchWeapon(SelectedTarget.GroupName);
            if (wp == null) { Notify($"未找到武器「{SelectedTarget.GroupName}」的素材配置。"); return; }
            string accKey = _orchestrator.CurrentSnapshot.CurrentAccount.AccountKey;
            var stages = CommandOrchestrator.BuildWeaponStagesForAccount(
                _bgiRootResolver(), _catalog, wp, _settings.Current, accKey,
                out bool openToday, out string domName, out string domNote, partyOverride: StagePartyName);
            if (stages.Count == 0)
            {
                Notify($"未在本机找到武器【{wp.Name}】对应的大世界怪物路线且今日武器本未开放，请先点击「同步脚本库」。");
                return;
            }
            var wPlan = new FarmPlan
            {
                OwnerAccountKey = accKey,
                ResumeFromBreakpoint = ResumeFromBreakpoint,
                StandbyOnComplete = StandbyOnComplete,
                Stages = stages
            };
            string chain = string.Join(" → ", stages.Select(s => s.GroupName));
            Notify($"正在启动武器【{wp.Name}】全套养成（{chain}）...");
            var wr = await _orchestrator.DispatchFarmPlanAsync(wPlan, session: OperationSessionContext.DesktopStudio);
            string note = openToday ? "" : $"\n（提示：武器本「{domName}」今日未开放，{domNote}）";
            Notify(wr.Message + note);
            return;
        }

        var stage = CommandOrchestrator.CreateStageFromTargetOption(SelectedTarget, StageDurationMinutes, StageTargetCount, StagePartyName);
        var plan = new FarmPlan
        {
            OwnerAccountKey = _orchestrator.CurrentSnapshot.CurrentAccount.AccountKey,
            ResumeFromBreakpoint = ResumeFromBreakpoint,
            StandbyOnComplete = StandbyOnComplete,
            Stages = new() { stage }
        };
        Notify($"正在启动执行【{SelectedTarget.GroupName}】...");
        var r = await _orchestrator.DispatchFarmPlanAsync(plan, session: OperationSessionContext.DesktopStudio);
        Notify(r.Message);
    }

    [RelayCommand]
    private async Task AddSelectedToPlanAsync()
    {
        if (SelectedTarget == null) { Notify("请先从左侧列表选择一个执行目标。"); return; }
        if (SelectedTarget.IsNativeScriptGroup || SelectedTarget.IsJsScript)
        {
            Notify("含 JS 的原生配置组/独立 JS 脚本由 BetterGI 原生调度器直启，请直接点击「立即执行」。");
            return;
        }

        // 统一单队列联动：当引擎处于运行/待命热态且未主动打开“重编新排班”草稿时，
        // 电脑点「加入当前队列」与手机发「排队 xxx」完全同源——直接热入队到同一份引擎实时队列！
        bool enqueueToLiveEngine = ShowLiveQueueMainView && _orchestrator.CurrentSnapshot.CanHotDispatchScheduler;

        if (SelectedTarget.IsWeaponTarget)
        {
            var wp = WeaponMaterialCatalog.TryMatchWeapon(SelectedTarget.GroupName);
            if (wp == null) { Notify($"未找到武器「{SelectedTarget.GroupName}」的素材配置。"); return; }
            string accKey = _orchestrator.CurrentSnapshot.CurrentAccount.AccountKey;
            var stages = CommandOrchestrator.BuildWeaponStagesForAccount(
                _bgiRootResolver(), _catalog, wp, _settings.Current, accKey,
                out bool openToday, out string domName, out string domNote, partyOverride: StagePartyName);
            if (stages.Count == 0)
            {
                Notify($"未在本机找到武器【{wp.Name}】对应路线，请先点击「同步脚本库」。");
                return;
            }
            if (enqueueToLiveEngine)
            {
                var livePlan = new FarmPlan
                {
                    OwnerAccountKey = accKey,
                    ResumeFromBreakpoint = ResumeFromBreakpoint,
                    StandbyOnComplete = StandbyOnComplete,
                    Stages = stages
                };
                var enqRes = await _orchestrator.DispatchFarmPlanAsync(livePlan, isEnqueue: true, session: OperationSessionContext.DesktopStudio);
                string note = openToday ? string.Empty : $"\n（提示：武器本「{domName}」今日未开放，{domNote}）";
                Notify(enqRes.Message + note);
                return;
            }
            foreach (var st in stages) PlannedStages.Add(st);
            _hasLocalDraftEdits = true;
            string chain = string.Join(" → ", stages.Select(s => s.GroupName));
            Notify(openToday
                ? $"已为武器【{wp.Name}】展开并加入 {stages.Count} 段排班：{chain}"
                : $"已为武器【{wp.Name}】加入 {stages.Count} 段大世界排班：{chain}（武器本「{domName}」今日未开放：{domNote}）");
            return;
        }

        var stage = CommandOrchestrator.CreateStageFromTargetOption(SelectedTarget, StageDurationMinutes, StageTargetCount, StagePartyName);
        if (enqueueToLiveEngine)
        {
            var livePlan = new FarmPlan
            {
                OwnerAccountKey = _orchestrator.CurrentSnapshot.CurrentAccount.AccountKey,
                ResumeFromBreakpoint = ResumeFromBreakpoint,
                StandbyOnComplete = StandbyOnComplete,
                Stages = new() { stage }
            };
            var enqRes = await _orchestrator.DispatchFarmPlanAsync(livePlan, isEnqueue: true, session: OperationSessionContext.DesktopStudio);
            Notify(enqRes.Message);
            return;
        }

        PlannedStages.Add(stage);
        _hasLocalDraftEdits = true;
        Notify($"已加入排班队列：【{SelectedTarget.GroupName}】");
    }

    [RelayCommand]
    private void RemoveStage(FarmStage? stage)
    {
        if (stage != null)
        {
            PlannedStages.Remove(stage);
            _hasLocalDraftEdits = true;
        }
    }

    [RelayCommand]
    private void ClearPlannedStages()
    {
        PlannedStages.Clear();
        _hasLocalDraftEdits = true;
    }

    private string _pendingReplaceConfirmKey = string.Empty;
    private DateTime _pendingReplaceConfirmAt = DateTime.MinValue;

    [RelayCommand]
    private async Task StartPlannedScheduleAsync()
    {
        if (PlannedStages.Count == 0 && SelectedTarget != null)
            await AddSelectedToPlanAsync();
        if (PlannedStages.Count == 0) { Notify("排班队列为空，请先添加至少一个刷取目标。"); return; }

        string accKey = _orchestrator.CurrentSnapshot.CurrentAccount.AccountKey;
        var plan = new FarmPlan
        {
            OwnerAccountKey = accKey,
            ResumeFromBreakpoint = ResumeFromBreakpoint,
            StandbyOnComplete = StandbyOnComplete,
            Stages = PlannedStages.ToList()
        };
        // 跨端 05：20 秒替换确认键绑定完整账号 + 全阶段参数签名（改次数/队伍/切号立刻失效！）
        string confirmKey = "plan:" + CommandOrchestrator.BuildPlanSignature(plan);
        bool confirmedReplace = string.Equals(_pendingReplaceConfirmKey, confirmKey, StringComparison.Ordinal) &&
                                (DateTime.Now - _pendingReplaceConfirmAt).TotalSeconds <= 20;

        string? followUpTarget = (!string.IsNullOrWhiteSpace(SelectedFollowUpNativeTarget) && SelectedFollowUpNativeTarget != "不接力")
            ? SelectedFollowUpNativeTarget
            : null;
        Notify("正在派发排班计划...");
        var r = await _orchestrator.DispatchFarmPlanAsync(
            plan,
            requireExplicitModeWhenBusy: !confirmedReplace,
            session: OperationSessionContext.DesktopStudio,
            followUpNativeTarget: followUpTarget);
        if (!r.Ok && string.Equals(r.ErrorCode, "BUSY_COLLISION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            _pendingReplaceConfirmKey = confirmKey;
            _pendingReplaceConfirmAt = DateTime.Now;
            Notify($"⚠ {r.Message}\n👉 如确实需要替换当前任务，请在 20 秒内再次点击「运行排班」确认替换（修改参数或切号后需重新确认）。");
            return;
        }
        _pendingReplaceConfirmKey = string.Empty;
        if (r.Ok)
        {
            _hasLocalDraftEdits = false;
            _dirtyByAccount[accKey] = false;
            _draftsByAccount[accKey] = PlannedStages.ToList();
            ShowDraftEditorWhileLive = false;
        }
        Notify(r.Message);
    }

    [RelayCommand]
    private async Task InterruptWithSelectedAsync()
    {
        if (SelectedTarget == null) { Notify("请先选择一个要插队的目标。"); return; }
        string accKey = _orchestrator.CurrentSnapshot.CurrentAccount.AccountKey;
        if (SelectedTarget.IsWeaponTarget)
        {
            var wp = WeaponMaterialCatalog.TryMatchWeapon(SelectedTarget.GroupName);
            if (wp == null) { Notify($"未找到武器「{SelectedTarget.GroupName}」的素材配置。"); return; }
            var stages = CommandOrchestrator.BuildWeaponStagesForAccount(
                _bgiRootResolver(), _catalog, wp, _settings.Current, accKey,
                out _, out _, out _, partyOverride: StagePartyName);
            if (stages.Count == 0) { Notify($"未在本机找到武器【{wp.Name}】对应路线，请先同步脚本库。"); return; }
            var wPlan = new FarmPlan
            {
                OwnerAccountKey = accKey,
                ResumeFromBreakpoint = true,
                StandbyOnComplete = StandbyOnComplete,
                Stages = stages
            };
            var wr = await _orchestrator.DispatchFarmPlanAsync(wPlan, isInterrupt: true, session: OperationSessionContext.DesktopStudio);
            Notify(wr.Message);
            return;
        }
        var stage = CommandOrchestrator.CreateStageFromTargetOption(SelectedTarget, StageDurationMinutes, StageTargetCount, StagePartyName);
        var plan = new FarmPlan
        {
            OwnerAccountKey = accKey,
            ResumeFromBreakpoint = true,
            StandbyOnComplete = StandbyOnComplete,
            Stages = new() { stage }
        };
        var r = await _orchestrator.DispatchFarmPlanAsync(plan, isInterrupt: true, session: OperationSessionContext.DesktopStudio);
        Notify(r.Message);
    }

    [RelayCommand]
    private async Task RunPresetAsync(WorkflowPreset? preset)
    {
        if (preset == null) return;
        string bgiRoot = _bgiRootResolver();
        if (preset.CreateNativeScriptGroup && preset.NativeJsScripts is { Count: > 0 })
        {
            var cr = _bridge.CreatePresetScriptGroup(bgiRoot, preset.Title, preset.NativeJsScripts);
            if (!cr.Ok) { Notify(cr.Message); return; }
            RefreshCatalogAndStrategies(force: true);
            Notify($"✅ {cr.Message}\n👉 可直接在 BetterGI 调度器或此处启动「{preset.Title}」（{preset.RecommendedPartyHint}）！");
            return;
        }

        var stages = new List<FarmStage>();
        foreach (string q in preset.TargetQueries)
        {
            if (q.StartsWith("solo:", StringComparison.OrdinalIgnoreCase))
            {
                string solo = q["solo:".Length..];
                stages.Add(new FarmStage { GroupName = preset.Title, TaskKind = FarmTaskKinds.Solo, SoloTaskName = solo });
            }
            else
            {
                var (exact, cands) = _catalog.ResolveTarget(bgiRoot, q);
                var chosen = exact ?? cands.FirstOrDefault();
                if (chosen != null)
                {
                    stages.Add(new FarmStage { GroupName = chosen.GroupName, SourceKey = chosen.SourceKey, RouteCount = chosen.EnabledPathingCount });
                }
            }
        }
        if (stages.Count == 0) { Notify($"还没找到「{preset.Title}」所需的地图路线，点本页右上角「一键下载/更新脚本库」就能自动装齐！"); return; }

        string presetKey = "preset:" + preset.Id;
        bool confirmedReplace = string.Equals(_pendingReplaceConfirmKey, presetKey, StringComparison.Ordinal) &&
                                (DateTime.Now - _pendingReplaceConfirmAt).TotalSeconds <= 20;
        var res = await _orchestrator.DispatchFarmPlanAsync(
            new FarmPlan { ResumeFromBreakpoint = true, StandbyOnComplete = true, Stages = stages },
            requireExplicitModeWhenBusy: !confirmedReplace);
        if (!res.Ok && string.Equals(res.ErrorCode, "BUSY_COLLISION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            _pendingReplaceConfirmKey = presetKey;
            _pendingReplaceConfirmAt = DateTime.Now;
            Notify($"⚠ {res.Message}\n👉 如确认要替换当前运行任务，请在 20 秒内再次点击预设「{preset.Title}」确认。");
            return;
        }
        _pendingReplaceConfirmKey = string.Empty;
        Notify(res.Message);
    }

    [RelayCommand]
    private async Task SyncOfficialScriptRepoAsync()
    {
        if (IsSyncingScriptRepo) return;
        string bgiRoot = _bgiRootResolver();
        IsSyncingScriptRepo = true;
        SyncScriptRepoBtnText = "正在同步...";
        try
        {
            var progress = new Progress<string>(msg => Notify(msg));
            var res = await _scriptSync.SyncOfficialRepositoryAsync(bgiRoot, progress);
            Notify(res.Message);
            if (res.Ok) RefreshCatalogAndStrategies(force: true);
        }
        finally
        {
            IsSyncingScriptRepo = false;
            SyncScriptRepoBtnText = "同步脚本库";
        }
    }

    [RelayCommand]
    private void ApplyCombatStrategy()
    {
        if (SelectedStrategyGroup == null) { Notify("请先在下方策略表中点击选中一个配置组。"); return; }
        if (string.IsNullOrWhiteSpace(SelectedCombatStrategyName)) { Notify("请选择要应用的战斗策略名称。"); return; }

        var res = _catalog.UpdateScriptGroupCombatStrategy(_bgiRootResolver(), SelectedStrategyGroup.GroupName, SelectedCombatStrategyName);
        if (res.Ok) RefreshCatalogAndStrategies(force: false);
        Notify(res.Message);
    }
}
