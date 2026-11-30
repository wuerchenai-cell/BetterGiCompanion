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
    public const int CurrentEngineVersion = 9;
    public static readonly string[] BundledAutoFightFiles =
    {
        "通用全角色循环(伴随内置).txt",
        "通用草神采集护航(伴随内置).txt",
        "通用挖矿护盾队(伴随内置).txt"
    };
    public string ScriptGroupName => "定时分段排班";

    private readonly string _dataDirectory;
    private readonly ITargetCatalogProvider _catalog;
    private readonly IAuditLogger _logger;
    private readonly object _queueLock = new();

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
                if (!forceOverwrite && File.Exists(targetPath)) continue;
                string content = ReadEmbeddedText($"Companion.BundledAssets.AutoFight.{fileName}");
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
                    var built = BuildRuntimeStage(bgiRoot, stage, plan.EnableBagSync, plan.PreferNahidaRoutes);
                    if (!built.Ok || built.Data == null) return OperationResult<bool>.Fail(built.Message, built.ErrorCode);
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

            string planSignature = ComputePlanSignature(runtimeStages);
            var schedulePayload = new Dictionary<string, object?>
            {
                ["version"] = CurrentEngineVersion,
                ["updatedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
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

            bool createdGroup = EnsureSchedulerScriptGroup(bgiRoot);
            return OperationResult<bool>.Success(createdGroup, $"已部署 {runtimeStages.Count} 段排班");
        }
        catch (Exception ex)
        {
            return OperationResult<bool>.Fail($"部署排班失败：{ex.Message}", "PLAN_DEPLOY_ERR");
        }
    }

    /// <summary>
    /// 计算排班内容的确定性指纹（仅依赖阶段语义，不依赖 updatedAt 时间戳）：
    /// 即使同排班计划被用户从主控台或 QQ 再次下发（刷新了 updatedAt），只要内容一致即可自动续跑被 F10 中断的现场！
    /// </summary>
    public static string ComputePlanSignature(IReadOnlyList<Dictionary<string, object>> runtimeStages)
    {
        if (runtimeStages == null || runtimeStages.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        foreach (var st in runtimeStages)
        {
            string kind = st.TryGetValue("taskKind", out var kv) ? Convert.ToString(kv) ?? "pathing" : "pathing";
            string group = st.TryGetValue("groupName", out var gv) ? Convert.ToString(gv) ?? "" : "";
            string solo = st.TryGetValue("soloTaskName", out var sv) ? Convert.ToString(sv) ?? "" : "";
            string dom = st.TryGetValue("domainName", out var dv) ? Convert.ToString(dv) ?? "" : "";
            string ley = st.TryGetValue("leyLineType", out var lv) ? Convert.ToString(lv) ?? "" : "";
            string boss = st.TryGetValue("bossName", out var bv) ? Convert.ToString(bv) ?? "" : "";
            string rounds = st.TryGetValue("roundCount", out var rdv) ? Convert.ToString(rdv) ?? "0" : "0";
            string mins = st.TryGetValue("durationMinutes", out var mv) ? Convert.ToString(mv) ?? "0" : "0";
            string tItem = st.TryGetValue("targetItemName", out var tiv) ? Convert.ToString(tiv) ?? "" : "";
            string tCnt = st.TryGetValue("targetItemCount", out var tcv) ? Convert.ToString(tcv) ?? "0" : "0";
            string party = st.TryGetValue("partyName", out var pv) ? Convert.ToString(pv) ?? "" : "";
            int rCnt = 0;
            string rFirst = "", rLast = "";
            if (st.TryGetValue("routes", out var rv) && rv is IEnumerable<string> routes)
            {
                var arr = routes.ToList();
                rCnt = arr.Count;
                if (rCnt > 0) { rFirst = arr[0]; rLast = arr[^1]; }
            }
            sb.Append($"{kind}|{group}|{solo}|{dom}|{ley}|{boss}|{rounds}|{mins}|{tItem}|{tCnt}|{party}|{rCnt}|{rFirst}|{rLast};");
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..16];
    }

    public OperationResult EnqueueCommand(string bgiRoot, Dictionary<string, object> command)
    {
        lock (_queueLock)
        {
            try
            {
                string jsDir = GetJsDir(bgiRoot);
                Directory.CreateDirectory(jsDir);
                string qPath = Path.Combine(jsDir, "command_queue.json");

                long latestSeq = 0;
                var cmds = new List<JsonNode>();
                if (File.Exists(qPath))
                {
                    try
                    {
                        var root = JsonNode.Parse(File.ReadAllText(qPath, Encoding.UTF8));
                        if (root != null)
                        {
                            latestSeq = root["latestSeq"]?.GetValue<long>() ?? 0;
                            if (root["commands"] is JsonArray arr)
                            {
                                foreach (var item in arr)
                                {
                                    if (item != null) cmds.Add(item.DeepClone());
                                }
                            }
                        }
                    }
                    catch { }
                }

                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long nextSeq = Math.Max(latestSeq + 1, nowMs);

                var obj = new JsonObject();
                foreach (var kv in command)
                {
                    obj[kv.Key] = JsonSerializer.SerializeToNode(kv.Value);
                }
                obj["seq"] = nextSeq;
                obj["createdAtMs"] = nowMs;
                obj["createdAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                cmds.Add(obj);

                if (cmds.Count > 40) cmds = cmds.Skip(cmds.Count - 40).ToList();

                var outRoot = new JsonObject
                {
                    ["latestSeq"] = nextSeq,
                    ["commands"] = new JsonArray(cmds.ToArray())
                };
                AtomicFileStore.WriteAllTextAtomic(qPath, outRoot.ToJsonString(AtomicFileStore.PrettyJson));
                return OperationResult.Success($"热命令 {command.GetValueOrDefault("type")} 已入队 (seq={nextSeq})");
            }
            catch (Exception ex)
            {
                return OperationResult.Fail($"写入热命令失败：{ex.Message}", "CMD_QUEUE_ERR");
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
                long handled = rt?.LastHandledCmdSeq ?? 0;
                var root = JsonNode.Parse(File.ReadAllText(qPath, Encoding.UTF8))?.AsObject();
                var arr = root?["commands"] as JsonArray;
                if (root == null || arr == null || arr.Count == 0)
                    return OperationResult<string>.Fail("队列为空，无可撤回指令。");

                for (int i = arr.Count - 1; i >= 0; i--)
                {
                    long seq = arr[i]?["seq"]?.GetValue<long>() ?? 0;
                    if (seq > handled)
                    {
                        string t = arr[i]?["type"]?.GetValue<string>() ?? "指令";
                        arr.RemoveAt(i);
                        AtomicFileStore.WriteAllTextAtomic(qPath, root.ToJsonString(AtomicFileStore.PrettyJson));
                        return OperationResult<string>.Success(t, $"✅ 已成功撤回尚未执行的指令：{t}");
                    }
                }
                return OperationResult<string>.Fail("最近一条指令已被引擎消费执行，无法直接从队列撤回。");
            }
            catch (Exception ex)
            {
                return OperationResult<string>.Fail($"撤回指令异常：{ex.Message}");
            }
        }
    }

    public SchedulerRuntimeState? ReadRuntimeState(string bgiRoot)
    {
        try
        {
            string p = Path.Combine(GetJsDir(bgiRoot), "runtime_state.json");
            if (!File.Exists(p)) return null;
            using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            return JsonSerializer.Deserialize<SchedulerRuntimeState>(sr.ReadToEnd(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch { return null; }
    }

    public IReadOnlyList<PendingEngineCommand> ReadPendingCommands(string bgiRoot, long lastHandledCmdSeq)
    {
        var result = new List<PendingEngineCommand>();
        try
        {
            string qPath = Path.Combine(GetJsDir(bgiRoot), "command_queue.json");
            if (!File.Exists(qPath)) return result;

            string raw;
            using (var fs = new FileStream(qPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
            {
                raw = sr.ReadToEnd();
            }

            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("commands", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var item in arr.EnumerateArray())
            {
                long seq = item.TryGetProperty("seq", out var seqEl) && seqEl.TryGetInt64(out long sv) ? sv : 0;
                if (seq <= lastHandledCmdSeq) continue;

                string type = item.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? string.Empty).Trim() : string.Empty;
                string createdAt = item.TryGetProperty("createdAt", out var cEl) ? (cEl.GetString() ?? string.Empty) : string.Empty;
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
                    "INTERRUPT" => $"插队优先：{(stageNames.Count > 0 ? stageNames[0] : "未知目标")}",
                    "REPLACE_ALL" => $"替换任务：{string.Join(" → ", stageNames)}",
                    "SWITCH_PARTY" => $"切换队伍：{(item.TryGetProperty("partyName", out var pEl) ? pEl.GetString() : "")}",
                    "SKIP_STAGE" => "跳过当前阶段",
                    "RESUME_STACK" => "提前返回原挂起任务",
                    "CLEAR_QUEUE" => "清空后续排队",
                    "REMOVE_QUEUE_AT" => $"移除排队第 {(item.TryGetProperty("index", out var idxEl) && idxEl.TryGetInt32(out int iv) ? iv + 1 : 1)} 项",
                    "AUTO_ENTER_STANDBY" => "免密进大世界待命",
                    _ => type
                };

                result.Add(new PendingEngineCommand(seq, type, summary, createdAt, stageNames));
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
