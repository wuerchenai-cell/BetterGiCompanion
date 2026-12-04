using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace Companion.Automation.Windows;

/// <summary>
/// BetterGI 零重启、抗卡死 Windows UIA 与游戏焦点驱动器（F01 按职责拆分为核心流程 / CLI 契约 / 一条龙与 Win32 三文件）：
/// 1. 严禁附着「BetterGI 桌面分身」RDP 宿主壳窗口，只精准定位「更好的原神」主窗；
/// 2. 遇到旧任务卡死挡住「运行」按钮时，自动点击界面「停止」清场并等待「运行」恢复；
/// 3. 点击「运行/启动」后立刻使用 AttachThreadInput + SetForegroundWindow 将焦点安全交还原神。
/// </summary>
public static partial class BetterGiUiaDriver
{
    public sealed class UiaResult
    {
        public bool Ok { get; set; }
        public string Message { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
    }

    /// <summary>
    /// 一条龙页面按钮 UIA 几何/语义快照（纯数据模型，供锚点选择器与自动化单元测试复用）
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
                return Finish(bgiRoot, trace, new UiaResult { Ok = false, Detail = "NotOnOneDragonPage", Message = "未能切换到 BetterGI「一条龙」页面（若当前停留在 0.67「新一条龙」页已拒绝误点）" });

            Thread.Sleep(260);
            var startBtn = WaitFindOneDragonStartButton(root, hwnd, 4200, trace);
            if (startBtn == null)
            {
                ClickNavEntry(root, hwnd, new[] { "启动", "Home", "Start" }, trace);
                Thread.Sleep(320);
                ClickNavEntry(root, hwnd, new[] { "一条龙", "OneDragon", "One-Dragon", "One Dragon" }, trace);
                Thread.Sleep(380);
                if (IsOnOneDragonPage(root))
                {
                    startBtn = WaitFindOneDragonStartButton(root, hwnd, 3600, trace);
                }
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
}
