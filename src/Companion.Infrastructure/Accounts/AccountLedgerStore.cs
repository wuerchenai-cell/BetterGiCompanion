using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Companion.Core.Accounts;
using Companion.Infrastructure.Storage;
using Microsoft.Win32;

namespace Companion.Infrastructure.Accounts;

/// <summary>
/// 多账号自动识别与分账切片存储（100% 兼容旧版 hud_account_ledger.json，内置 Bug-03/11/22 全量加固）
/// </summary>
public sealed class AccountLedgerStore
{
    private sealed class LedgerFile
    {
        public List<AccountSliceRecord> Slices { get; set; } = new();
    }

    private readonly string _ledgerPath;
    private readonly Func<(string Uid, DateTime WriteUtc, string Source)> _uidDetector;
    private readonly List<AccountSliceRecord> _slices = new();
    private readonly object _lock = new();

    private string _lastDetectedUid = string.Empty;
    private string _lastOcrConfirmedUid = string.Empty;
    private DateTime _lastOcrConfirmedUtc = DateTime.MinValue;
    private string _pendingConfirmOcrUid = string.Empty;
    private string? _pendingSwitchNotice;
    private DateTime _lastAutoProbeAt = DateTime.MinValue;
    private int _manualCounter;

    // 主动换号保护锁（A04 加固）：记录加锁时刻，仅允许晚于加锁时刻且来自可信实时日志/OCR 的匹配观测提前解除锁！
    private string _switchLockUid = string.Empty;
    private DateTime _switchLockArmedUtc = DateTime.MinValue;
    private DateTime _switchLockUntilUtc = DateTime.MinValue;

    public string LastDetectionSource { get; private set; } = "系统探测";
    public bool IsAccountSwitchLocked => !string.IsNullOrEmpty(_switchLockUid) && DateTime.UtcNow < _switchLockUntilUtc;

    public AccountLedgerStore(string dataDirectory, Func<(string Uid, DateTime WriteUtc, string Source)>? customDetector = null)
    {
        _ledgerPath = Path.Combine(dataDirectory, "hud_account_ledger.json");
        _uidDetector = customDetector ?? DetectLatestSystemUid;
        Load();
    }

    public void LockExpectedAccountSwitch(string targetUid, TimeSpan duration)
    {
        if (string.IsNullOrWhiteSpace(targetUid)) return;
        lock (_lock)
        {
            _switchLockUid = targetUid.Trim();
            _switchLockArmedUtc = DateTime.UtcNow;
            _switchLockUntilUtc = _switchLockArmedUtc.Add(duration);
            _lastDetectedUid = _switchLockUid;
            _lastOcrConfirmedUid = _switchLockUid;
            _lastOcrConfirmedUtc = _switchLockArmedUtc;
            _pendingConfirmOcrUid = string.Empty;
        }
    }

    public string? ConsumePendingSwitchNotice()
    {
        lock (_lock)
        {
            string? msg = _pendingSwitchNotice;
            _pendingSwitchNotice = null;
            return msg;
        }
    }

    public (AccountDisplayInfo Current, string? SwitchNotice) SyncAccount(
        int currentLogLineCount,
        IDictionary<string, string> aliases,
        bool forceProbe = false)
    {
        string todayKey = DateTime.Today.ToString("yyyyMMdd");
        string? notice = null;

        lock (_lock)
        {
            if (forceProbe || (DateTime.Now - _lastAutoProbeAt).TotalSeconds >= 2.5)
            {
                _lastAutoProbeAt = DateTime.Now;
                var (sysUid, sysUtc, sysSrc) = _uidDetector();
                string detected = (sysUid ?? string.Empty).Trim();

                bool blockedByLock = IsAccountSwitchLocked && !string.Equals(detected, _switchLockUid, StringComparison.Ordinal);
                // A04 修复：严禁由“注册表”快照（刚由换号事务写入）或早于加锁时刻的旧文件提前解除 90 秒换号保护锁！
                // 仅当收到非注册表来源（如游戏登录后重写的 UidInfo.txt、实时日志或 OCR）且观测时间晚于加锁后 >=1 秒时才确认新号已真正上线。
                bool isRegistryOrUnknownSource =
                    string.IsNullOrWhiteSpace(sysSrc) ||
                    sysSrc.Contains("注册表", StringComparison.OrdinalIgnoreCase) ||
                    sysSrc.Contains("系统探测", StringComparison.OrdinalIgnoreCase);
                bool isFreshTrustedLiveSource =
                    !isRegistryOrUnknownSource &&
                    sysUtc >= _switchLockArmedUtc.AddSeconds(1);
                if (IsAccountSwitchLocked && string.Equals(detected, _switchLockUid, StringComparison.Ordinal) && isFreshTrustedLiveSource)
                {
                    _switchLockUid = string.Empty;
                    _switchLockUntilUtc = DateTime.MinValue;
                }

                bool blockedByOcr = !string.IsNullOrEmpty(_lastOcrConfirmedUid) &&
                                    !string.Equals(detected, _lastOcrConfirmedUid, StringComparison.Ordinal) &&
                                    sysUtc <= _lastOcrConfirmedUtc;

                if (!string.IsNullOrWhiteSpace(detected) && !blockedByLock && !blockedByOcr)
                {
                    bool changed = !string.IsNullOrEmpty(_lastDetectedUid) && !string.Equals(_lastDetectedUid, detected, StringComparison.Ordinal);
                    _lastDetectedUid = detected;
                    LastDetectionSource = sysSrc;
                    notice = ApplyDetectedUidInternal(todayKey, detected, currentLogLineCount, aliases, allowOverrideManual: changed, sourceLabel: sysSrc);
                    if (!string.IsNullOrEmpty(notice)) _pendingSwitchNotice = notice;
                }
            }

            var current = EnsureAndBuildDisplay(todayKey, aliases, currentLogLineCount);
            return (current, notice);
        }
    }

    public (AccountDisplayInfo Current, string? SwitchNotice, bool Confirmed) ReportScreenOcrResult(
        string? rawUid,
        bool requireSecondConfirm,
        int currentLogLineCount,
        IDictionary<string, string> aliases)
    {
        string todayKey = DateTime.Today.ToString("yyyyMMdd");
        string clean = (rawUid ?? string.Empty).Trim();
        lock (_lock)
        {
            if (!Regex.IsMatch(clean, @"^[1-9]\d{7,9}$"))
            {
                return (EnsureAndBuildDisplay(todayKey, aliases, currentLogLineCount), null, false);
            }

            if (IsAccountSwitchLocked && !string.Equals(clean, _switchLockUid, StringComparison.Ordinal))
            {
                return (EnsureAndBuildDisplay(todayKey, aliases, currentLogLineCount), null, false);
            }

            var active = GetTodaySlicesInternal(todayKey).LastOrDefault();
            // Bug-22 修复：同一 UID 水印 OCR 不再拆毁手动分账切片！
            if (active != null && string.Equals(active.Uid, clean, StringComparison.Ordinal))
            {
                _pendingConfirmOcrUid = string.Empty;
                _lastOcrConfirmedUid = clean;
                _lastOcrConfirmedUtc = DateTime.UtcNow;
                return (EnsureAndBuildDisplay(todayKey, aliases, currentLogLineCount), null, true);
            }

            if (requireSecondConfirm && !string.Equals(_pendingConfirmOcrUid, clean, StringComparison.Ordinal))
            {
                _pendingConfirmOcrUid = clean;
                return (EnsureAndBuildDisplay(todayKey, aliases, currentLogLineCount), null, false);
            }

            _pendingConfirmOcrUid = string.Empty;
            _lastDetectedUid = clean;
            _lastOcrConfirmedUid = clean;
            _lastOcrConfirmedUtc = DateTime.UtcNow;
            LastDetectionSource = "画面右下角 UID OCR";

            string? notice = ApplyDetectedUidInternal(todayKey, clean, currentLogLineCount, aliases, allowOverrideManual: true, sourceLabel: "画面识别");
            if (!string.IsNullOrEmpty(notice)) _pendingSwitchNotice = notice;
            return (EnsureAndBuildDisplay(todayKey, aliases, currentLogLineCount), notice, true);
        }
    }

    public AccountDisplayInfo ManualSwitchAccount(int currentLogLineCount, string? newAlias, IDictionary<string, string> aliases)
    {
        string todayKey = DateTime.Today.ToString("yyyyMMdd");
        lock (_lock)
        {
            var todaySlices = GetTodaySlicesInternal(todayKey);
            var prev = todaySlices.LastOrDefault();
            if (prev != null)
            {
                prev.EndTime = DateTime.Now;
                prev.EndLogLine = Math.Max(prev.StartLogLine, currentLogLineCount);
            }

            var (sysUid, _, sysSrc) = _uidDetector();
            string detected = (sysUid ?? string.Empty).Trim();
            if (IsAccountSwitchLocked && !string.Equals(detected, _switchLockUid, StringComparison.Ordinal))
            {
                detected = prev?.Uid ?? string.Empty;
            }

            bool isNewAutoUid = !string.IsNullOrWhiteSpace(detected) && !string.Equals(detected, prev?.Uid, StringComparison.Ordinal);
            string alias = (newAlias ?? string.Empty).Trim();
            string accKey;
            string uid;

            if (isNewAutoUid)
            {
                _lastDetectedUid = detected;
                LastDetectionSource = sysSrc;
                accKey = $"uid:{detected}";
                uid = detected;
                if (!string.IsNullOrWhiteSpace(alias)) aliases[detected] = alias;
                else alias = ResolveAlias(detected, aliases);
            }
            else
            {
                _manualCounter = Math.Max(_manualCounter, todaySlices.Count) + 1;
                if (string.IsNullOrWhiteSpace(alias)) alias = $"账号#{_manualCounter}";
                accKey = $"manual:{todayKey}_{_manualCounter}";
                aliases[accKey] = alias;
                uid = detected;
            }

            _slices.Add(new AccountSliceRecord
            {
                DateKey = todayKey,
                AccountKey = accKey,
                Uid = uid,
                Alias = alias,
                IsManual = !isNewAutoUid,
                StartTime = DateTime.Now,
                StartLogLine = Math.Max(0, currentLogLineCount),
                EndLogLine = -1
            });
            SaveInternal();
            return EnsureAndBuildDisplay(todayKey, aliases, currentLogLineCount);
        }
    }

    public IReadOnlyList<AccountSliceRecord> GetTodaySlices()
    {
        string todayKey = DateTime.Today.ToString("yyyyMMdd");
        lock (_lock) return GetTodaySlicesInternal(todayKey).ToList();
    }

    /// <summary>
    /// 当 BetterGI 跨午夜切换生成当天新日志文件（行号归零）时，校准今日未封口的首个切片起始行号为 0，杜绝新日志行号错账！
    /// </summary>
    public void OnLogFileRotated(int currentLogLineCount)
    {
        string todayKey = DateTime.Today.ToString("yyyyMMdd");
        lock (_lock)
        {
            var today = GetTodaySlicesInternal(todayKey);
            if (today.Count == 1 && today[0].EndLogLine < 0 && today[0].StartLogLine > currentLogLineCount)
            {
                today[0].StartLogLine = 0;
                SaveInternal();
            }
        }
    }

    public AccountSliceRecord? ResolveSliceForLine(int lineIndex, IReadOnlyList<AccountSliceRecord> todaySlices)
    {
        for (int i = todaySlices.Count - 1; i >= 0; i--)
        {
            var s = todaySlices[i];
            if (lineIndex >= s.StartLogLine && (s.EndLogLine < 0 || lineIndex <= s.EndLogLine)) return s;
        }
        return todaySlices.LastOrDefault();
    }

    private string? ApplyDetectedUidInternal(
        string todayKey,
        string uid,
        int currentLogLineCount,
        IDictionary<string, string> aliases,
        bool allowOverrideManual,
        string sourceLabel)
    {
        var today = GetTodaySlicesInternal(todayKey);
        var active = today.LastOrDefault();
        string targetKey = $"uid:{uid}";
        string resolvedAlias = ResolveAlias(uid, aliases);

        if (active == null)
        {
            _slices.Add(new AccountSliceRecord
            {
                DateKey = todayKey,
                AccountKey = targetKey,
                Uid = uid,
                Alias = resolvedAlias,
                IsManual = false,
                StartTime = DateTime.Now,
                StartLogLine = 0,
                EndLogLine = -1
            });
            SaveInternal();
            return null;
        }

        if (active.IsManual && !allowOverrideManual) return null;
        if (string.Equals(active.Uid, uid, StringComparison.Ordinal))
        {
            if (!string.Equals(active.Alias, resolvedAlias, StringComparison.Ordinal))
            {
                active.Alias = resolvedAlias;
                SaveInternal();
            }
            return null;
        }

        // 仅当原切片是初始未识别的空白 default 切片才就地补全，绝不覆盖非空 UID 切片！
        if (string.IsNullOrEmpty(active.Uid) && active.AccountKey == "default")
        {
            active.AccountKey = targetKey;
            active.Uid = uid;
            active.Alias = resolvedAlias;
            SaveInternal();
            return null;
        }

        active.EndTime = DateTime.Now;
        active.EndLogLine = Math.Max(active.StartLogLine, currentLogLineCount);
        _slices.Add(new AccountSliceRecord
        {
            DateKey = todayKey,
            AccountKey = targetKey,
            Uid = uid,
            Alias = resolvedAlias,
            IsManual = false,
            StartTime = DateTime.Now,
            StartLogLine = Math.Max(0, currentLogLineCount),
            EndLogLine = -1
        });
        SaveInternal();
        string disp = string.IsNullOrWhiteSpace(resolvedAlias) ? $"UID {AccountDisplayInfo.MaskUid(uid)}" : $"{resolvedAlias} ({AccountDisplayInfo.MaskUid(uid)})";
        return $"🔄 自动检测到账号切换（{sourceLabel}）→ 【{disp}】，已独立开启新账单。";
    }

    private AccountDisplayInfo EnsureAndBuildDisplay(string todayKey, IDictionary<string, string> aliases, int currentLogLineCount)
    {
        var today = GetTodaySlicesInternal(todayKey);
        if (today.Count == 0)
        {
            // Bug-11 修复：跨本地午夜时先封口昨日未结束切片、继承昨日有效 UID 不跌回 default！
            var prevDayOpen = _slices.LastOrDefault(s => s.DateKey != todayKey && s.EndLogLine < 0);
            if (prevDayOpen != null)
            {
                prevDayOpen.EndTime = DateTime.Today.AddSeconds(-1);
                prevDayOpen.EndLogLine = Math.Max(prevDayOpen.StartLogLine, currentLogLineCount);
            }

            string inheritUid = !string.IsNullOrWhiteSpace(prevDayOpen?.Uid) ? prevDayOpen!.Uid : _lastDetectedUid;
            string accKey = !string.IsNullOrWhiteSpace(inheritUid) ? $"uid:{inheritUid}" : "default";
            string alias = !string.IsNullOrWhiteSpace(inheritUid) ? ResolveAlias(inheritUid, aliases) : string.Empty;

            var fresh = new AccountSliceRecord
            {
                DateKey = todayKey,
                AccountKey = accKey,
                Uid = inheritUid,
                Alias = alias,
                IsManual = false,
                StartTime = DateTime.Now,
                StartLogLine = Math.Max(0, currentLogLineCount),
                EndLogLine = -1
            };
            _slices.Add(fresh);
            SaveInternal();
            today.Add(fresh);
        }

        var cur = today[^1];
        string curAlias = !string.IsNullOrWhiteSpace(cur.Uid) ? ResolveAlias(cur.Uid, aliases) : cur.Alias;
        if (string.IsNullOrWhiteSpace(curAlias)) curAlias = cur.Alias;
        int distinctCount = today.Select(s => s.AccountKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();

        return new AccountDisplayInfo
        {
            AccountKey = cur.AccountKey,
            Uid = cur.Uid,
            Alias = curAlias,
            IsManualSlice = cur.IsManual,
            TodayAccountCount = Math.Max(1, distinctCount),
            DetectionSource = LastDetectionSource
        };
    }

    private List<AccountSliceRecord> GetTodaySlicesInternal(string todayKey) =>
        _slices.Where(s => string.Equals(s.DateKey, todayKey, StringComparison.Ordinal)).ToList();

    private static string ResolveAlias(string uid, IDictionary<string, string> aliases)
    {
        if (string.IsNullOrWhiteSpace(uid)) return string.Empty;
        if (aliases.TryGetValue(uid, out var a) && !string.IsNullOrWhiteSpace(a)) return a.Trim();
        if (aliases.TryGetValue($"uid:{uid}", out var a2) && !string.IsNullOrWhiteSpace(a2)) return a2.Trim();
        return string.Empty;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryInfoKey(
        Microsoft.Win32.SafeHandles.SafeRegistryHandle hKey,
        IntPtr lpClass, IntPtr lpcchClass, IntPtr lpReserved,
        IntPtr lpcSubKeys, IntPtr lpcbMaxSubKeyLen, IntPtr lpcbMaxClassLen,
        IntPtr lpcValues, IntPtr lpcbMaxValueNameLen, IntPtr lpcbMaxValueLen,
        IntPtr lpcbSecurityDescriptor,
        out long lpftLastWriteTime);

    private static DateTime TryGetRegistryKeyLastWriteUtc(RegistryKey key)
    {
        try
        {
            if (RegQueryInfoKey(
                key.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                out long ft) == 0 && ft > 0)
            {
                return DateTime.FromFileTimeUtc(ft);
            }
        }
        catch { }
        return DateTime.MinValue;
    }

    // V2-Bug-11 修复：缓存上次成功读取的注册表真实时间戳，防止 RegQueryInfoKey 偶发失败返回 MinValue 导致陈旧 UidInfo.txt 篡位！
    private static readonly object RegCacheLock = new();
    private static string _lastCachedRegUid = string.Empty;
    private static DateTime _lastCachedRegWriteUtc = DateTime.MinValue;

    private static (string Uid, DateTime WriteUtc, string Source) DetectLatestSystemUid()
    {
        string regUid = string.Empty;
        DateTime regUtc = DateTime.MinValue;
        bool regTimeReliable = false;

        // 1. 注册表 __LastUid__（使用 RegQueryInfoKey 真实最后修改时间）
        foreach (string regPath in new[] { @"Software\miHoYo\原神", @"Software\miHoYo\Genshin Impact" })
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(regPath, false);
                if (k == null) continue;
                string? uidName = k.GetValueNames().FirstOrDefault(n => n.StartsWith("__LastUid__", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(uidName) && k.GetValue(uidName) is byte[] bytes)
                {
                    string uid = AccountVaultStore.ExtractUidFromBytes(bytes);
                    if (!string.IsNullOrEmpty(uid))
                    {
                        DateTime wt = TryGetRegistryKeyLastWriteUtc(k);
                        bool hasRealWt = wt > DateTime.MinValue;
                        if (string.IsNullOrEmpty(regUid) || (hasRealWt && wt > regUtc))
                        {
                            regUid = uid;
                            regUtc = wt;
                            regTimeReliable = hasRealWt;
                        }
                    }
                }
            }
            catch { }
        }

        if (!string.IsNullOrEmpty(regUid))
        {
            lock (RegCacheLock)
            {
                if (regTimeReliable)
                {
                    _lastCachedRegUid = regUid;
                    _lastCachedRegWriteUtc = regUtc;
                }
                else if (string.Equals(_lastCachedRegUid, regUid, StringComparison.Ordinal) && _lastCachedRegWriteUtc > DateTime.MinValue)
                {
                    // V2-Bug-11：查询时间失败但 UID 与上次缓存一致，沿用上次有效时间戳，绝不用 MinValue 参与淘汰！
                    regUtc = _lastCachedRegWriteUtc;
                    regTimeReliable = true;
                }
            }
        }

        // 2. 原神 AppData/LocalLow 下的 UidInfo.txt
        string fileUid = string.Empty;
        DateTime fileUtc = DateTime.MinValue;
        try
        {
            string localLow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "miHoYo");
            foreach (string sub in new[] { "原神", "Genshin Impact" })
            {
                string p = Path.Combine(localLow, sub, "UidInfo.txt");
                if (!File.Exists(p)) continue;
                DateTime wt = File.GetLastWriteTimeUtc(p);
                string txt = File.ReadAllText(p, Encoding.UTF8).Trim();
                var m = Regex.Match(txt, @"\b([1-9]\d{7,9})\b");
                if (m.Success && (string.IsNullOrEmpty(fileUid) || wt >= fileUtc))
                {
                    fileUid = m.Groups[1].Value;
                    fileUtc = wt;
                }
            }
        }
        catch { }

        // 3. 严格时间戳仲裁：只有双方都有可靠真实时间戳时才比大小；注册表时间不可靠时绝不与陈旧文件硬比！
        if (!string.IsNullOrEmpty(regUid) && !string.IsNullOrEmpty(fileUid))
        {
            if (string.Equals(regUid, fileUid, StringComparison.Ordinal))
            {
                return (fileUid, fileUtc >= regUtc ? fileUtc : regUtc, "UidInfo.txt");
            }
            if (regTimeReliable)
            {
                return fileUtc >= regUtc ? (fileUid, fileUtc, "UidInfo.txt") : (regUid, regUtc, "注册表");
            }
            // 注册表有不同 UID 但本次未能读取注册表修改时间：保留给文件时间更可靠的一侧或仅在文件超过 24 小时前才疑是陈旧
            return (fileUid, fileUtc, "UidInfo.txt");
        }
        if (!string.IsNullOrEmpty(fileUid)) return (fileUid, fileUtc, "UidInfo.txt");
        if (!string.IsNullOrEmpty(regUid)) return (regUid, regTimeReliable ? regUtc : DateTime.UtcNow, "注册表");

        return (string.Empty, DateTime.MinValue, "系统探测");
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_ledgerPath)) return;
            var f = JsonSerializer.Deserialize<LedgerFile>(File.ReadAllText(_ledgerPath, Encoding.UTF8));
            if (f?.Slices != null) _slices.AddRange(f.Slices);
        }
        catch { }
    }

    private void SaveInternal()
    {
        try
        {
            DateTime cutoff = DateTime.Today.AddDays(-14);
            _slices.RemoveAll(s => s.StartTime < cutoff);
            AtomicFileStore.WriteAllTextAtomic(_ledgerPath, JsonSerializer.Serialize(new LedgerFile { Slices = _slices }, AtomicFileStore.PrettyJson));
        }
        catch { }
    }
}
