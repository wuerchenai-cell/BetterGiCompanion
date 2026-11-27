using System;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Companion.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace Companion.Desktop.Windows;

/// <summary>
/// 紧凑精致的 Fluent 2 Studio 高级工作台（带页面切换平滑动效，关闭时自动隐藏回托盘/浮窗不中断后台挂机）
/// </summary>
public partial class StudioWindow : FluentWindow
{
    private bool _allowRealClose;

    public StudioWindow(ShellViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
    }

    public void ForceClose()
    {
        _allowRealClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowRealClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void MainPageTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || !ReferenceEquals(e.OriginalSource, MainPageTabs)) return;
        try
        {
            var fade = new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(180));
            var slide = new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            MainPageTabs.BeginAnimation(OpacityProperty, fade);
            PageSlideTransform.BeginAnimation(TranslateTransform.YProperty, slide);
        }
        catch { }
    }
}
