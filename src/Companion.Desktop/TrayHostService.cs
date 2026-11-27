using System;
using System.Drawing;
using System.Windows;

namespace Companion.Desktop;

/// <summary>
/// 系统托盘常驻管理器：
/// 即使极简浮窗和主控台同时隐藏/关闭，也能从系统托盘一键呼出主控台、显示浮窗、暂停挂机或安全退出。
/// </summary>
public sealed class TrayHostService : IDisposable
{
    private readonly System.Windows.Forms.NotifyIcon _notifyIcon;
    private readonly Icon _ownedIcon;
    private bool _disposed;

    public TrayHostService(
        Action openStudioAction,
        Action toggleMiniHudAction,
        Action resetHudPositionAction,
        Action togglePauseAction,
        Action quickSwitchAccountAction,
        Action exitAppAction)
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("打开紧凑型 Studio 主控台", null, (_, _) => RunOnUi(openStudioAction));
        menu.Items.Add("显示 / 隐藏伴随浮窗 (Alt+~)", null, (_, _) => RunOnUi(toggleMiniHudAction));
        menu.Items.Add("复位浮窗到左下角安全区", null, (_, _) => RunOnUi(resetHudPositionAction));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("暂停 / 继续挂机 (F9)", null, (_, _) => RunOnUi(togglePauseAction));
        menu.Items.Add("快捷免密换号", null, (_, _) => RunOnUi(quickSwitchAccountAction));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("安全退出 BetterGI Companion", null, (_, _) => RunOnUi(exitAppAction));

        Icon? appIcon = null;
        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe)) appIcon = Icon.ExtractAssociatedIcon(exe);
        }
        catch { }

        // Bug-19 修复：绝不把共享的 SystemIcons.Application 直接交给 NotifyIcon 释放，失败时 Clone 独立副本！
        _ownedIcon = appIcon ?? (Icon)SystemIcons.Application.Clone();
        _notifyIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = _ownedIcon,
            Text = "BetterGI Companion Studio V2.0",
            Visible = true,
            ContextMenuStrip = menu
        };
        _notifyIcon.DoubleClick += (_, _) => RunOnUi(openStudioAction);
    }

    public void UpdateTooltip(string text)
    {
        if (_disposed) return;
        string safe = text.Length > 60 ? text[..60] : text;
        try { _notifyIcon.Text = safe; } catch { }
    }

    private static void RunOnUi(Action action)
    {
        var disp = System.Windows.Application.Current?.Dispatcher;
        if (disp != null && !disp.CheckAccess()) disp.BeginInvoke(action);
        else action();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Icon = null;
            _notifyIcon.Dispose();
            _ownedIcon.Dispose();
        }
        catch { }
    }
}
