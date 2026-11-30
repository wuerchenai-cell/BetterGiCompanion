using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Companion.Application.Orchestration;
using Companion.Core.Accounts;
using Companion.Core.Contracts;
using Companion.Core.StateMachine;
using Companion.Infrastructure.BetterGi;

namespace Companion.Desktop.ViewModels;

/// <summary>
/// 页面 3：多账号免密保险箱、冷却看板与战报导出 ViewModel
/// </summary>
public sealed partial class AccountsViewModel : ObservableObject
{
    private readonly CommandOrchestrator _orchestrator;
    private readonly IAccountVaultStore _vault;
    private readonly ICooldownStore _cooldowns;
    private readonly ISettingsStore _settings;
    private string _lastProfilesFp = string.Empty;
    private string _lastCooldownsFp = string.Empty;

    [ObservableProperty] private string _currentAccountSummary = "识别中...";
    [ObservableProperty] private string _newAliasInput = string.Empty;
    [ObservableProperty] private SavedAccountProfile? _selectedProfile;
    [ObservableProperty] private string _cooldownSectionTitle = "当前账号正在冷却的材料";
    [ObservableProperty] private string _selectedPrefTitle = "选中左侧任意账号即可单独设置草神与队伍";
    [ObservableProperty] private bool _selectedHasNahida;
    [ObservableProperty] private string _selectedMiningParty = string.Empty;
    [ObservableProperty] private string _selectedCombatParty = string.Empty;
    [ObservableProperty] private string _selectedGatherParty = string.Empty;
    [ObservableProperty] private string _selectedDomainParty = string.Empty;
    [ObservableProperty] private string _selectedBossParty = string.Empty;
    [ObservableProperty] private string _selectedFriendshipParty = string.Empty;
    [ObservableProperty] private string _autopilotButtonText = "全号巡航(一条龙)";
    [ObservableProperty] private string _feedbackMessage = string.Empty;
    [ObservableProperty] private bool _hasFeedback;

    public ObservableCollection<SavedAccountProfile> Profiles { get; } = new();
    public ObservableCollection<ActiveCooldownItem> ActiveCooldowns { get; } = new();

    public AccountsViewModel(
        CommandOrchestrator orchestrator,
        IAccountVaultStore vault,
        ICooldownStore cooldowns,
        ISettingsStore settings)
    {
        _orchestrator = orchestrator;
        _vault = vault;
        _cooldowns = cooldowns;
        _settings = settings;
    }

    partial void OnSelectedProfileChanged(SavedAccountProfile? value)
    {
        LoadSelectedProfilePreferences();
        RefreshLists(value?.AccountKey, force: true);
    }

    private void LoadSelectedProfilePreferences()
    {
        var cur = _orchestrator.CurrentSnapshot.CurrentAccount;
        string key = SelectedProfile?.AccountKey ?? cur.AccountKey;
        string label = SelectedProfile != null
            ? (string.IsNullOrWhiteSpace(SelectedProfile.Alias) ? SelectedProfile.MaskedUid : SelectedProfile.Alias)
            : cur.DisplayLabel;

        SelectedPrefTitle = $"账号偏好：{label}";
        var pref = _settings.Current.TryGetAccountPreference(key);
        SelectedHasNahida = pref?.HasNahida ?? false;
        SelectedMiningParty = pref?.MiningPartyName ?? string.Empty;
        SelectedCombatParty = pref?.CombatPartyName ?? string.Empty;
        SelectedGatherParty = pref?.GatherPartyName ?? string.Empty;
        SelectedDomainParty = pref?.DomainPartyName ?? string.Empty;
        SelectedBossParty = pref?.BossPartyName ?? string.Empty;
        SelectedFriendshipParty = pref?.FriendshipPartyName ?? string.Empty;
    }

    public void UpdateFromSnapshot(SessionSnapshot s)
    {
        CurrentAccountSummary = $"{s.CurrentAccount.DisplayLabel} ({s.CurrentAccount.MaskedUid}) · {s.PhaseDisplayName} · 识别来源：{s.CurrentAccount.DetectionSource}";
        AutopilotButtonText = _orchestrator.IsAutopilotRunning ? "中止全号巡航" : "全号巡航(一条龙)";
        string inspectKey = SelectedProfile?.AccountKey ?? s.CurrentAccount.AccountKey;
        string inspectLabel = SelectedProfile != null
            ? (string.IsNullOrWhiteSpace(SelectedProfile.Alias) ? SelectedProfile.MaskedUid : SelectedProfile.Alias)
            : s.CurrentAccount.DisplayLabel;
        CooldownSectionTitle = $"冷却状态 · {inspectLabel}";
        RefreshLists(inspectKey);
    }

    public void RefreshLists(string? accountKey = null, bool force = false)
    {
        string key = accountKey ?? _orchestrator.CurrentSnapshot.CurrentAccount.AccountKey;

        // 仅在账号档案或冷却内容真正变化时才重置集合，杜绝 750ms 轮询导致按钮点空或选中闪烁！
        var profList = _vault.GetProfiles();
        string profFp = string.Join(";", profList.Select(p => $"{p.AccountKey}:{p.Alias}:{p.SavedAt:O}"));
        if (force || !string.Equals(profFp, _lastProfilesFp, StringComparison.Ordinal))
        {
            _lastProfilesFp = profFp;
            string? selKey = SelectedProfile?.AccountKey;
            Profiles.Clear();
            foreach (var p in profList) Profiles.Add(p);
            if (!string.IsNullOrEmpty(selKey))
            {
                foreach (var p in Profiles)
                {
                    if (string.Equals(p.AccountKey, selKey, StringComparison.OrdinalIgnoreCase))
                    {
                        SelectedProfile = p;
                        break;
                    }
                }
            }
        }

        var cdList = _cooldowns.GetActiveCooldowns(key);
        string cdFp = key + "|" + string.Join(";", cdList.Select(c => $"{c.GroupName}:{c.RemainingText}"));
        if (force || !string.Equals(cdFp, _lastCooldownsFp, StringComparison.Ordinal))
        {
            _lastCooldownsFp = cdFp;
            ActiveCooldowns.Clear();
            foreach (var cd in cdList) ActiveCooldowns.Add(cd);
        }
    }

    public void ShowExternalFeedback(string msg) => Notify(msg);

    private void Notify(string msg)
    {
        FeedbackMessage = msg;
        HasFeedback = !string.IsNullOrWhiteSpace(msg);
    }

    [RelayCommand]
    private async Task SwitchToProfileAsync(SavedAccountProfile? profile)
    {
        var target = profile ?? SelectedProfile;
        if (target == null) { Notify("请先点击选择一个目标账号。"); return; }
        Notify($"正在全自动免密切换至【{target.Alias} ({target.MaskedUid})】...");
        var r = await _orchestrator.SwitchAccountFromVaultAsync(target.AccountKey, null);
        Notify(r.Message);
    }

    [RelayCommand]
    private async Task SwitchOtherAccountAsync()
    {
        Notify("正在切换至另一个已存档账号...");
        var r = await _orchestrator.SwitchAccountFromVaultAsync(null, null);
        Notify(r.Message);
    }

    [RelayCommand]
    private async Task EnterNoAccountStandbyAsync()
    {
        Notify("正在进入空号不登录待命...");
        var r = await _orchestrator.EnterNoAccountStandbyAsync();
        Notify(r.Message);
    }

    [RelayCommand]
    private async Task RestorePrimaryAccountAsync()
    {
        Notify("正在切回原账号...");
        var r = await _orchestrator.RestorePrimaryAccountAsync();
        Notify(r.Message);
    }

    [RelayCommand]
    private void SaveCurrentAccountCredential()
    {
        var acc = _orchestrator.CurrentSnapshot.CurrentAccount;
        var res = _vault.SaveCurrentRegistryProfile(acc.AccountKey, acc.Uid, acc.Alias);
        RefreshLists();
        Notify(res.Message);
    }

    [RelayCommand]
    private void SaveProfileAlias()
    {
        if (SelectedProfile == null) { Notify("请先选中一个账号再修改备注。"); return; }
        var res = _vault.UpdateAlias(SelectedProfile.AccountKey, NewAliasInput, _settings.Current.AccountAliases);
        if (res.Ok)
        {
            _settings.Save();
            NewAliasInput = string.Empty;
            RefreshLists();
        }
        Notify(res.Message);
    }

    [RelayCommand]
    private void ToggleMultiAccountAutopilot()
    {
        if (_orchestrator.IsAutopilotRunning)
        {
            var cRes = _orchestrator.CancelMultiAccountAutopilot();
            AutopilotButtonText = "全号巡航(一条龙)";
            Notify(cRes.Message);
            return;
        }
        var res = _orchestrator.StartMultiAccountAutopilot("一条龙", PostCompletionPowerAction.None);
        AutopilotButtonText = _orchestrator.IsAutopilotRunning ? "中止全号巡航" : "全号巡航(一条龙)";
        Notify(res.Message);
    }

    [RelayCommand]
    private void SaveSelectedAccountPreferences()
    {
        var cur = _orchestrator.CurrentSnapshot.CurrentAccount;
        string key = SelectedProfile?.AccountKey ?? cur.AccountKey;
        string label = SelectedProfile != null
            ? (string.IsNullOrWhiteSpace(SelectedProfile.Alias) ? SelectedProfile.MaskedUid : SelectedProfile.Alias)
            : cur.DisplayLabel;
        if (string.IsNullOrWhiteSpace(key) || key == "default")
        {
            Notify("请先在上方列表中选中一个已记住的账号。");
            return;
        }

        var pref = _settings.Current.GetOrCreateAccountPreference(key);
        pref.HasNahida = SelectedHasNahida;
        pref.MiningPartyName = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(SelectedMiningParty);
        pref.CombatPartyName = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(SelectedCombatParty);
        pref.GatherPartyName = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(SelectedGatherParty);
        pref.DomainPartyName = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(SelectedDomainParty);
        pref.BossPartyName = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(SelectedBossParty);
        pref.FriendshipPartyName = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(SelectedFriendshipParty);
        _settings.Save();
        Notify($"已保存账号【{label}】的 6 场景队伍与草神路线配置。");
    }

    [RelayCommand]
    private void ClearSingleCooldown(ActiveCooldownItem? item)
    {
        if (item == null) return;
        string key = SelectedProfile?.AccountKey ?? _orchestrator.CurrentSnapshot.CurrentAccount.AccountKey;
        _cooldowns.ClearCooldown(key, item.GroupName);
        RefreshLists(key, force: true);
        Notify($"已清除该账号【{item.GroupName}】的冷却记忆。");
    }

    [RelayCommand]
    private void ClearAllCooldowns()
    {
        string key = SelectedProfile?.AccountKey ?? _orchestrator.CurrentSnapshot.CurrentAccount.AccountKey;
        _cooldowns.ClearCooldown(key, null);
        RefreshLists(key, force: true);
        Notify("已清空所选账号的全部刷新冷却记录（绝不影响其他账号）。");
    }

    [RelayCommand]
    private void CopyTextReport()
    {
        string report = BetterGiEnvironmentService.BuildPlainTextReport(_orchestrator.CurrentSnapshot);
        try { System.Windows.Clipboard.SetText(report); Notify("已复制今日挂机战报到剪贴板！"); }
        catch (Exception ex) { Notify($"复制失败：{ex.Message}"); }
    }

    [RelayCommand]
    private void ExportTextReport()
    {
        string report = BetterGiEnvironmentService.BuildPlainTextReport(_orchestrator.CurrentSnapshot);
        string dir = Path.Combine(_settings.DataDirectory, "reports");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"BetterGI_Report_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
        File.WriteAllText(path, report);
        Notify($"已导出战报文件：{path}");
    }
}
