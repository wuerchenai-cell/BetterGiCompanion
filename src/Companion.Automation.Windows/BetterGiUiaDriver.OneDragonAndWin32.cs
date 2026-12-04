using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;

namespace Companion.Automation.Windows;

/// <summary>
/// BetterGiUiaDriver 新旧一条龙页面判定、多显示器几何锚点定位、安全落点复核与 Win32 P/Invoke（C01 / C02 / F01）
/// </summary>
public static partial class BetterGiUiaDriver
{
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

    /// <summary>
    /// 一条龙页面判定探针快照（纯数据模型，供 C01 新旧一条龙页面严格区分单元测试）
    /// </summary>
    public sealed record OneDragonPageProbe(
        bool IsSchedulerPage,
        bool HasAddTaskGroupButton,
        bool HasTaskListText,
        bool HasLegacyOneDragonFeature,
        bool HasConfigComboBox,
        bool HasMatchedStartButton,
        bool NewOneDragonNavSelected,
        bool HasPuloniaExclusiveFeature);

    /// <summary>
    /// C01 纯算法：严格区分官方 0.67.0 新增的 PuloniaOneDragonPage（新一条龙，页内同样含「任务列表」）与传统 OneDragonFlowPage（旧一条龙）。
    /// 仅凭「任务列表」文本绝不放行！
    /// </summary>
    public static bool EvaluateOneDragonPageSnapshot(OneDragonPageProbe probe)
    {
        if (probe.IsSchedulerPage) return false;
        // 传统 OneDragonFlowPage 拥有 AddTaskGroupButton（0.66 / 0.67 旧页强锚点）
        if (probe.HasAddTaskGroupButton) return true;
        // 若当前选中「新一条龙」或页面命中 PuloniaOneDragonPage 独有特征且无旧页 AddTaskGroupButton，严格判否防误点！
        if (probe.NewOneDragonNavSelected || probe.HasPuloniaExclusiveFeature) return false;
        // 仅有「任务列表」不足以通过，必须结合旧页独有特征或（配置下拉框 + 命中合法启动按钮）
        if (probe.HasLegacyOneDragonFeature) return true;
        if (probe.HasConfigComboBox && probe.HasMatchedStartButton) return true;
        return false;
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

    private static bool IsNavItemSelected(AutomationElement root, string[] names)
    {
        var el = FindFastByExactName(root, names);
        if (el == null) return false;
        try
        {
            var cur = el;
            for (int hop = 0; hop < 5 && cur != null; hop++)
            {
                if (cur.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object sp) && sp is SelectionItemPattern sel)
                {
                    return sel.Current.IsSelected;
                }
                cur = TreeWalker.RawViewWalker.GetParent(cur);
            }
        }
        catch { }
        return false;
    }

    private static bool IsOnOneDragonPage(AutomationElement root)
    {
        try
        {
            bool isSched = IsOnSchedulerPage(root);
            if (isSched) return false;

            bool hasAddGroupBtn = FindByAutomationId(root, "AddTaskGroupButton") != null;
            bool hasTaskList = FindFastByExactName(root, new[] { "任务列表", "Task List" }) != null;
            bool newNavSelected = IsNavItemSelected(root, new[] { "新一条龙", "New OneDragon", "Pulonia" });
            bool hasPuloniaExclusive =
                FindFastByExactName(root, new[] { "新一条龙（测试）", "新一条龙(测试)", "任务流程编排", "PuloniaOneDragonPage" }) != null ||
                FindByAutomationId(root, "PuloniaOneDragonPage") != null;

            bool hasLegacyFeature =
                FindFastByExactName(root, new[] { "新增配置", "一条龙配置", "领取每日委托奖励", "合成浓缩树脂", "开始一条龙", "运行一条龙", "一键启动" }) != null;

            bool hasCombo = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox)) != null;
            var (hitBtn, _) = FindOneDragonStartButton(root);

            var probe = new OneDragonPageProbe(
                IsSchedulerPage: isSched,
                HasAddTaskGroupButton: hasAddGroupBtn,
                HasTaskListText: hasTaskList,
                HasLegacyOneDragonFeature: hasLegacyFeature,
                HasConfigComboBox: hasCombo,
                HasMatchedStartButton: hitBtn != null,
                NewOneDragonNavSelected: newNavSelected,
                HasPuloniaExclusiveFeature: hasPuloniaExclusive);

            return EvaluateOneDragonPageSnapshot(probe);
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

                // C01 防护：0.67.0 SoloTaskButton 可能显示「管理」等非运行态，绝不能误点！
                if (lbl is "管理" or "Manage" || lbl.Contains("管理", StringComparison.Ordinal))
                {
                    trace.AppendLine($"  -> Skipping non-start OneDragon button state '{lbl}' ({matchReason})");
                    Thread.Sleep(220);
                    continue;
                }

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
    /// 4 级全版本一条龙启动按钮定位器（支持官方 0.66/0.67 旧页及负 X 左侧副屏）
    /// </summary>
    private static (AutomationElement? Button, string Reason) FindOneDragonStartButton(AutomationElement root)
    {
        try
        {
            Rect winRect = Rect.Empty;
            try { winRect = root.Current.BoundingRectangle; } catch { }
            double winLeft = winRect.IsEmpty || double.IsInfinity(winRect.Left) ? double.NaN : winRect.Left;
            double? winWidth = winRect.IsEmpty || double.IsInfinity(winRect.Width) || winRect.Width <= 0 ? null : winRect.Width;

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
                    double.IsNaN(winLeft) ? 0 : winLeft,
                    taskListRect.IsEmpty ? (double?)null : taskListRect.Left,
                    taskListRect.IsEmpty ? (double?)null : taskListRect.Top + taskListRect.Height / 2.0,
                    addBtnRect.IsEmpty ? (double?)null : addBtnRect.Left,
                    out string hReason,
                    winWidth);
                if (headerHit >= 0 && headerHit < headerBtns.Count)
                {
                    return (headerBtns[headerHit], $"L1a:{hReason}");
                }
            }

            // L1b + L2 全树扫描（保留无字纯图标按钮参与几何锚点匹配）
            var allBtns = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            var allCands = BuildButtonCandidates(allBtns, taskListParent);
            int hitIdx = SelectOneDragonStartButtonIndex(
                allCands,
                double.IsNaN(winLeft) ? 0 : winLeft,
                taskListRect.IsEmpty ? (double?)null : taskListRect.Left,
                taskListRect.IsEmpty ? (double?)null : taskListRect.Top + taskListRect.Height / 2.0,
                addBtnRect.IsEmpty ? (double?)null : addBtnRect.Left,
                out string reason,
                winWidth);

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

    private static List<OneDragonButtonCandidate> BuildButtonCandidates(AutomationElementCollection btns, AutomationElement? taskListParent)
    {
        var list = new List<OneDragonButtonCandidate>(btns.Count);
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
                bool invalidRect = r.IsEmpty || double.IsInfinity(r.Left) || double.IsNaN(r.Left) || double.IsInfinity(r.Top) || double.IsNaN(r.Top);
                list.Add(new OneDragonButtonCandidate(
                    i,
                    ExtractButtonLabel(b),
                    b.Current.AutomationId ?? string.Empty,
                    invalidRect ? double.NaN : r.Left,
                    invalidRect ? double.NaN : r.Top,
                    invalidRect ? 0 : r.Width,
                    invalidRect ? 0 : r.Height,
                    b.Current.IsEnabled,
                    b.Current.IsOffscreen,
                    sameParent));
            }
            catch { }
        }
        return list;
    }

    /// <summary>
    /// 兼容旧签名入口（自动转发至支持负 X 左侧副屏与可选窗口宽度的增强实现）
    /// </summary>
    public static int SelectOneDragonStartButtonIndex(
        IReadOnlyList<OneDragonButtonCandidate> candidates,
        double windowLeft,
        double? taskListLabelLeft,
        double? taskListLabelCenterY,
        double? addTaskGroupBtnLeft,
        out string matchedReason) =>
        SelectOneDragonStartButtonIndex(candidates, windowLeft, taskListLabelLeft, taskListLabelCenterY, addTaskGroupBtnLeft, out matchedReason, windowWidth: null);

    /// <summary>
    /// 纯算法核心（C01 + C02）：支持负 X 左侧副屏坐标、同父锚点同行与右侧约束、过滤 0.67.0 SoloTaskButton「管理」态与左侧导航栏「启动」。
    /// </summary>
    public static int SelectOneDragonStartButtonIndex(
        IReadOnlyList<OneDragonButtonCandidate> candidates,
        double windowLeft,
        double? taskListLabelLeft,
        double? taskListLabelCenterY,
        double? addTaskGroupBtnLeft,
        out string matchedReason,
        double? windowWidth)
    {
        matchedReason = string.Empty;
        if (candidates == null || candidates.Count == 0) return -1;

        string[] hardExcludes = { "启动停止", "添加", "新增", "新建", "删除", "保存", "连续执行", "取消", "导入", "导出", "打开", "刷新", "编辑", "复制", "重命名", "设置", "管理", "Manage", "配置" };

        static bool IsExcludedBtn(OneDragonButtonCandidate c, string[] excludes)
        {
            if (string.Equals(c.AutomationId, "AddTaskGroupButton", StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrWhiteSpace(c.Label) && excludes.Any(ex => c.Label.Contains(ex, StringComparison.OrdinalIgnoreCase))) return true;
            return false;
        }

        static bool HasValidGeometry(OneDragonButtonCandidate c, double winLeft, double? winWidth)
        {
            if (double.IsNaN(c.Left) || double.IsInfinity(c.Left) || double.IsNaN(c.Top) || double.IsInfinity(c.Top))
                return false;
            if (c.Width < 14 || c.Height < 14) return false;
            // C02 修复：彻底移除 c.Left >= 0 限制以支持负 X 左侧副屏；若已知窗口宽度则按相对窗口客户区校验！
            if (winWidth.HasValue && winWidth.Value > 0)
            {
                if (c.Left < winLeft - 12 || c.Left > winLeft + winWidth.Value + 12) return false;
            }
            return true;
        }

        // L1 几何锚点：同父容器或同水平行，且位于「任务列表」右侧、AddTaskGroupButton 左侧
        var anchorMatches = candidates
            .Where(c => !IsExcludedBtn(c, hardExcludes) && HasValidGeometry(c, windowLeft, windowWidth))
            .Where(c =>
            {
                if (c.IsSameParentAsTaskList)
                {
                    if (addTaskGroupBtnLeft.HasValue && c.Left >= addTaskGroupBtnLeft.Value - 2) return false;
                    // C02 修复：同父锚点同样验证位于「任务列表」标签右侧且大致同行，防止同容器内其他行/左侧按钮误中！
                    if (taskListLabelLeft.HasValue && c.Left < taskListLabelLeft.Value + 8) return false;
                    if (taskListLabelCenterY.HasValue)
                    {
                        double cy = c.Top + c.Height / 2.0;
                        if (Math.Abs(cy - taskListLabelCenterY.Value) > 36) return false;
                    }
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

        // L2 语义精准匹配（相对窗口左边界避开最左侧 195px 导航栏，支持负 X 左侧副屏）
        OneDragonButtonCandidate? best = null;
        double bestScore = -1;
        foreach (var c in candidates)
        {
            if (IsExcludedBtn(c, hardExcludes)) continue;
            if (string.IsNullOrWhiteSpace(c.Label) && string.IsNullOrWhiteSpace(c.AutomationId)) continue;
            if (c.Label is "停止" or "停止运行" or "Stop") continue;

            if (!double.IsNaN(c.Left) && !double.IsInfinity(c.Left))
            {
                double relLeft = c.Left - windowLeft;
                if (relLeft >= -8 && relLeft < 195 && c.Label is "启动" or "Start" or "Home")
                    continue;
            }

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
            var names = new List<string>();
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
            uint targetPid = 0;
            if (hwnd != IntPtr.Zero)
            {
                GetWindowThreadProcessId(hwnd, out targetPid);
                if (IsIconic(hwnd)) { ShowWindow(hwnd, SW_RESTORE); Thread.Sleep(180); }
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
            if (rect.IsEmpty || double.IsInfinity(rect.Left) || double.IsNaN(rect.Left) || rect.Width < 2 || rect.Height < 2)
                return false;

            int cx = (int)Math.Round(rect.Left + rect.Width / 2.0);
            int cy = (int)Math.Round(rect.Top + rect.Height / 2.0);

            // C02 修复：落点点击前校验该坐标处最顶层 UIA 元素确实归属目标进程（排除浮窗/通知弹窗遮挡）
            if (targetPid > 0)
            {
                try
                {
                    var hitEl = AutomationElement.FromPoint(new System.Windows.Point(cx, cy));
                    if (hitEl != null && hitEl.Current.ProcessId != (int)targetPid)
                    {
                        trace.AppendLine($"  -> ClickByCoords aborted: point ({cx},{cy}) occluded by PID={hitEl.Current.ProcessId} (expected {targetPid})");
                        return false;
                    }
                }
                catch { }
            }

            bool hasOrig = GetCursorPos(out POINT orig);
            if (!SetCursorPos(cx, cy))
            {
                trace.AppendLine($"  -> ClickByCoords aborted: SetCursorPos({cx},{cy}) returned false");
                return false;
            }
            Thread.Sleep(40);

            // C02 修复：鼠标落位后、发点击前再次校验目标窗仍在前台，杜绝抢焦瞬间误点异窗
            if (hwnd != IntPtr.Zero && GetForegroundWindow() != hwnd)
            {
                trace.AppendLine($"  -> ClickByCoords aborted: foreground changed before SendInput");
                if (hasOrig) SetCursorPos(orig.X, orig.Y);
                return false;
            }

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
}
