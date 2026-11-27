using System;
using System.Collections.Generic;

namespace Companion.Core.Accounts;

/// <summary>
/// 当前活跃账号展示信息
/// </summary>
public sealed record AccountDisplayInfo
{
    public string AccountKey { get; init; } = "default";
    public string Uid { get; init; } = string.Empty;
    public string Alias { get; init; } = string.Empty;
    public bool IsManualSlice { get; init; }
    public int TodayAccountCount { get; init; } = 1;
    public string DetectionSource { get; init; } = string.Empty;

    public string MaskedUid => MaskUid(Uid);

    public string DisplayLabel
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Alias)) return Alias;
            if (!string.IsNullOrWhiteSpace(Uid)) return $"UID {MaskedUid}";
            return AccountKey == "default" ? "默认账号" : AccountKey;
        }
    }

    public static string MaskUid(string? uid)
    {
        if (string.IsNullOrWhiteSpace(uid)) return string.Empty;
        string s = uid.Trim();
        if (s.Length <= 5) return s;
        return $"{s[..3]}****{s[^2..]}";
    }
}

/// <summary>
/// 当日账号分账切片记录（兼容旧版 hud_account_ledger.json 字段命名）
/// </summary>
public sealed class AccountSliceRecord
{
    public string DateKey { get; set; } = string.Empty;
    public string AccountKey { get; set; } = "default";
    public string Uid { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public bool IsManual { get; set; }
    public DateTime StartTime { get; set; }
    public DateTime? EndTime { get; set; }
    public int StartLogLine { get; set; }
    public int EndLogLine { get; set; } = -1;
}

/// <summary>
/// 账号免密保险箱实体（100% 兼容旧版 hud_account_vault.json 的 RegistryBase64Values 字典 + 新版分字段，永不丢失任何凭证！）
/// </summary>
public sealed class SavedAccountProfile
{
    public string AccountKey { get; set; } = string.Empty;
    public string Uid { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public string RegistrySubKey { get; set; } = @"Software\miHoYo\原神";
    public Dictionary<string, string> RegistryBase64Values { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string AdlValueName { get; set; } = string.Empty;
    public string AdlBase64 { get; set; } = string.Empty;
    public string LastUidValueName { get; set; } = string.Empty;
    public string LastUidBase64 { get; set; } = string.Empty;
    public DateTime SavedAt { get; set; } = DateTime.Now;

    public bool HasValidCredential =>
        (!string.IsNullOrWhiteSpace(AdlValueName) && !string.IsNullOrWhiteSpace(AdlBase64)) ||
        (RegistryBase64Values != null && RegistryBase64Values.Count > 0);
    public string MaskedUid => AccountDisplayInfo.MaskUid(Uid);
}

/// <summary>
/// 冷却记录条目（兼容旧版 hud_farm_cooldowns.json 字段命名）
/// </summary>
public sealed class CooldownRecord
{
    public string AccountKey { get; set; } = "default";
    public string GroupName { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public DateTime CompletedAt { get; set; }
}

/// <summary>
/// 冷却查询结果项
/// </summary>
public sealed record ActiveCooldownItem(
    string AccountKey,
    string GroupName,
    string Category,
    DateTime CompletedAt,
    DateTime ReadyAt,
    string RemainingText);

/// <summary>
/// 原神 48h 地方特产 / 72h 矿石 / 北京时间凌晨 4 点刷新纯规则引擎（零 IO，100% 可单测）
/// </summary>
public static class CooldownPolicy
{
    private static readonly TimeZoneInfo ChinaTimeZone = ResolveChinaTimeZone();

    private static TimeZoneInfo ResolveChinaTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("China Standard Time"); } catch { }
        try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai"); } catch { }
        return TimeZoneInfo.CreateCustomTimeZone("CST+8", TimeSpan.FromHours(8), "China Standard Time", "China Standard Time");
    }

    public static DateTime ComputeNextRefreshTime(DateTime completedAt, string category, string groupName)
    {
        string cat = (category ?? string.Empty).Trim();
        string name = (groupName ?? string.Empty).Trim();

        if (cat.Contains("特产", StringComparison.Ordinal))
        {
            return completedAt.AddHours(48);
        }

        if (cat.Contains("矿", StringComparison.Ordinal) ||
            name.Contains("水晶", StringComparison.Ordinal) ||
            name.Contains("萃凝晶", StringComparison.Ordinal) ||
            name.Contains("紫晶", StringComparison.Ordinal) ||
            name.Contains("虹滴晶", StringComparison.Ordinal) ||
            name.Contains("星银", StringComparison.Ordinal) ||
            name.Contains("魔晶", StringComparison.Ordinal) ||
            name.Contains("晶块", StringComparison.Ordinal))
        {
            return completedAt.AddHours(72);
        }

        // 其余（怪物、锄地、食材等）按国服北京时间 UTC+8 次日凌晨 04:00 刷新并转回本机时区
        DateTime utcCompleted = completedAt.Kind == DateTimeKind.Utc
            ? completedAt
            : completedAt.ToUniversalTime();
        DateTime cstCompleted = TimeZoneInfo.ConvertTimeFromUtc(utcCompleted, ChinaTimeZone);
        DateTime nextCst4Am = cstCompleted.Hour < 4
            ? cstCompleted.Date.AddHours(4)
            : cstCompleted.Date.AddDays(1).AddHours(4);
        DateTime nextUtc = TimeZoneInfo.ConvertTimeToUtc(nextCst4Am, ChinaTimeZone);
        return TimeZoneInfo.ConvertTimeFromUtc(nextUtc, TimeZoneInfo.Local);
    }

    public static string FormatRemaining(TimeSpan span)
    {
        if (span.TotalMinutes < 1) return "不到 1 分钟";
        if (span.TotalHours < 1) return $"{(int)Math.Ceiling(span.TotalMinutes)} 分钟";
        int hrs = (int)span.TotalHours;
        int mins = span.Minutes;
        return mins > 0 ? $"{hrs} 小时 {mins} 分" : $"{hrs} 小时";
    }
}
