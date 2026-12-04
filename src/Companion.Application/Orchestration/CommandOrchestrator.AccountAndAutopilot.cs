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
/// CommandOrchestrator 多账号免密切换、空号待命与全号自动巡航模块（F01 职责拆分）
/// </summary>
public sealed partial class CommandOrchestrator
{
    /// <summary>
    /// 真·空号不登录待命（先停稳任务 + 关原神释放登录态，再封存最终进度，0 顶号风险！）
    /// </summary>
    public async Task<OperationResult> EnterNoAccountStandbyAsync()
    {
        string traceId = NewTraceId();
        await _txLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var snap = _snapshotProvider();
            string curKey = snap.CurrentAccount.AccountKey;
            string curUid = snap.CurrentAccount.Uid;
            string curLabel = snap.CurrentAccount.DisplayLabel;
            _logger.Info("Orchestrator", $"进入空号不登录待命 (当前={curLabel})", traceId);

            if (!_isInsideAutopilotCall && IsAutopilotRunning)
            {
                _autopilotPreemptedByUser = true;
            }

            if (!string.IsNullOrWhiteSpace(curUid))
                _vault.SaveCurrentRegistryProfile(curKey, curUid, snap.CurrentAccount.Alias);

            // Bug-21 + A05 + E07 修复：先停稳 BetterGI 任务并仅在目标会话内安全关闭原神，确认停稳后再封存最终断点与排班！
            bool stoppedOld = await WaitStopOldTaskGracefullyAsync(snap, traceId).ConfigureAwait(false);
            if (!stoppedOld)
                return OperationResult.Fail("旧任务未能在 6.5 秒内停稳，已中止进入空号待命，请稍后重试。", "STOP_OLD_TIMEOUT", traceId);

            int targetSessionId = (snap.IsChildSession && snap.ChildSessionId.HasValue && snap.ChildSessionId.Value > 0)
                ? (int)snap.ChildSessionId.Value
                : (Environment.ProcessId > 0 ? System.Diagnostics.Process.GetCurrentProcess().SessionId : -1);
            var (hadGame, allExited, abortReason) = await _driver.CloseScopedGenshinProcessesSafelyAsync(targetSessionId, null, 3000).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(abortReason))
                return OperationResult.Fail(abortReason, "GAME_CLOSE_SCOPE_ABORT", traceId);
            if (hadGame && !allExited)
                return OperationResult.Fail("目标会话内的原神进程未能在 7 秒内完全退出，为防顶号已中止空号待命，请检查画面。", "GAME_CLOSE_TIMEOUT", traceId);

            if (!string.IsNullOrWhiteSpace(curKey))
            {
                AccountKeyBeforeAway = curKey;
                _vault.ArchiveCurrentProgressFile(snap.BgiRootPath, curKey);
                _vault.SwapAccountSchedulePlan(snap.BgiRootPath, curKey, null);
            }
            IsInNoAccountStandby = true;
            InvalidateActivePowerCountdown("进入空号待命");

            string note = !hadGame
                ? "原神原本未运行，现已进入【空号不登录待命】。"
                : "已安全关闭目标会话内的原神，当前电脑不登录任何账号（0 顶号风险、0 显存占用）！";

            return OperationResult.Success($"🚪 已为【{curLabel}】封存进度：\n• {note}\n👉 玩完发「我不玩了」或「换回我的号」自动恢复，或发「换号」改刷另一个号！", traceId);
        }
        finally { _txLock.Release(); }
    }

    /// <summary>
    /// 恢复上号 / 切回原号（Bug-01 + V2-Bug-03 修复：绝不在当前已是目标号或已手动切回主号后乱切朋友号！）
    /// </summary>
    public async Task<OperationResult> RestorePrimaryAccountAsync()
    {
        string traceId = NewTraceId();
        var snap = _snapshotProvider();
        string curKey = snap.CurrentAccount.AccountKey;
        string curUid = snap.CurrentAccount.Uid;

        if (!string.IsNullOrWhiteSpace(AccountKeyBeforeAway))
        {
            string target = AccountKeyBeforeAway;
            bool alreadyOnTarget = !IsInNoAccountStandby &&
                                   snap.IsGenshinProcessRunning &&
                                   (string.Equals(target, curKey, StringComparison.OrdinalIgnoreCase) ||
                                    (!string.IsNullOrWhiteSpace(curUid) && string.Equals(target, $"uid:{curUid}", StringComparison.OrdinalIgnoreCase)));
            if (alreadyOnTarget)
            {
                AccountKeyBeforeAway = string.Empty;
                return OperationResult.Success("ℹ 当前已在原账号运行中，无需重新切号（如需切其他号请直接说「换号」或「切号 朋友」）。", traceId);
            }
            var swRes = await SwitchAccountFromVaultAsync(target, null).ConfigureAwait(false);
            if (swRes.Ok) AccountKeyBeforeAway = string.Empty; // 仅在真正切回成功后才清空原号记忆，防止切号失败丢失退路！
            return swRes;
        }
        if (IsInNoAccountStandby || !snap.IsGenshinProcessRunning)
        {
            var first = _vault.GetProfileByIndex(1);
            if (first != null) return await SwitchAccountFromVaultAsync(first.AccountKey, null).ConfigureAwait(false);
        }
        return OperationResult.Success("ℹ 当前已在原账号运行中，无需重新切号（如需切其他号请直接说「换号」或「切号 朋友」）。", traceId);
    }

    /// <summary>
    /// 全自动双号/多号免密切换事务（停稳旧任务 + 90 秒保护锁 + 关旧游戏 + 清理并写新凭证 + 切换独立断点 + 联动重开原神！）
    /// 注意：纯换号（overridePlan == null）默认安全进大世界原地待命，绝不擅自重跑几天前遗留的历史排班！
    /// </summary>
    public async Task<OperationResult> SwitchAccountFromVaultAsync(
        string? query,
        FarmPlan? overridePlan,
        bool autoResumeSavedPlan = false)
    {
        string traceId = NewTraceId();
        await _txLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var snap = _snapshotProvider();
            string bgiRoot = snap.BgiRootPath;
            string prevKey = snap.CurrentAccount.AccountKey;
            string prevUid = snap.CurrentAccount.Uid;

            var profiles = _vault.GetProfiles();
            if (profiles.Count == 0 && !string.IsNullOrWhiteSpace(prevUid))
            {
                _vault.SaveCurrentRegistryProfile(prevKey, prevUid, snap.CurrentAccount.Alias);
                profiles = _vault.GetProfiles();
            }
            if (profiles.Count == 0)
                return OperationResult.Fail("账号保险箱暂无免密凭证。请先登录一次原神进大世界自动归档。", "VAULT_EMPTY", traceId);

            string cleanQ = (query ?? string.Empty).Trim();
            SavedAccountProfile? target;
            if (string.IsNullOrEmpty(cleanQ))
            {
                string exKey = IsInNoAccountStandby && !string.IsNullOrWhiteSpace(AccountKeyBeforeAway) ? AccountKeyBeforeAway : prevKey;
                string exUid = IsInNoAccountStandby ? string.Empty : prevUid;
                target = _vault.FindOtherProfile(exKey, exUid, _settings.Current.AccountAliases) ?? (IsInNoAccountStandby ? profiles[0] : null);
                if (target == null) return OperationResult.Fail("保险箱目前仅存档了 1 个账号，请先在电脑登录第 2 个号自动存档后再双号互切。", "ONLY_ONE_ACC", traceId);
            }
            else if (cleanQ.Length <= 2 && int.TryParse(cleanQ, out int idx))
            {
                target = _vault.GetProfileByIndex(idx);
            }
            else
            {
                target = _vault.FindProfile(cleanQ, _settings.Current.AccountAliases);
            }

            if (target == null)
                return OperationResult.Fail($"未在免密保险箱中找到账号「{cleanQ}」。", "ACC_NOT_FOUND", traceId);

            string targetLabel = !string.IsNullOrWhiteSpace(target.Alias) ? $"{target.Alias} ({target.MaskedUid})" : target.MaskedUid;
            bool isSame = !string.IsNullOrWhiteSpace(prevUid) && string.Equals(prevUid, target.Uid, StringComparison.Ordinal);
            _logger.Info("Orchestrator", $"开始全自动换号事务 -> {targetLabel} (same={isSame})", traceId);

            bool wasInNoAccountStandby = IsInNoAccountStandby;
            if (!wasInNoAccountStandby && !isSame && !string.IsNullOrWhiteSpace(prevUid))
            {
                _vault.SaveCurrentRegistryProfile(prevKey, prevUid, snap.CurrentAccount.Alias);
            }

            if (!_isInsideAutopilotCall && IsAutopilotRunning)
            {
                _autopilotPreemptedByUser = true;
            }

            // 1. 先停稳旧任务（A04/A05：若旧任务未能停稳则立即中止切号，绝不强杀正在跑图的旧任务）
            bool stoppedOld = await WaitStopOldTaskGracefullyAsync(snap, traceId).ConfigureAwait(false);
            if (!stoppedOld)
                return OperationResult.Fail("旧任务未能在 6.5 秒内停稳，为防进度丢失与串号已中止换号。", "STOP_OLD_TIMEOUT", traceId);
            IsSwitchingAccount = true;

            // 安全关闭当前目标会话内的旧原神（E07 修复：严格限定目标 SessionId，禁止跨会话误杀其他桌面的游戏！）
            int targetSessionId = (snap.IsChildSession && snap.ChildSessionId.HasValue && snap.ChildSessionId.Value > 0)
                ? (int)snap.ChildSessionId.Value
                : Environment.ProcessId > 0 ? System.Diagnostics.Process.GetCurrentProcess().SessionId : -1;
            var (hadOld, oldExited, abortReason) = await _driver.CloseScopedGenshinProcessesSafelyAsync(targetSessionId, null, 3000).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(abortReason))
                return OperationResult.Fail(abortReason, "GAME_CLOSE_SCOPE_ABORT", traceId);
            if (hadOld && !oldExited)
                return OperationResult.Fail("目标会话内的旧原神进程未能在 7 秒内退出，为防串号已中止切换。", "GAME_CLOSE_TIMEOUT", traceId);

            // 2. 原子写入新凭证（AccountVaultStore 内置全量备份与失败回滚）+ 切换独立 progress.json + 独立计划
            string swapFrom = wasInNoAccountStandby ? string.Empty : prevKey;
            var appRes = _vault.ApplyProfileAndSwapProgress(bgiRoot, swapFrom, target);
            if (!appRes.Ok) return appRes with { TraceId = traceId };

            // A04 修复：暂存待提交的 AccountKeyBeforeAway 变更，必须等到目标号计划部署且拉起确认成功后再提交，避免部署/拉起失败时丢失回原号记忆！
            string nextAccountKeyBeforeAway = AccountKeyBeforeAway;
            if (!wasInNoAccountStandby && !isSame)
            {
                bool returningHome = !string.IsNullOrWhiteSpace(AccountKeyBeforeAway) &&
                                     (string.Equals(AccountKeyBeforeAway, target.AccountKey, StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(AccountKeyBeforeAway, $"uid:{target.Uid}", StringComparison.OrdinalIgnoreCase));
                if (returningHome)
                {
                    nextAccountKeyBeforeAway = string.Empty;
                }
                else if (string.IsNullOrWhiteSpace(AccountKeyBeforeAway) && !string.IsNullOrWhiteSpace(prevKey))
                {
                    nextAccountKeyBeforeAway = prevKey;
                }
            }

            var savedTargetPlan = _vault.SwapAccountSchedulePlan(bgiRoot, swapFrom, target.AccountKey);
            if (!string.IsNullOrWhiteSpace(target.Uid))
            {
                _lockAccountSwitchCallback?.Invoke(target.Uid, TimeSpan.FromSeconds(90));
                _forceReportUidCallback?.Invoke(target.Uid);
            }
            IsInNoAccountStandby = false;
            _resetSessionBaselineCallback?.Invoke();

            // 3. 拉起 BetterGI 联动重开原神：仅在用户明确指定了新任务（或显式授权续刷旧排班）时才开刷，纯换号一律原地待命绝不诈尸跑旧排班！
            var planToRun = (overridePlan != null && overridePlan.Stages.Count > 0)
                ? overridePlan
                : (autoResumeSavedPlan && savedTargetPlan != null && savedTargetPlan.Stages.Count > 0 ? savedTargetPlan : null);

            if (planToRun != null)
            {
                planToRun.OwnerAccountKey = target.AccountKey;
                var targetPref = _settings.Current.TryGetAccountPreference(target.AccountKey);
                planToRun.PreferNahidaRoutes = targetPref?.HasNahida ?? false;
                planToRun.EnableBagSync = _settings.Current.EnableNahidaBagSync && planToRun.PreferNahidaRoutes;
                StagePartyResolver.ApplyDefaultParties(planToRun, targetPref);

                var dep = _bridge.SaveAndDeployPlan(bgiRoot, planToRun);
                if (!dep.Ok) return OperationResult.Fail($"{dep.Message}（已保留原号回退记忆，可重试或发「换回我的号」恢复）", dep.ErrorCode, traceId);
                var act = await ActivateSchedulerAndConfirmAsync(bgiRoot, snap.IsChildSession, $"【{targetLabel}】", traceId).ConfigureAwait(false);
                if (!act.Ok) return OperationResult.Fail($"{act.Message}\n👉 已保留原号回退记忆，可稍后重试或发「换回我的号」切回。", act.ErrorCode, traceId);

                AccountKeyBeforeAway = nextAccountKeyBeforeAway;
                string chain = string.Join(" → ", planToRun.Stages.Select(s => s.GroupName));
                bool isColdUnconfirmed = act.Message.Contains("冷启动", StringComparison.Ordinal);
                string stepSummary = isColdUnconfirmed
                    ? "① 凭证已切换 → ② 冷启动请求已下发 → ③ 引擎心跳等待中 → ④ 进大世界核实后将执行目标"
                    : "① 凭证已切换 → ② 启动请求已下发 → ③ 引擎心跳已确认 → ④ 正在进大世界并执行目标";
                return OperationResult.Success($"🔄 换号推进中 → 【{targetLabel}】\n• 进度：{stepSummary}\n• 附带目标：【{chain}】", traceId);
            }
            else
            {
                var standbyPlan = new FarmPlan { OwnerAccountKey = target.AccountKey, ResumeFromBreakpoint = true, StandbyOnComplete = true, Stages = new() };
                var dep = _bridge.SaveAndDeployPlan(bgiRoot, standbyPlan, new Dictionary<string, object>
                {
                    ["type"] = "AUTO_ENTER_STANDBY",
                    ["accountLabel"] = targetLabel
                });
                if (!dep.Ok) return OperationResult.Fail($"{dep.Message}（已保留原号回退记忆，可重试或发「换回我的号」恢复）", dep.ErrorCode, traceId);
                var act = await ActivateSchedulerAndConfirmAsync(bgiRoot, snap.IsChildSession, $"【{targetLabel}】免密进大世界待命", traceId).ConfigureAwait(false);
                if (!act.Ok) return OperationResult.Fail($"{act.Message}\n👉 已保留原号回退记忆，可稍后重试或发「换回我的号」切回。", act.ErrorCode, traceId);

                AccountKeyBeforeAway = nextAccountKeyBeforeAway;
                bool isColdUnconfirmed = act.Message.Contains("冷启动", StringComparison.Ordinal);
                string stepSummary = isColdUnconfirmed
                    ? "① 凭证已切换 → ② 冷启动请求已下发 → ③ 引擎心跳等待中 → ④ 待进入大世界后原地待命（请稍后发「状态」确认）"
                    : "① 凭证已切换 → ② 启动请求已下发 → ③ 引擎心跳已确认 → ④ 正在进大世界待命（约 20~40 秒后可发指令开刷）";
                string oldPlanNote = (savedTargetPlan != null && savedTargetPlan.Stages.Count > 0)
                    ? $"\n• 已安全待命，未自动重跑该号历史排班（{string.Join(" → ", savedTargetPlan.Stages.Select(s => s.GroupName))}），请直接发指令指定新任务！"
                    : string.Empty;
                return OperationResult.Success($"🔄 换号推进中 → 【{targetLabel}】\n• 进度：{stepSummary}{oldPlanNote}", traceId);
            }
        }
        finally
        {
            IsSwitchingAccount = false;
            _txLock.Release();
        }
    }

    public void RaiseProactiveNotification(string message) => ProactiveNotificationRequested?.Invoke(message);

    public OperationResult CancelMultiAccountAutopilot()
    {
        var cts = _autopilotCts;
        if (cts == null || cts.IsCancellationRequested)
            return OperationResult.Fail("当前没有正在运行的多号全自动巡航任务。");
        try { cts.Cancel(); } catch { }
        AutopilotStatusText = "正在中止多号巡航...";
        return OperationResult.Success("已发送中止信号，多号全自动巡航将停止继续切换下一个账号。");
    }

    /// <summary>
    /// 多账号全自动巡航引擎（Multi-Account Autopilot）：
    /// 自动遍历免密保险箱内全部账号 → 逐号安全切号 → 按设定执行（一条龙 / 秘境清体力 / 地脉清体力）→
    /// 单号超时/失败安全熔断不拖累后续账号 → 汇总多号联合战报并执行电源收尾动作！
    /// </summary>
    public OperationResult StartMultiAccountAutopilot(
        string mode = "一条龙",
        PostCompletionPowerAction powerAfter = PostCompletionPowerAction.None,
        string? domainOrLeyLineTarget = null,
        int perAccountTimeoutMinutes = 45)
    {
        string traceId = NewTraceId();
        var profiles = _vault.GetProfiles().ToList();
        if (profiles.Count == 0)
            return OperationResult.Fail("账号保险箱暂无免密账号。请至少在电脑登录一次原神进大世界自动归档。", "VAULT_EMPTY", traceId);

        CancellationTokenSource cts;
        string cleanMode = string.IsNullOrWhiteSpace(mode) ? "一条龙" : mode.Trim();
        int timeoutMin = Math.Clamp(perAccountTimeoutMinutes, 5, 180);
        // B01 修复：在锁内原子检查并占有巡航所有权，杜绝桌面与 QQ 并发重复启动！
        lock (_autopilotLock)
        {
            if (IsAutopilotRunning)
                return OperationResult.Fail($"已有正在进行的多号巡航（{AutopilotStatusText}），请先发「取消巡航」后再重新发起。", "AUTOPILOT_BUSY", traceId);

            cts = new CancellationTokenSource();
            _autopilotCts = cts;
            _autopilotPreemptedByUser = false;
            _autopilotOwnerAccountKey = string.Empty;
            AutopilotStatusText = $"巡航中 ({cleanMode})：共 {profiles.Count} 个账号";
        }

        string accountListStr = string.Join(" → ", profiles.Select(p => string.IsNullOrWhiteSpace(p.Alias) ? p.MaskedUid : p.Alias));
        _logger.Info("Autopilot", $"启动多号全自动巡航 [{cleanMode}]，账号序列={accountListStr}，收尾动作={powerAfter}", traceId);

        _ = Task.Run(async () =>
        {
            var reportLines = new List<string>();
            int okCount = 0;
            int failCount = 0;
            var ct = cts.Token;

            try
            {
                for (int i = 0; i < profiles.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_autopilotPreemptedByUser)
                    {
                        reportLines.Add("• 检测到前台手动指令接管，已安全中止后续多号巡航（不干扰你当前操作）");
                        break;
                    }

                    var profile = profiles[i];
                    _autopilotOwnerAccountKey = profile.AccountKey;
                    string label = string.IsNullOrWhiteSpace(profile.Alias) ? profile.MaskedUid : $"{profile.Alias}({profile.MaskedUid})";
                    AutopilotStatusText = $"巡航 ({i + 1}/{profiles.Count})：{label} · {cleanMode}";
                    RaiseProactiveNotification($"[多号巡航 {i + 1}/{profiles.Count}] 开始处理账号【{label}】· 模式：{cleanMode}");

                    try
                    {
                        FarmPlan? planForAccount = BuildAutopilotPlanForAccount(cleanMode, domainOrLeyLineTarget);
                        _isInsideAutopilotCall = true;
                        OperationResult swRes;
                        try
                        {
                            swRes = await SwitchAccountFromVaultAsync(profile.AccountKey, planForAccount).ConfigureAwait(false);
                        }
                        finally { _isInsideAutopilotCall = false; }

                        if (!swRes.Ok)
                        {
                            failCount++;
                            reportLines.Add($"• {label}：切号失败（{swRes.Message}），已跳过");
                            continue;
                        }

                        if (planForAccount == null)
                        {
                            bool entered = await WaitUntilConditionAsync(
                                () =>
                                {
                                    if (_autopilotPreemptedByUser) return true;
                                    var s = _snapshotProvider();
                                    return s.Phase is SessionRunPhase.StandbyReady or SessionRunPhase.Idle && s.IsGenshinProcessRunning;
                                },
                                TimeSpan.FromSeconds(105),
                                ct).ConfigureAwait(false);

                            if (_autopilotPreemptedByUser)
                            {
                                reportLines.Add($"• {label}：等待进大世界期间被前台手动指令接管，已停止巡航");
                                break;
                            }
                            if (!entered)
                            {
                                failCount++;
                                reportLines.Add($"• {label}：切号进入大世界超时（可能需要重新验证登录），已安全跳过");
                                continue;
                            }

                            _isInsideAutopilotCall = true;
                            OperationResult odRes;
                            try
                            {
                                odRes = await LaunchOneDragonAsync("默认配置").ConfigureAwait(false);
                            }
                            finally { _isInsideAutopilotCall = false; }

                            if (!odRes.Ok)
                            {
                                failCount++;
                                reportLines.Add($"• {label}：触发一条龙失败（{odRes.Message}），已跳过");
                                continue;
                            }
                        }

                        // B01 修复 1：必须先观测到该账号真正进入运行态（Running），直接 Offline 或未开跑均计异常！
                        bool observedStarted = await WaitUntilConditionAsync(
                            () =>
                            {
                                if (_autopilotPreemptedByUser) return true;
                                var s = _snapshotProvider();
                                return s.IsActivelyWorking || s.Phase == SessionRunPhase.Offline;
                            },
                            TimeSpan.FromSeconds(45),
                            ct).ConfigureAwait(false);

                        if (_autopilotPreemptedByUser)
                        {
                            reportLines.Add($"• {label}：启动后被前台手动指令接管，已停止巡航");
                            break;
                        }

                        var startSnap = _snapshotProvider();
                        if (!observedStarted || startSnap.Phase == SessionRunPhase.Offline)
                        {
                            failCount++;
                            reportLines.Add($"• {label}：未观测到任务正常启动（当前状态：{startSnap.PhaseDisplayName}），已计异常并跳过");
                            continue;
                        }
                        string observedRunId = startSnap.EngineRunId;

                        // B01 修复 2：等待同一账号/运行的终态；Offline / 前台抢占 / 账号被切走 / LastRunWasIncomplete 严禁算作完成！
                        bool reachedTerminal = await WaitUntilConditionAsync(
                            () =>
                            {
                                if (_autopilotPreemptedByUser) return true;
                                var s = _snapshotProvider();
                                bool accountDrifted = !string.IsNullOrWhiteSpace(s.CurrentAccount.AccountKey) &&
                                                      !string.Equals(s.CurrentAccount.AccountKey, "default", StringComparison.OrdinalIgnoreCase) &&
                                                      !string.Equals(s.CurrentAccount.AccountKey, profile.AccountKey, StringComparison.OrdinalIgnoreCase);
                                if (accountDrifted) return true;
                                return s.Phase is SessionRunPhase.StandbyReady or SessionRunPhase.Idle or SessionRunPhase.Offline;
                            },
                            TimeSpan.FromMinutes(timeoutMin),
                            ct).ConfigureAwait(false);

                        var finalSnap = _snapshotProvider();
                        bool drifted = !string.IsNullOrWhiteSpace(finalSnap.CurrentAccount.AccountKey) &&
                                       !string.Equals(finalSnap.CurrentAccount.AccountKey, "default", StringComparison.OrdinalIgnoreCase) &&
                                       !string.Equals(finalSnap.CurrentAccount.AccountKey, profile.AccountKey, StringComparison.OrdinalIgnoreCase);
                        bool runMismatch = !string.IsNullOrWhiteSpace(observedRunId) &&
                                           !string.IsNullOrWhiteSpace(finalSnap.EngineRunId) &&
                                           !string.Equals(observedRunId, finalSnap.EngineRunId, StringComparison.Ordinal);

                        if (_autopilotPreemptedByUser || drifted || runMismatch)
                        {
                            reportLines.Add($"• {label}：检测到前台切号或手动接管，已礼让退出巡航（未中断当前任务）");
                            break;
                        }

                        if (!reachedTerminal)
                        {
                            failCount++;
                            _isInsideAutopilotCall = true;
                            try { await StopCurrentTaskAsync().ConfigureAwait(false); }
                            finally { _isInsideAutopilotCall = false; }
                            reportLines.Add($"• {label}：超过单号上限 {timeoutMin} 分钟已触发熔断中止，继续下一账号");
                        }
                        else if (finalSnap.Phase == SessionRunPhase.Offline)
                        {
                            failCount++;
                            reportLines.Add($"• {label}：运行期间 BetterGI 离线或异常退出，已计异常（未算作完成）");
                        }
                        else if (finalSnap.LastRunWasIncomplete)
                        {
                            failCount++;
                            reportLines.Add($"• {label}：存在未完成/失败路线（{finalSnap.LastIncompleteReason}），已计异常");
                        }
                        else
                        {
                            okCount++;
                            reportLines.Add($"• {label}：已完成 · 本次收获 {finalSnap.SessionTotalLootCount} 件");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        failCount++;
                        reportLines.Add($"• {label}：执行异常（{ex.Message}），已跳过");
                    }
                }

                // E05 修复：巡航正常结束后显式触发 30 秒电源倒计时（无成功账号或被抢占时不盲目关机！）
                bool shouldTriggerPower = powerAfter != PostCompletionPowerAction.None && okCount > 0 && !_autopilotPreemptedByUser;
                string powerNote = shouldTriggerPower
                    ? $"\n已按预定策略立即启动 30 秒后执行：{powerAfter}（发送「取消关机」可撤销）。"
                    : (powerAfter != PostCompletionPowerAction.None ? "\n⚠ 本次巡航无成功完成账号或已被手动接管，已安全跳过自动电源动作。" : string.Empty);
                if (shouldTriggerPower)
                {
                    SetPendingPowerAction(powerAfter, boundRunId: $"autopilot:{traceId}", triggerImmediately: true);
                }

                string summary =
                    $"多号全自动巡航已结束（模式：{cleanMode} | 成功 {okCount} / 异常跳过 {failCount}）\n" +
                    string.Join("\n", reportLines) +
                    powerNote;
                _logger.Info("Autopilot", summary, traceId);
                RaiseProactiveNotification(summary);
            }
            catch (OperationCanceledException)
            {
                string cancelSummary = $"多号全自动巡航已手动中止（已处理 {okCount + failCount}/{profiles.Count} 个账号）\n" + string.Join("\n", reportLines);
                _logger.Info("Autopilot", cancelSummary, traceId);
                RaiseProactiveNotification(cancelSummary);
            }
            finally
            {
                lock (_autopilotLock)
                {
                    AutopilotStatusText = string.Empty;
                    _autopilotOwnerAccountKey = string.Empty;
                    if (ReferenceEquals(_autopilotCts, cts)) _autopilotCts = null;
                }
                cts.Dispose();
            }
        });

        string powerDesc = powerAfter != PostCompletionPowerAction.None ? $"，全部完成后将启动 30 秒倒计时执行 {powerAfter}" : string.Empty;
        return OperationResult.Success(
            $"已启动多号全自动巡航（模式：{cleanMode}，共 {profiles.Count} 个账号：{accountListStr}）{powerDesc}。\n" +
            $"单号超时上限 {timeoutMin} 分钟（BetterGI 离线或异常不会误算完成）；发送「取消巡航」或前台手动操作可随时中止。",
            traceId);
    }

    private static FarmPlan? BuildAutopilotPlanForAccount(string mode, string? target)
    {
        if (mode.Contains("一条龙", StringComparison.OrdinalIgnoreCase) || mode.Contains("日常", StringComparison.OrdinalIgnoreCase))
            return null; // null 代表切号进大世界后拉起原生一条龙

        if (mode.Contains("地脉", StringComparison.OrdinalIgnoreCase) || mode.Contains("摩拉", StringComparison.OrdinalIgnoreCase) || mode.Contains("经验", StringComparison.OrdinalIgnoreCase))
        {
            string leyType = (mode.Contains("经验", StringComparison.OrdinalIgnoreCase) || (target?.Contains("经验", StringComparison.OrdinalIgnoreCase) == true))
                ? "启示之花"
                : "藏金之花";
            return new FarmPlan
            {
                StandbyOnComplete = true,
                ResumeFromBreakpoint = false,
                Stages = new List<FarmStage>
                {
                    new FarmStage
                    {
                        TaskKind = FarmTaskKinds.AutoLeyLine,
                        GroupName = $"地脉·{leyType}",
                        SourceKey = $"leyline:{leyType}",
                        LeyLineType = leyType,
                        LeyLineCountry = "蒙德",
                        RoundCount = 0, // 0 = 清空原粹/浓缩树脂，严格不耗脆弱树脂
                        AllowFragileResin = false
                    },
                    new FarmStage { TaskKind = FarmTaskKinds.ClaimDaily, GroupName = "领取历练点奖励", SourceKey = "claim:daily" }
                }
            };
        }

        // 清体力秘境 + 顺手领取历练点奖励
        string domain = string.IsNullOrWhiteSpace(target) ? string.Empty : target.Trim();
        var stages = new List<FarmStage>();
        if (!string.IsNullOrWhiteSpace(domain))
        {
            stages.Add(new FarmStage
            {
                TaskKind = FarmTaskKinds.AutoDomain,
                GroupName = domain,
                SourceKey = $"domain:{domain}",
                DomainName = domain,
                RoundCount = 0,
                AllowFragileResin = false
            });
        }
        else
        {
            stages.Add(new FarmStage
            {
                TaskKind = FarmTaskKinds.Solo,
                SoloTaskName = "AutoDomain",
                GroupName = "自动秘境(清体力)"
            });
        }
        stages.Add(new FarmStage { TaskKind = FarmTaskKinds.ClaimDaily, GroupName = "领取历练点奖励", SourceKey = "claim:daily" });
        return new FarmPlan { StandbyOnComplete = true, ResumeFromBreakpoint = false, Stages = stages };
    }

}
