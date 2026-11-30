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

    [ObservableProperty] private string _searchKeyword = string.Empty;
    [ObservableProperty] private string _selectedCategory = "全部";
    [ObservableProperty] private TargetOption? _selectedTarget;
    [ObservableProperty] private int _stageDurationMinutes;
    [ObservableProperty] private int _stageTargetCount;
    [ObservableProperty] private string _stagePartyName = string.Empty;
    [ObservableProperty] private bool _resumeFromBreakpoint = true;
    [ObservableProperty] private bool _standbyOnComplete = true;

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

    public ObservableCollection<TargetOption> FilteredTargets { get; } = new();
    public ObservableCollection<FarmStage> PlannedStages { get; } = new();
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
                var (dom, _, openToday, schedNote) = GenshinKnowledgeGraph.ResolveDomain(wp.DomainBook);
                string domTitle = dom != null ? $"{dom.DomainName}·{wp.DomainBook}" : wp.DomainBook;
                TargetMiningHint = openToday
                    ? $"武器养成【{wp.Name}】：今日武器秘境「{domTitle}」开放，点击「立即执行」或「加入队列」将自动展开为「武器秘境清体力（严守脆弱树脂保护）→ {wp.EliteMonster} → {wp.CommonMonster}」全套排班。"
                    : $"武器养成【{wp.Name}】：武器秘境「{domTitle}」今日未开放（{schedNote}），将自动编排大世界「{wp.EliteMonster} → {wp.CommonMonster}」。";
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
            SyncCurrentAccountPreference(force: true);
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
            var plan = JsonSerializer.Deserialize<FarmPlan>(File.ReadAllText(planPath, Encoding.UTF8));
            if (plan == null) return;
            ResumeFromBreakpoint = plan.ResumeFromBreakpoint;
            StandbyOnComplete = plan.StandbyOnComplete;
            PlannedStages.Clear();
            foreach (var st in plan.Stages) PlannedStages.Add(st);
        }
        catch { }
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
            var stages = CommandOrchestrator.BuildWeaponStages(
                _bgiRootResolver(), _catalog, wp,
                out bool openToday, out string domName, out string domNote, partyOverride: StagePartyName);
            if (stages.Count == 0)
            {
                Notify($"未在本机找到武器【{wp.Name}】对应的大世界怪物路线且今日武器本未开放，请先点击「同步脚本库」。");
                return;
            }
            var wPlan = new FarmPlan
            {
                ResumeFromBreakpoint = ResumeFromBreakpoint,
                StandbyOnComplete = StandbyOnComplete,
                Stages = stages
            };
            string chain = string.Join(" → ", stages.Select(s => s.GroupName));
            Notify($"正在启动武器【{wp.Name}】全套养成（{chain}）...");
            var wr = await _orchestrator.DispatchFarmPlanAsync(wPlan);
            string note = openToday ? "" : $"\n（提示：武器本「{domName}」今日未开放，{domNote}）";
            Notify(wr.Message + note);
            return;
        }

        var stage = CommandOrchestrator.CreateStageFromTargetOption(SelectedTarget, StageDurationMinutes, StageTargetCount, StagePartyName);
        var plan = new FarmPlan
        {
            ResumeFromBreakpoint = ResumeFromBreakpoint,
            StandbyOnComplete = StandbyOnComplete,
            Stages = new() { stage }
        };
        Notify($"正在启动执行【{SelectedTarget.GroupName}】...");
        var r = await _orchestrator.DispatchFarmPlanAsync(plan);
        Notify(r.Message);
    }

    [RelayCommand]
    private void AddSelectedToPlan()
    {
        if (SelectedTarget == null) { Notify("请先从左侧列表选择一个执行目标。"); return; }
        if (SelectedTarget.IsNativeScriptGroup || SelectedTarget.IsJsScript)
        {
            Notify("含 JS 的原生配置组/独立 JS 脚本由 BetterGI 原生调度器直启，请直接点击「立即执行」。");
            return;
        }
        if (SelectedTarget.IsWeaponTarget)
        {
            var wp = WeaponMaterialCatalog.TryMatchWeapon(SelectedTarget.GroupName);
            if (wp == null) { Notify($"未找到武器「{SelectedTarget.GroupName}」的素材配置。"); return; }
            var stages = CommandOrchestrator.BuildWeaponStages(
                _bgiRootResolver(), _catalog, wp,
                out bool openToday, out string domName, out string domNote, partyOverride: StagePartyName);
            if (stages.Count == 0)
            {
                Notify($"未在本机找到武器【{wp.Name}】对应路线，请先点击「同步脚本库」。");
                return;
            }
            foreach (var st in stages) PlannedStages.Add(st);
            string chain = string.Join(" → ", stages.Select(s => s.GroupName));
            Notify(openToday
                ? $"已为武器【{wp.Name}】展开并加入 {stages.Count} 段排班：{chain}"
                : $"已为武器【{wp.Name}】加入 {stages.Count} 段大世界排班：{chain}（武器本「{domName}」今日未开放：{domNote}）");
            return;
        }
        PlannedStages.Add(CommandOrchestrator.CreateStageFromTargetOption(SelectedTarget, StageDurationMinutes, StageTargetCount, StagePartyName));
        Notify($"已加入排班队列：【{SelectedTarget.GroupName}】");
    }

    [RelayCommand]
    private void RemoveStage(FarmStage? stage)
    {
        if (stage != null) PlannedStages.Remove(stage);
    }

    [RelayCommand]
    private void ClearPlannedStages() => PlannedStages.Clear();

    [RelayCommand]
    private async Task StartPlannedScheduleAsync()
    {
        if (PlannedStages.Count == 0 && SelectedTarget != null)
            AddSelectedToPlan();
        if (PlannedStages.Count == 0) { Notify("排班队列为空，请先添加至少一个刷取目标。"); return; }

        var plan = new FarmPlan
        {
            ResumeFromBreakpoint = ResumeFromBreakpoint,
            StandbyOnComplete = StandbyOnComplete,
            Stages = PlannedStages.ToList()
        };
        Notify("正在派发排班计划...");
        var r = await _orchestrator.DispatchFarmPlanAsync(plan);
        Notify(r.Message);
    }

    [RelayCommand]
    private async Task InterruptWithSelectedAsync()
    {
        if (SelectedTarget == null) { Notify("请先选择一个要插队的目标。"); return; }
        if (SelectedTarget.IsWeaponTarget)
        {
            var wp = WeaponMaterialCatalog.TryMatchWeapon(SelectedTarget.GroupName);
            if (wp == null) { Notify($"未找到武器「{SelectedTarget.GroupName}」的素材配置。"); return; }
            var stages = CommandOrchestrator.BuildWeaponStages(
                _bgiRootResolver(), _catalog, wp,
                out _, out _, out _, partyOverride: StagePartyName);
            if (stages.Count == 0) { Notify($"未在本机找到武器【{wp.Name}】对应路线，请先同步脚本库。"); return; }
            var wPlan = new FarmPlan
            {
                ResumeFromBreakpoint = true,
                StandbyOnComplete = StandbyOnComplete,
                Stages = stages
            };
            var wr = await _orchestrator.DispatchFarmPlanAsync(wPlan, isInterrupt: true);
            Notify(wr.Message);
            return;
        }
        var stage = CommandOrchestrator.CreateStageFromTargetOption(SelectedTarget, StageDurationMinutes, StageTargetCount, StagePartyName);
        var plan = new FarmPlan
        {
            ResumeFromBreakpoint = true,
            StandbyOnComplete = StandbyOnComplete,
            Stages = new() { stage }
        };
        var r = await _orchestrator.DispatchFarmPlanAsync(plan, isInterrupt: true);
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

        var res = await _orchestrator.DispatchFarmPlanAsync(new FarmPlan { ResumeFromBreakpoint = true, StandbyOnComplete = true, Stages = stages });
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
