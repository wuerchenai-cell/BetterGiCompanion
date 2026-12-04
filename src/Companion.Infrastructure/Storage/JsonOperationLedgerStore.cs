using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Operations;

namespace Companion.Infrastructure.Storage;

/// <summary>
/// 跨端统一任务账本持久化实现（hud_operation_ledger.json）：
/// 1. 单调递增短编号 #1, #2... 与唯一 OperationId 持久化落盘；
/// 2. 持久化 QQ 来源 msg_id 幂等去重表，软件重启后重投消息返回原任务号绝不重刷；
/// 3. 保留最近 200 条任务卡供 QQ（发「刚才那条 / 结果 / #N」）、浮窗与主控台共同查询。
/// </summary>
public sealed class JsonOperationLedgerStore : IOperationLedgerStore
{
    private const int MaxStoredOperations = 200;
    private readonly string _filePath;
    private readonly IAuditLogger? _logger;
    private readonly object _lock = new();
    private LedgerDocument _doc = new();

    private sealed class LedgerDocument
    {
        public int NextShortNumber { get; set; } = 1;
        public List<TrackedOperationRecord> Operations { get; set; } = new();
    }

    public JsonOperationLedgerStore(string dataDirectory, IAuditLogger? logger = null)
    {
        _filePath = Path.Combine(dataDirectory, "hud_operation_ledger.json");
        _logger = logger;
        Load();
    }

    public TrackedOperationRecord CreateOperation(
        string actionKind,
        string summary,
        OperationSessionContext session,
        string targetAccountKey,
        string targetAccountLabel,
        string targetInstance = "default",
        string? parentOperationId = null)
    {
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(session.SourceMessageId))
            {
                var dup = _doc.Operations.FirstOrDefault(o =>
                    string.Equals(o.SourceMessageId, session.SourceMessageId, StringComparison.Ordinal));
                if (dup != null) return Clone(dup);
            }

            int shortNo = _doc.NextShortNumber++;
            var now = DateTime.UtcNow;
            var rec = new TrackedOperationRecord
            {
                ShortNumber = shortNo,
                OperationId = $"op_{shortNo}_{Guid.NewGuid():N}"[..Math.Min(18, 12 + shortNo.ToString().Length)],
                ParentOperationId = parentOperationId,
                SourceChannel = session.SourceChannel,
                SessionKey = session.SessionKey,
                SourceMessageId = session.SourceMessageId,
                ActionKind = actionKind,
                Summary = summary,
                TargetAccountKey = targetAccountKey ?? string.Empty,
                TargetAccountLabel = targetAccountLabel ?? string.Empty,
                TargetInstance = string.IsNullOrWhiteSpace(targetInstance) ? "default" : targetInstance,
                ExecutionState = OperationExecutionState.Accepted,
                GoalOutcome = OperationGoalOutcome.Pending,
                DeliveryState = session.SessionKey.StartsWith("qq:", StringComparison.OrdinalIgnoreCase)
                    ? OperationDeliveryState.Pending
                    : OperationDeliveryState.NotNeeded,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            _doc.Operations.Add(rec);
            TrimLocked();
            SaveLocked();
            return Clone(rec);
        }
    }

    public TrackedOperationRecord? FindBySourceMessageId(string? sourceMessageId)
    {
        if (string.IsNullOrWhiteSpace(sourceMessageId)) return null;
        lock (_lock)
        {
            var found = _doc.Operations.LastOrDefault(o =>
                string.Equals(o.SourceMessageId, sourceMessageId.Trim(), StringComparison.Ordinal));
            return found == null ? null : Clone(found);
        }
    }

    public TrackedOperationRecord? FindByIdOrNumber(string idOrNumber)
    {
        if (string.IsNullOrWhiteSpace(idOrNumber)) return null;
        string clean = idOrNumber.Trim().TrimStart('#');
        lock (_lock)
        {
            if (int.TryParse(clean, out int no))
            {
                var byNo = _doc.Operations.LastOrDefault(o => o.ShortNumber == no);
                if (byNo != null) return Clone(byNo);
            }
            var byId = _doc.Operations.LastOrDefault(o =>
                string.Equals(o.OperationId, idOrNumber.Trim(), StringComparison.OrdinalIgnoreCase));
            return byId == null ? null : Clone(byId);
        }
    }

    public TrackedOperationRecord? GetLatest(string? accountKey = null)
    {
        lock (_lock)
        {
            var seq = _doc.Operations.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(accountKey))
            {
                seq = seq.Where(o => string.Equals(o.TargetAccountKey, accountKey, StringComparison.OrdinalIgnoreCase));
            }
            var last = seq.LastOrDefault();
            return last == null ? null : Clone(last);
        }
    }

    public IReadOnlyList<TrackedOperationRecord> GetRecent(int maxCount = 25)
    {
        lock (_lock)
        {
            return _doc.Operations
                .TakeLast(Math.Max(1, maxCount))
                .Reverse()
                .Select(Clone)
                .ToList();
        }
    }

    public void Upsert(TrackedOperationRecord record)
    {
        if (record == null || string.IsNullOrWhiteSpace(record.OperationId)) return;
        lock (_lock)
        {
            record.UpdatedAtUtc = DateTime.UtcNow;
            int idx = _doc.Operations.FindIndex(o =>
                string.Equals(o.OperationId, record.OperationId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _doc.Operations[idx] = Clone(record);
            }
            else
            {
                if (record.ShortNumber <= 0) record.ShortNumber = _doc.NextShortNumber++;
                _doc.Operations.Add(Clone(record));
            }
            TrimLocked();
            SaveLocked();
        }
    }

    private void TrimLocked()
    {
        while (_doc.Operations.Count > MaxStoredOperations)
        {
            _doc.Operations.RemoveAt(0);
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            string? raw = AtomicFileStore.ReadAllTextSharedWithRetry(_filePath, maxRetries: 2);
            if (string.IsNullOrWhiteSpace(raw)) return;
            var loaded = JsonSerializer.Deserialize<LedgerDocument>(raw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (loaded != null)
            {
                _doc = loaded;
                int maxNo = _doc.Operations.Count > 0 ? _doc.Operations.Max(o => o.ShortNumber) : 0;
                if (_doc.NextShortNumber <= maxNo) _doc.NextShortNumber = maxNo + 1;
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn("OperationLedger", $"加载任务账本失败，将以空账本启动：{ex.Message}");
            _doc = new LedgerDocument();
        }
    }

    private void SaveLocked()
    {
        try
        {
            string json = JsonSerializer.Serialize(_doc, AtomicFileStore.PrettyJson);
            AtomicFileStore.WriteAllTextAtomic(_filePath, json);
        }
        catch (Exception ex)
        {
            _logger?.Warn("OperationLedger", $"保存任务账本失败：{ex.Message}");
        }
    }

    private static TrackedOperationRecord Clone(TrackedOperationRecord src) =>
        JsonSerializer.Deserialize<TrackedOperationRecord>(JsonSerializer.Serialize(src)) ?? src;
}
