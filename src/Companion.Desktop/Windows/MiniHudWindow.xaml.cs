using System;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Companion.Automation.Windows;
using Companion.Core.Contracts;
using Companion.Desktop.ViewModels;
using Microsoft.Win32;

namespace Companion.Desktop.Windows;

/// <summary>
/// 三态实用浮窗宿主：
/// 1. 完整继承旧版 GetCursorPos + CaptureMouse 无焦点原生拖拽（在 WS_EX_NOACTIVATE 下 100% 丝滑可拖，并永久保存相对锚点比例/角落坐标！）；
/// 2. 完整继承 Win32 Z 序同级寄生 + 像素级窗口遮挡检测：游戏可见时紧贴游戏上方一层，切到其他软件/最小化时自动收缩为屏幕角落极小悬浮球，绝不横在屏幕中央碍事！
/// 3. 高度展开/收缩时锚定底边，展开面板优雅向上弹出、收起时原位不跳动！
/// </summary>
public partial class MiniHudWindow : Window
{
    private readonly MiniHudViewModel _vm;
    private readonly ISettingsStore _settings;
    private readonly DispatcherTimer _followTimer;

    private IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private bool _hotkeyRegistered;
    private bool _manuallyHidden;
    private bool _userExpandedWithoutGame;
    private OverlayTargetInfo _latestTarget = new();

    // 原生无焦点拖拽状态
    private bool _isDragging;
    private int _dragStartMouseX;
    private int _dragStartMouseY;
    private double _dragStartLeft;
    private double _dragStartTop;

    public IntPtr WindowHandle => _hwnd;

    public MiniHudWindow(MiniHudViewModel vm, ISettingsStore settings)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        _settings = settings;

        _followTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _followTimer.Tick += (_, _) => SafeFollowTick();

        SourceInitialized += OnSourceInitialized;
        SizeChanged += OnWindowSizeChanged;
        SystemEvents.DisplaySettingsChanged += OnSystemDisplayOrPowerChanged;
        SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MiniHudViewModel.IsExpanded) && _vm.IsExpanded)
            {
                PlayExpandSpringAnimation();
            }
        };
        Loaded += (_, _) =>
        {
            PositionDesktopCornerOrb();
            _followTimer.Start();
            SafeFollowTick();
        };
        Closed += (_, _) =>
        {
            _followTimer.Stop();
            SystemEvents.DisplaySettingsChanged -= OnSystemDisplayOrPowerChanged;
            SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
            if (_hotkeyRegistered && _hwnd != IntPtr.Zero)
                WindowOverlayHelper.UnregisterGlobalToggleHotkey(_hwnd);
            _hwndSource?.RemoveHook(WndProc);
        };
    }

    private void OnSystemDisplayOrPowerChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(SafeFollowTick);
    }

    private void OnSystemPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            Dispatcher.BeginInvoke(SafeFollowTick);
        }
    }

    private void SafeFollowTick()
    {
        try
        {
            OnFollowTick();
        }
        catch
        {
            // 长期运行防抖：单次 Win32/DPI/锁屏唤醒瞬时异常绝不中断 220ms 跟随定时器！
        }
    }

    public void RevealFromTrayOrHotkey()
    {
        _manuallyHidden = false;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible) Show();
        SafeFollowTick();
        if (_hwnd != IntPtr.Zero)
        {
            WindowOverlayHelper.SyncZOrderAboveTarget(_hwnd, _latestTarget.IsFound ? _latestTarget.MainHwnd : IntPtr.Zero, forceTopmostForMiniOrb: true);
        }
    }

    public void ToggleVisibilityByUser()
    {
        if (IsVisible)
        {
            _manuallyHidden = true;
            Hide();
        }
        else
        {
            RevealFromTrayOrHotkey();
        }
    }

    public void RestoreLinkedGameWindow()
    {
        if (_latestTarget.IsFound && _latestTarget.MainHwnd != IntPtr.Zero)
        {
            _userExpandedWithoutGame = false;
            WindowOverlayHelper.RestoreAndFocusTargetWindow(_latestTarget.MainHwnd);
        }
        else
        {
            // 无游戏窗口时点击悬浮球：锁定展开态防止 220ms 后的 OnFollowTick 立刻缩回悬浮球，方便查看今日数据与主控台入口！
            _userExpandedWithoutGame = true;
            _vm.EnterMiniOrbMode(false);
            _vm.IsExpanded = true;
            PositionDesktopCornerOrb();
            WindowOverlayHelper.SyncZOrderAboveTarget(_hwnd, IntPtr.Zero, forceTopmostForMiniOrb: true);
        }
    }

    public void ResetToDefaultBottomLeftAnchor()
    {
        var s = _settings.Current;
        s.AttachToTarget = true;
        s.GameAnchorLeftRatio = 0.0104;
        s.GameAnchorBottomRatio = 0.723;
        s.BgiAnchorLeftRatio = 0.016;
        s.BgiAnchorBottomRatio = 0.975;
        s.MiniOrbLeftDip = -1;
        s.MiniOrbTopDip = -1;
        _settings.Save();
        _vm.SyncSettingsToUi();
        OnFollowTick();
    }

    public void ApplySettingsNow()
    {
        if (_hwnd != IntPtr.Zero)
        {
            if (_settings.Current.EnableGlobalToggleHotkey && !_hotkeyRegistered)
                _hotkeyRegistered = WindowOverlayHelper.RegisterGlobalToggleHotkey(_hwnd);
            else if (!_settings.Current.EnableGlobalToggleHotkey && _hotkeyRegistered)
            {
                WindowOverlayHelper.UnregisterGlobalToggleHotkey(_hwnd);
                _hotkeyRegistered = false;
            }
        }
        _vm.SyncSettingsToUi();
        OnFollowTick();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        WindowOverlayHelper.ConfigureNativeOverlayStyle(_hwnd, noActivate: true);
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);
        if (_settings.Current.EnableGlobalToggleHotkey)
            _hotkeyRegistered = WindowOverlayHelper.RegisterGlobalToggleHotkey(_hwnd);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WindowOverlayHelper.WM_HOTKEY && wParam.ToInt32() == WindowOverlayHelper.GLOBAL_TOGGLE_HOTKEY_ID)
        {
            ToggleVisibilityByUser();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsVisible || _isDragging) return;
        if (_vm.IsMiniOrbMode)
        {
            PositionDesktopCornerOrb();
            return;
        }
        if (_settings.Current.AttachToTarget && _latestTarget.IsFound && _latestTarget.ShouldBeVisible)
        {
            AlignToGameTarget(_latestTarget);
        }
        else if (e.HeightChanged && e.PreviousSize.Height > 1)
        {
            // 向上弹出/向下收起时保持底边固定不跳动！
            Top -= e.NewSize.Height - e.PreviousSize.Height;
        }
    }

    private void OnFollowTick()
    {
        if (_isDragging || _manuallyHidden || _hwnd == IntPtr.Zero) return;

        // 长期运行自愈：若窗口被系统命令意外最小化或透明度归零，自动拉回正常态！
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (Opacity < 0.95) Opacity = 1.0;

        var s = _settings.Current;
        var target = WindowOverlayHelper.DetectTargetWindow(_hwnd, includeBgiMainWindow: !s.OnlyLockGameWindow);
        _latestTarget = target;

        // 情况 A：游戏/桌面分身窗口可见且未被其他软件盖住 -> 态 2：贴在游戏画面用户自定义相对位置，稳稳浮在游戏上方！
        if (target.IsFound && target.ShouldBeVisible)
        {
            _userExpandedWithoutGame = false;
            _vm.EnterMiniOrbMode(false);
            if (!IsVisible) Show();
            if (s.AttachToTarget) AlignToGameTarget(target);
            else if (double.IsFinite(s.FreeLeftDip) && double.IsFinite(s.FreeTopDip) && s.FreeLeftDip >= 0 && s.FreeTopDip >= 0)
            {
                Left = s.FreeLeftDip;
                Top = s.FreeTopDip;
            }
            WindowOverlayHelper.SyncZOrderAboveTarget(_hwnd, target.MainHwnd, forceTopmostForMiniOrb: false);
            return;
        }

        // 情况 B0：无游戏可见但用户主动点击悬浮球展开了伴随面板 -> 保持展开态直到用户收起面板或切回游戏！
        if (_userExpandedWithoutGame)
        {
            if (_vm.IsExpanded)
            {
                if (!IsVisible) Show();
                WindowOverlayHelper.SyncZOrderAboveTarget(_hwnd, IntPtr.Zero, forceTopmostForMiniOrb: true);
                return;
            }
            _userExpandedWithoutGame = false;
        }

        // 情况 B：游戏/分身已最小化、被聊天/浏览器完全盖住、或暂未进入游戏画面
        if (s.ShowMiniOrbWhenMinimized)
        {
            // 立刻收缩为屏幕底角极小悬浮球（约 116x30px），可随时拖动到自己顺手的角落，绝不挡屏！
            _vm.EnterMiniOrbMode(true);
            if (!IsVisible) Show();
            PositionDesktopCornerOrb();
            WindowOverlayHelper.SyncZOrderAboveTarget(_hwnd, IntPtr.Zero, forceTopmostForMiniOrb: true);
        }
        else
        {
            if (IsVisible) Hide();
        }
    }

    private void AlignToGameTarget(OverlayTargetInfo target)
    {
        if (!target.IsFound || target.WidthPx < 100 || target.HeightPx < 100) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        double dpiX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double dpiY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        var s = _settings.Current;
        double leftRatio = target.IsGameSurface ? s.GameAnchorLeftRatio : s.BgiAnchorLeftRatio;
        double bottomRatio = target.IsGameSurface ? s.GameAnchorBottomRatio : s.BgiAnchorBottomRatio;

        double targetLeftDip = (target.LeftPx + target.WidthPx * leftRatio) / dpiX;
        double targetBottomDip = (target.TopPx + target.HeightPx * bottomRatio) / dpiY;

        double h = ActualHeight > 1 ? ActualHeight : 28;
        double w = ActualWidth > 1 ? ActualWidth : 240;

        double minX = SystemParameters.VirtualScreenLeft;
        double minY = SystemParameters.VirtualScreenTop;
        double maxX = minX + SystemParameters.VirtualScreenWidth - w;
        double maxY = minY + SystemParameters.VirtualScreenHeight - h;

        double newLeft = Math.Clamp(targetLeftDip, minX, Math.Max(minX, maxX));
        double newTop = Math.Clamp(targetBottomDip - h, minY, Math.Max(minY, maxY));

        if (double.IsFinite(newLeft) && (!double.IsFinite(Left) || Math.Abs(Left - newLeft) > 0.6)) Left = newLeft;
        if (double.IsFinite(newTop) && (!double.IsFinite(Top) || Math.Abs(Top - newTop) > 0.6)) Top = newTop;
    }

    private void PositionDesktopCornerOrb()
    {
        var wa = SystemParameters.WorkArea;
        double w = ActualWidth > 1 ? ActualWidth : 124;
        double h = ActualHeight > 1 ? ActualHeight : 30;
        var s = _settings.Current;

        double targetLeft = (double.IsFinite(s.MiniOrbLeftDip) && s.MiniOrbLeftDip >= 0) ? s.MiniOrbLeftDip : (wa.Left + 18);
        double targetTop = (double.IsFinite(s.MiniOrbTopDip) && s.MiniOrbTopDip >= 0) ? s.MiniOrbTopDip : (wa.Bottom - h - 18);

        // 支持多屏自由放置迷你悬浮球（按 VirtualScreen 钳制，不硬拉回主屏！）
        double minX = SystemParameters.VirtualScreenLeft + 4;
        double minY = SystemParameters.VirtualScreenTop + 4;
        double maxX = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - w - 4;
        double maxY = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - h - 4;

        double clampedL = Math.Clamp(targetLeft, minX, Math.Max(minX, maxX));
        double clampedT = Math.Clamp(targetTop, minY, Math.Max(minY, maxY));
        if (double.IsFinite(clampedL) && (!double.IsFinite(Left) || Math.Abs(Left - clampedL) > 0.6)) Left = clampedL;
        if (double.IsFinite(clampedT) && (!double.IsFinite(Top) || Math.Abs(Top - clampedT) > 0.6)) Top = clampedT;
    }

    // ==================== GetCursorPos + CaptureMouse 全状态丝滑无焦点拖拽（彻底修复拖不动！） ====================

    private void DragZone_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        if (IsInteractiveControl(e.OriginalSource as DependencyObject)) return;

        if (e.ClickCount == 2)
        {
            if (_vm.IsMiniOrbMode) RestoreLinkedGameWindow();
            else _vm.IsExpanded = !_vm.IsExpanded;
            e.Handled = true;
            return;
        }

        if (!WindowOverlayHelper.TryGetCursorPos(out _dragStartMouseX, out _dragStartMouseY)) return;
        _isDragging = true;
        _dragStartLeft = Left;
        _dragStartTop = Top;
        ((UIElement)sender).CaptureMouse();
        e.Handled = true;
    }

    private void DragZone_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDragging) return;
        if (Mouse.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag((UIElement)sender);
            return;
        }
        if (!WindowOverlayHelper.TryGetCursorPos(out int curX, out int curY)) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        double dpiX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double dpiY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        Left = _dragStartLeft + (curX - _dragStartMouseX) / dpiX;
        Top = _dragStartTop + (curY - _dragStartMouseY) / dpiY;
    }

    private void DragZone_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        EndDrag((UIElement)sender);
        e.Handled = true;
    }

    private void EndDrag(UIElement captureElement)
    {
        _isDragging = false;
        if (captureElement.IsMouseCaptured) captureElement.ReleaseMouseCapture();

        if (Math.Abs(Left - _dragStartLeft) > 1.5 || Math.Abs(Top - _dragStartTop) > 1.5)
        {
            SaveCustomPositionAfterDrag();
        }
    }

    private void SaveCustomPositionAfterDrag()
    {
        var s = _settings.Current;
        if (_vm.IsMiniOrbMode)
        {
            s.MiniOrbLeftDip = Left;
            s.MiniOrbTopDip = Top;
            _settings.Save();
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        double dpiX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double dpiY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        double h = ActualHeight > 1 ? ActualHeight : 28;

        if (s.AttachToTarget && _latestTarget.IsFound && _latestTarget.WidthPx > 100 && _latestTarget.HeightPx > 100)
        {
            double ratioX = Math.Clamp((Left * dpiX - _latestTarget.LeftPx) / _latestTarget.WidthPx, 0.0, 0.92);
            double ratioBottom = Math.Clamp(((Top + h) * dpiY - _latestTarget.TopPx) / _latestTarget.HeightPx, 0.06, 0.99);
            if (_latestTarget.IsGameSurface)
            {
                s.GameAnchorLeftRatio = Math.Round(ratioX, 4);
                s.GameAnchorBottomRatio = Math.Round(ratioBottom, 4);
            }
            else
            {
                s.BgiAnchorLeftRatio = Math.Round(ratioX, 4);
                s.BgiAnchorBottomRatio = Math.Round(ratioBottom, 4);
            }
        }
        else
        {
            s.FreeLeftDip = Left;
            s.FreeTopDip = Top;
        }
        _settings.Save();
    }

    private static bool IsInteractiveControl(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase ||
                source is System.Windows.Controls.Primitives.ScrollBar ||
                source is System.Windows.Controls.Primitives.Thumb)
                return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void HideToTrayBtn_Click(object sender, RoutedEventArgs e)
    {
        _manuallyHidden = true;
        Hide();
    }

    private void PlayExpandSpringAnimation()
    {
        try
        {
            var fade = new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200));
            var slide = new System.Windows.Media.Animation.DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            ExpandedPanelBorder.BeginAnimation(OpacityProperty, fade);
            ExpandPanelTranslate.BeginAnimation(TranslateTransform.YProperty, slide);
        }
        catch { }
    }
}
