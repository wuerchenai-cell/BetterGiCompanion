using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Companion.Core.Accounts;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;

namespace Companion.Infrastructure.Storage;

/// <summary>
/// 原子写盘助手：先写临时文件再替换目标，杜绝断电/崩溃写半截损坏用户 JSON 配置文件！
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
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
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
        }
        catch
        {
            File.Copy(tmp, targetPath, overwrite: true);
            try { File.Delete(tmp); } catch { }
        }
    }
}

/// <summary>
/// 插件自身结构化审计日志器：按天轮转写入 logs/companion-YYYYMMDD.jsonl，并向主控台诊断页实时推送事件流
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
        var ev = new AuditEvent(DateTime.Now, level, category, message, traceId, fields);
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
/// 100% 兼容旧版 hud_settings.json 的设置持久化存储
/// </summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    private readonly string _filePath;
    public string DataDirectory { get; }
    public CompanionSettings Current { get; }

    public JsonSettingsStore(string dataDirectory)
    {
        DataDirectory = dataDirectory;
        _filePath = Path.Combine(dataDirectory, "hud_settings.json");
        Current = LoadInternal();
    }

    private CompanionSettings LoadInternal()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var loaded = JsonSerializer.Deserialize<CompanionSettings>(File.ReadAllText(_filePath, Encoding.UTF8));
                if (loaded != null)
                {
                    loaded.AccountAliases ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    loaded.AccountPreferences ??= new Dictionary<string, AccountFarmPreference>(StringComparer.OrdinalIgnoreCase);
                    // 自动将旧版本默认占位仓库地址迁移到正式开源仓库，确保老用户升级后也能正常收到新版本提醒
                    if (string.IsNullOrWhiteSpace(loaded.UpdateRepoOwnerAndName) ||
                        string.Equals(loaded.UpdateRepoOwnerAndName.Trim(), "BetterGiCompanion/BetterGiCompanion", StringComparison.OrdinalIgnoreCase))
                    {
                        loaded.UpdateRepoOwnerAndName = Companion.Infrastructure.Updates.GitHubReleaseUpdateService.DefaultRepo;
                    }
                    return loaded;
                }
            }
        }
        catch
        {
        }
        return new CompanionSettings();
    }

    public void Save()
    {
        try
        {
            AtomicFileStore.WriteAllTextAtomic(_filePath, JsonSerializer.Serialize(Current, AtomicFileStore.PrettyJson));
        }
        catch
        {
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
