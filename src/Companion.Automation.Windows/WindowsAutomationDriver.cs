using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.StateMachine;

namespace Companion.Automation.Windows;

/// <summary>
/// Windows 平台自动化端口完整实现（实现 IBgiAutomationDriver，统一对外提供破 F9+F10 死锁、跨分身 UIA、安全聚焦与截屏）
/// </summary>
public sealed class WindowsAutomationDriver : IBgiAutomationDriver
{
    private readonly IAuditLogger _logger;

    public WindowsAutomationDriver(IAuditLogger logger)
    {
        _logger = logger;
    }

    public bool IsBgiProcessRunning() => HasAnyProcess("BetterGI");

    public bool IsGenshinProcessRunning() =>
        HasAnyProcess("YuanShen") || HasAnyProcess("GenshinImpact");

    private static bool HasAnyProcess(string processName)
    {
        var procs = Process.GetProcessesByName(processName);
        try { return procs.Length > 0; }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    public bool TryGetActiveChildSessionId(bool preferChildHint, out uint childSessionId) =>
        ChildSessionLauncher.TryGetActiveChildSessionId(preferChildHint, out childSessionId);

    public Task<OperationResult> SendSuspendHotkeyAsync(string hotkey, string hotkeyType, bool isChildSession, IntPtr hudHwnd) =>
        WindowOverlayHelper.SendBgiHotkeyAsync(hotkey, hotkeyType, isChildSession, hudHwnd);

    public async Task<OperationResult> SendReliableCancelHotkeyAsync(SessionSnapshot currentState, IntPtr hudHwnd)
    {
        if (!currentState.HasCancelHotkey)
            return OperationResult.Fail("尚未绑定 BetterGI 停止热键（F10）。", "NO_CANCEL_HOTKEY");

        // 与 V2-Bug-04 保持一致：严禁用 FindDesktopCloneWindow 空壳窗判定分身态，仅以真实活跃子会话为准！
        bool isChild = currentState.IsChildSession || ChildSessionLauncher.TryGetActiveChildSessionId(false, out _);
        var res = await WindowOverlayHelper.SendBgiHotkeyAsync(currentState.CancelHotkey, currentState.CancelHotkeyType, isChild, hudHwnd).ConfigureAwait(false);
        if (!res.Ok) return res;

        // 显式状态机判定需要破 F9 暂停死锁：自动执行 F10 → 160ms → F9(唤醒解锁) → 240ms → F10(兜底取消)！
        if (currentState.NeedsPauseDeadlockBreak && currentState.HasSuspendHotkey)
        {
            _logger.Info("Automation", "检测到处于 F9 暂停态，自动执行 F10→F9→F10 破暂停死锁三连击");
            await Task.Delay(160).ConfigureAwait(false);
            await WindowOverlayHelper.SendBgiHotkeyAsync(currentState.SuspendHotkey, currentState.SuspendHotkeyType, isChild, hudHwnd).ConfigureAwait(false);
            await Task.Delay(240).ConfigureAwait(false);
            await WindowOverlayHelper.SendBgiHotkeyAsync(currentState.CancelHotkey, currentState.CancelHotkeyType, isChild, hudHwnd).ConfigureAwait(false);
            return OperationResult.Success("已执行【F10→解除暂停→F10】破死锁强停！");
        }

        return OperationResult.Success("已发送安全停止信号（F10）");
    }

    /// <summary>
    /// 构造 BetterGI 冷启动命令行参数（经 BetterGI 官方 Helpers/CommandLineOptions.cs 源码验证：
    /// 一条龙按 arg1.Contains("startOneDragon") 匹配，--startOneDragon 与 --startGroups 统一双横线规范且 100% 合法！）
    /// </summary>
    public static string BuildColdStartArguments(bool isOneDragon, string targetName) =>
        isOneDragon
            ? (string.IsNullOrWhiteSpace(targetName) || targetName == "默认配置" ? "--startOneDragon" : $"--startOneDragon \"{targetName}\"")
            : $"--startGroups \"{targetName}\"";

    public async Task<OperationResult<string>> TriggerGroupOrOneDragonAsync(string bgiRoot, bool isOneDragon, string targetName, bool preferChildSession)
    {
        string bgiExe = Path.Combine(bgiRoot, "BetterGI.exe");
        if (!File.Exists(bgiExe)) return OperationResult<string>.Fail($"未找到 BetterGI 主程序：{bgiExe}", "BGI_NOT_FOUND");

        // 场景 A：BetterGI 未运行 -> 原生 CLI 冷启动（--startOneDragon / --startGroups 统一双横线规范）
        if (!IsBgiProcessRunning())
        {
            try
            {
                string args = BuildColdStartArguments(isOneDragon, targetName);
                Process.Start(new ProcessStartInfo(bgiExe) { Arguments = args, WorkingDirectory = bgiRoot, UseShellExecute = true });
                _logger.Info("Automation", $"冷启动 BetterGI：{args}");
                return OperationResult<string>.Success("BGI 冷启动直启", "已冷启动 BetterGI 执行目标任务");
            }
            catch (Exception ex)
            {
                return OperationResult<string>.Fail($"冷启动 BetterGI 失败：{ex.Message}", "COLD_START_ERR");
            }
        }

        // 场景 B：桌面分身 ChildSession 运行中 -> 跨会话静默 UIA 直启
        if (ChildSessionLauncher.TryGetActiveChildSessionId(preferChildSession, out uint childSid))
        {
            var childRes = await RunSelfHelperInChildSessionAsync(
                childSid,
                bgiRoot,
                isOneDragon ? $"--uia-trigger-onedragon \"{targetName}\"" : $"--uia-trigger-group \"{targetName}\"",
                timeoutMs: 15000).ConfigureAwait(false);

            if (childRes.Ok)
            {
                return OperationResult<string>.Success("桌面分身静默直启", childRes.Message);
            }

            // V2-Bug-04 修复：仅当子会话内未找到 BetterGI 主窗且当前主会话存在非壳窗主桌面 BetterGI 时，才安全回落主桌面 UIA；否则绝不回落误点壳窗！
            if (!string.Equals(childRes.Detail, "WindowNotFound", StringComparison.OrdinalIgnoreCase) || !HasBetterGiInCurrentSession())
            {
                return OperationResult<string>.Fail(childRes.Message, "CHILD_UIA_FAIL");
            }
            _logger.Warn("Automation", "子会话未找到 BetterGI 主窗且检测到当前会话运行着 BetterGI，安全回落当前会话 UIA 直启");
        }

        // 场景 C：主桌面 UIA 直启
        var localRes = await Task.Run(() => isOneDragon
            ? BetterGiUiaDriver.TriggerOneDragonInCurrentSession(bgiRoot, targetName, isChildContext: false)
            : BetterGiUiaDriver.TriggerScriptGroupInCurrentSession(bgiRoot, targetName, isChildContext: false)).ConfigureAwait(false);

        return localRes.Ok
            ? OperationResult<string>.Success("免重启 UIA 直启", localRes.Message)
            : OperationResult<string>.Fail(localRes.Message, localRes.Detail);
    }

    private static bool HasBetterGiInCurrentSession()
    {
        int curSid = Process.GetCurrentProcess().SessionId;
        var procs = Process.GetProcessesByName("BetterGI");
        try
        {
            foreach (var p in procs)
            {
                if (p.SessionId == curSid) return true;
            }
            return false;
        }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    public async Task<bool> EnsureGenshinFocusedAsync(string bgiRoot, bool preferChildSession)
    {
        try
        {
            if (ChildSessionLauncher.TryGetActiveChildSessionId(preferChildSession, out uint childSid))
            {
                var r = await RunSelfHelperInChildSessionAsync(childSid, bgiRoot, "--focus-genshin", timeoutMs: 4000).ConfigureAwait(false);
                return r.Ok;
            }
            var local = await Task.Run(() => BetterGiUiaDriver.FocusGenshinInCurrentSession(bgiRoot, isChildContext: false)).ConfigureAwait(false);
            return local.Ok;
        }
        catch { return false; }
    }

    public Task<(bool HadGame, bool AllExited)> CloseGenshinProcessesSafelyAsync(int gracefulWaitMs = 3000) =>
        WindowOverlayHelper.CloseGenshinProcessesSafelyAsync(gracefulWaitMs);

    public Task<OperationResult> LaunchBetterGiAsync(string bgiRoot)
    {
        try
        {
            string exe = Path.Combine(bgiRoot, "BetterGI.exe");
            if (!File.Exists(exe)) return Task.FromResult(OperationResult.Fail($"未找到：{exe}"));
            Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = bgiRoot, UseShellExecute = true });
            return Task.FromResult(OperationResult.Success("已启动 BetterGI"));
        }
        catch (Exception ex) { return Task.FromResult(OperationResult.Fail($"启动 BetterGI 失败：{ex.Message}")); }
    }

    public OperationResult ExecutePowerAction(PostCompletionPowerAction action) =>
        WindowOverlayHelper.ExecutePowerAction(action);

    public Task<(byte[]? JpegBytes, string Caption)> CaptureScreenshotAsync(IntPtr selfHudHwnd) =>
        Task.Run(() =>
        {
            var t = WindowOverlayHelper.DetectTargetWindow(selfHudHwnd, includeBgiMainWindow: false);
            return WindowOverlayHelper.CaptureTargetJpeg(t);
        });

    public Task<string?> TryRecognizeScreenUidAsync(IntPtr selfHudHwnd) =>
        Task.FromResult<string?>(null); // WinRT OCR 可选按需扩展，优先使用注册表 + UidInfo.txt + 日志

    private async Task<BetterGiUiaDriver.UiaResult> RunSelfHelperInChildSessionAsync(uint childSid, string bgiRoot, string actionArgs, int timeoutMs)
    {
        string? selfExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(selfExe) || !File.Exists(selfExe))
            return new BetterGiUiaDriver.UiaResult { Ok = false, Message = "无法定位当前插件可执行文件" };

        string jsDir = Path.Combine(bgiRoot, "User", "JsScript", "HudTimeScheduler");
        Directory.CreateDirectory(jsDir);
        string resultFile = Path.Combine(jsDir, $"helper_res_{Guid.NewGuid():N}.json");
        try
        {
            // P0 修复：使用共享契约方法构造参数（含 --child 与 --result-file），与 App.xaml.cs 100% 严格对齐！
            string fullArgs = BetterGiUiaDriver.BuildHelperCliArguments(actionArgs, bgiRoot, resultFile, isChild: true);
            var (ok, err) = ChildSessionLauncher.LaunchInChildSession(childSid, selfExe, fullArgs, Path.GetDirectoryName(selfExe) ?? bgiRoot);
            if (!ok) return new BetterGiUiaDriver.UiaResult { Ok = false, Message = $"派发分身助手失败：{err}" };

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                await Task.Delay(160).ConfigureAwait(false);
                if (File.Exists(resultFile))
                {
                    await Task.Delay(50).ConfigureAwait(false);
                    var res = BetterGiUiaDriver.ReadResultFile(resultFile);
                    if (res != null) return res;
                }
            }
            return new BetterGiUiaDriver.UiaResult { Ok = false, Message = $"分身助手在 {timeoutMs / 1000} 秒内未回传结果（请查看诊断日志）" };
        }
        finally
        {
            try { if (File.Exists(resultFile)) File.Delete(resultFile); } catch { }
        }
    }
}
