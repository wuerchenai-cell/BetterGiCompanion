using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Scheduling;
using Companion.Infrastructure.Storage;

namespace Companion.Infrastructure.BetterGi;

/// <summary>
/// 独立工程化调度引擎桥接器：
/// 从 EmbeddedResource 释放 main.js (EngineVersion=4) 并带语义版本守卫（绝不降级回写旧脚本）、
/// 管理 schedule.json / command_queue.json / progress.json / triggers_pref.json 与配置组预设生成！
/// </summary>
public sealed class SchedulerEngineBridge : ISchedulerEngineBridge
{
    public const string JsFolderName = "HudTimeScheduler";
    public const int CurrentEngineVersion = 11;
    public const int MaxUnackedCommands = 100;
    private const int MaxRetainedAckedCommands = 20;
    public static readonly string[] BundledAutoFightFiles =
    {
        "通用全角色循环(伴随内置).txt",
        "通用草神采集护航(伴随内置).txt",
        "通用挖矿护盾队(伴随内置).txt"
    };
    public string ScriptGroupName => ScheduleConstants.SchedulerGroupName;

    static SchedulerEngineBridge()
    {
        // F01：由基础设施层统一注入路线文件读取器，确保 Companion.Core 零文件 IO 依赖
        NahidaBagSyncAdvisor.RouteContentReader = ReadAutoPathingRouteContent;
    }

    public static string? ReadAutoPathingRouteContent(string bgiRoot, string relativeRoutePath)
    {
        if (string.IsNullOrWhiteSpace(bgiRoot) || string.IsNullOrWhiteSpace(relativeRoutePath)) return null;
        string autoPathingRoot = Path.Combine(bgiRoot, "User", "AutoPathing");
        if (!Directory.Exists(autoPathingRoot)) return null;
        string fullPath = Path.Combine(autoPathingRoot, relativeRoutePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(fullPath)) return null;
        return File.ReadAllText(fullPath, Encoding.UTF8);
    }

    private readonly string _dataDirectory;
    private readonly ITargetCatalogProvider _catalog;
    private readonly IAuditLogger _logger;
    private readonly object _queueLock = new();
    private readonly object _rtCacheLock = new();
    private readonly Dictionary<string, (SchedulerRuntimeState State, DateTime ReadAtUtc)> _lastValidRuntimeCache = new(StringComparer.OrdinalIgnoreCase);

    public SchedulerEngineBridge(string dataDirectory, ITargetCatalogProvider catalog, IAuditLogger logger)
    {
        _dataDirectory = dataDirectory;
        _catalog = catalog;
        _logger = logger;
    }

    public static string GetJsDir(string bgiRoot) => Path.Combine(bgiRoot, "User", "JsScript", JsFolderName);

    public OperationResult EnsureEngineDeployed(string bgiRoot, bool forceOverwriteScript = false)
    {
        try
        {
            string jsDir = GetJsDir(bgiRoot);
            Directory.CreateDirectory(jsDir);

            string mainJsPath = Path.Combine(jsDir, "main.js");
            string manifestPath = Path.Combine(jsDir, "manifest.json");

            // V2-Bug-07 修复：版本守卫拒绝降级回写旧版，同时对同版本热修补通过内容哈希自动更新磁盘脚本！
            int diskVer = ReadDiskEngineVersion(mainJsPath);
            string embeddedMain = ReadEmbeddedText("Companion.SchedulerEngine.main.js");
            bool sameVerContentDiff = diskVer == CurrentEngineVersion && !DiskTextMatchesEmbedded(mainJsPath, embeddedMain);
            if (forceOverwriteScript || diskVer < CurrentEngineVersion || sameVerContentDiff)
            {
                AtomicFileStore.WriteAllTextAtomic(mainJsPath, embeddedMain);
                AtomicFileStore.WriteAllTextAtomic(manifestPath, ReadEmbeddedText("Companion.SchedulerEngine.manifest.json"));
                string reason = sameVerContentDiff ? "同版本热修补哈希更新" : $"v{diskVer} -> v{CurrentEngineVersion}";
                _logger.Info("SchedulerBridge", $"已部署/升级独立调度引擎 main.js ({reason})");
            }

            // 预初始化所有读取文件，彻底消灭 BetterGI ReadTextSync 文件不存在红字报错！
            EnsureFileIfMissing(Path.Combine(jsDir, "progress.json"), "{}");
            EnsureFileIfMissing(Path.Combine(jsDir, "command_queue.json"), "{\"latestSeq\":0,\"commands\":[]}");
            EnsureFileIfMissing(Path.Combine(jsDir, "triggers_pref.json"), "[\"AutoPick\"]");

            EnsureSchedulerScriptGroup(bgiRoot);
            int deployedCombat = DeployBundledAutoFightScripts(bgiRoot, forceOverwriteScript);
            string extra = deployedCombat > 0 ? $"，并已自动安装 {deployedCombat} 套软件自带通用战斗脚本" : string.Empty;
            return OperationResult.Success($"调度引擎、内置脚本与配置组已就绪{extra}");
        }
        catch (Exception ex)
        {
            _logger.Error("SchedulerBridge", $"部署调度引擎失败：{ex.Message}");
            return OperationResult.Fail($"部署调度引擎失败：{ex.Message}", "BRIDGE_DEPLOY_ERR");
        }
    }

    /// <summary>
    /// 释放软件自带的通用 AutoFight 战斗策略包到 BetterGI/User/AutoFight（不覆盖用户已有自定义文件，除非强制重置）
    /// </summary>
    public int DeployBundledAutoFightScripts(string bgiRoot, bool forceOverwrite = false)
    {
        int deployed = 0;
        try
        {
            string combatDir = Path.Combine(bgiRoot, "User", "AutoFight");
            Directory.CreateDirectory(combatDir);
            foreach (string fileName in BundledAutoFightFiles)
            {
                string targetPath = Path.Combine(combatDir, fileName);
                string content = ReadEmbeddedText($"Companion.BundledAssets.AutoFight.{fileName}");
                if (!forceOverwrite && File.Exists(targetPath))
                {
                    // 仅当文件保留伴随内置头注释且内容落后于最新内置清单时热更新（避免覆盖用户完全自定义的策略）
                    string existing = File.ReadAllText(targetPath, Encoding.UTF8);
                    bool isCompanionManaged = existing.StartsWith("// BetterGI Companion 内置", StringComparison.Ordinal);
                    if (!isCompanionManaged || string.Equals(existing.Replace("\r\n", "\n"), content.Replace("\r\n", "\n"), StringComparison.Ordinal))
                    {
                        continue;
                    }
                }
                AtomicFileStore.WriteAllTextAtomic(targetPath, content);
                deployed++;
            }
            if (deployed > 0)
            {
                _catalog.InvalidateCache();
                _logger.Info("SchedulerBridge", $"已释放 {deployed} 套软件自带通用战斗策略至 User/AutoFight");
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("SchedulerBridge", $"释放内置战斗策略时跳过部分文件：{ex.Message}");
        }
        return deployed;
    }

    public OperationResult<bool> SaveAndDeployPlan(string bgiRoot, FarmPlan plan, Dictionary<string, object>? startupAction = null)
    {
        bool hasStartup = startupAction != null && startupAction.Count > 0;
        if (!hasStartup && (plan.Stages == null || plan.Stages.Count == 0))
        {
            return OperationResult<bool>.Fail("请至少包含 1 个排班阶段或启动动作。", "PLAN_EMPTY");
        }

        try
        {
            var deployRes = EnsureEngineDeployed(bgiRoot, forceOverwriteScript: false);
            if (!deployRes.Ok) return OperationResult<bool>.Fail(deployRes.Message, deployRes.ErrorCode);

            var runtimeStages = new List<Dictionary<string, object>>();
            if (plan.Stages != null)
            {
                foreach (var stage in plan.Stages)
                {
                    if (string.IsNullOrWhiteSpace(stage.StageId)) stage.StageId = Guid.NewGuid().ToString("N")[..12];
                    var built = BuildRuntimeStage(bgiRoot, stage, plan.EnableBagSync, plan.PreferNahidaRoutes);
                    if (!built.Ok || built.Data == null) return OperationResult<bool>.Fail(built.Message, built.ErrorCode);
                    built.Data["stageId"] = stage.StageId;
                    if (!string.IsNullOrWhiteSpace(stage.OperationId))
                        built.Data["operationId"] = stage.OperationId;
                    built.Data["requirePartySwitch"] = stage.RequirePartySwitch;
                    runtimeStages.Add(built.Data);
                }
            }

            if (runtimeStages.Count > 0)
            {
                string planFile = Path.Combine(_dataDirectory, "hud_schedule_plan.json");
                // Bug-10 保护：当临时单段计划即将覆盖用户已保存的多段排班（>=2段）时，自动备份到 .multi_bak.json！
                if (runtimeStages.Count == 1 && File.Exists(planFile))
                {
                    try
                    {
                        var existing = JsonSerializer.Deserialize<FarmPlan>(File.ReadAllText(planFile, Encoding.UTF8));
                        if (existing != null && existing.Stages.Count >= 2)
                        {
                            File.Copy(planFile, Path.Combine(_dataDirectory, "hud_schedule_plan.multi_bak.json"), overwrite: true);
                        }
                    }
                    catch { }
                }
                AtomicFileStore.WriteAllTextAtomic(planFile, JsonSerializer.Serialize(plan, AtomicFileStore.PrettyJson));
            }

            string planSignature = ComputePlanSignature(runtimeStages, plan.OwnerAccountKey);
            var schedulePayload = new Dictionary<string, object?>
            {
                ["version"] = CurrentEngineVersion,
                ["updatedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ["ownerAccountKey"] = plan.OwnerAccountKey ?? string.Empty,
                ["planSignature"] = planSignature,
                ["resumeFromBreakpoint"] = plan.ResumeFromBreakpoint,
                ["standbyOnComplete"] = plan.StandbyOnComplete,
                ["stages"] = runtimeStages,
                ["startupAction"] = startupAction
            };

            string jsDir = GetJsDir(bgiRoot);
            AtomicFileStore.WriteAllTextAtomic(
                Path.Combine(jsDir, "schedule.json"),
                JsonSerializer.Serialize(schedulePayload, AtomicFileStore.PrettyJson));

            // 实机 Bug #1a 修复：每次冷部署全新 schedule.json 时自动推进 command_queue.json 世代并清空上一次任务的陈旧残留指令（防止前一次未执行的 SWITCH_PARTY 在新任务里诈尸串切！）
            RotateCommandQueueGenerationLocked(jsDir);

            bool createdGroup = EnsureSchedulerScriptGroup(bgiRoot);
            return OperationResult<bool>.Success(createdGroup, $"已部署 {runtimeStages.Count} 段排班");
        }
        catch (Exception ex)
        {
            return OperationResult<bool>.Fail($"部署排班失败：{ex.Message}", "PLAN_DEPLOY_ERR");
        }
    }

    /// <summary>
    /// A05 修复：对规范化完整计划（含全部路线列表、周日序号、树脂开关、区服/国家与所属账号）计算确定性签名，
    /// 彻底避免中间路线或周日序号修改时误复用旧中断现场。
    /// </summary>
    public static string ComputePlanSignature(IReadOnlyList<Dictionary<string, object>> runtimeStages, string? ownerAccountKey = null)
    {
        if (runtimeStages == null || runtimeStages.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        sb.Append((ownerAccountKey ?? string.Empty).Trim().ToLowerInvariant()).Append(';');
        foreach (var st in runtimeStages)
        {
            string kind = st.TryGetValue("taskKind", out var kv) ? Convert.ToString(kv) ?? "pathing" : "pathing";
            string group = st.TryGetValue("groupName", out var gv) ? Convert.ToString(gv) ?? "" : "";
            string solo = st.TryGetValue("soloTaskName", out var sv) ? Convert.ToString(sv) ?? "" : "";
            string dom = st.TryGetValue("domainName", out var dv) ? Convert.ToString(dv) ?? "" : "";
            string sun = st.TryGetValue("sundaySelectedValue", out var snv) ? Convert.ToString(snv) ?? "" : "";
            string salv = st.TryGetValue("autoArtifactSalvage", out var alv) && alv is bool ab && ab ? "1" : "0";
            string frag = st.TryGetValue("allowFragileResin", out var fgv) && fgv is bool fb && fb ? "1" : "0";
            string ley = st.TryGetValue("leyLineType", out var lv) ? Convert.ToString(lv) ?? "" : "";
            string leyCountry = st.TryGetValue("leyLineCountry", out var lcv) ? Convert.ToString(lcv) ?? "" : "";
            string friendParty = st.TryGetValue("friendshipPartyName", out var fpv) ? Convert.ToString(fpv) ?? "" : "";
            string boss = st.TryGetValue("bossName", out var bv) ? Convert.ToString(bv) ?? "" : "";
            string rounds = st.TryGetValue("roundCount", out var rdv) ? Convert.ToString(rdv) ?? "0" : "0";
            string mins = st.TryGetValue("durationMinutes", out var mv) ? Convert.ToString(mv) ?? "0" : "0";
            string tItem = st.TryGetValue("targetItemName", out var tiv) ? Convert.ToString(tiv) ?? "" : "";
            string tCnt = st.TryGetValue("targetItemCount", out var tcv) ? Convert.ToString(tcv) ?? "0" : "0";
            string party = st.TryGetValue("partyName", out var pv) ? Convert.ToString(pv) ?? "" : "";
            int rCnt = 0;
            string allRoutes = "";
            if (st.TryGetValue("routes", out var rv) && rv is IEnumerable<string> routes)
            {
                var arr = routes.ToList();
                rCnt = arr.Count;
                if (rCnt > 0) allRoutes = string.Join(",", arr);
            }
            sb.Append($"{kind}|{group}|{solo}|{dom}|{sun}|{salv}|{frag}|{ley}|{leyCountry}|{friendParty}|{boss}|{rounds}|{mins}|{tItem}|{tCnt}|{party}|{rCnt}|{allRoutes};");
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..16];
    }

    private void RotateCommandQueueGenerationLocked(string jsDir)
    {
        lock (_queueLock)
        {
            try
            {
                string qPath = Path.Combine(jsDir, "command_queue.json");
                string freshGen = Guid.NewGuid().ToString("N")[..12];
                var freshQueue = new JsonObject
                {
                    ["queueGeneration"] = freshGen,
                    ["latestSeq"] = 0,
                    ["commands"] = new JsonArray()
                };
                AtomicFileStore.WriteAllTextAtomic(qPath, freshQueue.ToJsonString(AtomicFileStore.PrettyJson));
            }
            catch { }
        }
    }

    public OperationResult EnqueueCommand(string bgiRoot, Dictionary<string, object> command)
    {
        var det = EnqueueCommandDetailed(bgiRoot, command);
        return det.Ok
            ? OperationResult.Success(det.Message, det.TraceId)
            : OperationResult.Fail(det.Message, det.ErrorCode, det.TraceId);
    }

    public OperationResult<(string QueueGeneration, long Seq)> EnqueueCommandDetailed(string bgiRoot, Dictionary<string, object> command)
    {
        lock (_queueLock)
        {
            try
            {
                string jsDir = GetJsDir(bgiRoot);
                Directory.CreateDirectory(jsDir);
                string qPath = Path.Combine(jsDir, "command_queue.json");

                string queueGen = Guid.NewGuid().ToString("N")[..12];
                long latestSeq = 0;
                var cmds = new List<JsonNode>();
                if (File.Exists(qPath))
                {
                    try
                    {
                        string raw = AtomicFileStore.ReadAllTextSharedWithRetry(qPath) ?? File.ReadAllText(qPath, Encoding.UTF8);
                        var root = JsonNode.Parse(raw);
                        if (root == null) throw new JsonException("队列根节点为空");
                        string existingGen = root["queueGeneration"]?.GetValue<string>() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(existingGen)) queueGen = existingGen;
                        latestSeq = root["latestSeq"]?.GetValue<long>() ?? 0;
                        if (root["commands"] is JsonArray arr)
                        {
                            foreach (var item in arr)
                            {
                                if (item != null) cmds.Add(item.DeepClone());
                            }
                        }
                    }
                    catch (Exception parseEx)
                    {
                        // A06 修复：队列文件损坏时绝不用空队列悄悄覆盖，而是先备份损坏原件并明确返回错误！
                        try
                        {
                            string corruptBak = Path.Combine(jsDir, $"command_queue.corrupt.{DateTime.Now:yyyyMMddHHmmss}.json");
                            File.Copy(qPath, corruptBak, overwrite: true);
                        }
                        catch { }
                        _logger.Error("SchedulerBridge", $"command_queue.json 损坏，已备份原件并中止写入：{parseEx.Message}");
                        return OperationResult<(string, long)>.Fail($"命令队列文件损坏（已保留原件备份）：{parseEx.Message}", "CMD_QUEUE_CORRUPT");
                    }
                }

                // A06 + 跨端 06 修复：严格按同一世代清理已确认旧命令；未消费达上限时触发背压！
                var rt = ReadRuntimeState(bgiRoot);
                bool sameGen = rt != null && Companion.Core.Operations.QueueWatermarkComparer.IsSameGeneration(queueGen, rt.QueueGeneration);
                long ackedWatermark = sameGen ? rt!.LastHandledCmdSeq : 0;

                var ackedList = new List<JsonNode>();
                var unackedList = new List<JsonNode>();
                foreach (var c in cmds)
                {
                    long s = c["seq"]?.GetValue<long>() ?? 0;
                    if (ackedWatermark > 0 && s <= ackedWatermark) ackedList.Add(c);
                    else unackedList.Add(c);
                }

                if (unackedList.Count >= MaxUnackedCommands)
                {
                    return OperationResult<(string, long)>.Fail(
                        $"待生效热命令队列已满（{unackedList.Count}/{MaxUnackedCommands} 条未被引擎消费），已触发背压保护，请等待引擎处理或先清空队列。",
                        "CMD_QUEUE_FULL");
                }

                // 连续单调递增序号（不依赖系统时钟回拨，且同代时严格高于已确认水位）
                long nextSeq = Math.Max(latestSeq, ackedWatermark) + 1;
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                var obj = new JsonObject();
                foreach (var kv in command)
                {
                    obj[kv.Key] = JsonSerializer.SerializeToNode(kv.Value);
                }
                obj["seq"] = nextSeq;
                obj["createdAtMs"] = nowMs;
                obj["createdAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                unackedList.Add(obj);

                var trimmedAcked = ackedList.Count > MaxRetainedAckedCommands
                    ? ackedList.Skip(ackedList.Count - MaxRetainedAckedCommands)
                    : ackedList;
                var finalList = trimmedAcked.Concat(unackedList).ToArray();

                var outRoot = new JsonObject
                {
                    ["queueGeneration"] = queueGen,
                    ["latestSeq"] = nextSeq,
                    ["commands"] = new JsonArray(finalList)
                };
                AtomicFileStore.WriteAllTextAtomic(qPath, outRoot.ToJsonString(AtomicFileStore.PrettyJson));
                return OperationResult<(string, long)>.Success((queueGen, nextSeq), $"热命令 {command.GetValueOrDefault("type")} 已入队 (gen={queueGen}, seq={nextSeq})");
            }
            catch (Exception ex)
            {
                return OperationResult<(string, long)>.Fail($"写入热命令失败：{ex.Message}", "CMD_QUEUE_ERR");
            }
        }
    }

    public OperationResult<string> UndoLastPendingCommand(string bgiRoot)
    {
        lock (_queueLock)
        {
            try
            {
                string qPath = Path.Combine(GetJsDir(bgiRoot), "command_queue.json");
                if (!File.Exists(qPath)) return OperationResult<string>.Fail("当前没有待执行的排班命令可撤回。");

                var rt = ReadRuntimeState(bgiRoot);
                string raw = AtomicFileStore.ReadAllTextSharedWithRetry(qPath) ?? File.ReadAllText(qPath, Encoding.UTF8);
                var root = JsonNode.Parse(raw)?.AsObject();
                var arr = root?["commands"] as JsonArray;
                if (root == null || arr == null || arr.Count == 0)
                    return OperationResult<string>.Fail("队列为空，无可撤回指令。");

                string qGen = root["queueGeneration"]?.GetValue<string>() ?? string.Empty;
                for (int i = arr.Count - 1; i >= 0; i--)
                {
                    long seq = arr[i]?["seq"]?.GetValue<long>() ?? 0;
                    bool isPending = Companion.Core.Operations.QueueWatermarkComparer.IsCommandPending(
                        qGen, seq, rt?.QueueGeneration, rt?.LastHandledCmdSeq ?? 0, rt?.RecentCommandAcks);
                    if (isPending)
                    {
                        string t = arr[i]?["type"]?.GetValue<string>() ?? "指令";
                        arr.RemoveAt(i);
                        AtomicFileStore.WriteAllTextAtomic(qPath, root.ToJsonString(AtomicFileStore.PrettyJson));
                        return OperationResult<string>.Success(t, $"✅ 已从待生效队列撤回指令：{t}（seq={seq}；若引擎恰好在同毫秒前已读入内存，请以引擎下一帧状态为准）");
                    }
                }
                return OperationResult<string>.Fail("撤回过迟：最近一条指令已被调度引擎读取并确认执行，无法从队列撤回。", "UNDO_TOO_LATE");
            }
            catch (Exception ex)
            {
                return OperationResult<string>.Fail($"撤回指令异常：{ex.Message}");
            }
        }
    }

    public SchedulerRuntimeState? ReadRuntimeState(string bgiRoot)
    {
        string p = Path.Combine(GetJsDir(bgiRoot), "runtime_state.json");
        if (!File.Exists(p)) return null;

        try
        {
            string? raw = AtomicFileStore.ReadAllTextSharedWithRetry(p, maxRetries: 3);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var parsed = JsonSerializer.Deserialize<SchedulerRuntimeState>(raw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (parsed != null)
                {
                    lock (_rtCacheLock)
                    {
                        _lastValidRuntimeCache[bgiRoot] = (parsed, DateTime.UtcNow);
                    }
                    return parsed;
                }
            }
        }
        catch
        {
        }

        // B02 修复：若跨进程读取恰逢写半截导致瞬时解析失败，15 秒内返回最后有效快照防状态机闪断！
        lock (_rtCacheLock)
        {
            if (_lastValidRuntimeCache.TryGetValue(bgiRoot, out var cached) &&
                (DateTime.UtcNow - cached.ReadAtUtc).TotalSeconds <= 15)
            {
                return cached.State;
            }
        }
        return null;
    }

    public IReadOnlyList<PendingEngineCommand> ReadPendingCommands(string bgiRoot, long lastHandledCmdSeq) =>
        ReadPendingCommands(bgiRoot, lastHandledCmdSeq, runtimeQueueGeneration: null, runtimeAcks: null);

    public IReadOnlyList<PendingEngineCommand> ReadPendingCommands(
        string bgiRoot,
        long lastHandledCmdSeq,
        string? runtimeQueueGeneration,
        IReadOnlyList<CommandAckRecord>? runtimeAcks = null)
    {
        var result = new List<PendingEngineCommand>();
        try
        {
            string qPath = Path.Combine(GetJsDir(bgiRoot), "command_queue.json");
            if (!File.Exists(qPath)) return result;

            string? raw = AtomicFileStore.ReadAllTextSharedWithRetry(qPath, maxRetries: 2);
            if (string.IsNullOrWhiteSpace(raw)) return result;

            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("commands", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return result;

            string cmdGen = doc.RootElement.TryGetProperty("queueGeneration", out var genEl)
                ? (genEl.GetString() ?? string.Empty).Trim()
                : string.Empty;

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var item in arr.EnumerateArray())
            {
                long seq = item.TryGetProperty("seq", out var seqEl) && seqEl.TryGetInt64(out long sv) ? sv : 0;
                // 跨端 06 修复：统一按 (queueGeneration, seq, acks) 判断是否仍待引擎消费，杜绝旧代高水位盖住新代 seq=1！
                if (!Companion.Core.Operations.QueueWatermarkComparer.IsCommandPending(
                        cmdGen, seq, runtimeQueueGeneration, lastHandledCmdSeq, runtimeAcks))
                {
                    continue;
                }

                // A06 修复：当引擎尚未发布水位（lastHandledCmdSeq==0 且同代）时，与 JS 保持一致，跳过超过 10 分钟的陈旧命令防误显示！
                bool sameGen = Companion.Core.Operations.QueueWatermarkComparer.IsSameGeneration(cmdGen, runtimeQueueGeneration);
                if (sameGen && lastHandledCmdSeq <= 0 &&
                    item.TryGetProperty("createdAtMs", out var msEl) && msEl.TryGetInt64(out long createdMs) &&
                    nowMs - createdMs > 600000)
                {
                    continue;
                }

                string type = item.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? string.Empty).Trim() : string.Empty;
                string createdAt = item.TryGetProperty("createdAt", out var cEl) ? (cEl.GetString() ?? string.Empty) : string.Empty;
                string targetStageId = item.TryGetProperty("stageId", out var sidEl) ? (sidEl.GetString() ?? string.Empty).Trim() : string.Empty;
                string opId = item.TryGetProperty("operationId", out var opEl) ? (opEl.GetString() ?? string.Empty).Trim() : string.Empty;
                int targetIndex = item.TryGetProperty("index", out var idxValEl) && idxValEl.TryGetInt32(out int tiv) ? tiv : -1;
                var stageNames = new List<string>();

                if (item.TryGetProperty("stages", out var stArr) && stArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var st in stArr.EnumerateArray())
                    {
                        if (st.TryGetProperty("groupName", out var gEl))
                        {
                            string gn = (gEl.GetString() ?? string.Empty).Trim();
                            if (!string.IsNullOrEmpty(gn)) stageNames.Add(gn);
                        }
                    }
                }
                else if (item.TryGetProperty("stage", out var singleSt) && singleSt.ValueKind == JsonValueKind.Object &&
                         singleSt.TryGetProperty("groupName", out var sgEl))
                {
                    string gn = (sgEl.GetString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(gn)) stageNames.Add(gn);
                }

                string summary = type.ToUpperInvariant() switch
                {
                    "ENQUEUE" => $"排队接力：{string.Join(" → ", stageNames)}",
                    "INTERRUPT" => $"插队优先：{(stageNames.Count > 0 ? string.Join(" → ", stageNames) : "未知目标")}",
                    "REPLACE_ALL" => $"替换任务：{string.Join(" → ", stageNames)}",
                    "SWITCH_PARTY" => $"切换队伍：{(item.TryGetProperty("partyName", out var pEl) ? pEl.GetString() : "")}",
                    "SKIP_STAGE" => "跳过当前阶段",
                    "RESUME_STACK" => "提前返回原挂起任务",
                    "CLEAR_QUEUE" => "清空后续排队",
                    "REMOVE_QUEUE_AT" => !string.IsNullOrEmpty(targetStageId)
                        ? $"移除排队任务 ({targetStageId})"
                        : $"移除排队第 {(targetIndex >= 0 ? targetIndex + 1 : 1)} 项",
                    "AUTO_ENTER_STANDBY" => "免密进大世界待命",
                    _ => type
                };

                result.Add(new PendingEngineCommand(seq, type, summary, createdAt, stageNames, targetStageId, targetIndex, cmdGen, opId));
            }
        }
        catch { }
        return result;
    }

    public void SaveSingleGroupBreakpoint(string bgiRoot, string groupName, int completedIdx)
    {
        try
        {
            string jsDir = GetJsDir(bgiRoot);
            Directory.CreateDirectory(jsDir);
            string p = Path.Combine(jsDir, "progress.json");
            var dict = File.Exists(p)
                ? (JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(p, Encoding.UTF8)) ?? new())
                : new Dictionary<string, int>(StringComparer.Ordinal);
            dict[groupName] = Math.Max(0, completedIdx);
            AtomicFileStore.WriteAllTextAtomic(p, JsonSerializer.Serialize(dict, AtomicFileStore.PrettyJson));
        }
        catch { }
    }

    public OperationResult ClearBreakpoints(string bgiRoot)
    {
        try
        {
            string p = Path.Combine(GetJsDir(bgiRoot), "progress.json");
            AtomicFileStore.WriteAllTextAtomic(p, "{}");
            return OperationResult.Success("已清空所有路线断点，下次将从第 1 条重新开始。");
        }
        catch (Exception ex) { return OperationResult.Fail($"清空断点失败：{ex.Message}"); }
    }

    public (bool LinkedStartEnabled, bool AutoEnterEnabled) ReadLinkedStartStatus(string bgiRoot)
    {
        try
        {
            string p = Path.Combine(bgiRoot, "User", "config.json");
            if (!File.Exists(p)) return (false, false);
            using var doc = JsonDocument.Parse(File.ReadAllText(p, Encoding.UTF8));
            bool linked = doc.RootElement.TryGetProperty("genshinStartConfig", out var gs) &&
                          ((gs.TryGetProperty("linkedStartGenshinTime", out var ls) && ls.ValueKind == JsonValueKind.True) ||
                           (gs.TryGetProperty("linkedStartEnabled", out var ls2) && ls2.ValueKind == JsonValueKind.True));
            bool autoEnter = gs.ValueKind == JsonValueKind.Object &&
                             gs.TryGetProperty("autoEnterGameEnabled", out var ae) &&
                             ae.ValueKind == JsonValueKind.True;
            return (linked, autoEnter);
        }
        catch { return (false, false); }
    }

    public OperationResult OptimizeFightFinishDetectConfig(string bgiRoot)
    {
        if (Process.GetProcessesByName("BetterGI").Length > 0)
        {
            return OperationResult.Fail("检测到 BetterGI 正在运行（直接修改会被退出时覆盖）。请先关闭一次 BetterGI 后再点击优化！", "BGI_RUNNING");
        }

        string cfgPath = Path.Combine(bgiRoot, "User", "config.json");
        if (!File.Exists(cfgPath)) return OperationResult.Fail($"未找到 BetterGI 配置文件：{cfgPath}");

        try
        {
            string bak = cfgPath + ".bak_companion";
            if (!File.Exists(bak)) File.Copy(cfgPath, bak, overwrite: false);

            var root = JsonNode.Parse(File.ReadAllText(cfgPath, Encoding.UTF8));
            var af = root?["autoFightConfig"]?.AsObject();
            var fd = af?["finishDetectConfig"]?.AsObject();
            if (root == null || af == null || fd == null) return OperationResult.Fail("未找到 finishDetectConfig 配置节点");

            fd["beforeDetectDelay"] = "0.7";
            fd["checkEndDelay"] = "0.85;钟离,1.4;";
            fd["checkAfterSwitchAvatar"] = true;
            fd["fastCheckEnabled"] = true;
            af["timeout"] = 75;
            AtomicFileStore.WriteAllTextAtomic(cfgPath, root.ToJsonString(AtomicFileStore.PrettyJson));

            // 同步更新定时分段排班.json
            string sgPath = Path.Combine(bgiRoot, "User", "ScriptGroup", $"{ScriptGroupName}.json");
            if (File.Exists(sgPath))
            {
                var sg = JsonNode.Parse(File.ReadAllText(sgPath, Encoding.UTF8));
                var sgAf = sg?["config"]?["pathingConfig"]?["autoFightConfig"]?.AsObject();
                var sgFd = sgAf?["finishDetectConfig"]?.AsObject();
                if (sg != null && sgAf != null && sgFd != null)
                {
                    sgFd["beforeDetectDelay"] = "0.7";
                    sgFd["checkEndDelay"] = "0.85;钟离,1.4;";
                    sgFd["checkAfterSwitchAvatar"] = true;
                    sgFd["fastCheckEnabled"] = true;
                    sgAf["timeout"] = 75;
                    AtomicFileStore.WriteAllTextAtomic(sgPath, sg.ToJsonString(AtomicFileStore.PrettyJson));
                }
            }
            return OperationResult.Success("已优化 BetterGI 战斗结束判定参数（检测前延迟 0.7s、结束延迟 0.85s、超时 75s），下次启动 BetterGI 生效！");
        }
        catch (Exception ex)
        {
            return OperationResult.Fail($"写入战斗优化参数失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 一键生成原生 BetterGI JS 组合配置组（例如把「矿产资源批发(AbundantOre)」+「自动锻造魔矿(铁匠铺)」一键拼成配置组！）
    /// </summary>
    public OperationResult CreatePresetScriptGroup(string bgiRoot, string groupName, IReadOnlyList<string> jsScriptFolderNames)
    {
        try
        {
            string jsRoot = Path.Combine(bgiRoot, "User", "JsScript");
            var projects = new JsonArray();
            int idx = 1;
            var missing = new List<string>();

            foreach (string folder in jsScriptFolderNames)
            {
                string dir = Path.Combine(jsRoot, folder);
                if (!Directory.Exists(dir))
                {
                    missing.Add(folder);
                    continue;
                }
                projects.Add(new JsonObject
                {
                    ["name"] = folder,
                    ["folderName"] = folder,
                    ["index"] = idx++,
                    ["type"] = "Javascript",
                    ["status"] = "Enabled",
                    ["schedule"] = "Daily",
                    ["runNum"] = 1,
                    ["allowJsNotification"] = true
                });
            }

            if (projects.Count == 0)
            {
                return OperationResult.Fail($"未在本机 BetterGI/User/JsScript 中找到对应脚本：{string.Join("、", missing)}");
            }

            string sgDir = Path.Combine(bgiRoot, "User", "ScriptGroup");
            Directory.CreateDirectory(sgDir);
            string outPath = Path.Combine(sgDir, $"{groupName}.json");

            var root = new JsonObject
            {
                ["index"] = Directory.GetFiles(sgDir, "*.json").Length + 1,
                ["name"] = groupName,
                ["config"] = new JsonObject
                {
                    ["pathingConfig"] = new JsonObject
                    {
                        ["enabled"] = true,
                        ["autoPickEnabled"] = true,
                        ["autoFightEnabled"] = true,
                        ["jsScriptUseEnabled"] = true,
                        ["autoFightConfig"] = new JsonObject { ["strategyName"] = "根据队伍自动选择" }
                    }
                },
                ["projects"] = projects
            };

            AtomicFileStore.WriteAllTextAtomic(outPath, root.ToJsonString(AtomicFileStore.PrettyJson));
            _catalog.InvalidateCache();
            string missNote = missing.Count > 0 ? $"（跳过未安装：{string.Join("、", missing)}）" : "";
            return OperationResult.Success($"✅ 已生成配置组【{groupName}.json】（含 {projects.Count} 个 JS 脚本）{missNote}！重启或刷新调度器后即可直接运行。");
        }
        catch (Exception ex)
        {
            return OperationResult.Fail($"生成预设配置组失败：{ex.Message}");
        }
    }

    private OperationResult<Dictionary<string, object>> BuildRuntimeStage(string bgiRoot, FarmStage stage, bool planEnableBagSync, bool preferNahidaRoutes)
    {
        string kind = string.IsNullOrWhiteSpace(stage.TaskKind) ? FarmTaskKinds.Pathing : stage.TaskKind.Trim().ToLowerInvariant();
        if (kind == FarmTaskKinds.Solo)
        {
            if (string.IsNullOrWhiteSpace(stage.SoloTaskName))
                return OperationResult<Dictionary<string, object>>.Fail($"独立任务「{stage.GroupName}」缺少 SoloTaskName");
            stage.RouteCount = 1;
            return OperationResult<Dictionary<string, object>>.Success(new Dictionary<string, object>
            {
                ["taskKind"] = "solo",
                ["soloTaskName"] = stage.SoloTaskName.Trim(),
                ["groupName"] = string.IsNullOrWhiteSpace(stage.GroupName) ? stage.SoloTaskName : stage.GroupName,
                ["sourceKey"] = $"solo:{stage.SoloTaskName}",
                ["durationMinutes"] = Math.Max(0, stage.DurationMinutes),
                ["targetItemName"] = string.Empty,
                ["targetItemCount"] = 0,
                ["partyName"] = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(stage.PartyName),
                ["routes"] = new List<string> { $"[独立任务] {stage.GroupName}" }
            });
        }

        if (kind == FarmTaskKinds.AutoDomain)
        {
            string domain = string.IsNullOrWhiteSpace(stage.DomainName) ? stage.GroupName : stage.DomainName.Trim();
            if (string.IsNullOrWhiteSpace(domain))
                return OperationResult<Dictionary<string, object>>.Fail("请指定要刷取的秘境名称。");
            int rounds = Math.Max(0, stage.RoundCount);
            stage.RouteCount = Math.Max(1, rounds == 0 ? 1 : rounds);
            return OperationResult<Dictionary<string, object>>.Success(new Dictionary<string, object>
            {
                ["taskKind"] = FarmTaskKinds.AutoDomain,
                ["groupName"] = string.IsNullOrWhiteSpace(stage.GroupName) ? $"秘境·{domain}" : stage.GroupName,
                ["sourceKey"] = $"domain:{domain}",
                ["domainName"] = domain,
                ["requireExactDomain"] = stage.RequireExactDomain,
                ["allowGenericDomainFallback"] = stage.AllowGenericDomainFallback,
                ["roundCount"] = rounds,
                ["sundaySelectedValue"] = stage.SundaySelectedValue > 0 ? stage.SundaySelectedValue.ToString() : string.Empty,
                ["autoArtifactSalvage"] = stage.AutoArtifactSalvage,
                ["allowFragileResin"] = stage.AllowFragileResin,
                ["durationMinutes"] = 0,
                ["targetItemName"] = string.Empty,
                ["targetItemCount"] = 0,
                ["partyName"] = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(stage.PartyName),
                ["routes"] = new List<string> { $"[秘境] {domain} ({(rounds > 0 ? $"{rounds}次" : "清体力")})" }
            });
        }

        if (kind == FarmTaskKinds.AutoLeyLine)
        {
            string leyType = string.IsNullOrWhiteSpace(stage.LeyLineType) ? "藏金之花" : stage.LeyLineType.Trim();
            string country = string.IsNullOrWhiteSpace(stage.LeyLineCountry) ? "蒙德" : stage.LeyLineCountry.Trim();
            int rounds = Math.Max(0, stage.RoundCount);
            stage.RouteCount = Math.Max(1, rounds == 0 ? 1 : rounds);
            return OperationResult<Dictionary<string, object>>.Success(new Dictionary<string, object>
            {
                ["taskKind"] = FarmTaskKinds.AutoLeyLine,
                ["groupName"] = string.IsNullOrWhiteSpace(stage.GroupName) ? $"地脉·{leyType}" : stage.GroupName,
                ["sourceKey"] = $"leyline:{leyType}",
                ["leyLineType"] = leyType,
                ["leyLineCountry"] = country,
                ["roundCount"] = rounds,
                ["allowFragileResin"] = stage.AllowFragileResin,
                ["durationMinutes"] = 0,
                ["targetItemName"] = string.Empty,
                ["targetItemCount"] = 0,
                ["partyName"] = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(stage.PartyName),
                ["friendshipPartyName"] = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(stage.FriendshipPartyName),
                ["routes"] = new List<string> { $"[地脉] {country}·{leyType} ({(rounds > 0 ? $"{rounds}次" : "清体力")})" }
            });
        }

        if (kind == FarmTaskKinds.AutoBoss)
        {
            string boss = string.IsNullOrWhiteSpace(stage.BossName) ? stage.GroupName : stage.BossName.Trim();
            if (string.IsNullOrWhiteSpace(boss))
                return OperationResult<Dictionary<string, object>>.Fail("请指定要讨伐的首领 BOSS 名称。");
            int rounds = Math.Max(1, stage.RoundCount);
            stage.RouteCount = rounds;
            return OperationResult<Dictionary<string, object>>.Success(new Dictionary<string, object>
            {
                ["taskKind"] = FarmTaskKinds.AutoBoss,
                ["groupName"] = string.IsNullOrWhiteSpace(stage.GroupName) ? $"首领·{boss}" : stage.GroupName,
                ["sourceKey"] = $"boss:{boss}",
                ["bossName"] = boss,
                ["roundCount"] = rounds,
                ["allowFragileResin"] = stage.AllowFragileResin,
                ["durationMinutes"] = 0,
                ["targetItemName"] = string.Empty,
                ["targetItemCount"] = 0,
                ["partyName"] = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(stage.PartyName),
                ["routes"] = new List<string> { $"[首领] {boss} ({rounds}次)" }
            });
        }

        if (kind == FarmTaskKinds.AutoStygian)
        {
            stage.RouteCount = 1;
            return OperationResult<Dictionary<string, object>>.Success(new Dictionary<string, object>
            {
                ["taskKind"] = FarmTaskKinds.AutoStygian,
                ["groupName"] = string.IsNullOrWhiteSpace(stage.GroupName) ? "幽境危战" : stage.GroupName,
                ["sourceKey"] = "stygian:auto",
                ["durationMinutes"] = 0,
                ["targetItemName"] = string.Empty,
                ["targetItemCount"] = 0,
                ["partyName"] = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(stage.PartyName),
                ["routes"] = new List<string> { "[幽境危战]" }
            });
        }

        if (kind == FarmTaskKinds.ClaimDaily)
        {
            stage.RouteCount = 1;
            return OperationResult<Dictionary<string, object>>.Success(new Dictionary<string, object>
            {
                ["taskKind"] = FarmTaskKinds.ClaimDaily,
                ["groupName"] = string.IsNullOrWhiteSpace(stage.GroupName) ? "领取历练点奖励" : stage.GroupName,
                ["sourceKey"] = "claim:daily",
                ["durationMinutes"] = 0,
                ["targetItemName"] = string.Empty,
                ["targetItemCount"] = 0,
                ["partyName"] = string.Empty,
                ["routes"] = new List<string> { "[日常] 领取历练点奖励" }
            });
        }

        if (kind == FarmTaskKinds.Inventory)
        {
            var items = (stage.InventoryItemNames ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct().ToList();
            if (items.Count == 0) return OperationResult<Dictionary<string, object>>.Fail("请指定至少 1 个背包查询材料");
            stage.RouteCount = 1;
            return OperationResult<Dictionary<string, object>>.Success(new Dictionary<string, object>
            {
                ["taskKind"] = "inventory",
                ["inventoryItemNames"] = items,
                ["groupName"] = string.IsNullOrWhiteSpace(stage.GroupName) ? $"查背包({string.Join("/", items.Take(2))})" : stage.GroupName,
                ["sourceKey"] = "inventory:check",
                ["durationMinutes"] = 0,
                ["targetItemName"] = string.Empty,
                ["targetItemCount"] = 0,
                ["partyName"] = string.Empty,
                ["routes"] = new List<string> { $"[背包盘点] {string.Join("、", items)}" }
            });
        }

        var routes = _catalog.ResolveStageRoutes(bgiRoot, stage, preferNahidaRoutes);
        if (routes.Count == 0)
            return OperationResult<Dictionary<string, object>>.Fail($"「{stage.GroupName}」中未找到可用地图追踪路线");

        stage.RouteCount = routes.Count;
        string bagSyncItem = NahidaBagSyncAdvisor.ResolveBagSyncItemName(bgiRoot, stage, routes, planEnableBagSync);
        return OperationResult<Dictionary<string, object>>.Success(new Dictionary<string, object>
        {
            ["taskKind"] = "pathing",
            ["groupName"] = stage.GroupName,
            ["sourceKey"] = stage.SourceKey ?? string.Empty,
            ["durationMinutes"] = Math.Max(0, stage.DurationMinutes),
            ["targetItemName"] = (stage.TargetItemName ?? string.Empty).Trim(),
            ["targetItemCount"] = Math.Max(0, stage.TargetItemCount),
            ["goalMode"] = string.IsNullOrWhiteSpace(stage.GoalMode) ? "delta" : stage.GoalMode.Trim().ToLowerInvariant(),
            ["bagSyncItemName"] = bagSyncItem,
            ["bagSyncInterval"] = 5,
            ["partyName"] = Companion.Core.Nlu.SlotExtractor.SanitizePartyName(stage.PartyName),
            ["routes"] = routes
        });
    }

    private bool EnsureSchedulerScriptGroup(string bgiRoot)
    {
        string sgDir = Path.Combine(bgiRoot, "User", "ScriptGroup");
        Directory.CreateDirectory(sgDir);
        string sgPath = Path.Combine(sgDir, $"{ScriptGroupName}.json");
        if (File.Exists(sgPath))
        {
            // 确保始终置顶 index=0
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(sgPath, Encoding.UTF8))?.AsObject();
                if (node != null && (node["index"]?.GetValue<int>() ?? 99) != 0)
                {
                    node["index"] = 0;
                    AtomicFileStore.WriteAllTextAtomic(sgPath, node.ToJsonString(AtomicFileStore.PrettyJson));
                }
            }
            catch { }
            return false;
        }

        var root = new JsonObject
        {
            ["index"] = 0,
            ["name"] = ScriptGroupName,
            ["config"] = new JsonObject
            {
                ["pathingConfig"] = new JsonObject
                {
                    ["enabled"] = true,
                    ["autoPickEnabled"] = true,
                    ["autoFightEnabled"] = true,
                    ["soloTaskUseFightEnabled"] = true,
                    ["jsScriptUseEnabled"] = true,
                    ["autoFightConfig"] = new JsonObject
                    {
                        ["strategyName"] = "根据队伍自动选择",
                        ["fightFinishDetectEnabled"] = true,
                        ["timeout"] = 75,
                        ["finishDetectConfig"] = new JsonObject
                        {
                            ["beforeDetectDelay"] = "0.7",
                            ["checkEndDelay"] = "0.85;钟离,1.4;",
                            ["checkAfterSwitchAvatar"] = true,
                            ["fastCheckEnabled"] = true
                        }
                    }
                }
            },
            ["projects"] = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = JsFolderName,
                    ["folderName"] = JsFolderName,
                    ["index"] = 1,
                    ["type"] = "Javascript",
                    ["status"] = "Enabled",
                    ["schedule"] = "Daily",
                    ["runNum"] = 1,
                    ["allowJsNotification"] = true
                }
            }
        };
        AtomicFileStore.WriteAllTextAtomic(sgPath, root.ToJsonString(AtomicFileStore.PrettyJson));
        return true;
    }

    private static bool DiskTextMatchesEmbedded(string diskPath, string embeddedContent)
    {
        try
        {
            if (!File.Exists(diskPath)) return false;
            string diskNorm = File.ReadAllText(diskPath, Encoding.UTF8).Replace("\r\n", "\n");
            string embNorm = embeddedContent.Replace("\r\n", "\n");
            byte[] h1 = SHA256.HashData(Encoding.UTF8.GetBytes(diskNorm));
            byte[] h2 = SHA256.HashData(Encoding.UTF8.GetBytes(embNorm));
            return h1.AsSpan().SequenceEqual(h2);
        }
        catch { return false; }
    }

    private static int ReadDiskEngineVersion(string mainJsPath)
    {
        try
        {
            if (!File.Exists(mainJsPath)) return 0;
            string head = File.ReadAllText(mainJsPath, Encoding.UTF8);
            var m = Regex.Match(head, @"ENGINE_VERSION\s*=\s*(\d+)");
            return m.Success && int.TryParse(m.Groups[1].Value, out int v) ? v : 1;
        }
        catch { return 0; }
    }

    private static void EnsureFileIfMissing(string path, string defaultContent)
    {
        if (!File.Exists(path)) AtomicFileStore.WriteAllTextAtomic(path, defaultContent);
    }

    public static string ReadEmbeddedText(string logicalName)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(logicalName)
            ?? throw new InvalidOperationException($"未找到内嵌资源：{logicalName}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
