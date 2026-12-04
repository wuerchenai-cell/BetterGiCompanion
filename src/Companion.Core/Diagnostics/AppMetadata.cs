using System;
using System.Reflection;

namespace Companion.Core.Diagnostics;

/// <summary>
/// 统一应用版本与能力元数据单一数据源（消除诊断报告、手册、界面与版本检查间的版本漂移）
/// </summary>
public static class AppMetadata
{
    /// <summary>
    /// 语义化版本号（如 "3.3.0"），固定从 Companion.Core 程序集读取，不受测试宿主（testhost）影响。
    /// </summary>
    public static string VersionNumber
    {
        get
        {
            var asm = typeof(AppMetadata).Assembly;
            string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plus = info.IndexOf('+');
                string clean = (plus > 0 ? info[..plus] : info).TrimStart('v', 'V');
                if (!string.IsNullOrWhiteSpace(clean)) return clean;
            }
            var v = asm.GetName().Version;
            return v == null ? "3.3.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
    }

    /// <summary>
    /// 带 "v" 前缀的统一展示版本号（如 "v3.3.0"）
    /// </summary>
    public static string DisplayVersion => $"v{VersionNumber}";
}
