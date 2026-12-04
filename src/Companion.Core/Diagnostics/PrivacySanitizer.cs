using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Companion.Core.Accounts;

namespace Companion.Core.Diagnostics;

/// <summary>
/// 统一隐私脱敏工具：审计日志、脱敏诊断包与云端 AI 出站上下文共用同一套规则，防止完整 UID、密钥或本机绝对路径外泄。
/// </summary>
public static class PrivacySanitizer
{
    private static readonly Regex UidKeyRegex = new(@"\b(uid\s*[:=]\s*)([1-9]\d{7,9})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BareUidContextRegex = new(@"(UID\s*[:=：]?\s*)([1-9]\d{7,9})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SecretBearerRegex = new(@"(Bearer\s+)[A-Za-z0-9._\-]{12,}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SecretApiKeyRegex = new(@"\b(sk|ghp|gho|github_pat|pat)[-_][A-Za-z0-9_\-]{10,}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DpapiTokenRegex = new(@"DPAPI:v\d+:[A-Za-z0-9+/=]{4,}", RegexOptions.Compiled);
    private static readonly Regex WindowsAbsPathRegex = new(@"(?<![A-Za-z0-9_])([A-Za-z]:\\(?:[^\r\n""'<>|*?\u4e00-\u9fa5]*[^\r\n""'<>|*?\s,，。;；\)）\]】])?)", RegexOptions.Compiled);
    private static readonly Regex WindowsGeneralPathRegex = new(@"(?<![A-Za-z0-9_])[A-Za-z]:\\[^\r\n""'<>|*?\s,，。;；\)）\]】]+", RegexOptions.Compiled);

    /// <summary>
    /// 脱敏账号键（例如 uid:123456789 -> uid:123****89）
    /// </summary>
    public static string MaskAccountKey(string? accountKey)
    {
        if (string.IsNullOrWhiteSpace(accountKey)) return "default";
        string key = accountKey.Trim();
        if (key.StartsWith("uid:", StringComparison.OrdinalIgnoreCase))
        {
            string rawUid = key[4..].Trim();
            return $"uid:{AccountDisplayInfo.MaskUid(rawUid)}";
        }
        return UidKeyRegex.Replace(key, m => m.Groups[1].Value + AccountDisplayInfo.MaskUid(m.Groups[2].Value));
    }

    /// <summary>
    /// 脱敏绝对路径：优先替换当前用户目录为 %USERPROFILE%，并将其余盘符绝对路径收敛为 &lt;DRIVE&gt;:\...\尾段，避免暴露本机目录结构。
    /// </summary>
    public static string SanitizePaths(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string s = text;
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            s = s.Replace(userProfile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }

        s = WindowsGeneralPathRegex.Replace(s, m =>
        {
            string p = m.Value;
            if (p.StartsWith("%USERPROFILE%", StringComparison.OrdinalIgnoreCase)) return p;
            int idxUser = p.IndexOf(@"\User\", StringComparison.OrdinalIgnoreCase);
            if (idxUser >= 0) return "<BGI_ROOT>" + p[idxUser..];
            int lastSlash = p.LastIndexOf('\\');
            if (lastSlash > 2 && lastSlash < p.Length - 1)
            {
                string leaf = p[(lastSlash + 1)..];
                return $"<LOCAL_PATH>\\{leaf}";
            }
            return "<LOCAL_PATH>";
        });

        return s;
    }

    /// <summary>
    /// 脱敏密钥、Token、DPAPI 密文块与显式 UID 标识。
    /// </summary>
    public static string SanitizeSecretsAndIds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string s = text;
        s = DpapiTokenRegex.Replace(s, "[PROTECTED_SECRET]");
        s = SecretBearerRegex.Replace(s, "$1[REDACTED]");
        s = SecretApiKeyRegex.Replace(s, "[REDACTED_KEY]");
        s = UidKeyRegex.Replace(s, m => m.Groups[1].Value + AccountDisplayInfo.MaskUid(m.Groups[2].Value));
        s = BareUidContextRegex.Replace(s, m => m.Groups[1].Value + AccountDisplayInfo.MaskUid(m.Groups[2].Value));
        return s;
    }

    /// <summary>
    /// 用于审计日志记录用户自由文本输入：同时脱敏裸露的 8~10 位数字标识、密钥与路径并限长。
    /// </summary>
    public static string SanitizeFreeText(string? text, int maxLength = 80)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string s = SanitizeForDiagnostics(text);
        s = Regex.Replace(s, @"(?<!\d)([1-9]\d{7,9})(?!\d)", m => AccountDisplayInfo.MaskUid(m.Groups[1].Value));
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        if (maxLength > 0 && s.Length > maxLength) s = s[..maxLength] + "...";
        return s;
    }

    /// <summary>
    /// 诊断包与日志统一脱敏入口。
    /// </summary>
    public static string SanitizeForDiagnostics(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        return SanitizePaths(SanitizeSecretsAndIds(text));
    }

    /// <summary>
    /// 云端大模型出站文本脱敏（包含裸露 8~10 位 UID、密钥、绝对路径）。
    /// </summary>
    public static string SanitizeForCloudLlm(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string s = SanitizeForDiagnostics(text);
        return Regex.Replace(s, @"(?<!\d)([1-9]\d{7,9})(?!\d)", m => AccountDisplayInfo.MaskUid(m.Groups[1].Value));
    }

    /// <summary>
    /// 批量脱敏结构化日志扩展字段。
    /// </summary>
    public static Dictionary<string, string>? SanitizeFields(Dictionary<string, string>? fields)
    {
        if (fields == null || fields.Count == 0) return fields;
        var clean = new Dictionary<string, string>(fields.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in fields)
        {
            clean[kv.Key] = SanitizeFreeText(kv.Value, 160);
        }
        return clean;
    }
}
