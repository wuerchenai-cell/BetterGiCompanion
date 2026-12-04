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

    /// <summary>
    /// 可选实时状态刷新回调（由宿主绑定 SessionMonitorService.CurrentSnapshot，供 C03 破暂停流程步步核对状态）
    /// </summary>
    public Func<SessionSnapshot?>? SnapshotRefresher { get; set; }

    public WindowsAutomationDriver(IAuditLogger logger, Func<SessionSnapshot?>? snapshotRefresher = null)
    {
        _logger = logger;
        SnapshotRefresher = snapshotRefresher;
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

    public Task<OperationResult> SendReliableCancelHotkeyAsync(SessionSnapshot currentState, IntPtr hudHwnd)
    {
        // 与 V2-Bug-04 保持一致：严禁用 FindDesktopCloneWindow 空壳窗判定分身态，仅以真实活跃子会话为准！
        bool isChild = currentState.IsChildSession || ChildSessionLauncher.TryGetActiveChildSessionId(false, out _);
        return ExecuteReliableCancelSequenceAsync(
            currentState,
            (hotkey, hotkeyType, child) => WindowOverlayHelper.SendBgiHotkeyAsync(hotkey, hotkeyType, child, hudHwnd),
            SnapshotRefresher,
            isChild,
            delayAfterFirstCancelMs: 180,
            delayAfterSuspendMs: 240,
            log: msg => _logger.Info("Automation", msg));
    }

    /// <summary>
    /// C03 修复：可单测的可靠停止与破 F9 暂停死锁状态机。
    /// 每一步热键发送都严格检验返回结果（绝不吞失败）；在发送 F9 唤醒前必须复核最新状态，避免把已恢复或已停止的任务误按回暂停！
    /// </summary>
    public static async Task<OperationResult> ExecuteReliableCancelSequenceAsync(
        SessionSnapshot currentState,
        Func<string, string, bool, Task<OperationResult>> sendHotkeyAsync,
        Func<SessionSnapshot?>? refreshState = null,
        bool isChildSession = false,
        int delayAfterFirstCancelMs = 180,
        int delayAfterSuspendMs = 240,
        Action<string>? log = null)
    {
        if (!currentState.HasCancelHotkey)
            return OperationResult.Fail("尚未绑定 BetterGI 停止热键（F10）。", "NO_CANCEL_HOTKEY");

        var firstCancel = await sendHotkeyAsync(currentState.CancelHotkey, currentState.CancelHotkeyType, isChildSession).ConfigureAwait(false);
        if (!firstCancel.Ok)
            return OperationResult.Fail($"首次发送停止热键（{currentState.CancelHotkey}）失败：{firstCancel.Message}", firstCancel.ErrorCode ?? "CANCEL_STEP1_FAIL");

        if (!currentState.NeedsPauseDeadlockBreak || !currentState.HasSuspendHotkey)
        {
            return OperationResult.Success($"已发送安全停止信号（{currentState.CancelHotkey}）");
        }

        if (delayAfterFirstCancelMs > 0)
            await Task.Delay(delayAfterFirstCancelMs).ConfigureAwait(false);

        // 第 2 步前重新核对实时状态：若首次 F10 已让任务停稳，立即结束绝不误按 F9！
        var fresh = refreshState?.Invoke();
        if (fresh != null)
        {
            if (!fresh.NeedsPauseDeadlockBreak && !fresh.IsActivelyWorking)
            {
                log?.Invoke("首次 F10 后复核状态已停稳，跳过 F9 破暂停步骤避免误触发");
                return OperationResult.Success($"已发送安全停止信号（{currentState.CancelHotkey}）并确认脱离暂停态");
            }
            if (!fresh.NeedsPauseDeadlockBreak && fresh.IsActivelyWorking)
            {
                log?.Invoke("首次 F10 后任务已自行解除暂停但仍在运行，跳过 F9 直接补发兜底 F10");
                var fallbackCancel = await sendHotkeyAsync(currentState.CancelHotkey, currentState.CancelHotkeyType, isChildSession).ConfigureAwait(false);
                if (!fallbackCancel.Ok)
                    return OperationResult.Fail($"兜底停止热键（{currentState.CancelHotkey}）发送失败：{fallbackCancel.Message}", fallbackCancel.ErrorCode ?? "CANCEL_FALLBACK_FAIL");
                return OperationResult.Success($"已补发停止信号（{currentState.CancelHotkey}）");
            }
        }

        log?.Invoke("确认仍处于 F9 暂停态，执行 F10→F9→F10 破暂停死锁并逐拍校验回执");
        var resumeStep = await sendHotkeyAsync(currentState.SuspendHotkey, currentState.SuspendHotkeyType, isChildSession).ConfigureAwait(false);
        if (!resumeStep.Ok)
            return OperationResult.Fail($"破暂停唤醒热键（{currentState.SuspendHotkey}）发送失败：{resumeStep.Message}", resumeStep.ErrorCode ?? "CANCEL_STEP2_FAIL");

        if (delayAfterSuspendMs > 0)
            await Task.Delay(delayAfterSuspendMs).ConfigureAwait(false);

        var finalCancel = await sendHotkeyAsync(currentState.CancelHotkey, currentState.CancelHotkeyType, isChildSession).ConfigureAwait(false);
        if (!finalCancel.Ok)
            return OperationResult.Fail($"破暂停后的终结停止热键（{currentState.CancelHotkey}）发送失败：{finalCancel.Message}", finalCancel.ErrorCode ?? "CANCEL_STEP3_FAIL");

        return OperationResult.Success($"已执行【{currentState.CancelHotkey}→解除暂停({currentState.SuspendHotkey})→{currentState.CancelHotkey}】破死锁强停！");
    }

    /// <summary>
    /// 构造 BetterGI 冷启动命令行参数（经 BetterGI 官方 Helpers/CommandLineOptions.cs 源码验证：
    /// 一条龙按 arg1.Contains("startOneDragon") 匹配，--startOneDragon 与 --startGroups 统一双横线规范且 100% 合法！）
    /// </summary>
    public static string BuildColdStartArguments(bool isOneDragon, string targetName)
    {
        var argv = BuildColdStartArgumentList(isOneDragon, targetName);
        if (argv.Length == 1) return argv[0];
        string escapedTarget = BetterGiUiaDriver.EscapeWindowsArgument(argv[1]);
        if (!escapedTarget.StartsWith("\"", StringComparison.Ordinal))
        {
            escapedTarget = $"\"{escapedTarget}\"";
        }
        return $"{argv[0]} {escapedTarget}";
    }

    public static string[] BuildColdStartArgumentList(bool isOneDragon, string targetName)
    {
        if (isOneDragon)
        {
            return (string.IsNullOrWhiteSpace(targetName) || targetName == "默认配置")
                ? new[] { "--startOneDragon" }
                : new[] { "--startOneDragon", targetName };
        }
        return new[] { "--startGroups", targetName };
    }

    public async Task<OperationResult<string>> TriggerGroupOrOneDragonAsync(string bgiRoot, bool isOneDragon, string targetName, bool preferChildSession)
    {
        string bgiExe = Path.Combine(bgiRoot, "BetterGI.exe");
        if (!File.Exists(bgiExe)) return OperationResult<string>.Fail($"未找到 BetterGI 主程序：{bgiExe}", "BGI_NOT_FOUND");
        if (!BetterGiUiaDriver.IsSafeHelperTarget(targetName))
            return OperationResult<string>.Fail("目标名称包含非法控制字符或超过长度限制", "INVALID_TARGET_NAME");

        // 场景 A：BetterGI 未运行 -> 使用 ArgumentList 安全冷启动（零手工引号拼接）
        if (!IsBgiProcessRunning())
        {
            try
            {
                var argv = BuildColdStartArgumentList(isOneDragon, targetName);
                var psi = new ProcessStartInfo(bgiExe) { WorkingDirectory = bgiRoot, UseShellExecute = false };
                foreach (string a in argv) psi.ArgumentList.Add(a);
                Process.Start(psi);
                _logger.Info("Automation", $"冷启动 BetterGI：{BuildColdStartArguments(isOneDragon, targetName)}");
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
                isOneDragon ? "onedragon" : "group",
                targetName,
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
                var r = await RunSelfHelperInChildSessionAsync(childSid, bgiRoot, "focus", null, timeoutMs: 4000).ConfigureAwait(false);
                return r.Ok;
            }
            var local = await Task.Run(() => BetterGiUiaDriver.FocusGenshinInCurrentSession(bgiRoot, isChildContext: false)).ConfigureAwait(false);
            return local.Ok;
        }
        catch { return false; }
    }

    public Task<(bool HadGame, bool AllExited)> CloseGenshinProcessesSafelyAsync(int gracefulWaitMs = 3000) =>
        WindowOverlayHelper.CloseGenshinProcessesSafelyAsync(gracefulWaitMs);

    public Task<(bool HadGame, bool AllExited, string? AbortReason)> CloseScopedGenshinProcessesSafelyAsync(
        int? targetSessionId,
        int? targetProcessId = null,
        int gracefulWaitMs = 3000) =>
        WindowOverlayHelper.CloseScopedGenshinProcessesSafelyAsync(targetSessionId, targetProcessId, gracefulWaitMs);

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
        CaptureScreenshotAsync(selfHudHwnd, maskUidRegion: true);

    public Task<(byte[]? JpegBytes, string Caption)> CaptureScreenshotAsync(IntPtr selfHudHwnd, bool maskUidRegion) =>
        Task.Run(() =>
        {
            var t = WindowOverlayHelper.DetectTargetWindow(selfHudHwnd, includeBgiMainWindow: false);
            return WindowOverlayHelper.CaptureTargetJpeg(t, maskUidRegion);
        });

    public Task<string?> TryRecognizeScreenUidAsync(IntPtr selfHudHwnd) =>
        Task.FromResult<string?>(null); // WinRT OCR 可选按需扩展，优先使用注册表 + UidInfo.txt + 日志

    private async Task<BetterGiUiaDriver.UiaResult> RunSelfHelperInChildSessionAsync(uint childSid, string bgiRoot, string mode, string? targetName, int timeoutMs)
    {
        string? selfExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(selfExe) || !File.Exists(selfExe))
            return new BetterGiUiaDriver.UiaResult { Ok = false, Message = "无法定位当前插件可执行文件" };

        string jsDir = Path.Combine(bgiRoot, "User", "JsScript", "HudTimeScheduler");
        Directory.CreateDirectory(jsDir);
        string resultFile = Path.Combine(jsDir, $"helper_res_{Guid.NewGuid():N}.json");
        try
        {
            // E06 修复：使用固定动作白名单 + 严格 Windows argv 转义 + 受控结果路径构造助手参数
            string fullArgs = BetterGiUiaDriver.BuildStructuredHelperCliArguments(mode, targetName, bgiRoot, resultFile, isChild: true);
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
