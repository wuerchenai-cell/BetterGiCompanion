using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using Companion.Core.Accounts;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;

namespace Companion.Infrastructure.Storage;

/// <summary>
/// 原子写盘助手：同卷临时文件写入 + 有限重试原子替换，禁止降级为非原子覆盖写入。
/// </summary>
public static class AtomicFileStore
{
    public static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static void WriteAllTextAtomic(string targetPath, string content)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        string tmp = targetPath + $".tmp_{Environment.ProcessId}_{Guid.NewGuid():N}";

        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                sw.Write(content);
                sw.Flush();
                fs.Flush(flushToDisk: true);
            }

            Exception? lastEx = null;
            int[] backoffMs = { 20, 40, 80, 120, 160 };
            for (int attempt = 0; attempt <= backoffMs.Length; attempt++)
            {
                try
                {
                    if (File.Exists(targetPath))
                    {
                        File.Replace(tmp, targetPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(tmp, targetPath);
                    }
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lastEx = ex;
                    if (attempt < backoffMs.Length)
                    {
                        Thread.Sleep(backoffMs[attempt]);
                    }
                }
            }

            throw new IOException($"原子替换文件失败（已重试 {backoffMs.Length} 次）：{Path.GetFileName(targetPath)}", lastEx);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { }
            }
        }
    }

    public static string? ReadAllTextSharedWithRetry(string path, int maxRetries = 3)
    {
        if (!File.Exists(path)) return null;
        for (int i = 0; i <= maxRetries; i++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                return sr.ReadToEnd();
            }
            catch (IOException) when (i < maxRetries)
            {
                Thread.Sleep(25 * (i + 1));
            }
            catch
            {
                return null;
            }
        }
        return null;
    }
}

/// <summary>
/// 插件自身结构化审计日志器：按天轮转写入 logs/companion-YYYYMMDD.jsonl，落盘前统一脱敏 UID、密钥与绝对路径。
/// </summary>
public sealed class StructuredAuditLogger : IAuditLogger
{
    private readonly string _logDir;
    private readonly object _lock = new();
    private readonly LinkedList<AuditEvent> _ring = new();
    private const int MaxRingSize = 600;

    public event Action<AuditEvent>? EventLogged;

    public StructuredAuditLogger(string dataDirectory)
    {
        _logDir = Path.Combine(dataDirectory, "logs");
        try { Directory.CreateDirectory(_logDir); } catch { }
    }

    public string GetLogDirectory() => _logDir;

    public void Log(AuditLevel level, string category, string message, string traceId = "", Dictionary<string, string>? fields = null)
    {
        string safeMessage = PrivacySanitizer.SanitizeForDiagnostics(message);
        var safeFields = PrivacySanitizer.SanitizeFields(fields);
        var ev = new AuditEvent(DateTime.Now, level, category, safeMessage, traceId, safeFields);
        lock (_lock)
        {
            _ring.AddLast(ev);
            while (_ring.Count > MaxRingSize) _ring.RemoveFirst();

            try
            {
                string path = Path.Combine(_logDir, $"companion-{ev.Timestamp:yyyyMMdd}.jsonl");
                string line = JsonSerializer.Serialize(new
                {
                    ts = ev.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                    level = ev.LevelTag,
                    cat = ev.Category,
                    trace = ev.TraceId,
                    msg = ev.Message,
                    fields = ev.Fields
                }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                File.AppendAllText(path, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch
            {
            }
        }

        try { EventLogged?.Invoke(ev); } catch { }
    }

    public IReadOnlyList<AuditEvent> GetRecentEvents(int maxCount = 300)
    {
        lock (_lock)
        {
            return _ring.Reverse().Take(Math.Max(1, maxCount)).ToList();
        }
    }
}

/// <summary>
/// 100% 兼容旧版 hud_settings.json 的设置持久化存储（AiApiKey 落盘自动受 Windows DPAPI 当前用户加密保护）
/// </summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    private readonly string _filePath;
    private readonly ISecretProtector _protector;
    private readonly IAuditLogger? _logger;
    public string DataDirectory { get; }
    public CompanionSettings Current { get; }

    public JsonSettingsStore(string dataDirectory, ISecretProtector? protector = null, IAuditLogger? logger = null)
    {
        DataDirectory = dataDirectory;
        _filePath = Path.Combine(dataDirectory, "hud_settings.json");
        _protector = protector ?? WindowsDpapiProtector.Instance;
        _logger = logger;
        Current = LoadInternal(out bool needsMigrationSave);
        if (needsMigrationSave)
        {
            var migRes = TrySave();
            if (migRes.Ok)
            {
                _logger?.Info("Settings", "已将旧版明文 AI API 密钥安全迁移为 Windows DPAPI 加密存储");
            }
            else
            {
                _logger?.Warn("Settings", $"旧版 AI API 密钥加密迁移写盘失败：{migRes.Message}");
            }
        }
    }

    private CompanionSettings LoadInternal(out bool needsMigrationSave)
    {
        needsMigrationSave = false;
        try
        {
            if (File.Exists(_filePath))
            {
                string raw = AtomicFileStore.ReadAllTextSharedWithRetry(_filePath) ?? File.ReadAllText(_filePath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<CompanionSettings>(raw);
                if (loaded != null)
                {
                    loaded.AccountAliases ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    loaded.AccountPreferences ??= new Dictionary<string, AccountFarmPreference>(StringComparer.OrdinalIgnoreCase);
                    if (string.IsNullOrWhiteSpace(loaded.DefaultServerRegion)) loaded.DefaultServerRegion = "CN";
                    loaded.AiHistoryMaxMessages = Math.Clamp(loaded.AiHistoryMaxMessages, 0, 10);

                    // 自动将旧版本默认占位仓库地址迁移到正式开源仓库
                    if (string.IsNullOrWhiteSpace(loaded.UpdateRepoOwnerAndName) ||
                        string.Equals(loaded.UpdateRepoOwnerAndName.Trim(), "BetterGiCompanion/BetterGiCompanion", StringComparison.OrdinalIgnoreCase))
                    {
                        loaded.UpdateRepoOwnerAndName = Companion.Infrastructure.Updates.GitHubReleaseUpdateService.DefaultRepo;
                    }

                    // 解密 AiApiKey（兼容旧明文并做加密往返自校验后触发升级迁移）
                    if (!string.IsNullOrWhiteSpace(loaded.AiApiKey))
                    {
                        if (_protector.TryUnprotectString(loaded.AiApiKey, out string plainKey, out bool wasLegacy))
                        {
                            loaded.AiApiKey = plainKey;
                            if (wasLegacy)
                            {
                                string probeCipher = _protector.ProtectString(plainKey);
                                if (_protector.TryUnprotectString(probeCipher, out string verified, out _) &&
                                    string.Equals(verified, plainKey, StringComparison.Ordinal))
                                {
                                    needsMigrationSave = true;
                                }
                            }
                        }
                        else
                        {
                            _logger?.Warn("Settings", "检测到已加密的 AI API 密钥无法由当前 Windows 用户解密，已清空内存中密钥，请重新填写保存");
                            loaded.AiApiKey = string.Empty;
                        }
                    }

                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn("Settings", $"读取设置文件失败，将使用默认配置：{ex.Message}");
        }
        return new CompanionSettings();
    }

    public OperationResult TrySave()
    {
        try
        {
            string plainKey = Current.AiApiKey ?? string.Empty;
            string serialized = JsonSerializer.Serialize(Current, AtomicFileStore.PrettyJson);
            if (!string.IsNullOrWhiteSpace(plainKey))
            {
                string protectedKey = _protector.ProtectString(plainKey);
                if (!_protector.TryUnprotectString(protectedKey, out string check, out _) ||
                    !string.Equals(check, plainKey, StringComparison.Ordinal))
                {
                    return OperationResult.Fail("AI API 密钥 DPAPI 加密自校验失败，已中止写入以防损坏配置", "SETTINGS_DPAPI_ERR");
                }

                // 仅替换落盘副本中的 AiApiKey 字段，绝不污染内存中的明文
                var clone = JsonSerializer.Deserialize<CompanionSettings>(serialized);
                if (clone != null)
                {
                    clone.AiApiKey = protectedKey;
                    serialized = JsonSerializer.Serialize(clone, AtomicFileStore.PrettyJson);
                }
            }

            AtomicFileStore.WriteAllTextAtomic(_filePath, serialized);
            return OperationResult.Success("设置已安全保存");
        }
        catch (Exception ex)
        {
            _logger?.Error("Settings", $"保存设置文件失败：{ex.Message}");
            return OperationResult.Fail($"保存设置失败：{ex.Message}", "SETTINGS_SAVE_ERR");
        }
    }

    public void Save()
    {
        var res = TrySave();
        if (!res.Ok)
        {
            _logger?.Error("Settings", res.Message);
        }
    }
}

/// <summary>
/// 100% 兼容旧版 hud_farm_cooldowns.json 的分账号冷却存储
/// </summary>
public sealed class JsonCooldownStore : ICooldownStore
{
    private sealed class CooldownFile
    {
        public List<CooldownRecord> Records { get; set; } = new();
    }

    private readonly string _filePath;
    private readonly object _lock = new();
    private readonly List<CooldownRecord> _records = new();

    public JsonCooldownStore(string dataDirectory)
    {
        _filePath = Path.Combine(dataDirectory, "hud_farm_cooldowns.json");
        Load();
    }

    public void RecordCompleted(string accountKey, string groupName, string category, DateTime? completedAt = null)
    {
        if (string.IsNullOrWhiteSpace(groupName)) return;
        string key = string.IsNullOrWhiteSpace(accountKey) ? "default" : accountKey.Trim();
        string name = groupName.Trim();
        DateTime ts = completedAt ?? DateTime.Now;

        lock (_lock)
        {
            var existing = _records.FirstOrDefault(r =>
                string.Equals(r.AccountKey, key, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.GroupName, name, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (ts >= existing.CompletedAt)
                {
                    existing.CompletedAt = ts;
                    if (!string.IsNullOrWhiteSpace(category)) existing.Category = category;
                }
            }
            else
            {
                _records.Add(new CooldownRecord
                {
                    AccountKey = key,
                    GroupName = name,
                    Category = category ?? string.Empty,
                    CompletedAt = ts
                });
            }
            PruneAndSave();
        }
    }

    public (bool IsOnCooldown, DateTime? ReadyAt, string Reason) CheckCooldown(string accountKey, string groupName, string category)
    {
        if (string.IsNullOrWhiteSpace(groupName)) return (false, null, string.Empty);
        string key = string.IsNullOrWhiteSpace(accountKey) ? "default" : accountKey.Trim();
        string name = groupName.Trim();

        lock (_lock)
        {
            var rec = _records.FirstOrDefault(r =>
                string.Equals(r.AccountKey, key, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.GroupName, name, StringComparison.OrdinalIgnoreCase));
            if (rec == null) return (false, null, string.Empty);

            string effCat = !string.IsNullOrWhiteSpace(category) ? category : rec.Category;
            DateTime readyAt = CooldownPolicy.ComputeNextRefreshTime(rec.CompletedAt, effCat, name);
            DateTime now = DateTime.Now;
            if (now >= readyAt) return (false, readyAt, string.Empty);

            string rem = CooldownPolicy.FormatRemaining(readyAt - now);
            return (true, readyAt, $"「{name}」上次于 {rec.CompletedAt:MM-dd HH:mm} 全刷完，预计还需 {rem}（{readyAt:MM-dd HH:mm}）刷新。");
        }
    }

    public IReadOnlyList<ActiveCooldownItem> GetActiveCooldowns(string accountKey)
    {
        string key = string.IsNullOrWhiteSpace(accountKey) ? "default" : accountKey.Trim();
        DateTime now = DateTime.Now;
        var list = new List<ActiveCooldownItem>();
        lock (_lock)
        {
            foreach (var r in _records)
            {
                if (!string.Equals(r.AccountKey, key, StringComparison.OrdinalIgnoreCase)) continue;
                DateTime ready = CooldownPolicy.ComputeNextRefreshTime(r.CompletedAt, r.Category, r.GroupName);
                if (ready > now)
                {
                    list.Add(new ActiveCooldownItem(r.AccountKey, r.GroupName, r.Category, r.CompletedAt, ready, CooldownPolicy.FormatRemaining(ready - now)));
                }
            }
        }
        return list.OrderBy(x => x.ReadyAt).ToList();
    }

    public bool ClearCooldown(string accountKey, string? groupName = null)
    {
        string key = string.IsNullOrWhiteSpace(accountKey) ? "default" : accountKey.Trim();
        lock (_lock)
        {
            int removed = string.IsNullOrWhiteSpace(groupName)
                ? _records.RemoveAll(r => string.Equals(r.AccountKey, key, StringComparison.OrdinalIgnoreCase))
                : _records.RemoveAll(r =>
                    string.Equals(r.AccountKey, key, StringComparison.OrdinalIgnoreCase) &&
                    r.GroupName.Contains(groupName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (removed > 0) PruneAndSave();
            return removed > 0;
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            var file = JsonSerializer.Deserialize<CooldownFile>(File.ReadAllText(_filePath, Encoding.UTF8));
            if (file?.Records != null) _records.AddRange(file.Records);
        }
        catch { }
    }

    private void PruneAndSave()
    {
        DateTime cutoff = DateTime.Now.AddDays(-5);
        _records.RemoveAll(r => r.CompletedAt < cutoff);
        try
        {
            AtomicFileStore.WriteAllTextAtomic(_filePath, JsonSerializer.Serialize(new CooldownFile { Records = _records }, AtomicFileStore.PrettyJson));
        }
        catch { }
    }
}
