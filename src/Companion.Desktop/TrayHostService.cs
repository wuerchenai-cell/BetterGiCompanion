using System;
using System.Drawing;
using System.Reflection;

namespace Companion.Desktop;

/// <summary>
/// 系统托盘常驻管理器：优先加载内嵌高清应用图标，提供规范简洁的右键控制菜单。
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
        menu.Items.Add("打开主控台", null, (_, _) => RunOnUi(openStudioAction));
        menu.Items.Add("显示 / 隐藏浮窗 (Alt+~)", null, (_, _) => RunOnUi(toggleMiniHudAction));
        menu.Items.Add("重置浮窗位置", null, (_, _) => RunOnUi(resetHudPositionAction));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("暂停 / 继续任务 (F9)", null, (_, _) => RunOnUi(togglePauseAction));
        menu.Items.Add("切换账号", null, (_, _) => RunOnUi(quickSwitchAccountAction));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("退出 BetterGI Companion", null, (_, _) => RunOnUi(exitAppAction));

        _ownedIcon = LoadApplicationIcon();
        _notifyIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = _ownedIcon,
            Text = "BetterGI Companion",
            Visible = true,
            ContextMenuStrip = menu
        };
        _notifyIcon.DoubleClick += (_, _) => RunOnUi(openStudioAction);
    }

    private static Icon LoadApplicationIcon()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Companion.Desktop.Assets.app.ico");
            if (stream != null) return new Icon(stream);
        }
        catch { }

        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var extracted = Icon.ExtractAssociatedIcon(exe);
                if (extracted != null) return extracted;
            }
        }
        catch { }

        return (Icon)SystemIcons.Application.Clone();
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
