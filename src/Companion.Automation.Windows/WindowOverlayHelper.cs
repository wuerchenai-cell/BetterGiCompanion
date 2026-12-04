using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Companion.Core.Diagnostics;
using Companion.Core.StateMachine;

namespace Companion.Automation.Windows;

/// <summary>
/// 宿主窗口定位快照（完整支持 BetterGI 桌面分身精确 RDP 子画面定位 + 像素级遮挡判断！）
/// </summary>
public sealed class OverlayTargetInfo
{
    public bool IsFound { get; init; }
    public IntPtr MainHwnd { get; init; }
    public bool IsCloneWindow { get; init; }
    public bool IsGameSurface { get; init; }
    public bool IsMinimized { get; init; }
    public bool ShouldBeVisible { get; init; }
    public int LeftPx { get; init; }
    public int TopPx { get; init; }
    public int WidthPx { get; init; }
    public int HeightPx { get; init; }
}

/// <summary>
/// Windows 底层窗口 Z 序同级寄生、遮挡避让、无焦点光标拖拽、热键派发、安全关游戏、截屏与电源操作隔离封装
/// </summary>
public static class WindowOverlayHelper
{
    public const int WM_HOTKEY = 0x0312;
    public const int GLOBAL_TOGGLE_HOTKEY_ID = 0xB611;

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_APPWINDOW = 0x00040000;
    private const long WS_EX_TOPMOST = 0x00000008;
    private const uint GW_HWNDPREV = 3;
    private const uint GA_ROOT = 2;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_OEM_3 = 0xC0;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_TOP = IntPtr.Zero;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint MAPVK_VK_TO_VSC = 0;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool EnableWindow(IntPtr hWnd, bool bEnable);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint uCode, uint uMapType);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; public int Width => Right - Left; public int Height => Bottom - Top; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion U; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public KEYBDINPUT ki; [FieldOffset(0)] public MOUSEINPUT mi; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    public static bool TryGetCursorPos(out int x, out int y)
    {
        if (GetCursorPos(out var pt)) { x = pt.X; y = pt.Y; return true; }
        x = 0; y = 0; return false;
    }

    public static void ConfigureNativeOverlayStyle(IntPtr hwnd, bool noActivate = true)
    {
        if (hwnd == IntPtr.Zero) return;
        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        ex &= ~WS_EX_APPWINDOW;
        ex |= WS_EX_TOOLWINDOW;
        if (noActivate) ex |= WS_EX_NOACTIVATE;
        else ex &= ~WS_EX_NOACTIVATE;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex));
    }

    public static bool RegisterGlobalToggleHotkey(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && RegisterHotKey(hwnd, GLOBAL_TOGGLE_HOTKEY_ID, MOD_ALT | MOD_NOREPEAT, VK_OEM_3);

    public static void UnregisterGlobalToggleHotkey(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero) try { UnregisterHotKey(hwnd, GLOBAL_TOGGLE_HOTKEY_ID); } catch { }
    }

    /// <summary>
    /// 黄金级 Z 序紧贴寄生（根治长期运行/最大化桌面分身下浮窗被压到背后的 Win32 GW_HWNDPREV 大坑！）：
    /// 1. 当作为角落迷你悬浮球，或游戏/桌面分身正是当前前台窗口时，直接 HWND_TOPMOST 置顶（配 WS_EX_NOACTIVATE 绝不抢焦点），100% 不被最大化游戏或 RDP 画布盖住！
    /// 2. 当游戏可见但非前台（如分屏并排）时，跳过所有 Topmost 与不可见幽灵窗，精准插在游戏正上方第一个同层可见窗之后，绝不遮挡旁边的浏览器/聊天窗！
    /// </summary>
    public static void SyncZOrderAboveTarget(IntPtr selfHwnd, IntPtr targetHwnd, bool forceTopmostForMiniOrb = false)
    {
        if (selfHwnd == IntPtr.Zero || !IsWindow(selfHwnd)) return;

        if (forceTopmostForMiniOrb)
        {
            SetWindowPos(selfHwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            return;
        }

        if (targetHwnd == IntPtr.Zero || !IsWindow(targetHwnd))
        {
            long selfEx = GetWindowLongPtr(selfHwnd, GWL_EXSTYLE).ToInt64();
            if ((selfEx & WS_EX_TOPMOST) != 0)
            {
                SetWindowPos(selfHwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            return;
        }

        bool targetIsTopmost = (GetWindowLongPtr(targetHwnd, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) != 0;
        IntPtr fg = GetForegroundWindow();
        bool targetIsForeground = fg == targetHwnd ||
                                  fg == selfHwnd ||
                                  IsWindowBelongsToProcess(fg, "BetterGI") ||
                                  IsWindowBelongsToProcess(fg, "YuanShen") ||
                                  IsWindowBelongsToProcess(fg, "GenshinImpact");

        // 游戏/桌面分身正处于前台（或本身置顶）时直接 Topmost，彻底杜绝全屏/最大化 RDP 画布重绘把浮窗压到底下看不见！
        if (targetIsTopmost || targetIsForeground)
        {
            SetWindowPos(selfHwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            return;
        }

        long curSelfEx = GetWindowLongPtr(selfHwnd, GWL_EXSTYLE).ToInt64();
        if ((curSelfEx & WS_EX_TOPMOST) != 0)
        {
            SetWindowPos(selfHwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        // 向上遍历跳过所有 Topmost 窗口与不可见幽灵窗，找到真正同层的上一个非 Topmost 可见窗！
        IntPtr prev = GetWindow(targetHwnd, GW_HWNDPREV);
        IntPtr safeInsertAfter = HWND_TOP;
        int guard = 0;
        while (prev != IntPtr.Zero && guard++ < 64)
        {
            if (prev == selfHwnd) return; // 已紧贴在目标正上方，无需重复抖动
            bool prevIsTopmost = (GetWindowLongPtr(prev, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) != 0;
            if (!prevIsTopmost && IsWindowVisible(prev))
            {
                safeInsertAfter = prev;
                break;
            }
            prev = GetWindow(prev, GW_HWNDPREV);
        }

        SetWindowPos(selfHwnd, safeInsertAfter, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public static void RestoreAndFocusTargetWindow(IntPtr targetHwnd)
    {
        if (targetHwnd == IntPtr.Zero || !IsWindow(targetHwnd)) return;
        if (IsIconic(targetHwnd)) ShowWindow(targetHwnd, 9); // SW_RESTORE
        SetForegroundWindow(targetHwnd);
    }

    public static IntPtr FindDesktopCloneWindow()
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            var sb = new StringBuilder(256);
            if (GetWindowText(h, sb, sb.Capacity) > 0)
            {
                string t = sb.ToString();
                if (t.Contains("BetterGI 桌面分身", StringComparison.OrdinalIgnoreCase) ||
                    t.Contains("桌面分身", StringComparison.OrdinalIgnoreCase))
                {
                    if (IsIconic(h) || (GetWindowRect(h, out var wr) && wr.Width >= 320 && wr.Height >= 220))
                    {
                        found = h;
                        return false;
                    }
                }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// 精准定位宿主画面窗口（桌面分身 RDP 子画布 / 本地原神 / 可选 BGI 主窗），含像素级遮挡判断！
    /// 仅当子会话真实活跃运行 BetterGI/原神时，才把「桌面分身」窗口当作游戏画面吸附，避免黑屏「桌面分身尚未启动」空壳窗抢占主桌面原神或打断无游戏展开态！
    /// </summary>
    public static OverlayTargetInfo DetectTargetWindow(IntPtr selfHwnd, bool includeBgiMainWindow)
    {
        // 1. 锁定「BetterGI 桌面分身」的实际 RDP 游戏视频画布区：
        // 只要子会话活跃，或桌面分身窗口内真实存在可见的大面积 RDP 子画布控件（排除“桌面分身尚未启动”空壳黑屏窗！），即稳定吸附！
        bool hasActiveChild = ChildSessionLauncher.TryGetActiveChildSessionId(false, out _);
        IntPtr cloneCand = FindDesktopCloneWindow();
        IntPtr clone = (cloneCand != IntPtr.Zero && (hasActiveChild || HasVisibleRdpCanvasChild(cloneCand)))
            ? cloneCand
            : IntPtr.Zero;
        if (clone != IntPtr.Zero)
        {
            bool iconic = IsIconic(clone);
            if (!iconic && TryGetClientScreenRect(clone, out var clientRect) && clientRect.Width >= 200 && clientRect.Height >= 150)
            {
                var surface = FindBestRdpChildRect(clone, clientRect);
                bool uncovered = !IsTargetFullyCovered(clone, selfHwnd, surface);
                return new OverlayTargetInfo
                {
                    IsFound = true, MainHwnd = clone, IsCloneWindow = true, IsGameSurface = true,
                    IsMinimized = false, ShouldBeVisible = uncovered,
                    LeftPx = surface.Left, TopPx = surface.Top, WidthPx = surface.Width, HeightPx = surface.Height
                };
            }
            return new OverlayTargetInfo
            {
                IsFound = true, MainHwnd = clone, IsCloneWindow = true, IsGameSurface = true,
                IsMinimized = iconic, ShouldBeVisible = false
            };
        }

        // 2. 其次锁定当前会话内的本地原神窗口
        int curSid = Process.GetCurrentProcess().SessionId;
        foreach (string pn in new[] { "YuanShen", "GenshinImpact" })
        {
            var procs = Process.GetProcessesByName(pn);
            try
            {
                foreach (var p in procs)
                {
                    if (p.SessionId != curSid) continue;
                    IntPtr h = p.MainWindowHandle;
                    if (h != IntPtr.Zero && h != selfHwnd && IsWindowVisible(h))
                    {
                        bool iconic = IsIconic(h);
                        if (!iconic && TryGetClientScreenRect(h, out var r) && r.Width >= 200 && r.Height >= 150)
                        {
                            bool uncovered = !IsTargetFullyCovered(h, selfHwnd, r);
                            return new OverlayTargetInfo
                            {
                                IsFound = true, MainHwnd = h, IsCloneWindow = false, IsGameSurface = true,
                                IsMinimized = false, ShouldBeVisible = uncovered,
                                LeftPx = r.Left, TopPx = r.Top, WidthPx = r.Width, HeightPx = r.Height
                            };
                        }
                        return new OverlayTargetInfo
                        {
                            IsFound = true, MainHwnd = h, IsCloneWindow = false, IsGameSurface = true,
                            IsMinimized = iconic, ShouldBeVisible = false
                        };
                    }
                }
            }
            finally { foreach (var p in procs) p.Dispose(); }
        }

        // 3. 可选锁定 BetterGI 主窗
        if (includeBgiMainWindow)
        {
            var procs = Process.GetProcessesByName("BetterGI");
            try
            {
                foreach (var p in procs)
                {
                    if (p.SessionId != curSid) continue;
                    IntPtr h = p.MainWindowHandle;
                    if (h != IntPtr.Zero && h != selfHwnd && IsWindowVisible(h))
                    {
                        bool iconic = IsIconic(h);
                        if (!iconic && TryGetClientScreenRect(h, out var r) && r.Width >= 200 && r.Height >= 150)
                        {
                            bool uncovered = !IsTargetFullyCovered(h, selfHwnd, r);
                            return new OverlayTargetInfo
                            {
                                IsFound = true, MainHwnd = h, IsCloneWindow = false, IsGameSurface = false,
                                IsMinimized = false, ShouldBeVisible = uncovered,
                                LeftPx = r.Left, TopPx = r.Top, WidthPx = r.Width, HeightPx = r.Height
                            };
                        }
                        return new OverlayTargetInfo
                        {
                            IsFound = true, MainHwnd = h, IsCloneWindow = false, IsGameSurface = false,
                            IsMinimized = iconic, ShouldBeVisible = false
                        };
                    }
                }
            }
            finally { foreach (var p in procs) p.Dispose(); }
        }

        return new OverlayTargetInfo { IsFound = false, ShouldBeVisible = false };
    }

    private static bool HasVisibleRdpCanvasChild(IntPtr cloneHwnd)
    {
        if (cloneHwnd == IntPtr.Zero || IsIconic(cloneHwnd)) return false;
        if (!TryGetClientScreenRect(cloneHwnd, out var clientRect) || clientRect.Width < 300 || clientRect.Height < 200)
            return false;

        bool found = false;
        EnumChildWindows(cloneHwnd, (child, _) =>
        {
            if (!IsWindowVisible(child) || !GetWindowRect(child, out var r)) return true;
            if (r.Width >= clientRect.Width * 0.65 && r.Height >= clientRect.Height * 0.65)
            {
                found = true;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static RECT FindBestRdpChildRect(IntPtr cloneHwnd, RECT clientFallback)
    {
        RECT best = default;
        long bestArea = 0;
        EnumChildWindows(cloneHwnd, (child, _) =>
        {
            if (!IsWindowVisible(child) || !GetWindowRect(child, out var r)) return true;
            if (r.Width < clientFallback.Width * 0.65 || r.Height < clientFallback.Height * 0.65) return true;
            long area = (long)r.Width * r.Height + (r.Top > clientFallback.Top + 10 ? 10_000_000 : 0);
            if (area > bestArea) { bestArea = area; best = r; }
            return true;
        }, IntPtr.Zero);
        if (bestArea > 0) return best;

        int barSkip = Math.Min(40, clientFallback.Height / 10);
        return new RECT { Left = clientFallback.Left, Top = clientFallback.Top + barSkip, Right = clientFallback.Right, Bottom = clientFallback.Bottom };
    }

    private static bool TryGetClientScreenRect(IntPtr hwnd, out RECT rect)
    {
        rect = default;
        if (!IsWindow(hwnd) || !GetClientRect(hwnd, out var cr)) return false;
        var pt = new POINT { X = cr.Left, Y = cr.Top };
        if (!ClientToScreen(hwnd, ref pt)) return false;
        rect = new RECT { Left = pt.X, Top = pt.Y, Right = pt.X + cr.Width, Bottom = pt.Y + cr.Height };
        return true;
    }

    private static bool IsTargetFullyCovered(IntPtr targetHwnd, IntPtr selfHwnd, RECT surface)
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == targetHwnd || fg == selfHwnd || IsWindowBelongsToProcess(fg, "BetterGI")) return false;

        var samples = new[]
        {
            new POINT { X = surface.Left + Math.Max(40, surface.Width / 8), Y = surface.Top + (int)(surface.Height * 0.72) },
            new POINT { X = surface.Left + surface.Width / 2, Y = surface.Top + surface.Height / 2 }
        };
        foreach (var pt in samples)
        {
            IntPtr hit = WindowFromPoint(pt);
            if (hit == IntPtr.Zero) continue;
            IntPtr root = GetAncestor(hit, GA_ROOT);
            if (root == IntPtr.Zero) root = hit;
            if (root == targetHwnd || root == selfHwnd ||
                IsWindowBelongsToProcess(root, "BetterGI") ||
                IsWindowBelongsToProcess(root, "YuanShen") ||
                IsWindowBelongsToProcess(root, "GenshinImpact"))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsWindowBelongsToProcess(IntPtr hwnd, string procName)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return false;
            using var p = Process.GetProcessById((int)pid);
            return string.Equals(p.ProcessName, procName, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// 纯逻辑热键路由决策（供生产发送与自动化单测共用）：
    /// 仅当 isChildSession 为真（子会话内真实运行 BetterGI/原神）时才允许把桌面分身壳窗作为热键聚焦目标，
    /// 彻底杜绝桌面上开着「桌面分身尚未启动」空壳窗时劫持主桌面 F10/F9 热键！
    /// </summary>
    public static (bool UseCloneWindow, bool NeedFocusTarget) ResolveHotkeyRouting(bool isChildSession, bool hasCloneWindow, string hotkeyType)
    {
        bool useClone = isChildSession && hasCloneWindow;
        bool isGlobalRegister = string.Equals(hotkeyType, "GlobalRegister", StringComparison.OrdinalIgnoreCase);
        bool needFocus = useClone || isChildSession || !isGlobalRegister;
        return (useClone, needFocus);
    }

    /// <summary>
    /// 高可靠热键透传（完整恢复并加固桌面分身 Input Capture Window 精准聚焦 + 组合键 + 55ms 按键驻留 + 140ms 焦点安全还原）
    /// </summary>
    public static async Task<OperationResult> SendBgiHotkeyAsync(string hotkey, string hotkeyType, bool isChildSession, IntPtr selfHudHwnd)
    {
        if (!TryParseHotkeyChord(hotkey, out var modifiers, out ushort mainVk))
            return OperationResult.Fail($"无法识别的热键格式：{hotkey}", "HOTKEY_INVALID");

        IntPtr prevForeground = GetForegroundWindow();
        // 关键防劫持修复：仅当确认处于活跃桌面分身会话（isChildSession=true）时才查找分身窗；主桌面模式严禁被「桌面分身尚未启动」空壳窗劫持！
        IntPtr rawCloneHwnd = isChildSession ? FindDesktopCloneWindow() : IntPtr.Zero;
        var (useCloneWindow, needFocusTarget) = ResolveHotkeyRouting(isChildSession, rawCloneHwnd != IntPtr.Zero, hotkeyType);
        IntPtr cloneHwnd = useCloneWindow ? rawCloneHwnd : IntPtr.Zero;
        IntPtr targetHwnd = cloneHwnd != IntPtr.Zero ? cloneHwnd : FindVisibleGenshinOrBgiWindow();

        // 若已知处于桌面分身模式但分身壳窗已隐藏且本会话没有可见原神，明确告知失败而非假装成功
        if (isChildSession && cloneHwnd == IntPtr.Zero && FindVisibleProcessMainWindow("YuanShen", "GenshinImpact") == IntPtr.Zero)
        {
            return OperationResult.Fail("当前桌面分身窗口已隐藏，跨会话按键无法送达；请从托盘打开「桌面分身」窗口后再试。", "CLONE_HIDDEN");
        }

        IntPtr rdpInputHwnd = cloneHwnd != IntPtr.Zero ? FindRdpInputWindow(cloneHwnd) : IntPtr.Zero;
        bool wasRdpDisabled = rdpInputHwnd != IntPtr.Zero && !IsWindowEnabled(rdpInputHwnd);
        bool sendOk;

        try
        {
            if (needFocusTarget && targetHwnd != IntPtr.Zero)
            {
                if (IsIconic(targetHwnd))
                {
                    ShowWindow(targetHwnd, 9); // SW_RESTORE
                }
                ForceForeground(targetHwnd);

                if (rdpInputHwnd != IntPtr.Zero)
                {
                    if (wasRdpDisabled) EnableWindow(rdpInputHwnd, true);
                    ForceChildFocus(rdpInputHwnd);
                }

                await Task.Delay(95).ConfigureAwait(false);
            }

            sendOk = await SendKeyChordAsync(modifiers, mainVk).ConfigureAwait(false);

            // V2-Bug-08 修复：必须在重新禁用 Input Capture Window 之前留足 140ms 确保 RDP 转发完按键帧！
            if (rdpInputHwnd != IntPtr.Zero && wasRdpDisabled)
            {
                await Task.Delay(140).ConfigureAwait(false);
            }
        }
        finally
        {
            if (wasRdpDisabled && rdpInputHwnd != IntPtr.Zero)
            {
                EnableWindow(rdpInputHwnd, false);
            }
        }

        // 留足时间确保目标线程消费完热键后再优雅归还用户前台焦点
        if (needFocusTarget && prevForeground != IntPtr.Zero &&
            prevForeground != selfHudHwnd && prevForeground != targetHwnd &&
            IsWindowVisible(prevForeground))
        {
            if (!(rdpInputHwnd != IntPtr.Zero && wasRdpDisabled))
            {
                await Task.Delay(140).ConfigureAwait(false);
            }
            ForceForeground(prevForeground);
        }

        string modeDesc = cloneHwnd != IntPtr.Zero ? "桌面分身" : "本地模式";
        return sendOk
            ? OperationResult.Success($"已发送热键 {hotkey} ({modeDesc})")
            : OperationResult.Fail($"SendInput 发送 {hotkey} 失败 (Win32={Marshal.GetLastWin32Error()})", "HOTKEY_SEND_FAIL");
    }

    private static IntPtr FindVisibleProcessMainWindow(params string[] procNames)
    {
        int curSid = Process.GetCurrentProcess().SessionId;
        foreach (string pn in procNames)
        {
            var procs = Process.GetProcessesByName(pn);
            try
            {
                foreach (var p in procs)
                {
                    if (p.SessionId == curSid && p.MainWindowHandle != IntPtr.Zero && IsWindowVisible(p.MainWindowHandle))
                        return p.MainWindowHandle;
                }
            }
            catch { }
            finally { foreach (var p in procs) p.Dispose(); }
        }
        return IntPtr.Zero;
    }

    private static IntPtr FindVisibleGenshinOrBgiWindow() =>
        FindVisibleProcessMainWindow("YuanShen", "GenshinImpact", "BetterGI");

    private static IntPtr FindRdpInputWindow(IntPtr cloneHwnd)
    {
        IntPtr found = IntPtr.Zero;
        EnumChildWindows(cloneHwnd, (child, _) =>
        {
            var sb = new StringBuilder(128);
            GetWindowText(child, sb, sb.Capacity);
            if (string.Equals(sb.ToString(), "Input Capture Window", StringComparison.Ordinal))
            {
                found = child;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static void ForceChildFocus(IntPtr childHwnd)
    {
        uint curThread = GetCurrentThreadId();
        uint targetThread = GetWindowThreadProcessId(childHwnd, out _);
        bool attached = targetThread != 0 && targetThread != curThread && AttachThreadInput(curThread, targetThread, true);
        try { SetFocus(childHwnd); }
        finally { if (attached) AttachThreadInput(curThread, targetThread, false); }
    }

    private static void ForceForeground(IntPtr hWnd)
    {
        IntPtr curFg = GetForegroundWindow();
        if (curFg == hWnd) return;

        uint curThread = GetCurrentThreadId();
        uint fgThread = curFg != IntPtr.Zero ? GetWindowThreadProcessId(curFg, out _) : 0;
        uint targetThread = GetWindowThreadProcessId(hWnd, out _);

        bool attachedFg = fgThread != 0 && fgThread != curThread && AttachThreadInput(curThread, fgThread, true);
        bool attachedTarget = targetThread != 0 && targetThread != curThread && targetThread != fgThread && AttachThreadInput(curThread, targetThread, true);
        try { SetForegroundWindow(hWnd); }
        finally
        {
            if (attachedTarget) AttachThreadInput(curThread, targetThread, false);
            if (attachedFg) AttachThreadInput(curThread, fgThread, false);
        }
    }

    private static async Task<bool> SendKeyChordAsync(List<ushort> modifiers, ushort mainVk)
    {
        var downInputs = new List<INPUT>(modifiers.Count + 1);
        foreach (ushort mod in modifiers) downInputs.Add(BuildKeyInput(mod, isUp: false));
        downInputs.Add(BuildKeyInput(mainVk, isUp: false));

        uint sentDown = SendInput((uint)downInputs.Count, downInputs.ToArray(), Marshal.SizeOf<INPUT>());
        await Task.Delay(55).ConfigureAwait(false);

        var upInputs = new List<INPUT>(modifiers.Count + 1) { BuildKeyInput(mainVk, isUp: true) };
        for (int i = modifiers.Count - 1; i >= 0; i--) upInputs.Add(BuildKeyInput(modifiers[i], isUp: true));
        uint sentUp = SendInput((uint)upInputs.Count, upInputs.ToArray(), Marshal.SizeOf<INPUT>());
        return sentDown > 0 && sentUp > 0;
    }

    private static INPUT BuildKeyInput(ushort vk, bool isUp)
    {
        ushort scan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC);
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = isUp ? KEYEVENTF_KEYUP : 0 }
            }
        };
    }

    public static bool TryParseHotkeyChord(string hotkeyText, out List<ushort> modifiers, out ushort mainVk)
    {
        modifiers = new List<ushort>();
        mainVk = 0;
        if (string.IsNullOrWhiteSpace(hotkeyText)) return false;

        var parts = hotkeyText.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string raw in parts)
        {
            string token = raw.ToUpperInvariant();
            switch (token)
            {
                case "CTRL": case "CONTROL": modifiers.Add(0x11); break;
                case "ALT": modifiers.Add(0x12); break;
                case "SHIFT": modifiers.Add(0x10); break;
                case "WIN": modifiers.Add(0x5B); break;
                default:
                    if (!TryParseVirtualKey(token, out mainVk)) return false;
                    break;
            }
        }
        return mainVk != 0;
    }

    /// <summary>
    /// 纯逻辑筛选目标会话/PID 归属的游戏进程（E07 修复：绝不对全机无差别关闭，避免跨会话强杀其他桌面的原神）。
    /// </summary>
    public static (IReadOnlyList<int> MatchedPids, string? AbortReason) SelectScopedTargetPids(
        IReadOnlyList<(int Pid, int SessionId)> runningGameProcesses,
        int? targetSessionId,
        int? targetProcessId = null)
    {
        if (runningGameProcesses == null || runningGameProcesses.Count == 0)
            return (Array.Empty<int>(), null);

        if (targetProcessId.HasValue && targetProcessId.Value > 0)
        {
            var exact = runningGameProcesses.Where(p => p.Pid == targetProcessId.Value).ToList();
            if (exact.Count == 0) return (Array.Empty<int>(), null);
            if (targetSessionId.HasValue && exact[0].SessionId != targetSessionId.Value)
            {
                return (Array.Empty<int>(), $"目标 PID={targetProcessId.Value} 属于 Session {exact[0].SessionId}，与预期会话 {targetSessionId.Value} 不符，已中止停机。");
            }
            return (new[] { exact[0].Pid }, null);
        }

        if (!targetSessionId.HasValue || targetSessionId.Value < 0)
        {
            return (Array.Empty<int>(), "未确认目标游戏所属的 Windows 会话 ID，为防止误杀其他会话的游戏进程已中止换号。");
        }

        var inSession = runningGameProcesses.Where(p => p.SessionId == targetSessionId.Value).Select(p => p.Pid).Distinct().ToList();
        if (inSession.Count > 1)
        {
            return (Array.Empty<int>(), $"目标会话 Session {targetSessionId.Value} 同时存在 {inSession.Count} 个游戏进程（PID={string.Join(",", inSession)}）且未指定唯一 PID，为防误杀已中止。");
        }
        return (inSession, null);
    }

    public static Task<(bool HadGame, bool AllExited)> CloseGenshinProcessesSafelyAsync(int gracefulWaitMs = 3000) =>
        CloseScopedGenshinProcessesSafelyAsync(Process.GetCurrentProcess().SessionId, null, gracefulWaitMs)
            .ContinueWith(t => (t.Result.HadGame, t.Result.AllExited));

    public static async Task<(bool HadGame, bool AllExited, string? AbortReason)> CloseScopedGenshinProcessesSafelyAsync(
        int? targetSessionId,
        int? targetProcessId = null,
        int gracefulWaitMs = 3000)
    {
        var allProcs = new List<Process>();
        foreach (string n in new[] { "YuanShen", "GenshinImpact" }) allProcs.AddRange(Process.GetProcessesByName(n));
        if (allProcs.Count == 0) return (false, true, null);

        var targets = new List<Process>();
        try
        {
            var snapshots = new List<(int Pid, int SessionId)>(allProcs.Count);
            foreach (var p in allProcs)
            {
                try { snapshots.Add((p.Id, p.SessionId)); } catch { }
            }

            var (matchedPids, abortReason) = SelectScopedTargetPids(snapshots, targetSessionId, targetProcessId);
            if (!string.IsNullOrWhiteSpace(abortReason))
            {
                return (true, false, abortReason);
            }
            if (matchedPids.Count == 0)
            {
                return (false, true, null);
            }

            var pidSet = new HashSet<int>(matchedPids);
            foreach (var p in allProcs)
            {
                try
                {
                    if (pidSet.Contains(p.Id)) targets.Add(p);
                }
                catch { }
            }

            if (targets.Count == 0) return (false, true, null);

            foreach (var p in targets) try { p.CloseMainWindow(); } catch { }
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < gracefulWaitMs)
            {
                if (targets.All(p => { try { return p.HasExited; } catch { return true; } })) return (true, true, null);
                await Task.Delay(200).ConfigureAwait(false);
            }

            // 仅终止已校验归属的目标 PID 进程，绝不波及其他会话或全机进程
            foreach (var p in targets) try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            sw.Restart();
            while (sw.ElapsedMilliseconds < 4000)
            {
                if (targets.All(p => { try { return p.HasExited; } catch { return true; } })) return (true, true, null);
                await Task.Delay(200).ConfigureAwait(false);
            }
            return (true, false, $"目标会话 (Session={targetSessionId}) 内的游戏进程未能在超时内退出");
        }
        finally
        {
            foreach (var p in allProcs) p.Dispose();
        }
    }

    public static OperationResult ExecutePowerAction(PostCompletionPowerAction action)
    {
        try
        {
            if (action == PostCompletionPowerAction.Hibernate)
            {
                Process.Start(new ProcessStartInfo("shutdown.exe", "/h") { CreateNoWindow = true, UseShellExecute = false });
                return OperationResult.Success("已触发系统休眠");
            }
            if (action == PostCompletionPowerAction.Shutdown)
            {
                Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 5") { CreateNoWindow = true, UseShellExecute = false });
                return OperationResult.Success("已触发 5 秒后自动关机");
            }
            return OperationResult.Success("无电源动作");
        }
        catch (Exception ex) { return OperationResult.Fail($"执行电源动作失败：{ex.Message}", "POWER_ERR"); }
    }

    public static (byte[]? JpegBytes, string Caption) CaptureTargetJpeg(OverlayTargetInfo target, bool maskUidRegion = true)
    {
        try
        {
            Bitmap? bmp = null;
            string caption = "实时桌面截屏";
            if (target.IsFound && target.ShouldBeVisible && target.WidthPx > 100 && target.HeightPx > 100)
            {
                bmp = new Bitmap(target.WidthPx, target.HeightPx, PixelFormat.Format32bppArgb);
                using var g = Graphics.FromImage(bmp);
                IntPtr hdc = g.GetHdc();
                bool ok = PrintWindow(target.MainHwnd, hdc, 2);
                g.ReleaseHdc(hdc);
                if (!ok) g.CopyFromScreen(target.LeftPx, target.TopPx, 0, 0, new Size(target.WidthPx, target.HeightPx));
                caption = target.IsCloneWindow ? "桌面分身实时画面" : "原神游戏实时画面";
            }
            else
            {
                var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
                bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
                using var g = Graphics.FromImage(bmp);
                g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size);
            }

            using (bmp)
            {
                // E04/E09：默认遮挡右下角游戏 UID 水印区域，防止外发截图泄露账号标识
                if (maskUidRegion && bmp.Width >= 320 && bmp.Height >= 200)
                {
                    using var mg = Graphics.FromImage(bmp);
                    int maskW = Math.Max(140, (int)(bmp.Width * 0.17));
                    int maskH = Math.Max(24, (int)(bmp.Height * 0.045));
                    var rect = new Rectangle(bmp.Width - maskW, bmp.Height - maskH, maskW, maskH);
                    using var brush = new SolidBrush(Color.FromArgb(235, 16, 18, 24));
                    mg.FillRectangle(brush, rect);
                    using var font = new Font("Segoe UI", Math.Max(9f, maskH * 0.42f), FontStyle.Bold, GraphicsUnit.Pixel);
                    using var textBrush = new SolidBrush(Color.FromArgb(180, 148, 163, 184));
                    var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    mg.DrawString("UID HIDDEN", font, textBrush, rect, sf);
                }

                using var ms = new MemoryStream();
                var encoder = ImageCodecInfo.GetImageDecoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
                if (encoder != null)
                {
                    using var ep = new EncoderParameters(1);
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 78L);
                    bmp.Save(ms, encoder, ep);
                }
                else bmp.Save(ms, ImageFormat.Jpeg);
                return (ms.ToArray(), caption);
            }
        }
        catch (Exception ex) { return (null, $"截屏失败：{ex.Message}"); }
    }

    private static bool TryParseVirtualKey(string keyName, out ushort vk)
    {
        vk = 0;
        if (string.IsNullOrWhiteSpace(keyName)) return false;
        string k = keyName.Trim().ToUpperInvariant();
        if (k.StartsWith("F") && int.TryParse(k[1..], out int fn) && fn >= 1 && fn <= 24) { vk = (ushort)(0x6F + fn); return true; }
        if (k.Length == 2 && k[0] == 'D' && char.IsDigit(k[1])) { vk = (ushort)k[1]; return true; }
        if (k.Length == 1 && char.IsAsciiLetterOrDigit(k[0])) { vk = (ushort)k[0]; return true; }
        vk = k switch
        {
            "PAUSE" or "BREAK" => 0x13,
            "ESC" or "ESCAPE" => 0x1B,
            "SPACE" => 0x20,
            "HOME" => 0x24,
            "END" => 0x23,
            "INSERT" => 0x2D,
            "DELETE" => 0x2E,
            "PAGEUP" or "PRIOR" => 0x21,
            "PAGEDOWN" or "NEXT" => 0x22,
            "OEM3" or "OEMTILDE" => 0xC0,
            "OEMMINUS" => 0xBD,
            "OEMPLUS" => 0xBB,
            "SCROLL" => 0x91,
            _ => (ushort)0
        };
        return vk != 0;
    }
}
