using System;
using System.Collections.Generic;
using Companion.Core.Accounts;
using Companion.Core.Contracts;
using Companion.Core.StateMachine;
using Companion.Infrastructure.Accounts;

namespace Companion.Infrastructure.BetterGi;

/// <summary>
/// 组合 BgiLogStreamReader 与 AccountLedgerStore 的实时状态源适配器
/// </summary>
public sealed class BetterGiSessionSource : ISessionSnapshotSource
{
    private readonly BgiLogStreamReader _logReader;
    private readonly AccountLedgerStore _ledger;

    public BetterGiSessionSource(BgiLogStreamReader logReader, AccountLedgerStore ledger)
    {
        _logReader = logReader;
        _ledger = ledger;
    }

    public bool IsAccountSwitchLocked => _ledger.IsAccountSwitchLocked;

    public SessionSnapshot ReadSnapshot(
        string bgiRoot,
        bool isBgiRunning,
        bool isGenshinRunning,
        bool isChildSessionActive,
        uint? childSessionId,
        bool isSwitchingAccount,
        bool isInNoAccountStandby,
        IDictionary<string, string> aliases)
    {
        return _logReader.ReadSnapshot(
            bgiRoot,
            isBgiRunning,
            isGenshinRunning,
            isChildSessionActive,
            childSessionId,
            isSwitchingAccount,
            isInNoAccountStandby,
            _ledger,
            aliases);
    }

    public List<string> ConsumePendingAlerts() => _logReader.ConsumePendingAlerts();

    public List<(string GroupName, DateTime CompletedAt, string? OwnerAccountKey)> ConsumeCompletedGroups()
    {
        var raw = _logReader.ConsumeCompletedGroups();
        if (raw.Count == 0) return new List<(string, DateTime, string?)>();
        var slices = _ledger.GetTodaySlices();
        var result = new List<(string, DateTime, string?)>(raw.Count);
        foreach (var (grp, at, lineIdx) in raw)
        {
            // 按事件实际发生的日志行号严格定位归属账号切片，彻底杜绝切号交界处 CD 串号！
            var owner = slices.Count > 0 ? _ledger.ResolveSliceForLine(lineIdx, slices) : null;
            result.Add((grp, at, owner?.AccountKey));
        }
        return result;
    }
    public string? ConsumeAccountSwitchNotice() => _ledger.ConsumePendingSwitchNotice();
    public void ResetSessionBaseline(string bgiRoot) => _logReader.ResetSessionBaseline(bgiRoot);
    public void LockExpectedAccountSwitch(string targetUid, TimeSpan duration) => _ledger.LockExpectedAccountSwitch(targetUid, duration);

    public void ForceReportAccountUid(string uid, IDictionary<string, string> aliases)
    {
        if (string.IsNullOrWhiteSpace(uid)) return;
        _ledger.ReportScreenOcrResult(uid, requireSecondConfirm: false, _logReader.CurrentLogLineCount, aliases);
    }

    public AccountDisplayInfo ManualSwitchAccount(string? newAlias, IDictionary<string, string> aliases) =>
        _ledger.ManualSwitchAccount(_logReader.CurrentLogLineCount, newAlias, aliases);

    public IReadOnlyList<AccountSliceRecord> GetTodaySlices() => _ledger.GetTodaySlices();
}
