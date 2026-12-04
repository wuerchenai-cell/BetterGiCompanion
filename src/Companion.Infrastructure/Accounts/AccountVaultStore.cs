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
/// 多账号免密凭证保险箱（Windows 当前用户 DPAPI 静态加密 + 旧版 Base64 自校验无损迁移 + 注册表备份回滚 + 计划归属隔离）
/// </summary>
public sealed class AccountVaultStore : IAccountVaultStore
{
    private sealed class VaultFile
    {
        public int FormatVersion { get; set; } = 2;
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
    private readonly ISecretProtector _protector;
    private readonly object _lock = new();
    private readonly List<SavedAccountProfile> _profiles = new();

    public AccountVaultStore(string dataDirectory, IAuditLogger logger, ISecretProtector? protector = null)
    {
        _dataDirectory = dataDirectory;
        _vaultFilePath = Path.Combine(dataDirectory, "hud_account_vault.json");
        _logger = logger;
        _protector = protector ?? WindowsDpapiProtector.Instance;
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

        // 先对所有注册表原始字节执行 DPAPI 加密并做往返解密自校验，确认无损后再更新内存并写盘
        string protectedAdl;
        string protectedLastUid = string.Empty;
        var protectedAll = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            protectedAdl = ProtectAndVerifyBytes(regSnap.Value.AdlBytes);
            if (regSnap.Value.LastUidBytes.Length > 0)
            {
                protectedLastUid = ProtectAndVerifyBytes(regSnap.Value.LastUidBytes);
            }
            foreach (var kv in regSnap.Value.AllRawValues)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is { Length: > 0 })
                {
                    protectedAll[kv.Key] = ProtectAndVerifyBytes(kv.Value);
                }
            }
            if (!protectedAll.ContainsKey(regSnap.Value.AdlName))
                protectedAll[regSnap.Value.AdlName] = protectedAdl;
            if (!string.IsNullOrWhiteSpace(regSnap.Value.LastUidName) && !string.IsNullOrWhiteSpace(protectedLastUid) &&
                !protectedAll.ContainsKey(regSnap.Value.LastUidName))
                protectedAll[regSnap.Value.LastUidName] = protectedLastUid;
        }
        catch (Exception ex)
        {
            _logger.Error("AccountVault", $"免密凭证 DPAPI 加密校验失败，已中止写入：{ex.Message}");
            return OperationResult.Fail($"免密凭证加密校验失败：{ex.Message}", "VAULT_DPAPI_ERR");
        }

        lock (_lock)
        {
            var backupSnapshot = CloneProfilesLocked();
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
            existing.AdlBase64 = protectedAdl;
            existing.LastUidValueName = regSnap.Value.LastUidName;
            existing.LastUidBase64 = protectedLastUid;
            existing.RegistryBase64Values = protectedAll;
            existing.SavedAt = DateTime.Now;

            var saveRes = SaveInternal();
            if (!saveRes.Ok)
            {
                _profiles.Clear();
                _profiles.AddRange(backupSnapshot);
                return saveRes;
            }
        }

        _logger.Info("AccountVault", $"已通过 Windows DPAPI 加密归档账号免密凭证：{AccountDisplayInfo.MaskUid(cleanUid)} ({alias})");
        return OperationResult.Success("免密凭证已安全加密归档");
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
            string oldAlias = target.Alias;
            target.Alias = cleanAlias;
            var saveRes = SaveInternal();
            if (!saveRes.Ok)
            {
                target.Alias = oldAlias;
                return saveRes;
            }
            if (settingsAliases != null && !string.IsNullOrWhiteSpace(target.Uid))
            {
                settingsAliases[target.Uid] = cleanAlias;
            }
        }
        return OperationResult.Success($"已将 {target.MaskedUid} 备注为【{cleanAlias}】");
    }

    public OperationResult ApplyProfileAndSwapProgress(string bgiRoot, string? fromAccountKey, SavedAccountProfile target)
    {
        if (!target.HasValidCredential)
        {
            return OperationResult.Fail("目标账号缺少有效的免密注册表凭证", "VAULT_INVALID_CRED");
        }

        // 阶段 1：写入注册表前，先完整解密并校验目标账号所有待写键值，防止中途解密失败导致原登录态被清空
        var decodedTargetValues = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (target.RegistryBase64Values != null && target.RegistryBase64Values.Count > 0)
            {
                foreach (var kv in target.RegistryBase64Values)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value)) continue;
                    if (!_protector.TryUnprotectBytes(kv.Value, out byte[] raw, out _) || raw.Length == 0)
                    {
                        return OperationResult.Fail($"目标账号凭证项「{kv.Key}」解密失败（可能非当前 Windows 用户加密或文件损坏），已中止换号以保护当前登录态", "VAULT_DECRYPT_ERR");
                    }
                    decodedTargetValues[kv.Key] = raw;
                }
            }
            else
            {
                if (!_protector.TryUnprotectBytes(target.AdlBase64, out byte[] adlBytes, out _) || adlBytes.Length == 0)
                {
                    return OperationResult.Fail("目标账号主免密令牌解密失败，已中止换号以保护当前登录态", "VAULT_DECRYPT_ERR");
                }
                decodedTargetValues[target.AdlValueName] = adlBytes;
                if (!string.IsNullOrWhiteSpace(target.LastUidValueName) && !string.IsNullOrWhiteSpace(target.LastUidBase64))
                {
                    if (!_protector.TryUnprotectBytes(target.LastUidBase64, out byte[] uidBytes, out _) || uidBytes.Length == 0)
                    {
                        return OperationResult.Fail("目标账号 LastUid 凭证解密失败，已中止换号以保护当前登录态", "VAULT_DECRYPT_ERR");
                    }
                    decodedTargetValues[target.LastUidValueName] = uidBytes;
                }
            }

            bool hasAdl = decodedTargetValues.Keys.Any(k => k.StartsWith("MIHOYOSDK_ADL_", StringComparison.OrdinalIgnoreCase));
            if (!hasAdl)
            {
                return OperationResult.Fail("目标账号凭证缺少 MIHOYOSDK_ADL 登录令牌，已中止换号", "VAULT_INVALID_CRED");
            }
        }
        catch (Exception ex)
        {
            return OperationResult.Fail($"校验目标账号凭证失败：{ex.Message}", "VAULT_DECRYPT_ERR");
        }

        string subKeyPath = string.IsNullOrWhiteSpace(target.RegistrySubKey) ? GenshinRegistryPaths[0] : target.RegistrySubKey;
        var previousRegBackup = new Dictionary<string, (object Value, RegistryValueKind Kind)>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true);
            if (key == null) return OperationResult.Fail($"无法写入注册表项：{subKeyPath}", "VAULT_REG_ACCESS");

            // 阶段 2：先完整备份当前注册表内全部 MIHOYOSDK_ADL_* 与 __LastUid__* 键值，保证写入失败可自动回滚
            foreach (string valName in key.GetValueNames().ToArray())
            {
                if (valName.StartsWith("MIHOYOSDK_ADL_", StringComparison.OrdinalIgnoreCase) ||
                    valName.StartsWith("__LastUid__", StringComparison.OrdinalIgnoreCase))
                {
                    object? oldVal = key.GetValue(valName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (oldVal != null)
                    {
                        previousRegBackup[valName] = (oldVal, key.GetValueKind(valName));
                    }
                }
            }

            try
            {
                // 阶段 3：清理旧键并原子式写入已校验通过的全部新键值
                foreach (string valName in previousRegBackup.Keys)
                {
                    key.DeleteValue(valName, throwOnMissingValue: false);
                }

                foreach (var kv in decodedTargetValues)
                {
                    key.SetValue(kv.Key, kv.Value, RegistryValueKind.Binary);
                }
                key.Flush();
            }
            catch (Exception writeEx)
            {
                // 写入阶段发生任意异常，立即执行注册表补偿回滚
                bool rolledBack = TryRollbackRegistryValues(key, decodedTargetValues.Keys, previousRegBackup);
                _logger.Error("AccountVault", $"写入目标账号注册表凭证失败（回滚={(rolledBack ? "成功" : "失败")}）：{writeEx.Message}");
                return OperationResult.Fail(
                    $"写入免密凭证失败：{writeEx.Message}（{(rolledBack ? "已自动回滚恢复原账号注册表登录态" : "自动回滚也失败，请重新登录原神")}）",
                    "VAULT_APPLY_ERR");
            }

            SwapAccountProgressFile(bgiRoot, fromAccountKey, target.AccountKey);
            _logger.Info("AccountVault", $"已切换注册表凭证与独立路线断点 -> {target.Alias} ({target.MaskedUid})");
            return OperationResult.Success($"已写入【{target.Alias} ({target.MaskedUid})】免密凭证与独立断点");
        }
        catch (Exception ex)
        {
            _logger.Error("AccountVault", $"打开或操作账号注册表失败：{ex.Message}");
            return OperationResult.Fail($"写入免密凭证失败：{ex.Message}", "VAULT_APPLY_ERR");
        }
    }

    private static bool TryRollbackRegistryValues(
        RegistryKey key,
        IEnumerable<string> writtenKeys,
        Dictionary<string, (object Value, RegistryValueKind Kind)> backup)
    {
        try
        {
            foreach (string k in writtenKeys)
            {
                try { key.DeleteValue(k, throwOnMissingValue: false); } catch { }
            }
            foreach (var kv in backup)
            {
                key.SetValue(kv.Key, kv.Value.Value, kv.Value.Kind);
            }
            key.Flush();
            return true;
        }
        catch
        {
            return false;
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
                    string activeRaw = AtomicFileStore.ReadAllTextSharedWithRetry(activePlanFile) ?? File.ReadAllText(activePlanFile, Encoding.UTF8);
                    var curPlan = JsonSerializer.Deserialize<FarmPlan>(activeRaw);
                    bool ownerMatches = curPlan != null &&
                        (string.IsNullOrWhiteSpace(curPlan.OwnerAccountKey) ||
                         string.Equals(curPlan.OwnerAccountKey, fromAccountKey, StringComparison.OrdinalIgnoreCase));

                    if (curPlan != null && ownerMatches)
                    {
                        if (curPlan.Stages.Count > 0)
                        {
                            curPlan.OwnerAccountKey = fromAccountKey;
                            AtomicFileStore.WriteAllTextAtomic(savePath, JsonSerializer.Serialize(curPlan, AtomicFileStore.PrettyJson));
                        }
                        else if (File.Exists(savePath))
                        {
                            // 当前队列为空时删除旧分号计划防“诈尸”
                            try { File.Delete(savePath); } catch { }
                        }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(toAccountKey))
            {
                string targetPlanFile = Path.Combine(jsDir, $"plan_{SanitizeKey(toAccountKey)}.json");
                if (File.Exists(targetPlanFile))
                {
                    string targetRaw = AtomicFileStore.ReadAllTextSharedWithRetry(targetPlanFile) ?? File.ReadAllText(targetPlanFile, Encoding.UTF8);
                    var loaded = JsonSerializer.Deserialize<FarmPlan>(targetRaw);
                    if (loaded != null && loaded.Stages.Count > 0)
                    {
                        loaded.OwnerAccountKey = toAccountKey;
                        AtomicFileStore.WriteAllTextAtomic(activePlanFile, JsonSerializer.Serialize(loaded, AtomicFileStore.PrettyJson));
                        return loaded;
                    }
                }

                // A10 修复：目标账号无历史计划时，显式写入绑定该账号的空计划文件，彻底杜绝离开新号时继承上一号的活动计划！
                var emptyForTarget = new FarmPlan
                {
                    OwnerAccountKey = toAccountKey,
                    ResumeFromBreakpoint = true,
                    StandbyOnComplete = true,
                    Stages = new List<FarmStage>()
                };
                AtomicFileStore.WriteAllTextAtomic(activePlanFile, JsonSerializer.Serialize(emptyForTarget, AtomicFileStore.PrettyJson));
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("AccountVault", $"切换账号排班计划文件时发生异常：{ex.Message}");
        }
        return null;
    }

    private static (string SubKey, string AdlName, byte[] AdlBytes, string LastUidName, byte[] LastUidBytes, string DecodedLastUid, Dictionary<string, byte[]> AllRawValues)? ReadPreferredActiveRegistryCredential()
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
                var allValues = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                string primaryAdlName = string.Empty;
                byte[] primaryAdlBytes = Array.Empty<byte>();
                string primaryLastUidName = string.Empty;
                byte[] primaryLastUidBytes = Array.Empty<byte>();
                string decodedUid = string.Empty;

                foreach (string name in key.GetValueNames())
                {
                    if (name.StartsWith("MIHOYOSDK_ADL_", StringComparison.OrdinalIgnoreCase))
                    {
                        if (key.GetValue(name) is byte[] b && b.Length >= 16)
                        {
                            allValues[name] = b;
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
                            allValues[name] = b;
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

    private string ProtectAndVerifyBytes(byte[] plainBytes)
    {
        string protectedStr = _protector.ProtectBytes(plainBytes);
        if (!_protector.TryUnprotectBytes(protectedStr, out byte[] verified, out _) ||
            !plainBytes.SequenceEqual(verified))
        {
            throw new InvalidOperationException("DPAPI 加密往返自校验失败");
        }
        return protectedStr;
    }

    private List<SavedAccountProfile> CloneProfilesLocked()
    {
        return _profiles.Select(p => new SavedAccountProfile
        {
            AccountKey = p.AccountKey,
            Uid = p.Uid,
            Alias = p.Alias,
            RegistrySubKey = p.RegistrySubKey,
            RegistryBase64Values = new Dictionary<string, string>(p.RegistryBase64Values ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase),
            AdlValueName = p.AdlValueName,
            AdlBase64 = p.AdlBase64,
            LastUidValueName = p.LastUidValueName,
            LastUidBase64 = p.LastUidBase64,
            SavedAt = p.SavedAt
        }).ToList();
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
        bool migratedAny = false;
        bool migrationFailed = false;
        try
        {
            if (!File.Exists(_vaultFilePath)) return;
            string rawJson = AtomicFileStore.ReadAllTextSharedWithRetry(_vaultFilePath) ?? File.ReadAllText(_vaultFilePath, Encoding.UTF8);
            var f = JsonSerializer.Deserialize<VaultFile>(rawJson);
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

                    // 自动将旧版未加密 Base64 升级为 Windows DPAPI 加密（先往返验证无损再标记落盘）
                    if (TryMigrateProfileToProtected(p, out bool profMigrated))
                    {
                        if (profMigrated) migratedAny = true;
                    }
                    else
                    {
                        migrationFailed = true;
                    }

                    _profiles.Add(p);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("AccountVault", $"加载账号保险箱失败：{ex.Message}");
            return;
        }

        if (migratedAny && !migrationFailed)
        {
            var saveRes = SaveInternal();
            if (saveRes.Ok)
            {
                _logger.Info("AccountVault", $"已将旧版免密保险箱安全升级为 Windows DPAPI 加密存储（共 {_profiles.Count} 个账号）");
            }
            else
            {
                _logger.Warn("AccountVault", $"免密保险箱加密迁移写盘失败，原文件已保留：{saveRes.Message}");
            }
        }
    }

    private bool TryMigrateProfileToProtected(SavedAccountProfile p, out bool changed)
    {
        changed = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(p.AdlBase64) && !_protector.IsProtectedValue(p.AdlBase64))
            {
                if (!_protector.TryUnprotectBytes(p.AdlBase64, out byte[] raw, out _)) return false;
                p.AdlBase64 = ProtectAndVerifyBytes(raw);
                changed = true;
            }

            if (!string.IsNullOrWhiteSpace(p.LastUidBase64) && !_protector.IsProtectedValue(p.LastUidBase64))
            {
                if (!_protector.TryUnprotectBytes(p.LastUidBase64, out byte[] raw, out _)) return false;
                p.LastUidBase64 = ProtectAndVerifyBytes(raw);
                changed = true;
            }

            if (p.RegistryBase64Values != null && p.RegistryBase64Values.Count > 0)
            {
                foreach (string key in p.RegistryBase64Values.Keys.ToList())
                {
                    string val = p.RegistryBase64Values[key];
                    if (string.IsNullOrWhiteSpace(val) || _protector.IsProtectedValue(val)) continue;
                    if (!_protector.TryUnprotectBytes(val, out byte[] raw, out _)) return false;
                    p.RegistryBase64Values[key] = ProtectAndVerifyBytes(raw);
                    changed = true;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn("AccountVault", $"迁移账号 {p.MaskedUid} 的旧凭证加密失败：{ex.Message}");
            return false;
        }
    }

    private OperationResult SaveInternal()
    {
        try
        {
            string json = JsonSerializer.Serialize(new VaultFile { FormatVersion = 2, Profiles = _profiles }, AtomicFileStore.PrettyJson);
            AtomicFileStore.WriteAllTextAtomic(_vaultFilePath, json);
            return OperationResult.Success("账号保险箱已持久化");
        }
        catch (Exception ex)
        {
            _logger.Error("AccountVault", $"持久化账号保险箱失败：{ex.Message}");
            return OperationResult.Fail($"保存免密保险箱失败：{ex.Message}", "VAULT_SAVE_ERR");
        }
    }
}
