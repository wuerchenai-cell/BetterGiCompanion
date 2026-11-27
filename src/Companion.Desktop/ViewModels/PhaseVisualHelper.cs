using System;
using System.Windows.Media;
using Companion.Core.StateMachine;

namespace Companion.Desktop.ViewModels;

/// <summary>
/// 显式状态机阶段到 Fluent 2 语义色映射助手（极简胶囊与主控台 100% 统一视觉语言）
/// </summary>
public static class PhaseVisualHelper
{
    public static SolidColorBrush GetPhaseAccentBrush(SessionRunPhase phase) => phase switch
    {
        SessionRunPhase.RunningNormalGroup or SessionRunPhase.RunningScheduler => Freeze("#34D399"),
        SessionRunPhase.StandbyReady or SessionRunPhase.GateStandby => Freeze("#38BDF8"),
        SessionRunPhase.Paused => Freeze("#F59E0B"),
        SessionRunPhase.NoAccountStandby => Freeze("#A78BFA"),
        SessionRunPhase.SwitchingAccount => Freeze("#E5B85C"),
        SessionRunPhase.Stopping => Freeze("#F87171"),
        SessionRunPhase.Idle => Freeze("#94A3B8"),
        _ => Freeze("#64748B")
    };

    public static SolidColorBrush GetPhaseSoftBackground(SessionRunPhase phase) => phase switch
    {
        SessionRunPhase.RunningNormalGroup or SessionRunPhase.RunningScheduler => Freeze("#2434D399"),
        SessionRunPhase.StandbyReady or SessionRunPhase.GateStandby => Freeze("#2438BDF8"),
        SessionRunPhase.Paused => Freeze("#26F59E0B"),
        SessionRunPhase.NoAccountStandby => Freeze("#26A78BFA"),
        SessionRunPhase.SwitchingAccount => Freeze("#2CE5B85C"),
        SessionRunPhase.Stopping => Freeze("#26F87171"),
        _ => Freeze("#2464748B")
    };

    private static SolidColorBrush Freeze(string hex)
    {
        var b = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
}
