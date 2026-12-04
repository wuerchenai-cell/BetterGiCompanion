using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Companion.Core.Accounts;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Knowledge;
using Companion.Core.Scheduling;
using Companion.Core.StateMachine;

namespace Companion.Application.Orchestration;

/// <summary>
/// CommandOrchestrator 停稳等待、UIA 心跳核验与热命令载荷构建模块（F01 职责拆分）
/// </summary>
public sealed partial class CommandOrchestrator
{
    private static async Task<bool> WaitUntilConditionAsync(Func<bool> predicate, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (predicate()) return true;
            await Task.Delay(2500, ct).ConfigureAwait(false);
        }
        return predicate();
    }

    private async Task<bool> WaitStopOldTaskGracefullyAsync(SessionSnapshot currentState, string traceId)
    {
        if (!currentState.IsBgiProcessRunning) return true;
        if (currentState.Phase is not (SessionRunPhase.RunningNormalGroup or SessionRunPhase.RunningScheduler or SessionRunPhase.Paused or SessionRunPhase.StandbyReady or SessionRunPhase.GateStandby))
            return true;

        var cancelRes = await _driver.SendReliableCancelHotkeyAsync(currentState, _hudHwndProvider()).ConfigureAwait(false);
        if (!cancelRes.Ok)
        {
            _logger.Warn("Orchestrator", $"发送停止热键失败：{cancelRes.Message}", traceId);
        }

        bool retried = false;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 6500)
        {
            await Task.Delay(250).ConfigureAwait(false);
            var latest = _snapshotProvider();
            if (latest.Phase is SessionRunPhase.Idle or SessionRunPhase.Offline)
            {
                await Task.Delay(350).ConfigureAwait(false);
                return true;
            }
            if (!retried && sw.ElapsedMilliseconds >= 2500)
            {
                retried = true;
                _logger.Warn("Orchestrator", $"旧任务停稳超时 ({latest.Phase})，自动补发一次破死锁停止信号", traceId);
                await _driver.SendReliableCancelHotkeyAsync(latest, _hudHwndProvider()).ConfigureAwait(false);
            }
        }

        var finalSnap = _snapshotProvider();
        bool stopped = finalSnap.Phase is SessionRunPhase.Idle or SessionRunPhase.Offline;
        if (!stopped)
        {
            _logger.Error("Orchestrator", $"旧任务在 6.5 秒内仍未停稳（最终状态：{finalSnap.Phase}）", traceId);
        }
        return stopped;
    }

    private async Task<OperationResult> ActivateSchedulerAndConfirmAsync(string bgiRoot, bool preferChild, string desc, string traceId)
    {
        var act = await _driver.TriggerGroupOrOneDragonAsync(bgiRoot, isOneDragon: false, _bridge.ScriptGroupName, preferChild).ConfigureAwait(false);
        if (!act.Ok)
        {
            // 自愈重试：偶发 BetterGI 停留在旧停止/暂停态或右侧「运行」按钮未渲染时，先补发一次 F10 清场并等待 900ms 后自动重试一次！
            _logger.Warn("Orchestrator", $"首次拉起调度引擎失败 ({act.ErrorCode}): {act.Message}，正在自动清场并重试...", traceId);
            var latestSnap = _snapshotProvider();
            if (latestSnap.IsBgiProcessRunning && latestSnap.HasCancelHotkey)
            {
                try { await _driver.SendReliableCancelHotkeyAsync(latestSnap, _hudHwndProvider()).ConfigureAwait(false); } catch { }
            }
            await Task.Delay(900).ConfigureAwait(false);
            act = await _driver.TriggerGroupOrOneDragonAsync(bgiRoot, isOneDragon: false, _bridge.ScriptGroupName, preferChild).ConfigureAwait(false);
        }
        if (!act.Ok)
        {
            _logger.Error("Orchestrator", $"拉起调度引擎失败 ({act.ErrorCode}): {act.Message}", traceId);
            return OperationResult.Fail($"⚠ 自动拉起 {desc} 失败：{act.Message}\n👉 建议检查 BetterGI 窗口是否停留在弹窗/设置页，或在「检查与设置」打开详细日志查看。", act.ErrorCode, traceId);
        }

        // 等待心跳落盘并顺手补一次焦点聚焦
        var sw = Stopwatch.StartNew();
        string rtPath = System.IO.Path.Combine(bgiRoot, "User", "JsScript", "HudTimeScheduler", "runtime_state.json");
        DateTime sendUtc = DateTime.UtcNow.AddMilliseconds(-400);
        bool confirmed = false;
        bool isColdStart = act.Data?.Contains("冷启动") == true;
        int maxWait = isColdStart ? 7000 : 4500;
        while (sw.ElapsedMilliseconds < maxWait)
        {
            await Task.Delay(280).ConfigureAwait(false);
            if (System.IO.File.Exists(rtPath) && System.IO.File.GetLastWriteTimeUtc(rtPath) >= sendUtc)
            {
                confirmed = true;
                _ = _driver.EnsureGenshinFocusedAsync(bgiRoot, preferChild);
                break;
            }
        }

        _logger.Info("Orchestrator", $"拉起回执 ({act.Data}, heartbeat={confirmed}) -> {desc}", traceId);
        if (confirmed)
        {
            return OperationResult.Success($"✅ 已开跑 {desc}（{act.Data}，已确认引擎心跳并聚焦原神）！", traceId);
        }
        if (isColdStart)
        {
            return OperationResult.Success($"🚀 已发送冷启动指令 {desc}（{act.Data}，BetterGI 正在启动加载中，稍后请发「状态」确认引擎心跳）。", traceId);
        }
        // A05 修复：热态 UIA 点击后超时仍未收到调度引擎心跳，不再谎报 Success！
        return OperationResult.Fail(
            $"⚠ 已向 BetterGI 发送启动指令（{act.Data}），但在 {maxWait / 1000.0:F1} 秒内未收到调度引擎心跳回执（可能页面未切回或被弹窗遮挡）。请发「截屏」或「状态」核实。",
            "HEARTBEAT_TIMEOUT",
            traceId);
    }

    private Dictionary<string, object> BuildStageCommandDict(string bgiRoot, FarmStage s, List<string> routes, string? detectedPartyMembers, bool enableBagSync)
    {
        string bagSyncItem = NahidaBagSyncAdvisor.ResolveBagSyncItemName(
            bgiRoot, s, routes, enableBagSync, detectedPartyMembers);
        return new Dictionary<string, object>
        {
            ["stageId"] = string.IsNullOrWhiteSpace(s.StageId) ? Guid.NewGuid().ToString("N")[..12] : s.StageId,
            ["operationId"] = s.OperationId ?? string.Empty,
            ["taskKind"] = string.IsNullOrWhiteSpace(s.TaskKind) ? FarmTaskKinds.Pathing : s.TaskKind,
            ["soloTaskName"] = s.SoloTaskName ?? string.Empty,
            ["inventoryItemNames"] = s.InventoryItemNames ?? new List<string>(),
            ["groupName"] = s.GroupName,
            ["sourceKey"] = s.SourceKey ?? string.Empty,
            ["durationMinutes"] = Math.Max(0, s.DurationMinutes),
            ["targetItemName"] = s.TargetItemName ?? string.Empty,
            ["targetItemCount"] = Math.Max(0, s.TargetItemCount),
            ["goalMode"] = string.IsNullOrWhiteSpace(s.GoalMode) ? (s.TargetItemCount > 0 ? "delta" : "routes") : s.GoalMode,
            ["bagSyncItemName"] = bagSyncItem,
            ["bagSyncInterval"] = 5,
            ["partyName"] = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(s.PartyName),
            ["requirePartySwitch"] = s.RequirePartySwitch,
            ["domainName"] = s.DomainName ?? string.Empty,
            ["requireExactDomain"] = s.RequireExactDomain,
            ["allowGenericDomainFallback"] = s.AllowGenericDomainFallback,
            ["roundCount"] = Math.Max(0, s.RoundCount),
            ["sundaySelectedValue"] = s.SundaySelectedValue > 0 ? s.SundaySelectedValue.ToString() : string.Empty,
            ["autoArtifactSalvage"] = s.AutoArtifactSalvage,
            ["allowFragileResin"] = s.AllowFragileResin,
            ["leyLineType"] = s.LeyLineType ?? string.Empty,
            ["leyLineCountry"] = string.IsNullOrWhiteSpace(s.LeyLineCountry) ? "蒙德" : s.LeyLineCountry,
            ["friendshipPartyName"] = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(s.FriendshipPartyName),
            ["bossName"] = s.BossName ?? string.Empty,
            ["routes"] = routes
        };
    }

    /// <summary>
    /// 探测 BetterGI 0.67.0+ 可选本机只读外部访问服务与 Pulonia 原生计划能力（零破坏、纯只读）。
    /// </summary>
    public async Task<HostCapabilitySnapshot> ProbeHostCapabilitiesAsync(CancellationToken ct = default)
    {
        var state = _snapshotProvider();
        if (_externalProbe == null || !_settings.Current.EnableBgiExternalAccessProbe)
        {
            return new HostCapabilitySnapshot(
                ExternalAccessEnabled: false,
                ExternalHealthReachable: false,
                HostVersion: string.Empty,
                HostProcessId: null,
                InstanceRole: "local",
                ParamDomainCapability: "Unverified",
                LiveLogCapability: "Disabled",
                PuloniaCapability: "Unverified",
                CheckedAtUtc: DateTime.UtcNow,
                SummaryNote: "未启用本机 ExternalAccess 探测（使用日志流与本地调度桥接模式）");
        }
        return await _externalProbe.ProbeCapabilitiesAsync(_settings.Current, state.BgiRootPath, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 跨端 11：按 BetterGI 0.67.0 Pulonia 计划 ID 受控触发原生计划（先停稳旧任务，再按 --pulonia-run 启动并登记任务卡）。
    /// </summary>
    public async Task<OperationResult> LaunchPuloniaPlanAsync(string planId, Companion.Core.Operations.OperationSessionContext? session = null)
    {
        string traceId = NewTraceId();
        string cleanId = (planId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanId)) return OperationResult.Fail("请指定 Pulonia 计划 ID。", "EMPTY_PULONIA_ID", traceId);
        if (_externalProbe == null) return OperationResult.Fail("当前环境未注入 BetterGI 外部探测与 Pulonia 启动器。", "NO_PROBE", traceId);

        await _txLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = _snapshotProvider();
            bool stoppedOld = await WaitStopOldTaskGracefullyAsync(state, traceId).ConfigureAwait(false);
            if (!stoppedOld)
                return OperationResult.Fail("旧任务未能在 6.5 秒内停稳，已中止触发 Pulonia 计划。", "STOP_OLD_TIMEOUT", traceId);

            var res = await _externalProbe.TriggerPuloniaPlanAsync(state.BgiRootPath, cleanId).ConfigureAwait(false);
            if (_operations != null)
            {
                var (rec, _) = _operations.BeginOperation(
                    "PULONIA_RUN",
                    $"Pulonia 原生计划 [{cleanId}]",
                    session,
                    state.CurrentAccount.AccountKey,
                    state.CurrentAccount.DisplayLabel);
                _operations.MarkExecutionOutcome(
                    rec.OperationId,
                    res.Ok ? Companion.Core.Operations.OperationExecutionState.Dispatched : Companion.Core.Operations.OperationExecutionState.Failed,
                    res.Ok ? Companion.Core.Operations.OperationGoalOutcome.Pending : Companion.Core.Operations.OperationGoalOutcome.Failed,
                    res.Message,
                    res.Ok ? "原生计划已交由 BetterGI 接管，可发「状态」或「截屏」观察进度" : "请确认 BetterGI 版本 >= 0.67.0 且计划 ID 正确",
                    isFailure: !res.Ok);
            }
            return res.Ok
                ? OperationResult.Success(res.Message, traceId)
                : OperationResult.Fail(res.Message, res.ErrorCode, traceId);
        }
        finally { _txLock.Release(); }
    }
}
