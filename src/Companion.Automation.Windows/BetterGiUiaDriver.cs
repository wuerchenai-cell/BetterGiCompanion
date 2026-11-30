using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Automation;

namespace Companion.Automation.Windows;

/// <summary>
/// BetterGI 零重启、抗卡死 Windows UIA 与游戏焦点驱动器（完整集成全部实战加固）：
/// 1. 严禁附着「BetterGI 桌面分身」RDP 宿主壳窗口，只精准定位「更好的原神」主窗；
/// 2. 遇到旧任务卡死挡住「运行」按钮时，自动点击界面「停止」清场并等待「运行」恢复；
/// 3. 点击「运行/启动」后立刻使用 AttachThreadInput + SetForegroundWindow 将焦点安全交还原神，彻底杜绝 100 秒焦墙假完成！
/// </summary>
public static class BetterGiUiaDriver
{
    public sealed class UiaResult
    {
        public bool Ok { get; set; }
        public string Message { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
    }

    private const int SW_RESTORE = 9;
    private const int SW_SHOW = 5;
    private const uint INPUT_MOUSE = 0;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion U; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    private static readonly object TraceFileLock = new();

    public sealed record HelperCliArgs(string Mode, string? Target, string BgiRoot, string? ResultFile, bool IsChild);

    /// <summary>
    /// 跨桌面分身助手统一命令行参数构造（调用端与接收端共用同一契约，彻底根治 --result-file / --out 不匹配！）
    /// </summary>
    public static string BuildHelperCliArguments(string actionArgs, string bgiRoot, string resultFile, bool isChild) =>
        $"{actionArgs}{(isChild ? " --child" : "")} --bgi-root \"{bgiRoot}\" --result-file \"{resultFile}\"";

    /// <summary>
    /// 解析跨桌面分身助手命令行参数（同时兼容 --result-file 与 --out）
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
        return mode == null ? null : new HelperCliArgs(mode, target, bgiRoot ?? string.Empty, outPath, isChild);
    }

    public static bool IsDesktopCloneShellTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title) &&
        (title.Contains("桌面分身", StringComparison.OrdinalIgnoreCase) || title.Contains("ChildSession", StringComparison.OrdinalIgnoreCase));

    public static UiaResult TriggerScriptGroupInCurrentSession(string bgiRoot, string groupName, bool isChildContext)
    {
        var trace = new StringBuilder();
        var sw = Stopwatch.StartNew();
        trace.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] TriggerGroup=\"{groupName}\" Session={Process.GetCurrentProcess().SessionId} IsChild={isChildContext}");

        try
        {
            var (root, hwnd, err) = FindBetterGiMainWindow(bgiRoot, isChildContext, trace);
            if (root == null) return Finish(bgiRoot, trace, new UiaResult { Ok = false, Detail = "WindowNotFound", Message = err });

            if (!EnsureOnSchedulerPage(root, hwnd, trace))
                return Finish(bgiRoot, trace, new UiaResult { Ok = false, Detail = "NavSchedulerFailed", Message = "未能切换到 BetterGI「调度器」页面" });

            var item = FindGroupListItem(root, groupName, trace);
            if (item == null)
            {
                ClickNavEntry(root, hwnd, new[] { "启动", "Home", "Start" }, trace);
                Thread.Sleep(350);
                EnsureOnSchedulerPage(root, hwnd, trace);
                item = FindGroupListItem(root, groupName, trace);
            }
            if (item == null)
                return Finish(bgiRoot, trace, new UiaResult { Ok = false, Detail = "GroupNotFound", Message = $"调度器列表中未找到「{groupName}」" });

            if (!SelectListItem(item, hwnd, trace))
                return Finish(bgiRoot, trace, new UiaResult { Ok = false, Detail = "SelectFailed", Message = $"选中配置组「{groupName}」失败" });

            Thread.Sleep(280);

            var runBtn = WaitFindButton(root, new[] { "运行", "Run" }, new[] { "连续执行", "启动", "运行记录" }, 2200);
            if (runBtn == null)
            {
                // 若有旧任务卡住导致显示「停止」按钮，先点「停止」清场再等「运行」恢复！
                var stopBtn = FindExactButton(root, new[] { "停止", "停止运行", "Stop" }, Array.Empty<string>());
                if (stopBtn != null)
                {
                    trace.AppendLine($"[{sw.ElapsedMilliseconds}ms] Stop button active, clicking Stop first");
                    ClickButton(stopBtn, hwnd, trace);
                    Thread.Sleep(1000);
                    runBtn = WaitFindButton(root, new[] { "运行", "Run" }, new[] { "连续执行", "启动", "运行记录" }, 3400);
                }
            }

            if (runBtn == null)
            {
                trace.AppendLine($"[{sw.ElapsedMilliseconds}ms] Run button missing, trying ScrollIntoView + re-click item");
                try
                {
                    if (item.TryGetCurrentPattern(ScrollItemPattern.Pattern, out object sip) && sip is ScrollItemPattern scrollItem)
                    {
                        scrollItem.ScrollIntoView();
                        Thread.Sleep(120);
                    }
                }
                catch { }
                SelectListItem(item, hwnd, trace);
                ClickByCoords(item, hwnd, trace);
                Thread.Sleep(320);
                runBtn = WaitFindButton(root, new[] { "运行", "Run" }, new[] { "连续执行", "启动", "运行记录" }, 2000);
            }

            if (runBtn == null)
            {
                // 终极页面刷新自愈：切去「启动」页再切回「调度器」重刷列表与详情视图，根治偶发右侧按钮未渲染导致唤不起！
                trace.AppendLine($"[{sw.ElapsedMilliseconds}ms] Run button still missing, reloading Scheduler page");
                ClickNavEntry(root, hwnd, new[] { "启动", "Home", "Start" }, trace);
                Thread.Sleep(380);
                if (EnsureOnSchedulerPage(root, hwnd, trace))
                {
                    var refreshedItem = FindGroupListItem(root, groupName, trace);
                    if (refreshedItem != null)
                    {
                        SelectListItem(refreshedItem, hwnd, trace);
                        Thread.Sleep(300);
                        runBtn = WaitFindButton(root, new[] { "运行", "Run" }, new[] { "连续执行", "启动", "运行记录" }, 2400);
                    }
                }
            }

            if (runBtn == null)
                return Finish(bgiRoot, trace, new UiaResult { Ok = false, Detail = "RunButtonNotFound", Message = $"未找到「{groupName}」右侧「运行」按钮" });

            if (ClickButton(runBtn, hwnd, trace))
            {
                Thread.Sleep(220);
                TryFocusGenshinInCurrentSession(trace);
                return Finish(bgiRoot, trace, new UiaResult { Ok = true, Message = $"已直启 BetterGI【{groupName} → 运行】（{sw.ElapsedMilliseconds}ms）" });
            }

            return Finish(bgiRoot, trace, new UiaResult { Ok = false, Detail = "ClickRunFailed", Message = "点击「运行」按钮失败" });
        }
        catch (Exception ex)
        {
            trace.AppendLine($"EXCEPTION: {ex}");
            return Finish(bgiRoot, trace, new UiaResult { Ok = false, Detail = ex.GetType().Name, Message = $"UIA 异常：{ex.Message}" });
        }
    }

    public static UiaResult TriggerOneDragonInCurrentSession(string bgiRoot, string configName, bool isChildContext)
    {
        var trace = new StringBuilder();
        var sw = Stopwatch.StartNew();
        trace.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] TriggerOneDragon=\"{configName}\" Session={Process.GetCurrentProcess().SessionId}");

        try
        {
            var (root, hwnd, err) = FindBetterGiMainWindow(bgiRoot, isChildContext, trace);
            if (root == null) return Finish(bgiRoot, trace, new UiaResult { Ok = false, Message = err });

            if (!ClickNavEntry(root, hwnd, new[] { "一条龙", "OneDragon", "One-Dragon", "One Dragon" }, trace))
                return Finish(bgiRoot, trace, new UiaResult { Ok = false, Detail = "NavOneDragonFailed", Message = "未找到「一条龙」导航入口" });

            WaitUntil(() => IsOnOneDragonPage(root), 1800);
            if (!IsOnOneDragonPage(root))
            {
                var navEl = FindFastByExactName(root, new[] { "一条龙", "OneDragon", "One-Dragon", "One Dragon" });
                if (navEl != null) ClickByCoords(navEl, hwnd, trace);
                WaitUntil(() => IsOnOneDragonPage(root), 1800);
            }
            if (!IsOnOneDragonPage(root))
                return Finish(bgiRoot, trace, new UiaResult { Ok = false, Detail = "NotOnOneDragonPage", Message = "未能切换到 BetterGI「一条龙」页面" });

            Thread.Sleep(260);
            var startBtn = WaitFindOneDragonStartButton(root, hwnd, 4200, trace);
            if (startBtn == null)
            {
                // 茶包版/0.67.x 兼容：切页重刷一次再查，避免异步界面尚未渲染完成
                ClickNavEntry(root, hwnd, new[] { "启动", "Home", "Start" }, trace);
                Thread.Sleep(320);
                ClickNavEntry(root, hwnd, new[] { "一条龙", "OneDragon", "One-Dragon", "One Dragon" }, trace);
                Thread.Sleep(380);
                startBtn = WaitFindOneDragonStartButton(root, hwnd, 3600, trace);
            }
            if (startBtn == null)
            {
                DumpVisibleButtonsForTrace(root, trace);
                return Finish(bgiRoot, trace, new UiaResult { Ok = false, Detail = "StartBtnNotFound", Message = "未找到一条龙启动按钮（已将当前页面控件坐标快照写入 uia_last_fail_trace.log）" });
            }

            if (ClickButton(startBtn, hwnd, trace))
            {
                Thread.Sleep(220);
                TryFocusGenshinInCurrentSession(trace);
                return Finish(bgiRoot, trace, new UiaResult { Ok = true, Message = $"已启动 BetterGI 一条龙【{configName}】（{sw.ElapsedMilliseconds}ms）" });
            }
            return Finish(bgiRoot, trace, new UiaResult { Ok = false, Detail = "ClickStartFailed", Message = "点击一条龙启动按钮失败" });
        }
        catch (Exception ex)
        {
            trace.AppendLine($"EXCEPTION: {ex}");
            return Finish(bgiRoot, trace, new UiaResult { Ok = false, Message = $"一条龙启动异常：{ex.Message}" });
        }
    }

    public static UiaResult FocusGenshinInCurrentSession(string bgiRoot, bool isChildContext)
    {
        var trace = new StringBuilder();
        trace.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] FocusGenshin Session={Process.GetCurrentProcess().SessionId} IsChild={isChildContext}");
        bool ok = TryFocusGenshinInCurrentSession(trace);
        return Finish(bgiRoot, trace, new UiaResult { Ok = ok, Detail = ok ? "Focused" : "FocusFailed", Message = ok ? "已切焦回原神" : "未找到可聚焦的原神窗口" });
    }

    public static void WriteResultFile(string? path, UiaResult res)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { File.WriteAllText(path, JsonSerializer.Serialize(res), new UTF8Encoding(false)); } catch { }
    }

    public static UiaResult? ReadResultFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<UiaResult>(File.ReadAllText(path, Encoding.UTF8)); } catch { return null; }
    }

    private static bool TryFocusGenshinInCurrentSession(StringBuilder trace)
    {
        try
        {
            int curSid = Process.GetCurrentProcess().SessionId;
            IntPtr gameHwnd = IntPtr.Zero;
            foreach (string pn in new[] { "YuanShen", "GenshinImpact" })
            {
                var procs = Process.GetProcessesByName(pn);
                try
                {
                    foreach (var p in procs)
                    {
                        if (p.SessionId == curSid && p.MainWindowHandle != IntPtr.Zero && IsWindow(p.MainWindowHandle))
                        {
                            gameHwnd = p.MainWindowHandle;
                            break;
                        }
                    }
                }
                finally { foreach (var p in procs) p.Dispose(); }
                if (gameHwnd != IntPtr.Zero) break;
            }
            if (gameHwnd == IntPtr.Zero) { trace.AppendLine("  -> No game window in session"); return false; }

            IntPtr fgBefore = GetForegroundWindow();
            if (fgBefore == gameHwnd) return true;
            if (IsIconic(gameHwnd)) { ShowWindow(gameHwnd, SW_RESTORE); Thread.Sleep(100); }
            else if (!IsWindowVisible(gameHwnd)) { ShowWindow(gameHwnd, SW_SHOW); Thread.Sleep(80); }

            uint curTid = GetCurrentThreadId();
            uint fgTid = fgBefore != IntPtr.Zero ? GetWindowThreadProcessId(fgBefore, out _) : 0;
            uint gameTid = GetWindowThreadProcessId(gameHwnd, out _);
            bool a1 = fgTid != 0 && fgTid != curTid && AttachThreadInput(curTid, fgTid, true);
            bool a2 = gameTid != 0 && gameTid != curTid && gameTid != fgTid && AttachThreadInput(curTid, gameTid, true);
            try
            {
                BringWindowToTop(gameHwnd);
                SetForegroundWindow(gameHwnd);
            }
            finally
            {
                if (a2) AttachThreadInput(curTid, gameTid, false);
                if (a1) AttachThreadInput(curTid, fgTid, false);
            }
            Thread.Sleep(90);
            bool ok = GetForegroundWindow() == gameHwnd;
            trace.AppendLine($"  -> FocusGenshin HWND=0x{gameHwnd:X} ok={ok}");
            return ok;
        }
        catch (Exception ex) { trace.AppendLine($"  -> FocusGenshin error: {ex.Message}"); return false; }
    }

    private static (AutomationElement? Root, IntPtr Hwnd, string Error) FindBetterGiMainWindow(string bgiRoot, bool isChild, StringBuilder trace)
    {
        int curSid = Process.GetCurrentProcess().SessionId;
        Process? bgiProc = null;
        foreach (var p in Process.GetProcessesByName("BetterGI"))
        {
            if (bgiProc == null && p.SessionId == curSid) bgiProc = p;
            else p.Dispose();
        }
        if (bgiProc == null) return (null, IntPtr.Zero, $"当前会话(Session {curSid})未找到 BetterGI 进程");

        using (bgiProc)
        {
            IntPtr hwnd = FindNonCloneWindowHandle(bgiProc, trace);
            if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd))
            {
                string exe = Path.Combine(bgiRoot, "BetterGI.exe");
                if (File.Exists(exe))
                {
                    try { Process.Start(new ProcessStartInfo(exe) { Arguments = isChild ? "--instance childSession" : "", WorkingDirectory = bgiRoot, UseShellExecute = true }); } catch { }
                }
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 2800)
                {
                    Thread.Sleep(200);
                    bgiProc.Refresh();
                    hwnd = FindNonCloneWindowHandle(bgiProc, trace);
                    if (hwnd != IntPtr.Zero && IsWindowVisible(hwnd)) break;
                }
            }
            if (hwnd == IntPtr.Zero) return (null, IntPtr.Zero, "未能获取 BetterGI 主窗口（可能隐藏在托盘或仅存在桌面分身壳窗口）");
            if (IsIconic(hwnd)) { ShowWindow(hwnd, SW_RESTORE); Thread.Sleep(240); }
            else if (!IsWindowVisible(hwnd)) { ShowWindow(hwnd, SW_SHOW); Thread.Sleep(240); }

            var root = AutomationElement.FromHandle(hwnd);
            if (root == null) return (null, hwnd, "UIA 无法附着到 BetterGI 主窗口");
            trace.AppendLine($"Attached UIA root: Name=\"{root.Current.Name}\"");
            return (root, hwnd, string.Empty);
        }
    }

    private static IntPtr FindNonCloneWindowHandle(Process bgiProc, StringBuilder trace)
    {
        uint targetPid = (uint)bgiProc.Id;
        IntPtr bestVisible = IntPtr.Zero, fallback = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out uint pid);
            if (pid != targetPid) return true;
            var sb = new StringBuilder(256);
            string title = GetWindowText(h, sb, sb.Capacity) > 0 ? sb.ToString().Trim() : "";
            if (string.IsNullOrEmpty(title) || IsDesktopCloneShellTitle(title)) return true;
            bool isMain = title.Contains("更好的原神", StringComparison.OrdinalIgnoreCase) || string.Equals(title, "BetterGI", StringComparison.OrdinalIgnoreCase);
            if (isMain && IsWindowVisible(h)) { bestVisible = h; return false; }
            if (isMain && fallback == IntPtr.Zero) fallback = h;
            return true;
        }, IntPtr.Zero);

        if (bestVisible != IntPtr.Zero) return bestVisible;
        if (fallback != IntPtr.Zero) return fallback;

        IntPtr mh = bgiProc.MainWindowHandle;
        if (mh != IntPtr.Zero)
        {
            var sb = new StringBuilder(256);
            string t = GetWindowText(mh, sb, sb.Capacity) > 0 ? sb.ToString().Trim() : "";
            if (IsDesktopCloneShellTitle(t))
            {
                trace.AppendLine($"  -> Filtered out clone shell window: \"{t}\"");
                return IntPtr.Zero;
            }
        }
        return mh;
    }

    private static bool IsOnSchedulerPage(AutomationElement root) =>
        FindExactButton(root, new[] { "连续执行", "Run All" }, Array.Empty<string>()) != null ||
        FindFastByExactName(root, new[] { "新增配置组" }) != null;

    /// <summary>
    /// 一条龙页面按钮 UIA 几何/语义快照（纯数据模型，供 4 级锚点选择器与自动化单元测试复用）
    /// </summary>
    public sealed record OneDragonButtonCandidate(
        int Index,
        string Label,
        string AutomationId,
        double Left,
        double Top,
        double Width,
        double Height,
        bool IsEnabled,
        bool IsOffscreen,
        bool IsSameParentAsTaskList);

    private static bool IsOnOneDragonPage(AutomationElement root)
    {
        // Bug-07 & 茶包版 0.67.2 / 官方 0.67.0 兼容：严格区分调度器页面，同时兼容新版/旧版/茶包版一条龙特征锚点
        if (IsOnSchedulerPage(root)) return false;
        try
        {
            if (FindByAutomationId(root, "AddTaskGroupButton") != null) return true;

            bool hasOneDragonFeature =
                FindFastByExactName(root, new[] { "任务列表", "Task List", "新增配置", "一条龙配置", "领取邮件", "领取每日委托奖励", "合成浓缩树脂", "开始一条龙", "运行一条龙", "一键启动" }) != null;
            if (hasOneDragonFeature) return true;

            bool hasCombo = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox)) != null;
            var (hitBtn, _) = FindOneDragonStartButton(root);
            return hasCombo && hitBtn != null;
        }
        catch { return false; }
    }

    private static AutomationElement? WaitFindOneDragonStartButton(AutomationElement root, IntPtr hwnd, int timeoutMs, StringBuilder trace)
    {
        var sw = Stopwatch.StartNew();
        bool clickedStopOnce = false;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var (btn, matchReason) = FindOneDragonStartButton(root);
            if (btn != null)
            {
                string lbl = ExtractButtonLabel(btn);
                bool enabled = false;
                try { enabled = btn.Current.IsEnabled; } catch { }

                // 0.67.0 SoloTaskButton：若当前显示「停止」，说明一条龙仍残留运行态 -> 先点停止清场再等恢复成「启动」
                if (!clickedStopOnce && enabled && lbl is "停止" or "停止运行" or "Stop")
                {
                    clickedStopOnce = true;
                    trace.AppendLine($"  -> OneDragon button is currently '{lbl}' ({matchReason}), clicking Stop first");
                    ClickButton(btn, hwnd, trace);
                    Thread.Sleep(600);
                    continue;
                }

                // 若处于「停止中 / 处理中…」或短暂 Disabled（刚停完旧任务释放锁中），继续等待恢复可用！
                if (!enabled || lbl.Contains("停止中", StringComparison.Ordinal) || lbl.Contains("处理中", StringComparison.Ordinal) || lbl.Contains("启动中", StringComparison.Ordinal))
                {
                    Thread.Sleep(200);
                    continue;
                }

                trace.AppendLine($"  -> Matched OneDragon button ({matchReason}): Name=\"{lbl}\" AutoId=\"{btn.Current.AutomationId}\"");
                return btn;
            }
            Thread.Sleep(180);
        }
        return null;
    }

    /// <summary>
    /// 4 级全版本通杀一条龙启动按钮定位器：
    /// L1 黄金几何锚点（同父容器 / 同水平行夹在「任务列表」与 AddTaskGroupButton 之间的第 1 颗按钮 — 100% 通杀 0.66/茶包版无字 Play24 图标按钮与 0.67 SoloTaskButton！）
    /// L2 严格避开最左侧导航栏的语义匹配（「开始一条龙」「一键启动」「启动」「开始」「运行」）
    /// </summary>
    private static (AutomationElement? Button, string Reason) FindOneDragonStartButton(AutomationElement root)
    {
        try
        {
            Rect winRect = Rect.Empty;
            try { winRect = root.Current.BoundingRectangle; } catch { }

            AutomationElement? taskListLabel = FindFastByExactName(root, new[] { "任务列表", "Task List" });
            AutomationElement? addGroupBtn = FindByAutomationId(root, "AddTaskGroupButton");

            Rect taskListRect = Rect.Empty;
            AutomationElement? taskListParent = null;
            if (taskListLabel != null)
            {
                try { taskListRect = taskListLabel.Current.BoundingRectangle; } catch { }
                try { taskListParent = TreeWalker.ControlViewWalker.GetParent(taskListLabel); } catch { }
            }

            Rect addBtnRect = Rect.Empty;
            if (addGroupBtn != null)
            {
                try { addBtnRect = addGroupBtn.Current.BoundingRectangle; } catch { }
                if (taskListParent == null)
                {
                    try { taskListParent = TreeWalker.ControlViewWalker.GetParent(addGroupBtn); } catch { }
                }
            }

            // L1a 极速通道：直接在「任务列表」与 AddTaskGroupButton 的共同父 Grid 中查找全部 Button
            if (taskListParent != null)
            {
                var headerBtns = taskListParent.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                var headerCands = BuildButtonCandidates(headerBtns, taskListParent);
                int headerHit = SelectOneDragonStartButtonIndex(
                    headerCands,
                    winRect.IsEmpty ? 0 : winRect.Left,
                    taskListRect.IsEmpty ? (double?)null : taskListRect.Left,
                    taskListRect.IsEmpty ? (double?)null : taskListRect.Top + taskListRect.Height / 2.0,
                    addBtnRect.IsEmpty ? (double?)null : addBtnRect.Left,
                    out string hReason);
                if (headerHit >= 0 && headerHit < headerBtns.Count)
                {
                    return (headerBtns[headerHit], $"L1a:{hReason}");
                }
            }

            // L1b + L2 全树扫描（兼容父级容器被样式包装的改版/茶包版，且保留无字纯图标按钮参与几何锚点匹配！）
            var allBtns = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            var allCands = BuildButtonCandidates(allBtns, taskListParent);
            int hitIdx = SelectOneDragonStartButtonIndex(
                allCands,
                winRect.IsEmpty ? 0 : winRect.Left,
                taskListRect.IsEmpty ? (double?)null : taskListRect.Left,
                taskListRect.IsEmpty ? (double?)null : taskListRect.Top + taskListRect.Height / 2.0,
                addBtnRect.IsEmpty ? (double?)null : addBtnRect.Left,
                out string reason);

            if (hitIdx >= 0 && hitIdx < allBtns.Count)
            {
                return (allBtns[hitIdx], reason);
            }
            return (null, "None");
        }
        catch
        {
            return (null, "Exception");
        }
    }

    private static System.Collections.Generic.List<OneDragonButtonCandidate> BuildButtonCandidates(AutomationElementCollection btns, AutomationElement? taskListParent)
    {
        var list = new System.Collections.Generic.List<OneDragonButtonCandidate>(btns.Count);
        for (int i = 0; i < btns.Count; i++)
        {
            var b = btns[i];
            if (b == null) continue;
            try
            {
                Rect r = b.Current.BoundingRectangle;
                bool sameParent = false;
                if (taskListParent != null)
                {
                    try
                    {
                        var p = TreeWalker.ControlViewWalker.GetParent(b);
                        sameParent = p != null && System.Windows.Automation.Automation.Compare(p, taskListParent);
                    }
                    catch { }
                }
                list.Add(new OneDragonButtonCandidate(
                    i,
                    ExtractButtonLabel(b),
                    b.Current.AutomationId ?? string.Empty,
                    r.IsEmpty || double.IsInfinity(r.Left) ? -1 : r.Left,
                    r.IsEmpty || double.IsInfinity(r.Top) ? -1 : r.Top,
                    r.IsEmpty || double.IsInfinity(r.Width) ? 0 : r.Width,
                    r.IsEmpty || double.IsInfinity(r.Height) ? 0 : r.Height,
                    b.Current.IsEnabled,
                    b.Current.IsOffscreen,
                    sameParent));
            }
            catch { }
        }
        return list;
    }

    /// <summary>
    /// 纯算法核心：根据几何锚点与语义特征从候选按钮中精准挑出一条龙启动按钮（支持无字 Play24 图标按钮 & 0.67 SoloTaskButton，杜绝误点左侧导航栏「启动」！）
    /// </summary>
    public static int SelectOneDragonStartButtonIndex(
        System.Collections.Generic.IReadOnlyList<OneDragonButtonCandidate> candidates,
        double windowLeft,
        double? taskListLabelLeft,
        double? taskListLabelCenterY,
        double? addTaskGroupBtnLeft,
        out string matchedReason)
    {
        matchedReason = string.Empty;
        if (candidates == null || candidates.Count == 0) return -1;

        string[] hardExcludes = { "启动停止", "添加", "新增", "新建", "删除", "保存", "连续执行", "取消", "导入", "导出", "打开", "刷新", "编辑", "复制", "重命名", "设置" };

        static bool IsExcludedBtn(OneDragonButtonCandidate c, string[] excludes)
        {
            if (string.Equals(c.AutomationId, "AddTaskGroupButton", StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrWhiteSpace(c.Label) && excludes.Any(ex => c.Label.Contains(ex, StringComparison.OrdinalIgnoreCase))) return true;
            return false;
        }

        // L1 黄金几何锚点：与「任务列表」同父容器或同水平行（|cy - labelCy| <= 30），位于「任务列表」右侧且在 AddTaskGroupButton 左侧的第 1 颗按钮！
        // 注意：刻意允许 Label == "" && AutomationId == ""，从而 100% 精准命中 0.66 / 茶包版 0.67.2 的无字 Play24 图标启动按钮！
        var anchorMatches = candidates
            .Where(c => !IsExcludedBtn(c, hardExcludes) && c.Width >= 14 && c.Height >= 14 && c.Left >= 0)
            .Where(c =>
            {
                if (c.IsSameParentAsTaskList)
                {
                    if (addTaskGroupBtnLeft.HasValue && c.Left >= addTaskGroupBtnLeft.Value - 2) return false;
                    return true;
                }
                if (taskListLabelLeft.HasValue && taskListLabelCenterY.HasValue)
                {
                    double cy = c.Top + c.Height / 2.0;
                    bool sameRow = Math.Abs(cy - taskListLabelCenterY.Value) <= 30;
                    bool rightOfLabel = c.Left >= taskListLabelLeft.Value + 16;
                    bool leftOfAddOrNear = addTaskGroupBtnLeft.HasValue
                        ? c.Left < addTaskGroupBtnLeft.Value - 2
                        : (c.Left - taskListLabelLeft.Value) <= 280;
                    return sameRow && rightOfLabel && leftOfAddOrNear;
                }
                return false;
            })
            .OrderByDescending(c => c.IsSameParentAsTaskList)
            .ThenBy(c => c.IsOffscreen)
            .ThenBy(c => c.Left)
            .ToList();

        if (anchorMatches.Count > 0)
        {
            matchedReason = string.IsNullOrWhiteSpace(anchorMatches[0].Label)
                ? "AnchorIconButton(Play24)"
                : $"AnchorButton({anchorMatches[0].Label})";
            return anchorMatches[0].Index;
        }

        // L2 语义精准匹配（严格避开最左侧导航栏 195px 区域，杜绝误点左侧「启动」导航项！）
        OneDragonButtonCandidate? best = null;
        double bestScore = -1;
        foreach (var c in candidates)
        {
            if (IsExcludedBtn(c, hardExcludes)) continue;
            if (string.IsNullOrWhiteSpace(c.Label) && string.IsNullOrWhiteSpace(c.AutomationId)) continue;
            if (c.Label is "停止" or "停止运行" or "Stop") continue;

            // 严禁命中窗口最左侧 195px 导航栏中的「启动」项
            if (c.Left >= 0 && (c.Left - windowLeft) < 195 && c.Label is "启动" or "Start" or "Home")
                continue;

            double score = 0;
            if (c.Label.Contains("一条龙", StringComparison.OrdinalIgnoreCase) &&
                (c.Label.Contains("开始", StringComparison.OrdinalIgnoreCase) || c.Label.Contains("运行", StringComparison.OrdinalIgnoreCase) || c.Label.Contains("启动", StringComparison.OrdinalIgnoreCase)))
                score = 100;
            else if (c.Label is "开始运行" or "立即运行" or "一键启动" or "一键执行" or "开始执行")
                score = 92;
            else if (c.Label is "启动" or "开始" or "运行" or "Start" or "Run")
                score = 80;
            else if (c.Label.Contains("启动", StringComparison.OrdinalIgnoreCase) || c.Label.Contains("开始", StringComparison.OrdinalIgnoreCase) || c.Label.Contains("运行", StringComparison.OrdinalIgnoreCase))
                score = 65;
            else if (c.AutomationId.Contains("Start", StringComparison.OrdinalIgnoreCase) || c.AutomationId.Contains("RunOneDragon", StringComparison.OrdinalIgnoreCase))
                score = 60;

            if (score <= 0) continue;
            if (!c.IsOffscreen) score += 10;
            if (c.IsEnabled) score += 5;

            if (score > bestScore)
            {
                bestScore = score;
                best = c;
            }
        }

        if (best != null)
        {
            matchedReason = $"Semantic({best.Label})";
            return best.Index;
        }
        return -1;
    }

    private static AutomationElement? FindByAutomationId(AutomationElement root, string automationId)
    {
        try
        {
            return root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
        }
        catch { return null; }
    }

    private static string ExtractButtonLabel(AutomationElement btn)
    {
        string name = (btn.Current.Name ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(name)) return name;
        try
        {
            var texts = btn.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            var sb = new StringBuilder();
            for (int i = 0; i < texts.Count; i++)
            {
                string t = (texts[i].Current.Name ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(t)) sb.Append(t);
            }
            return sb.ToString();
        }
        catch { return string.Empty; }
    }

    private static void DumpVisibleButtonsForTrace(AutomationElement root, StringBuilder trace)
    {
        try
        {
            var taskList = FindFastByExactName(root, new[] { "任务列表", "Task List" });
            if (taskList != null)
            {
                var tr = taskList.Current.BoundingRectangle;
                trace.AppendLine($"  -> Anchor '任务列表' Rect=({tr.Left:F0},{tr.Top:F0},{tr.Width:F0}x{tr.Height:F0})");
            }
            var allBtns = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            var names = new System.Collections.Generic.List<string>();
            for (int i = 0; i < allBtns.Count && names.Count < 30; i++)
            {
                var b = allBtns[i];
                string lbl = ExtractButtonLabel(b);
                string aid = b.Current.AutomationId ?? "";
                var r = b.Current.BoundingRectangle;
                names.Add($"\"{lbl}\"[{aid}]@({r.Left:F0},{r.Top:F0},{r.Width:F0}x{r.Height:F0},en={b.Current.IsEnabled})");
            }
            trace.AppendLine("  -> Buttons snapshot: " + string.Join(", ", names));
        }
        catch { }
    }

    private static bool EnsureOnSchedulerPage(AutomationElement root, IntPtr hwnd, StringBuilder trace)
    {
        if (IsOnSchedulerPage(root)) return true;
        if (ClickNavEntry(root, hwnd, new[] { "调度器", "Scheduler" }, trace) && WaitUntil(() => IsOnSchedulerPage(root), 1200)) return true;
        if (ClickNavEntry(root, hwnd, new[] { "全自动", "Auto" }, trace))
        {
            WaitUntil(() => FindFastByExactName(root, new[] { "调度器", "Scheduler" }) != null, 1200);
            Thread.Sleep(150);
            if (ClickNavEntry(root, hwnd, new[] { "调度器", "Scheduler" }, trace) && WaitUntil(() => IsOnSchedulerPage(root), 1800)) return true;
        }
        return IsOnSchedulerPage(root);
    }

    private static bool ClickNavEntry(AutomationElement root, IntPtr hwnd, string[] names, StringBuilder trace)
    {
        var el = FindFastByExactName(root, names);
        if (el == null) { trace.AppendLine($"Nav [{string.Join("/", names)}] not found"); return false; }

        // 关键加固：WPF-UI NavigationViewItem 往往被命中其内部的 TextBlock（不支持 Invoke/Select），
        // 必须向上爬最多 5 层祖先找到真正的 NavigationViewItem / ListItem / Button 静默调用 Invoke/Select，无需抢前台焦点！
        bool patOk = false;
        try
        {
            var cur = el;
            for (int hop = 0; hop < 5 && cur != null; hop++)
            {
                if (cur.TryGetCurrentPattern(InvokePattern.Pattern, out object ip) && ip is InvokePattern inv)
                {
                    inv.Invoke();
                    patOk = true;
                    break;
                }
                if (cur.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object sp) && sp is SelectionItemPattern sel)
                {
                    sel.Select();
                    patOk = true;
                    break;
                }
                cur = TreeWalker.RawViewWalker.GetParent(cur);
            }
        }
        catch { }
        if (!patOk) return ClickByCoords(el, hwnd, trace);

        Thread.Sleep(200);
        if (names.Contains("调度器") && !IsOnSchedulerPage(root)) return ClickByCoords(el, hwnd, trace);
        if (names.Contains("一条龙") && !IsOnOneDragonPage(root)) return ClickByCoords(el, hwnd, trace);
        return true;
    }

    private static AutomationElement? FindGroupListItem(AutomationElement root, string groupName, StringBuilder trace)
    {
        var hit = FindVisibleListItem(root, groupName);
        if (hit != null) return hit;

        try
        {
            var lists = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.List));
            for (int i = 0; i < lists.Count; i++)
            {
                if (!lists[i].TryGetCurrentPattern(ScrollPattern.Pattern, out object spObj) || spObj is not ScrollPattern sp || !sp.Current.VerticallyScrollable) continue;
                try { sp.SetScrollPercent(ScrollPattern.NoScroll, 0.0); Thread.Sleep(120); } catch { }
                for (int step = 0; step < 12; step++)
                {
                    hit = FindVisibleListItem(lists[i], groupName);
                    if (hit != null) return hit;
                    double before = sp.Current.VerticalScrollPercent;
                    if (before >= 99.5) break;
                    try { sp.Scroll(ScrollAmount.NoAmount, ScrollAmount.LargeIncrement); Thread.Sleep(110); if (Math.Abs(sp.Current.VerticalScrollPercent - before) < 0.1) break; }
                    catch { break; }
                }
            }
        }
        catch (Exception ex) { trace.AppendLine($"Scroll error: {ex.Message}"); }
        return null;
    }

    private static AutomationElement? FindVisibleListItem(AutomationElement scope, string name)
    {
        try
        {
            var matches = scope.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name));
            for (int i = 0; i < matches.Count; i++)
            {
                var cur = matches[i];
                for (int h = 0; h < 5 && cur != null; h++)
                {
                    if (cur.Current.ControlType == ControlType.ListItem) return cur;
                    cur = TreeWalker.RawViewWalker.GetParent(cur);
                }
            }
        }
        catch { }
        return null;
    }

    private static bool SelectListItem(AutomationElement item, IntPtr hwnd, StringBuilder trace)
    {
        try
        {
            if (item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object sp) && sp is SelectionItemPattern sel)
            {
                sel.Select();
                Thread.Sleep(100);
                if (sel.Current.IsSelected) return true;
            }
        }
        catch { }
        return ClickByCoords(item, hwnd, trace);
    }

    private static bool ClickButton(AutomationElement btn, IntPtr hwnd, StringBuilder trace)
    {
        try
        {
            if (btn.TryGetCurrentPattern(InvokePattern.Pattern, out object ip) && ip is InvokePattern inv)
            {
                inv.Invoke();
                return true;
            }
        }
        catch { }
        return ClickByCoords(btn, hwnd, trace);
    }

    private static bool ClickByCoords(AutomationElement el, IntPtr hwnd, StringBuilder trace)
    {
        try
        {
            if (hwnd != IntPtr.Zero)
            {
                if (IsIconic(hwnd)) { ShowWindow(hwnd, SW_RESTORE); Thread.Sleep(180); }
                // Bug-08 修复：使用 AttachThreadInput 强力前置目标窗口并严格校验前台句柄，杜绝点歪或静默假成功！
                IntPtr fgBefore = GetForegroundWindow();
                if (fgBefore != hwnd)
                {
                    uint curTid = GetCurrentThreadId();
                    uint fgTid = fgBefore != IntPtr.Zero ? GetWindowThreadProcessId(fgBefore, out _) : 0;
                    uint targetTid = GetWindowThreadProcessId(hwnd, out _);
                    bool a1 = fgTid != 0 && fgTid != curTid && AttachThreadInput(curTid, fgTid, true);
                    bool a2 = targetTid != 0 && targetTid != curTid && targetTid != fgTid && AttachThreadInput(curTid, targetTid, true);
                    try
                    {
                        BringWindowToTop(hwnd);
                        SetForegroundWindow(hwnd);
                    }
                    finally
                    {
                        if (a2) AttachThreadInput(curTid, targetTid, false);
                        if (a1) AttachThreadInput(curTid, fgTid, false);
                    }
                    Thread.Sleep(110);
                }

                IntPtr fg = GetForegroundWindow();
                if (fg != hwnd)
                {
                    trace.AppendLine($"  -> ClickByCoords aborted: fg=0x{fg:X} != hwnd=0x{hwnd:X}");
                    return false;
                }
            }

            Rect rect = el.Current.BoundingRectangle;
            if (rect.IsEmpty || double.IsInfinity(rect.Left) || rect.Width < 2 || rect.Height < 2) return false;
            int cx = (int)Math.Round(rect.Left + rect.Width / 2.0);
            int cy = (int)Math.Round(rect.Top + rect.Height / 2.0);

            bool hasOrig = GetCursorPos(out POINT orig);
            SetCursorPos(cx, cy);
            Thread.Sleep(40);
            var inputs = new INPUT[]
            {
                new() { type = INPUT_MOUSE, U = new InputUnion { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTDOWN } } },
                new() { type = INPUT_MOUSE, U = new InputUnion { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTUP } } }
            };
            uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
            Thread.Sleep(50);
            if (hasOrig) SetCursorPos(orig.X, orig.Y);
            return sent >= (uint)inputs.Length;
        }
        catch { return false; }
    }

    private static AutomationElement? WaitFindButton(AutomationElement root, string[] names, string[] excludes, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var b = FindExactButton(root, names, excludes);
            if (b != null) return b;
            Thread.Sleep(150);
        }
        return null;
    }

    private static AutomationElement? FindExactButton(AutomationElement root, string[] names, string[] excludes)
    {
        // 两阶段查找：优先屏幕可见按钮；若 BetterGI 窗口较窄或刚从分身后台恢复导致 IsOffscreen=true，回退允许通过 InvokePattern 直接唤起！
        AutomationElement? offscreenFallback = null;
        foreach (string n in names)
        {
            try
            {
                var allMatches = root.FindAll(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new PropertyCondition(AutomationElement.NameProperty, n)));
                for (int i = 0; i < allMatches.Count; i++)
                {
                    var found = allMatches[i];
                    if (found == null || !found.Current.IsEnabled) continue;
                    if (excludes.Any(ex => string.Equals(found.Current.Name, ex, StringComparison.OrdinalIgnoreCase))) continue;
                    if (!found.Current.IsOffscreen) return found;
                    offscreenFallback ??= found;
                }
            }
            catch { }
        }
        return offscreenFallback;
    }

    private static AutomationElement? FindFastByExactName(AutomationElement root, string[] names)
    {
        AutomationElement? offscreenFallback = null;
        foreach (string n in names)
        {
            try
            {
                var found = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, n));
                if (found == null) continue;
                if (!found.Current.BoundingRectangle.IsEmpty) return found;
                offscreenFallback ??= found;
            }
            catch { }
        }
        return offscreenFallback;
    }

    private static bool WaitUntil(Func<bool> cond, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (cond()) return true;
            Thread.Sleep(120);
        }
        return cond();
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
