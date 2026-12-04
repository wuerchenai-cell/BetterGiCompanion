using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Companion.Automation.Windows;

/// <summary>
/// BetterGiUiaDriver 跨会话助手命令行契约、参数安全转义与结果文件受控读写（E06 / F01）
/// </summary>
public static partial class BetterGiUiaDriver
{
    public sealed record HelperCliArgs(string Mode, string? Target, string BgiRoot, string? ResultFile, bool IsChild);

    private static readonly Regex SafeResultFileNameRegex =
        new(@"^helper_res_[0-9a-fA-F]{32}\.json$", RegexOptions.Compiled);

    private static readonly object TraceFileLock = new();

    /// <summary>
    /// 符合 Windows CreateProcess/CommandLineToArgvW 规范的单参数安全转义（正确处理内嵌双引号与结尾反斜杠）
    /// </summary>
    public static string EscapeWindowsArgument(string? arg)
    {
        if (string.IsNullOrEmpty(arg)) return "\"\"";
        bool needsQuotes = arg.Any(c => char.IsWhiteSpace(c) || c == '"');
        if (!needsQuotes) return arg;

        var sb = new StringBuilder();
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>
    /// 校验助手目标参数：严禁控制字符（换行/NUL 等）且长度受控，防止参数污染
    /// </summary>
    public static bool IsSafeHelperTarget(string? target)
    {
        if (string.IsNullOrEmpty(target)) return true;
        if (target.Length > 200) return false;
        return !target.Any(char.IsControl);
    }

    /// <summary>
    /// 校验助手结果文件路径：必须为绝对路径、匹配 helper_res_&lt;32hex&gt;.json、位于受控目录且不包含符号链接/目录穿越。
    /// </summary>
    public static bool IsSafeHelperResultPath(string? resultFile, string? bgiRoot)
    {
        if (string.IsNullOrWhiteSpace(resultFile)) return false;
        try
        {
            string fullPath = Path.GetFullPath(resultFile);
            string fileName = Path.GetFileName(fullPath);
            if (!SafeResultFileNameRegex.IsMatch(fileName)) return false;

            string? dir = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(dir)) return false;

            // 仅允许落在 {bgiRoot}\User\JsScript\HudTimeScheduler 或受控临时目录 %TEMP%\BetterGiCompanion_Helper
            var allowedRoots = new List<string>();
            if (!string.IsNullOrWhiteSpace(bgiRoot))
            {
                allowedRoots.Add(Path.GetFullPath(Path.Combine(bgiRoot, "User", "JsScript", "HudTimeScheduler")));
            }
            allowedRoots.Add(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "BetterGiCompanion_Helper")));

            bool inAllowedDir = allowedRoots.Any(r =>
                string.Equals(dir.TrimEnd('\\'), r.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
            if (!inAllowedDir) return false;

            if (Directory.Exists(dir) && (new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            if (File.Exists(fullPath) && (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 结构化构造跨桌面分身助手命令行参数（固定动作白名单 + 严格 Windows argv 转义，杜绝引号/尾斜杠注入）
    /// </summary>
    public static string BuildStructuredHelperCliArguments(string mode, string? target, string bgiRoot, string resultFile, bool isChild)
    {
        if (!IsSafeHelperTarget(target))
            throw new ArgumentException("助手目标参数包含非法控制字符或超长", nameof(target));
        if (!IsSafeHelperResultPath(resultFile, bgiRoot))
            throw new ArgumentException("助手结果路径不在受控目录或文件名不合规", nameof(resultFile));

        var tokens = new List<string>();
        switch (mode)
        {
            case "group":
                tokens.Add("--uia-trigger-group");
                tokens.Add(EscapeWindowsArgument(target ?? "定时分段排班"));
                break;
            case "onedragon":
                tokens.Add("--uia-trigger-onedragon");
                tokens.Add(EscapeWindowsArgument(target ?? "默认配置"));
                break;
            case "focus":
                tokens.Add("--focus-genshin");
                break;
            default:
                throw new ArgumentException($"不支持的助手动作模式：{mode}", nameof(mode));
        }

        if (isChild) tokens.Add("--child");
        tokens.Add("--bgi-root");
        tokens.Add(EscapeWindowsArgument(bgiRoot));
        tokens.Add("--result-file");
        tokens.Add(EscapeWindowsArgument(resultFile));
        return string.Join(" ", tokens);
    }

    /// <summary>
    /// 兼容旧调用的命令行参数构造（内部自动对路径参数执行 Windows argv 安全转义）
    /// </summary>
    public static string BuildHelperCliArguments(string actionArgs, string bgiRoot, string resultFile, bool isChild) =>
        $"{actionArgs}{(isChild ? " --child" : "")} --bgi-root {EscapeWindowsArgument(bgiRoot)} --result-file {EscapeWindowsArgument(resultFile)}";

    /// <summary>
    /// 解析跨桌面分身助手命令行参数（严格限定动作白名单与目标校验）
    /// </summary>
    public static HelperCliArgs? ParseHelperCliArguments(string[]? args)
    {
        if (args == null || args.Length == 0) return null;
        string? mode = null, target = null, bgiRoot = null, outPath = null;
        bool isChild = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("--uia-trigger-group", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) { mode = "group"; target = args[++i]; }
            else if (a.Equals("--uia-trigger-onedragon", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) { mode = "onedragon"; target = args[++i]; }
            else if (a.Equals("--focus-genshin", StringComparison.OrdinalIgnoreCase)) { mode = "focus"; }
            else if (a.Equals("--bgi-root", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) { bgiRoot = args[++i]; }
            else if ((a.Equals("--result-file", StringComparison.OrdinalIgnoreCase) || a.Equals("--out", StringComparison.OrdinalIgnoreCase)) && i + 1 < args.Length) { outPath = args[++i]; }
            else if (a.Equals("--child", StringComparison.OrdinalIgnoreCase)) { isChild = true; }
        }
        if (mode == null || !IsSafeHelperTarget(target)) return null;
        return new HelperCliArgs(mode, target, bgiRoot ?? string.Empty, outPath, isChild);
    }

    public static bool IsDesktopCloneShellTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title) &&
        (title.Contains("桌面分身", StringComparison.OrdinalIgnoreCase) || title.Contains("ChildSession", StringComparison.OrdinalIgnoreCase));

    public static void WriteResultFile(string? path, UiaResult res, string? allowedBgiRoot = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!IsSafeHelperResultPath(path, allowedBgiRoot)) return;
        try { File.WriteAllText(path, JsonSerializer.Serialize(res), new UTF8Encoding(false)); } catch { }
    }

    public static UiaResult? ReadResultFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<UiaResult>(File.ReadAllText(path, Encoding.UTF8)); } catch { return null; }
    }

    private static UiaResult Finish(string bgiRoot, StringBuilder trace, UiaResult res)
    {
        trace.AppendLine($"RESULT: Ok={res.Ok} Detail={res.Detail} Msg={res.Message}");
        lock (TraceFileLock)
        {
            try
            {
                string dir = Path.Combine(bgiRoot, "User", "JsScript", "HudTimeScheduler");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "uia_last_trace.log"), trace.ToString(), new UTF8Encoding(false));
                if (!res.Ok)
                {
                    File.WriteAllText(Path.Combine(dir, "uia_last_fail_trace.log"), trace.ToString(), new UTF8Encoding(false));
                }
            }
            catch { }
        }
        return res;
    }
}
