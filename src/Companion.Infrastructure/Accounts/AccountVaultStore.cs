using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Companion.Core.Accounts;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Scheduling;
using Companion.Infrastructure.Storage;
using Microsoft.Win32;

namespace Companion.Infrastructure.Accounts;

/// <summary>
/// 企业级多账号免密凭证保险箱（100% 兼容旧版 hud_account_vault.json，内置 Bug-03/09/10 全部防串号加固）
/// </summary>
public sealed class AccountVaultStore : IAccountVaultStore
{
    private sealed class VaultFile
    {
        public List<SavedAccountProfile> Profiles { get; set; } = new();
    }

    private static readonly string[] GenshinRegistryPaths =
    {
        @"Software\miHoYo\原神",
        @"Software\miHoYo\Genshin Impact"
    };

    private readonly string _vaultFilePath;
    private readonly string _dataDirectory;
    private readonly IAuditLogger _logger;
    private readonly object _lock = new();
    private readonly List<SavedAccountProfile> _profiles = new();

    public AccountVaultStore(string dataDirectory, IAuditLogger logger)
    {
        _dataDirectory = dataDirectory;
        _vaultFilePath = Path.Combine(dataDirectory, "hud_account_vault.json");
        _logger = logger;
        Load();
    }

    public IReadOnlyList<SavedAccountProfile> GetProfiles()
    {
        lock (_lock)
        {
            return _profiles.OrderByDescending(p => p.SavedAt).ToList();
        }
    }

    public SavedAccountProfile? GetProfileByIndex(int oneBasedIndex)
    {
        if (oneBasedIndex <= 0) return null;
        var list = GetProfiles();
        return oneBasedIndex <= list.Count ? list[oneBasedIndex - 1] : null;
    }

    public SavedAccountProfile? FindProfile(string query, IDictionary<string, string>? aliases = null)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        string q = query.Trim();
        var list = GetProfiles();

        return list.FirstOrDefault(p =>
                   string.Equals(p.Alias, q, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(p.Uid, q, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(p.AccountKey, q, StringComparison.OrdinalIgnoreCase) ||
                   (aliases != null && !string.IsNullOrWhiteSpace(p.Uid) && aliases.TryGetValue(p.Uid, out var a) && string.Equals(a, q, StringComparison.OrdinalIgnoreCase)))
               ?? list.FirstOrDefault(p =>
                   (!string.IsNullOrWhiteSpace(p.Alias) && p.Alias.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                   (!string.IsNullOrWhiteSpace(p.Uid) && p.Uid.EndsWith(q, StringComparison.OrdinalIgnoreCase)));
    }

    public SavedAccountProfile? FindOtherProfile(string? currentAccountKey, string? currentUid, IDictionary<string, string>? aliases = null)
    {
        var list = GetProfiles();
        foreach (var p in list)
        {
            bool sameKey = !string.IsNullOrWhiteSpace(currentAccountKey) && string.Equals(p.AccountKey, currentAccountKey, StringComparison.OrdinalIgnoreCase);
            bool sameUid = !string.IsNullOrWhiteSpace(currentUid) && string.Equals(p.Uid, currentUid, StringComparison.OrdinalIgnoreCase);
            if (!sameKey && !sameUid && p.HasValidCredential) return p;
        }
        return null;
    }

    public OperationResult SaveCurrentRegistryProfile(string accountKey, string uid, string alias)
    {
        if (string.IsNullOrWhiteSpace(uid))
        {
            return OperationResult.Fail("UID 为空，拒绝写入保险箱以防污染", "VAULT_EMPTY_UID");
        }

        string cleanUid = uid.Trim();
        var regSnap = ReadPreferredActiveRegistryCredential();
        if (regSnap == null)
        {
            return OperationResult.Fail("未在注册表找到有效的米哈游免密令牌（MIHOYOSDK_ADL）", "VAULT_NO_REG");
        }

        // Bug-03 双重校验：注册表 __LastUid__ 与当前 UID 不一致时严禁串号覆写！
        if (!string.IsNullOrWhiteSpace(regSnap.Value.DecodedLastUid) &&
            !string.Equals(regSnap.Value.DecodedLastUid, cleanUid, StringComparison.Ordinal))
        {
            _logger.Warn("AccountVault", $"拦截串号写盘：注册表 LastUid={AccountDisplayInfo.MaskUid(regSnap.Value.DecodedLastUid)} 与请求保存 UID={AccountDisplayInfo.MaskUid(cleanUid)} 不一致！");
            return OperationResult.Fail("注册表当前登录态与目标 UID 不一致，已拦截防串号写入", "VAULT_UID_MISMATCH");
        }

        string key = string.IsNullOrWhiteSpace(accountKey) ? $"uid:{cleanUid}" : accountKey.Trim();
        lock (_lock)
        {
            var existing = _profiles.FirstOrDefault(p =>
                string.Equals(p.Uid, cleanUid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.AccountKey, key, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                existing = new SavedAccountProfile { AccountKey = key, Uid = cleanUid };
                _profiles.Add(existing);
            }
            existing.AccountKey = key;
            existing.Uid = cleanUid;
            if (!string.IsNullOrWhiteSpace(alias)) existing.Alias = alias.Trim();
            existing.RegistrySubKey = regSnap.Value.SubKey;
            existing.AdlValueName = regSnap.Value.AdlName;
            existing.AdlBase64 = Convert.ToBase64String(regSnap.Value.AdlBytes);
            existing.LastUidValueName = regSnap.Value.LastUidName;
            existing.LastUidBase64 = regSnap.Value.LastUidBytes.Length > 0 ? Convert.ToBase64String(regSnap.Value.LastUidBytes) : string.Empty;
            // V2-Bug-12 修复：保留该注册表子键下枚举到的全部 MIHOYOSDK_ADL_* 与 __LastUid__* 值，严禁删瘦多值凭证！
            existing.RegistryBase64Values = new Dictionary<string, string>(regSnap.Value.AllBase64Values, StringComparer.OrdinalIgnoreCase);
            if (!existing.RegistryBase64Values.ContainsKey(existing.AdlValueName))
            {
                existing.RegistryBase64Values[existing.AdlValueName] = existing.AdlBase64;
            }
            if (!string.IsNullOrWhiteSpace(existing.LastUidValueName) && !string.IsNullOrWhiteSpace(existing.LastUidBase64) &&
                !existing.RegistryBase64Values.ContainsKey(existing.LastUidValueName))
            {
                existing.RegistryBase64Values[existing.LastUidValueName] = existing.LastUidBase64;
            }
            existing.SavedAt = DateTime.Now;
            SaveInternal();
        }

        _logger.Info("AccountVault", $"已安全归档账号免密凭证：{AccountDisplayInfo.MaskUid(cleanUid)} ({alias})");
        return OperationResult.Success("免密凭证已安全归档");
    }

    public OperationResult UpdateAlias(string selector, string newAlias, IDictionary<string, string>? settingsAliases = null)
    {
        if (string.IsNullOrWhiteSpace(newAlias)) return OperationResult.Fail("备注名不能为空");
        string cleanAlias = newAlias.Trim();
        SavedAccountProfile? target = (selector.Length <= 2 && int.TryParse(selector, out int idx))
            ? GetProfileByIndex(idx)
            : FindProfile(selector, settingsAliases);

        if (target == null) return OperationResult.Fail($"未找到匹配「{selector}」的已存档账号");

        lock (_lock)
        {
            target.Alias = cleanAlias;
            if (settingsAliases != null && !string.IsNullOrWhiteSpace(target.Uid))
            {
                settingsAliases[target.Uid] = cleanAlias;
            }
            SaveInternal();
        }
        return OperationResult.Success($"已将 {target.MaskedUid} 备注为【{cleanAlias}】");
    }

    public OperationResult ApplyProfileAndSwapProgress(string bgiRoot, string? fromAccountKey, SavedAccountProfile target)
    {
        if (!target.HasValidCredential)
        {
            return OperationResult.Fail("目标账号缺少有效的免密注册表凭证", "VAULT_INVALID_CRED");
        }

        try
        {
            string subKeyPath = string.IsNullOrWhiteSpace(target.RegistrySubKey) ? GenshinRegistryPaths[0] : target.RegistrySubKey;

            using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true);
            if (key == null) return OperationResult.Fail($"无法写入注册表项：{subKeyPath}", "VAULT_REG_ACCESS");

            // Bug-09 修复：写入新凭证前先枚举删除残留的旧 MIHOYOSDK_ADL_* 与 __LastUid__* 值名防双键冲突！
            foreach (string valName in key.GetValueNames().ToArray())
            {
                if (valName.StartsWith("MIHOYOSDK_ADL_", StringComparison.OrdinalIgnoreCase) ||
                    valName.StartsWith("__LastUid__", StringComparison.OrdinalIgnoreCase))
                {
                    try { key.DeleteValue(valName, throwOnMissingValue: false); } catch { }
                }
            }

            if (target.RegistryBase64Values != null && target.RegistryBase64Values.Count > 0)
            {
                foreach (var kv in target.RegistryBase64Values)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        key.SetValue(kv.Key, Convert.FromBase64String(kv.Value), RegistryValueKind.Binary);
                    }
                }
            }
            else
            {
                byte[] adlBytes = Convert.FromBase64String(target.AdlBase64);
                key.SetValue(target.AdlValueName, adlBytes, RegistryValueKind.Binary);
                if (!string.IsNullOrWhiteSpace(target.LastUidValueName) && !string.IsNullOrWhiteSpace(target.LastUidBase64))
                {
                    key.SetValue(target.LastUidValueName, Convert.FromBase64String(target.LastUidBase64), RegistryValueKind.Binary);
                }
            }
            key.Flush();

            SwapAccountProgressFile(bgiRoot, fromAccountKey, target.AccountKey);
            _logger.Info("AccountVault", $"已切换注册表凭证与独立路线断点 -> {target.Alias} ({target.MaskedUid})");
            return OperationResult.Success($"已写入【{target.Alias} ({target.MaskedUid})】免密凭证与独立断点");
        }
        catch (Exception ex)
        {
            _logger.Error("AccountVault", $"写入目标账号注册表凭证失败：{ex.Message}");
            return OperationResult.Fail($"写入免密凭证失败：{ex.Message}", "VAULT_APPLY_ERR");
        }
    }

    public void ArchiveCurrentProgressFile(string bgiRoot, string accountKey) =>
        SwapAccountProgressFile(bgiRoot, accountKey, null);

    public void SwapProgressFiles(string bgiRoot, string? fromAccountKey, string? toAccountKey) =>
        SwapAccountProgressFile(bgiRoot, fromAccountKey, toAccountKey);

    public static void SwapAccountProgressFile(string bgiRoot, string? fromAccountKey, string? toAccountKey)
    {
        try
        {
            string jsDir = Path.Combine(bgiRoot, "User", "JsScript", "HudTimeScheduler");
            Directory.CreateDirectory(jsDir);
            string activeProg = Path.Combine(jsDir, "progress.json");

            if (!string.IsNullOrWhiteSpace(fromAccountKey) && File.Exists(activeProg))
            {
                File.Copy(activeProg, Path.Combine(jsDir, $"progress_{SanitizeKey(fromAccountKey)}.json"), overwrite: true);
            }

            if (!string.IsNullOrWhiteSpace(toAccountKey))
            {
                string targetProg = Path.Combine(jsDir, $"progress_{SanitizeKey(toAccountKey)}.json");
                if (File.Exists(targetProg))
                {
                    File.Copy(targetProg, activeProg, overwrite: true);
                }
                else
                {
                    AtomicFileStore.WriteAllTextAtomic(activeProg, "{}");
                }
            }
        }
        catch { }
    }

    public FarmPlan? SwapAccountSchedulePlan(string bgiRoot, string? fromAccountKey, string? toAccountKey)
    {
        try
        {
            string jsDir = Path.Combine(bgiRoot, "User", "JsScript", "HudTimeScheduler");
            Directory.CreateDirectory(jsDir);
            string activePlanFile = Path.Combine(_dataDirectory, "hud_schedule_plan.json");

            if (!string.IsNullOrWhiteSpace(fromAccountKey))
            {
                string savePath = Path.Combine(jsDir, $"plan_{SanitizeKey(fromAccountKey)}.json");
                if (File.Exists(activePlanFile))
                {
                    var curPlan = JsonSerializer.Deserialize<FarmPlan>(File.ReadAllText(activePlanFile, Encoding.UTF8));
                    if (curPlan != null && curPlan.Stages.Count > 0)
                    {
                        File.Copy(activePlanFile, savePath, overwrite: true);
                    }
                    else if (File.Exists(savePath))
                    {
                        // Bug-10 修复：当前队列为空时删除旧分号计划防“诈尸”！
                        try { File.Delete(savePath); } catch { }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(toAccountKey))
            {
                string targetPlanFile = Path.Combine(jsDir, $"plan_{SanitizeKey(toAccountKey)}.json");
                if (File.Exists(targetPlanFile))
                {
                    var loaded = JsonSerializer.Deserialize<FarmPlan>(File.ReadAllText(targetPlanFile, Encoding.UTF8));
                    if (loaded != null && loaded.Stages.Count > 0)
                    {
                        File.Copy(targetPlanFile, activePlanFile, overwrite: true);
                        return loaded;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static (string SubKey, string AdlName, byte[] AdlBytes, string LastUidName, byte[] LastUidBytes, string DecodedLastUid, Dictionary<string, string> AllBase64Values)? ReadPreferredActiveRegistryCredential()
    {
        bool intlRunning = Process.GetProcessesByName("GenshinImpact").Length > 0;
        var orderedPaths = intlRunning
            ? new[] { GenshinRegistryPaths[1], GenshinRegistryPaths[0] }
            : GenshinRegistryPaths;

        foreach (string path in orderedPaths)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
                if (key == null) continue;
                var allValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string primaryAdlName = string.Empty;
                byte[] primaryAdlBytes = Array.Empty<byte>();
                string primaryLastUidName = string.Empty;
                byte[] primaryLastUidBytes = Array.Empty<byte>();
                string decodedUid = string.Empty;

                // V2-Bug-12 修复：完整枚举该子键下全部 MIHOYOSDK_ADL_* 与 __LastUid__* 值，绝不漏存多渠道凭证！
                foreach (string name in key.GetValueNames())
                {
                    if (name.StartsWith("MIHOYOSDK_ADL_", StringComparison.OrdinalIgnoreCase))
                    {
                        if (key.GetValue(name) is byte[] b && b.Length >= 16)
                        {
                            allValues[name] = Convert.ToBase64String(b);
                            if (string.IsNullOrEmpty(primaryAdlName))
                            {
                                primaryAdlName = name;
                                primaryAdlBytes = b;
                            }
                        }
                    }
                    else if (name.StartsWith("__LastUid__", StringComparison.OrdinalIgnoreCase))
                    {
                        if (key.GetValue(name) is byte[] b && b.Length > 0)
                        {
                            allValues[name] = Convert.ToBase64String(b);
                            if (string.IsNullOrEmpty(primaryLastUidName))
                            {
                                primaryLastUidName = name;
                                primaryLastUidBytes = b;
                                decodedUid = ExtractUidFromBytes(b);
                            }
                        }
                    }
                }

                if (string.IsNullOrEmpty(primaryAdlName)) continue;
                return (path, primaryAdlName, primaryAdlBytes, primaryLastUidName, primaryLastUidBytes, decodedUid, allValues);
            }
            catch { }
        }
        return null;
    }

    public static string ExtractUidFromBytes(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0) return string.Empty;
        string s = Encoding.ASCII.GetString(bytes).Trim('\0', ' ', '\r', '\n');
        var m = Regex.Match(s, @"\b([1-9]\d{7,9})\b");
        return m.Success ? m.Groups[1].Value : string.Empty;
    }

    public static string SanitizeKey(string key)
    {
        var sb = new StringBuilder(key.Length);
        foreach (char c in key) sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        return sb.ToString();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_vaultFilePath)) return;
            var f = JsonSerializer.Deserialize<VaultFile>(File.ReadAllText(_vaultFilePath, Encoding.UTF8));
            if (f?.Profiles != null)
            {
                foreach (var p in f.Profiles)
                {
                    p.RegistryBase64Values ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    // 双向无损兼容：旧版 RegistryBase64Values <-> 新版分字段互相补全
                    if (string.IsNullOrWhiteSpace(p.AdlValueName) && p.RegistryBase64Values.Count > 0)
                    {
                        var adl = p.RegistryBase64Values.FirstOrDefault(kv => kv.Key.StartsWith("MIHOYOSDK_ADL_", StringComparison.OrdinalIgnoreCase));
                        if (!string.IsNullOrWhiteSpace(adl.Key)) { p.AdlValueName = adl.Key; p.AdlBase64 = adl.Value; }
                        var uid = p.RegistryBase64Values.FirstOrDefault(kv => kv.Key.StartsWith("__LastUid__", StringComparison.OrdinalIgnoreCase));
                        if (!string.IsNullOrWhiteSpace(uid.Key)) { p.LastUidValueName = uid.Key; p.LastUidBase64 = uid.Value; }
                    }
                    else if (p.RegistryBase64Values.Count == 0 && !string.IsNullOrWhiteSpace(p.AdlValueName) && !string.IsNullOrWhiteSpace(p.AdlBase64))
                    {
                        p.RegistryBase64Values[p.AdlValueName] = p.AdlBase64;
                        if (!string.IsNullOrWhiteSpace(p.LastUidValueName) && !string.IsNullOrWhiteSpace(p.LastUidBase64))
                            p.RegistryBase64Values[p.LastUidValueName] = p.LastUidBase64;
                    }
                    _profiles.Add(p);
                }
            }
        }
        catch { }
    }

    private void SaveInternal()
    {
        try
        {
            AtomicFileStore.WriteAllTextAtomic(_vaultFilePath, JsonSerializer.Serialize(new VaultFile { Profiles = _profiles }, AtomicFileStore.PrettyJson));
        }
        catch { }
    }
}
