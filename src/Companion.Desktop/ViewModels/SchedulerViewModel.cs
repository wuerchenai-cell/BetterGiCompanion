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
    [ObservableProperty] private string _syncScriptRepoBtnText = "一键下载/更新脚本库";
    [ObservableProperty] private string _scriptRepoStatusBadge = string.Empty;

    // 当前账号专属队伍与草神偏好（严格按号隔离 + 醒目展示已生效状态！）
    private string _boundAccountKey = string.Empty;
    [ObservableProperty] private string _currentAccountPrefTitle = "正在配置：当前账号";
    [ObservableProperty] private bool _accountHasNahida;
    [ObservableProperty] private string _accountMiningParty = string.Empty;
    [ObservableProperty] private string _accountCombatParty = string.Empty;
    [ObservableProperty] private string _accountGatherParty = string.Empty;
    [ObservableProperty] private string _accountPrefActiveSummary = "尚未配置自动切队（填好游戏里的队伍名并点「保存本号配置」即可生效）";

    public IReadOnlyList<string> Categories { get; } = new[] { "全部", "配置组", "地方特产", "敌人与魔物", "矿物", "食材与炼金", "锄地专区" };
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
        RebuildAccountPrefSummary(acc.DisplayLabel, pref);
    }

    private void RebuildAccountPrefSummary(string accountLabel, AccountFarmPreference? pref)
    {
        bool hasNahida = pref?.HasNahida ?? NahidaBagSyncAdvisor.HasNahidaInParty(_orchestrator.CurrentSnapshot.DetectedPartyMembers);
        string nahidaText = hasNahida ? "有草神（优先草神路线）" : "无草神（自动避开草神专属路线）";
        var parts = new List<string> { nahidaText };
        if (!string.IsNullOrWhiteSpace(pref?.MiningPartyName)) parts.Add($"挖矿→{pref.MiningPartyName}");
        if (!string.IsNullOrWhiteSpace(pref?.CombatPartyName)) parts.Add($"打怪→{pref.CombatPartyName}");
        if (!string.IsNullOrWhiteSpace(pref?.GatherPartyName)) parts.Add($"采花→{pref.GatherPartyName}");
        if (parts.Count == 1) parts.Add("未设置自动切队（将保持游戏当前队伍）");
        AccountPrefActiveSummary = $"✅ 当前已为【{accountLabel}】生效：{string.Join(" · ", parts)}";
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
        AccountMiningParty = pref.MiningPartyName;
        AccountCombatParty = pref.CombatPartyName;
        AccountGatherParty = pref.GatherPartyName;
        _settings.Save();
        RebuildAccountPrefSummary(acc.DisplayLabel, pref);
        Notify($"✅ 已保存账号【{acc.DisplayLabel}】的队伍与草神偏好！之后连刷挖矿/打怪/采花时会自动按这里配置的队伍切换（并仅对该账号生效，不会影响其他账号）。");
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
            query = query.Where(t => !t.IsCatalogEntry);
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
        if (SelectedTarget == null) { Notify("请先在左侧列表里点一下你想刷的材料或怪物。"); return; }
        var plan = new FarmPlan
        {
            ResumeFromBreakpoint = ResumeFromBreakpoint,
            StandbyOnComplete = StandbyOnComplete,
            Stages = new()
            {
                new FarmStage
                {
                    GroupName = SelectedTarget.GroupName,
                    SourceKey = SelectedTarget.SourceKey,
                    DurationMinutes = Math.Max(0, StageDurationMinutes),
                    TargetItemName = StageTargetCount > 0 ? SelectedTarget.GroupName : string.Empty,
                    TargetItemCount = Math.Max(0, StageTargetCount),
                    PartyName = (StagePartyName ?? string.Empty).Trim(),
                    RouteCount = SelectedTarget.EnabledPathingCount
                }
            }
        };
        Notify($"正在启动刷取【{SelectedTarget.GroupName}】...");
        var r = await _orchestrator.DispatchFarmPlanAsync(plan);
        Notify(r.Message);
    }

    [RelayCommand]
    private void AddSelectedToPlan()
    {
        if (SelectedTarget == null) { Notify("请先从左侧列表选择一个刷取目标。"); return; }
        PlannedStages.Add(new FarmStage
        {
            GroupName = SelectedTarget.GroupName,
            SourceKey = SelectedTarget.SourceKey,
            DurationMinutes = Math.Max(0, StageDurationMinutes),
            TargetItemName = StageTargetCount > 0 ? SelectedTarget.GroupName : string.Empty,
            TargetItemCount = Math.Max(0, StageTargetCount),
            PartyName = (StagePartyName ?? string.Empty).Trim(),
            RouteCount = SelectedTarget.EnabledPathingCount
        });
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
        var plan = new FarmPlan
        {
            ResumeFromBreakpoint = true,
            StandbyOnComplete = StandbyOnComplete,
            Stages = new()
            {
                new FarmStage
                {
                    GroupName = SelectedTarget.GroupName,
                    SourceKey = SelectedTarget.SourceKey,
                    DurationMinutes = Math.Max(0, StageDurationMinutes),
                    TargetItemName = StageTargetCount > 0 ? SelectedTarget.GroupName : string.Empty,
                    TargetItemCount = Math.Max(0, StageTargetCount),
                    PartyName = (StagePartyName ?? string.Empty).Trim(),
                    RouteCount = SelectedTarget.EnabledPathingCount
                }
            }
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
            SyncScriptRepoBtnText = "一键下载/更新脚本库";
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
