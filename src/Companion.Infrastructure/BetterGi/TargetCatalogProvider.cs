using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Knowledge;
using Companion.Core.Scheduling;
using Companion.Infrastructure.Storage;

namespace Companion.Infrastructure.BetterGi;

/// <summary>
/// 全图鉴免建组目录 + 智能多作者去重 + 配置组/战斗策略透视器（含 Bug-14 & Bug-31 全量加固）
/// </summary>
public sealed class TargetCatalogProvider : ITargetCatalogProvider
{
    private static readonly Dictionary<string, string[]> DropAliasMap = new(StringComparer.OrdinalIgnoreCase)
    {
        // D03 修复：以正式掉落全称为主键；严格区分丘丘人射手（箭簇）与丘丘人全族（面具），短词「棱镜/棱晶」返回双候选不盲猜！
        ["箭簇"] = new[] { "丘丘人射手" },
        ["牢固的箭簇"] = new[] { "丘丘人射手" },
        ["锐利的箭簇"] = new[] { "丘丘人射手" },
        ["历战的箭簇"] = new[] { "丘丘人射手" },
        ["面具"] = new[] { "丘丘人", "丘丘萨满", "丘丘人射手", "丘丘暴徒", "丘丘王" },
        ["破损的面具"] = new[] { "丘丘人", "丘丘萨满", "丘丘人射手", "丘丘暴徒", "丘丘王" },
        ["污秽的面具"] = new[] { "丘丘人", "丘丘萨满", "丘丘人射手", "丘丘暴徒", "丘丘王" },
        ["不祥的面具"] = new[] { "丘丘人", "丘丘萨满", "丘丘人射手", "丘丘暴徒", "丘丘王" },
        ["丘丘人"] = new[] { "丘丘人", "丘丘萨满", "丘丘人射手", "丘丘暴徒", "丘丘王" },
        ["绘卷"] = new[] { "丘丘萨满" },
        ["导能绘卷"] = new[] { "丘丘萨满" },
        ["号角"] = new[] { "丘丘王", "丘丘暴徒" },
        ["沉重号角"] = new[] { "丘丘王", "丘丘暴徒" },
        ["刀镡"] = new[] { "野伏众", "海乱鬼" },
        ["破旧的刀镡"] = new[] { "野伏众" },
        ["海乱鬼"] = new[] { "野伏众" },
        ["花蜜"] = new[] { "骗骗花" },
        ["骗骗花蜜"] = new[] { "骗骗花" },
        ["齿轮"] = new[] { "发条机关" },
        ["啮合齿轮"] = new[] { "发条机关" },
        ["机芯"] = new[] { "发条机关" },
        ["尖齿"] = new[] { "纳塔龙众" },
        ["稚嫩的尖齿"] = new[] { "纳塔龙众" },
        ["利齿"] = new[] { "纳塔龙众" },
        ["龙众"] = new[] { "纳塔龙众" },
        ["晶核"] = new[] { "晶蝶" },
        ["凝液"] = new[] { "史莱姆" },
        ["史莱姆凝液"] = new[] { "史莱姆" },
        ["地脉的旧枝"] = new[] { "深渊法师" }, // Bug-31：保留掉落物全称，严禁短键「地脉」误打深渊法师
        ["混沌装置"] = new[] { "遗迹守卫" },
        ["混沌回路"] = new[] { "遗迹守卫" },
        ["混沌炉心"] = new[] { "遗迹守卫" },
        ["混沌机关"] = new[] { "遗迹机兵" },
        ["混沌枢纽"] = new[] { "遗迹机兵" },
        ["混沌真眼"] = new[] { "遗迹机兵" },
        ["混沌容器"] = new[] { "遗迹龙兽" },
        ["混沌模块"] = new[] { "遗迹龙兽" },
        ["混沌锚栓"] = new[] { "遗迹龙兽" },
        ["残毁的剑柄"] = new[] { "魔像禁卫" },
        ["裂断的剑柄"] = new[] { "魔像禁卫" },
        ["剑柄"] = new[] { "魔像禁卫" },
        ["秘源轴"] = new[] { "秘源机兵" },
        ["秘源机鞘"] = new[] { "秘源机兵" },
        ["秘源核心"] = new[] { "秘源机兵" },
        ["浊水"] = new[] { "浊水幻灵" },
        ["浊水的一滴"] = new[] { "浊水幻灵" },
        ["隐兽"] = new[] { "兽境之狼" },
        ["隐兽指爪"] = new[] { "兽境之狼" },
        ["晦暗刻像"] = new[] { "黑蛇众" },
        ["黑晶"] = new[] { "黑蛇众" },
        ["黯淡棱镜"] = new[] { "冬国仕女" },
        ["水晶棱镜"] = new[] { "冬国仕女" },
        ["偏光棱镜"] = new[] { "冬国仕女" },
        ["破缺棱晶"] = new[] { "元能构装体" },
        ["混浊棱晶"] = new[] { "元能构装体" },
        ["辉光棱晶"] = new[] { "元能构装体" },
        ["毁损棱镜"] = new[] { "元能构装体" },
        ["棱镜"] = new[] { "冬国仕女", "元能构装体" },
        ["棱晶"] = new[] { "元能构装体", "冬国仕女" },
        ["聚燃的石块"] = new[] { "熔岩游像" },
        ["熔岩"] = new[] { "熔岩游像" },
        ["意志破碎的残片"] = new[] { "大灵显化身" },
        ["意志碎片"] = new[] { "大灵显化身" },
        ["大灵"] = new[] { "大灵显化身" },
        ["折光的胚芽"] = new[] { "深邃拟覆叶" },
        ["折光芽"] = new[] { "深邃拟覆叶" },
        ["冷裂壳块"] = new[] { "炉壳山鼬" },
        ["冷裂壳"] = new[] { "炉壳山鼬" },
        ["羽状鳍翅"] = new[] { "玄文兽" },
        ["残毁的横脊"] = new[] { "圣骸兽" },
        ["残翼"] = new[] { "圣骸兽" },
        ["构装体"] = new[] { "元能构装体" },
        ["隙间之核"] = new[] { "隙境原体" },
        ["异界生命核"] = new[] { "隙境原体" },
        ["隙境"] = new[] { "隙境原体" },
        ["老旧的役人怀表"] = new[] { "愚人众风役人" },
        ["怀表"] = new[] { "愚人众风役人" },
        ["风役人"] = new[] { "愚人众风役人" },
        ["脆弱的骨片"] = new[] { "龙蜥" },
        ["骨片"] = new[] { "龙蜥" },
        ["寻宝鸦印"] = new[] { "盗宝团" },
        ["鸦印"] = new[] { "盗宝团" },
        ["新兵的徽记"] = new[] { "愚人众先遣队" },
        ["徽记"] = new[] { "愚人众先遣队" },
        ["猎兵祭刀"] = new[] { "债务处理人" },
        ["祭刀"] = new[] { "债务处理人" },
        ["雾虚花粉"] = new[] { "愚人众萤术士", "萤术士", "雷萤术士", "冰萤术士" },
        ["雾虚"] = new[] { "愚人众萤术士", "萤术士", "雷萤术士", "冰萤术士" },
        ["褪色红绸"] = new[] { "镀金旅团" },
        ["红绸"] = new[] { "镀金旅团" },
        ["蕈兽孢子"] = new[] { "蕈兽" },
        ["失活菌核"] = new[] { "蕈兽" },
        ["休眠菌核"] = new[] { "蕈兽" },
        ["茁壮菌核"] = new[] { "蕈兽" },
        ["孢子"] = new[] { "蕈兽" },
        ["孢粉"] = new[] { "蕈兽" },
        ["异海凝珠"] = new[] { "原海异种" },
        ["异海"] = new[] { "原海异种" },
        ["浮游干核"] = new[] { "飘浮灵" },
        ["卫从的木哨"] = new[] { "部族龙形武士", "纳塔部族勇士" },
        ["哨子"] = new[] { "部族龙形武士", "纳塔部族勇士" },
        ["磨损的执凭"] = new[] { "愚人众特辖队" },
        ["执凭"] = new[] { "愚人众特辖队" },
        ["毁损机轴"] = new[] { "巡陆艇" },
        ["机轴"] = new[] { "巡陆艇" },
        ["幻造萤屑"] = new[] { "肌生晶石的妖精" },
        ["嵌合种"] = new[] { "异种合成魔兽" },
        ["嵌合胞"] = new[] { "异种合成魔兽" },
        ["嵌合体"] = new[] { "异种合成魔兽" },
        ["并生嵌合胞"] = new[] { "异种合成魔兽" },
        ["源生嵌合体"] = new[] { "异种合成魔兽" },
        ["狗粮"] = new[] { "精英400@汐", "小怪2000@mno" },
        ["锄地"] = new[] { "精英400@汐", "小怪2000@mno", "挪德卡莱锄地小怪" },
        ["伐木"] = new[] { "木材伐木点", "智能CD采集与伐木" },
        ["水晶"] = new[] { "水晶块" },
        ["挖矿"] = new[] { "水晶块", "萃凝晶", "紫晶块", "虹滴晶" },
        ["武器经验"] = new[] { "萃凝晶", "水晶块", "紫晶块" }
    };

    private readonly object _cacheLock = new();
    private string _cachedRoot = string.Empty;
    private DateTime _cachedAtUtc = DateTime.MinValue;
    private List<TargetOption> _cachedTargets = new();

    public event Action<string>? CatalogRefreshed;

    public void InvalidateCache()
    {
        lock (_cacheLock)
        {
            _cachedAtUtc = DateTime.MinValue;
            _cachedTargets.Clear();
        }
        try
        {
            CatalogRefreshed?.Invoke("catalog_invalidated");
        }
        catch { }
    }

    public IReadOnlyList<TargetOption> GetUnifiedTargets(string bgiRoot, bool forceRefresh = false)
    {
        lock (_cacheLock)
        {
            if (!forceRefresh &&
                string.Equals(_cachedRoot, bgiRoot, StringComparison.OrdinalIgnoreCase) &&
                _cachedTargets.Count > 0 &&
                (DateTime.UtcNow - _cachedAtUtc).TotalSeconds < 20)
            {
                return _cachedTargets;
            }

            var list = new List<TargetOption>();
            list.AddRange(LoadExistingScriptGroups(bgiRoot));
            list.AddRange(BuildKnowledgeTargets());
            list.AddRange(ScanJsScripts(bgiRoot));
            list.AddRange(ScanAutoPathingCatalog(bgiRoot));

            _cachedRoot = bgiRoot;
            _cachedAtUtc = DateTime.UtcNow;
            _cachedTargets = list;
            return _cachedTargets;
        }
    }

    public (TargetOption? ExactMatch, List<TargetOption> Candidates) ResolveTarget(string bgiRoot, string query)
    {
        string q = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(q)) return (null, new List<TargetOption>());

        var all = GetUnifiedTargets(bgiRoot);

        // 1. 精确匹配（配置组优先于素材库）
        var exact = all.FirstOrDefault(x => !x.IsCatalogEntry && string.Equals(x.GroupName, q, StringComparison.OrdinalIgnoreCase))
                    ?? all.FirstOrDefault(x => x.IsCatalogEntry && string.Equals(x.GroupName, q, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return (exact, new List<TargetOption> { exact });

        // 2. 掉落物精确别名反查（按精确名优先 + 最短名/字典序稳定排序，彻底消除文件系统顺序依赖！）
        if (DropAliasMap.TryGetValue(q, out var mappedTargets))
        {
            var mapped = new List<TargetOption>();
            foreach (var tn in mappedTargets)
            {
                var hit = all.Where(x => string.Equals(x.GroupName, tn, StringComparison.OrdinalIgnoreCase))
                              .OrderBy(x => x.IsCatalogEntry ? 1 : 0)
                              .ThenBy(x => x.SourceKey, StringComparer.OrdinalIgnoreCase)
                              .FirstOrDefault()
                          ?? all.Where(x => x.GroupName.Contains(tn, StringComparison.OrdinalIgnoreCase))
                              .OrderBy(x => x.GroupName.Length)
                              .ThenBy(x => x.GroupName, StringComparer.OrdinalIgnoreCase)
                              .ThenBy(x => x.SourceKey, StringComparer.OrdinalIgnoreCase)
                              .FirstOrDefault();
                if (hit != null && !mapped.Any(m => m.GroupName == hit.GroupName && m.SourceKey == hit.SourceKey)) mapped.Add(hit);
            }
            if (mapped.Count == 1) return (mapped[0], mapped);
            if (mapped.Count > 1) return (null, mapped);
        }

        // 3. 评分模糊匹配（Bug-31 安全阀：基础分 < 80 或超大型合集绝不盲跑！）
        var scored = new List<(TargetOption Item, int BaseScore, int TotalScore)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in all)
        {
            int baseScore = 0;
            if (item.GroupName.StartsWith(q, StringComparison.OrdinalIgnoreCase)) baseScore = 100;
            else if (item.GroupName.Contains(q, StringComparison.OrdinalIgnoreCase)) baseScore = 80;
            else if (q.Length >= 2 && item.SearchAliases.Any(a => string.Equals(a, q, StringComparison.OrdinalIgnoreCase))) baseScore = 95;
            else if (q.Length >= 3 && item.SearchAliases.Any(a => a.Contains(q, StringComparison.OrdinalIgnoreCase))) baseScore = 70;
            else if (!string.IsNullOrEmpty(item.Region) && string.Equals(item.Region, q, StringComparison.OrdinalIgnoreCase)) baseScore = 50;
            else if (string.Equals(item.Category, q, StringComparison.OrdinalIgnoreCase)) baseScore = 45;

            if (baseScore > 0 && seen.Add(item.GroupName))
            {
                scored.Add((item, baseScore, baseScore + (!item.IsCatalogEntry ? 10 : 0)));
            }
        }

        var ordered = scored.OrderByDescending(x => x.TotalScore).ThenBy(x => x.Item.GroupName.Length).ToList();
        if (ordered.Count == 1)
        {
            var only = ordered[0];
            if (only.BaseScore < 80 || (only.Item.EnabledPathingCount >= 500 && !q.Contains("大世界", StringComparison.OrdinalIgnoreCase)))
            {
                return (null, new List<TargetOption> { only.Item });
            }
            return (only.Item, new List<TargetOption> { only.Item });
        }
        if (ordered.Count > 1)
        {
            return (null, ordered.Select(x => x.Item).ToList());
        }

        // 4. 混合中文智能纠错（同音归一 + Damerau-Levenshtein + Bigram，绝不盲跑，精准反问候选）
        var typos = all
            .Select(x =>
            {
                double best = ChineseFuzzyMatcher.ComputeSimilarity(q, x.GroupName);
                foreach (string alias in x.SearchAliases)
                {
                    double aScore = ChineseFuzzyMatcher.ComputeSimilarity(q, alias);
                    if (aScore > best) best = aScore;
                }
                return (Item: x, Score: best);
            })
            .Where(x => x.Score >= 0.62)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Item.GroupName.Length)
            .GroupBy(x => x.Item.GroupName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First().Item)
            .Take(8)
            .ToList();
        return (null, typos);
    }

    public List<TargetOption> FilterByCategoryOrKeyword(string bgiRoot, string? filter)
    {
        var all = GetUnifiedTargets(bgiRoot);
        string q = (filter ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(q) || q == "全部") return all.ToList();
        if (q == "配置组" || q.Contains("原生配置组"))
            return all.Where(x => x.Category is "配置组" or "原生配置组(含JS)").ToList();
        if (q.Contains("秘境") || q.Contains("副本"))
            return all.Where(x => x.Category == "秘境副本").ToList();
        if (q.Contains("武器") || q.Contains("专武"))
            return all.Where(x => x.Category == "武器养成").ToList();
        if (q.Contains("地脉") || q.Contains("首领") || q.Contains("BOSS", StringComparison.OrdinalIgnoreCase))
            return all.Where(x => x.Category == "地脉与首领").ToList();
        if (q.Contains("JS", StringComparison.OrdinalIgnoreCase) || q.Contains("脚本"))
            return all.Where(x => x.Category is "JS脚本" or "原生配置组(含JS)").ToList();
        if (q.Contains("特产")) return all.Where(x => x.Category == "地方特产").ToList();
        if (q.Contains("怪") || q.Contains("魔物")) return all.Where(x => x.Category == "敌人与魔物").ToList();
        if (q.Contains("矿")) return all.Where(x => x.Category == "矿物").ToList();
        if (q.Contains("食材") || q.Contains("炼金")) return all.Where(x => x.Category == "食材与炼金").ToList();
        if (q.Contains("锄地")) return all.Where(x => x.Category == "锄地专区").ToList();
        var (_, cands) = ResolveTarget(bgiRoot, q);
        return cands;
    }

    public List<string> ResolveStageRoutes(string bgiRoot, FarmStage stage, bool preferNahidaRoutes = false)
    {
        string autoRoot = Path.Combine(bgiRoot, "User", "AutoPathing");
        if (!string.IsNullOrWhiteSpace(stage.SourceKey) && stage.SourceKey.StartsWith("catalog:", StringComparison.OrdinalIgnoreCase))
        {
            string rel = stage.SourceKey["catalog:".Length..];
            string dir = Path.Combine(autoRoot, rel);
            return Directory.Exists(dir) ? CollectDeduplicatedRoutes(autoRoot, dir, preferNahidaRoutes) : new List<string>();
        }

        var groupRoutes = ReadEnabledPathingRelativePaths(bgiRoot, stage.GroupName);

        // 实机反馈修复：当无草神账号命中同名旧配置组（如风车菊.json 勾了「有草神效率路线」），
        // 若本地 AutoPathing 素材库存在该材料的无草神替代路线，自动降级切换至无草神版本，彻底杜绝误提示“需要草神”与 0 收获报错！
        if (!preferNahidaRoutes && groupRoutes.Count > 0 && RoutesRequireNahida(bgiRoot, groupRoutes))
        {
            string? catalogDir = TryFindCatalogDirByName(autoRoot, stage.GroupName);
            if (!string.IsNullOrWhiteSpace(catalogDir))
            {
                var nonNahidaRoutes = CollectDeduplicatedRoutes(autoRoot, catalogDir, preferNahidaRoutes: false);
                if (nonNahidaRoutes.Count > 0 && !RoutesRequireNahida(bgiRoot, nonNahidaRoutes))
                {
                    return nonNahidaRoutes;
                }
            }
        }

        return groupRoutes;
    }

    private static bool RoutesRequireNahida(string bgiRoot, IReadOnlyList<string> routes)
    {
        if (routes.Count == 0) return false;
        if (NahidaBagSyncAdvisor.RoutesContainNahidaCollect(bgiRoot, routes)) return true;
        foreach (string r in routes)
        {
            var segs = r.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Any(IsNahidaExclusiveFolder)) return true;
        }
        return false;
    }

    private static string? TryFindCatalogDirByName(string autoRoot, string? groupName)
    {
        if (string.IsNullOrWhiteSpace(groupName) || !Directory.Exists(autoRoot)) return null;
        string clean = groupName.Trim();
        try
        {
            foreach (string topDir in Directory.GetDirectories(autoRoot))
            {
                string cat = Path.GetFileName(topDir);
                if (string.Equals(cat, "地方特产", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (string regionDir in Directory.GetDirectories(topDir))
                    {
                        foreach (string matDir in Directory.GetDirectories(regionDir))
                        {
                            if (string.Equals(Path.GetFileName(matDir), clean, StringComparison.OrdinalIgnoreCase))
                                return matDir;
                        }
                    }
                }
                else
                {
                    foreach (string itemDir in Directory.GetDirectories(topDir))
                    {
                        if (string.Equals(Path.GetFileName(itemDir), clean, StringComparison.OrdinalIgnoreCase))
                            return itemDir;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    public OperationResult CreateScriptGroupFromTarget(string bgiRoot, TargetOption entry, string? customName = null)
    {
        try
        {
            string sgDir = Path.Combine(bgiRoot, "User", "ScriptGroup");
            Directory.CreateDirectory(sgDir);
            string safeName = string.IsNullOrWhiteSpace(customName) ? entry.GroupName : customName.Trim();
            foreach (char c in Path.GetInvalidFileNameChars()) safeName = safeName.Replace(c, '_');

            var projects = new JsonArray();
            int idx = 1;
            foreach (var rel in entry.RouteRelativePaths)
            {
                string norm = rel.Replace('/', '\\');
                projects.Add(new JsonObject
                {
                    ["name"] = Path.GetFileName(norm),
                    ["folderName"] = Path.GetDirectoryName(norm) ?? string.Empty,
                    ["index"] = idx++,
                    ["type"] = "Pathing",
                    ["status"] = "Enabled",
                    ["schedule"] = "Daily",
                    ["runNum"] = 1
                });
            }

            var root = new JsonObject
            {
                ["index"] = Directory.GetFiles(sgDir, "*.json").Length + 1,
                ["name"] = safeName,
                ["config"] = new JsonObject
                {
                    ["pathingConfig"] = new JsonObject
                    {
                        ["enabled"] = true,
                        ["autoPickEnabled"] = true,
                        ["autoFightEnabled"] = true,
                        ["autoFightConfig"] = new JsonObject { ["strategyName"] = "根据队伍自动选择" }
                    }
                },
                ["projects"] = projects
            };

            AtomicFileStore.WriteAllTextAtomic(Path.Combine(sgDir, $"{safeName}.json"), root.ToJsonString(AtomicFileStore.PrettyJson));
            InvalidateCache();
            return OperationResult.Success($"已生成配置组【{safeName}.json】（{entry.RouteRelativePaths.Count} 条路线）");
        }
        catch (Exception ex)
        {
            return OperationResult.Fail($"创建配置组失败：{ex.Message}");
        }
    }

    public IReadOnlyList<ScriptGroupStrategyInfo> InspectScriptGroupStrategies(string bgiRoot)
    {
        var result = new List<ScriptGroupStrategyInfo>();
        string globalStrat = ReadGlobalAutoFightStrategy(bgiRoot);
        string sgDir = Path.Combine(bgiRoot, "User", "ScriptGroup");
        if (!Directory.Exists(sgDir)) return result;

        foreach (string file in Directory.GetFiles(sgDir, "*.json").OrderBy(Path.GetFileName, StringComparer.CurrentCulture))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
                var root = doc.RootElement;
                string name = root.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? Path.GetFileNameWithoutExtension(file)) : Path.GetFileNameWithoutExtension(file);
                int enabledCnt = 0;
                var routes = new List<string>();
                if (root.TryGetProperty("projects", out var projs) && projs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in projs.EnumerateArray())
                    {
                        if (p.TryGetProperty("status", out var st) && string.Equals(st.GetString(), "Enabled", StringComparison.OrdinalIgnoreCase))
                        {
                            enabledCnt++;
                            string folder = p.TryGetProperty("folderName", out var fEl) ? (fEl.GetString() ?? "") : "";
                            string pn = p.TryGetProperty("name", out var pnEl) ? (pnEl.GetString() ?? "") : "";
                            if (!string.IsNullOrEmpty(pn)) routes.Add(string.IsNullOrEmpty(folder) ? pn : $"{folder}\\{pn}");
                        }
                    }
                }

                string strat = "根据队伍自动选择";
                string beforeDelay = "0.4";
                string checkEndDelay = "0.4";
                int timeout = 120;
                bool fastCheck = false;

                if (root.TryGetProperty("config", out var cfg) &&
                    cfg.TryGetProperty("pathingConfig", out var pc) &&
                    pc.TryGetProperty("autoFightConfig", out var af))
                {
                    if (af.TryGetProperty("strategyName", out var sn) && !string.IsNullOrWhiteSpace(sn.GetString()))
                        strat = sn.GetString()!;
                    if (af.TryGetProperty("timeout", out var to) && to.TryGetInt32(out int tv)) timeout = tv;
                    if (af.TryGetProperty("finishDetectConfig", out var fd))
                    {
                        if (fd.TryGetProperty("beforeDetectDelay", out var bd)) beforeDelay = bd.ToString();
                        if (fd.TryGetProperty("checkEndDelay", out var cd)) checkEndDelay = cd.ToString();
                        if (fd.TryGetProperty("fastCheckEnabled", out var fc) && fc.ValueKind == JsonValueKind.True) fastCheck = true;
                    }
                }

                var (hasDup, dupSummary) = DetectDuplicateAuthors(routes);
                result.Add(new ScriptGroupStrategyInfo(
                    name,
                    file,
                    enabledCnt,
                    strat,
                    globalStrat,
                    strat.Contains("自动选择", StringComparison.Ordinal),
                    beforeDelay,
                    checkEndDelay,
                    timeout,
                    fastCheck,
                    hasDup,
                    dupSummary));
            }
            catch { }
        }
        return result;
    }

    public IReadOnlyList<string> ListAvailableAutoFightStrategies(string bgiRoot)
    {
        var list = new List<string> { "根据队伍自动选择" };
        string afDir = Path.Combine(bgiRoot, "User", "AutoFight");
        if (!Directory.Exists(afDir)) return list;

        foreach (string f in Directory.GetFiles(afDir, "*.*", SearchOption.TopDirectoryOnly)
                     .Where(p => p.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(Path.GetFileName, StringComparer.CurrentCulture))
        {
            string name = Path.GetFileNameWithoutExtension(f);
            if (!list.Contains(name, StringComparer.OrdinalIgnoreCase)) list.Add(name);
        }
        return list;
    }

    public OperationResult UpdateScriptGroupCombatStrategy(string bgiRoot, string groupName, string newStrategyName, bool allowWhenBgiRunning = false)
    {
        // V2-Bug-15 修复：BetterGI 运行时直接修改 ScriptGroup JSON 会在 BetterGI 退出时被内存配置盖回，必须统一拦截提示！
        if (!allowWhenBgiRunning && Process.GetProcessesByName("BetterGI").Length > 0)
        {
            return OperationResult.Fail("检测到 BetterGI 正在运行（直接修改配置组文件会在 BetterGI 退出时被覆盖还原）。请先关闭 BetterGI 后再切换战斗策略！", "BGI_RUNNING");
        }

        string path = Path.Combine(bgiRoot, "User", "ScriptGroup", $"{groupName}.json");
        if (!File.Exists(path)) return OperationResult.Fail($"未找到配置组文件：{groupName}.json");

        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (node == null) return OperationResult.Fail("配置组 JSON 解析失败");
            var cfg = (node["config"] ??= new JsonObject()).AsObject();
            var pc = (cfg["pathingConfig"] ??= new JsonObject()).AsObject();
            var af = (pc["autoFightConfig"] ??= new JsonObject()).AsObject();
            af["strategyName"] = newStrategyName;
            AtomicFileStore.WriteAllTextAtomic(path, node.ToJsonString(AtomicFileStore.PrettyJson));
            return OperationResult.Success($"已将【{groupName}】的战斗策略更新为：{newStrategyName}（下次启动 BetterGI 生效）");
        }
        catch (Exception ex)
        {
            return OperationResult.Fail($"更新战斗策略失败：{ex.Message}");
        }
    }

    public static List<string> ReadEnabledPathingRelativePaths(string bgiRoot, string groupName)
    {
        var routes = new List<string>();
        string sgPath = Path.Combine(bgiRoot, "User", "ScriptGroup", $"{groupName}.json");
        if (!File.Exists(sgPath)) return routes;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(sgPath, Encoding.UTF8));
            if (!doc.RootElement.TryGetProperty("projects", out var projs) || projs.ValueKind != JsonValueKind.Array) return routes;
            string autoRoot = Path.Combine(bgiRoot, "User", "AutoPathing");
            foreach (var p in projs.EnumerateArray())
            {
                string type = p.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "") : "";
                string st = p.TryGetProperty("status", out var sp) ? (sp.GetString() ?? "") : "";
                if (!string.Equals(type, "Pathing", StringComparison.OrdinalIgnoreCase) || !string.Equals(st, "Enabled", StringComparison.OrdinalIgnoreCase)) continue;
                string folder = p.TryGetProperty("folderName", out var fp) ? (fp.GetString() ?? "") : "";
                string name = p.TryGetProperty("name", out var np) ? (np.GetString() ?? "") : "";
                if (string.IsNullOrWhiteSpace(name)) continue;
                string rel = string.IsNullOrWhiteSpace(folder) ? name : Path.Combine(folder, name);
                if (File.Exists(Path.Combine(autoRoot, rel))) routes.Add(rel);
            }
        }
        catch { }
        return routes;
    }

    private static List<TargetOption> LoadExistingScriptGroups(string bgiRoot)
    {
        var list = new List<TargetOption>();
        string sgDir = Path.Combine(bgiRoot, "User", "ScriptGroup");
        if (!Directory.Exists(sgDir)) return list;

        foreach (string file in Directory.GetFiles(sgDir, "*.json").OrderBy(Path.GetFileName, StringComparer.CurrentCulture))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (string.Equals(name, "定时分段排班", StringComparison.OrdinalIgnoreCase)) continue;

            var routes = ReadEnabledPathingRelativePaths(bgiRoot, name);
            var (nonPathingCount, jsAliases) = InspectNonPathingProjects(file);
            int totalEnabled = routes.Count + nonPathingCount;
            if (totalEnabled == 0) continue;

            // 彻底修复社区反馈：凡包含 Javascript / KeyMouse / Shell 项目的配置组绝不丢弃，
            // 标记为 nativegroup:<name> 交由 BetterGI 原生调度器完整执行（所有 JS 与追踪一个不漏！）
            bool hasNativeScripts = nonPathingCount > 0;
            list.Add(new TargetOption
            {
                GroupName = name,
                SourceKey = hasNativeScripts ? $"nativegroup:{name}" : string.Empty,
                Category = hasNativeScripts ? "原生配置组(含JS)" : "配置组",
                EnabledPathingCount = totalEnabled,
                RouteRelativePaths = routes,
                SearchAliases = jsAliases
            });
        }
        return list;
    }

    private static (int NonPathingCount, List<string> Aliases) InspectNonPathingProjects(string sgFilePath)
    {
        int count = 0;
        var aliases = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(sgFilePath, Encoding.UTF8));
            if (!doc.RootElement.TryGetProperty("projects", out var projs) || projs.ValueKind != JsonValueKind.Array)
                return (0, aliases);

            foreach (var p in projs.EnumerateArray())
            {
                string st = p.TryGetProperty("status", out var sp) ? (sp.GetString() ?? "") : "";
                if (!string.Equals(st, "Enabled", StringComparison.OrdinalIgnoreCase)) continue;
                string type = p.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "") : "";
                if (string.Equals(type, "Pathing", StringComparison.OrdinalIgnoreCase)) continue;

                count++;
                string pName = p.TryGetProperty("name", out var np) ? (np.GetString() ?? "") : "";
                string folder = p.TryGetProperty("folderName", out var fp) ? (fp.GetString() ?? "") : "";
                if (!string.IsNullOrWhiteSpace(pName)) aliases.Add(pName);
                if (!string.IsNullOrWhiteSpace(folder) && !string.Equals(folder, pName, StringComparison.OrdinalIgnoreCase))
                    aliases.Add(folder);
            }
        }
        catch { }
        return (count, aliases.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>
    /// 扫描本机 BetterGI/User/JsScript 全部可用 JS 脚本（排除内置调度引擎目录），
    /// 自动读取 manifest.json 的中文名称，支持直接在主控台或 QQ 调用任意 JS 脚本！
    /// </summary>
    private static List<TargetOption> ScanJsScripts(string bgiRoot)
    {
        var results = new List<TargetOption>();
        string jsRoot = Path.Combine(bgiRoot, "User", "JsScript");
        if (!Directory.Exists(jsRoot)) return results;

        foreach (string dir in Directory.GetDirectories(jsRoot).OrderBy(Path.GetFileName, StringComparer.CurrentCulture))
        {
            string folderName = Path.GetFileName(dir);
            if (string.IsNullOrWhiteSpace(folderName) ||
                string.Equals(folderName, SchedulerEngineBridge.JsFolderName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!File.Exists(Path.Combine(dir, "main.js"))) continue;

            string displayName = folderName;
            var aliases = new List<string> { folderName };
            string manifestPath = Path.Combine(dir, "manifest.json");
            if (File.Exists(manifestPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
                    if (doc.RootElement.TryGetProperty("name", out var nEl))
                    {
                        string? mn = nEl.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(mn))
                        {
                            displayName = mn;
                            if (!aliases.Contains(mn, StringComparer.OrdinalIgnoreCase)) aliases.Add(mn);
                        }
                    }
                }
                catch { }
            }

            results.Add(new TargetOption
            {
                GroupName = displayName,
                SourceKey = $"js:{folderName}",
                Category = "JS脚本",
                EnabledPathingCount = 1,
                SearchAliases = aliases
            });
        }
        return results;
    }

    /// <summary>
    /// 将原神全量秘境副本、地脉花、40 体力首领 BOSS、幽境危战与历练点纳入统一目录（零外部路线开箱即用！）
    /// </summary>
    private static List<TargetOption> BuildKnowledgeTargets()
    {
        var results = new List<TargetOption>();

        foreach (var d in GenshinKnowledgeGraph.Domains)
        {
            var aliases = new List<string>(d.Aliases);
            if (!string.IsNullOrWhiteSpace(d.Kind)) aliases.Add(d.Kind);
            results.Add(new TargetOption
            {
                GroupName = d.DomainName,
                SourceKey = $"domain:{d.DomainName}",
                Category = "秘境副本",
                Region = d.Region,
                EnabledPathingCount = 1,
                SearchAliases = aliases.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            });
        }

        results.Add(new TargetOption
        {
            GroupName = "地脉·摩拉(藏金之花)",
            SourceKey = "leyline:藏金之花",
            Category = "地脉与首领",
            EnabledPathingCount = 1,
            SearchAliases = new List<string> { "摩拉花", "金花", "藏金之花", "摩拉地脉", "金币花", "地脉摩拉" }
        });
        results.Add(new TargetOption
        {
            GroupName = "地脉·经验书(启示之花)",
            SourceKey = "leyline:启示之花",
            Category = "地脉与首领",
            EnabledPathingCount = 1,
            SearchAliases = new List<string> { "经验花", "蓝花", "启示之花", "经验书地脉", "紫书花", "地脉经验" }
        });
        results.Add(new TargetOption
        {
            GroupName = "幽境危战",
            SourceKey = "stygian:auto",
            Category = "地脉与首领",
            EnabledPathingCount = 1,
            SearchAliases = new List<string> { "幽境", "危战", "幽境危战" }
        });
        results.Add(new TargetOption
        {
            GroupName = "领取历练点奖励",
            SourceKey = "claim:daily",
            Category = "地脉与首领",
            EnabledPathingCount = 1,
            SearchAliases = new List<string> { "历练点", "领历练点", "领日常奖励", "凯瑟琳" }
        });

        foreach (var b in GenshinKnowledgeGraph.Bosses)
        {
            results.Add(new TargetOption
            {
                GroupName = b.BossName,
                SourceKey = $"boss:{b.BossName}",
                Category = "地脉与首领",
                Region = b.Region,
                EnabledPathingCount = 1,
                SearchAliases = b.Aliases.ToList()
            });
        }

        // 76 把主流 5★/4★ 武器全维养成方案（自动按今日日历展开「武器秘境(若开放) + 精英怪 + 普通怪」排班！）
        foreach (var w in WeaponMaterialCatalog.All)
        {
            results.Add(new TargetOption
            {
                GroupName = w.Name,
                SourceKey = $"weapon:{w.Name}",
                Category = "武器养成",
                Region = $"{w.Rarity}★{w.WeaponType}",
                EnabledPathingCount = 3,
                SearchAliases = w.Aliases.ToList(),
                SubtitleHint = $"{w.DomainBook} · {w.EliteMonster} · {w.CommonMonster}"
            });
        }

        return results;
    }

    private static List<TargetOption> ScanAutoPathingCatalog(string bgiRoot)
    {
        var results = new List<TargetOption>();
        string autoRoot = Path.Combine(bgiRoot, "User", "AutoPathing");
        if (!Directory.Exists(autoRoot)) return results;

        string[] orderedCategories = { "地方特产", "敌人与魔物", "矿物", "食材与炼金", "锄地专区", "其他" };
        var topDirs = Directory.GetDirectories(autoRoot)
            .OrderBy(d => { int i = Array.IndexOf(orderedCategories, Path.GetFileName(d)); return i >= 0 ? i : 99; })
            .ThenBy(Path.GetFileName, StringComparer.CurrentCulture);

        foreach (string topDir in topDirs)
        {
            string category = Path.GetFileName(topDir);
            if (string.Equals(category, "地方特产", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string regionDir in Directory.GetDirectories(topDir).OrderBy(Path.GetFileName, StringComparer.CurrentCulture))
                {
                    string region = Path.GetFileName(regionDir);
                    foreach (string matDir in Directory.GetDirectories(regionDir).OrderBy(Path.GetFileName, StringComparer.CurrentCulture))
                    {
                        AddCatalogEntry(results, autoRoot, matDir, category, region);
                    }
                }
            }
            else
            {
                foreach (string itemDir in Directory.GetDirectories(topDir).OrderBy(Path.GetFileName, StringComparer.CurrentCulture))
                {
                    if (category == "其他" && Path.GetFileName(itemDir) == "成就") continue;
                    AddCatalogEntry(results, autoRoot, itemDir, category, string.Empty);
                }
            }
        }
        return results;
    }

    private static void AddCatalogEntry(List<TargetOption> results, string autoRoot, string itemDir, string category, string region)
    {
        var routes = CollectDeduplicatedRoutes(autoRoot, itemDir);
        if (routes.Count == 0) return;

        string name = Path.GetFileName(itemDir);
        var aliases = DropAliasMap
            .Where(kv => kv.Value.Any(v => string.Equals(v, name, StringComparison.OrdinalIgnoreCase)))
            .Select(kv => kv.Key)
            .ToList();

        results.Add(new TargetOption
        {
            GroupName = name,
            SourceKey = $"catalog:{Path.GetRelativePath(autoRoot, itemDir)}",
            Category = category,
            Region = region,
            EnabledPathingCount = routes.Count,
            RouteRelativePaths = routes,
            SearchAliases = aliases
        });
    }

    /// <summary>
    /// 多作者路线智能去重（完整保留 Bug-14 修复 + 支持分账号草神/无草神双向优选：
    /// 账号无草神时严格优先「无草神/通用」目录且不混拼草神专属目录；账号有草神时优先高效草神目录！）
    /// </summary>
    public static List<string> CollectDeduplicatedRoutes(string autoRoot, string itemDir, bool preferNahidaRoutes = false)
    {
        var directJsons = Directory.GetFiles(itemDir, "*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.CurrentCulture)
            .Select(f => Path.GetRelativePath(autoRoot, f))
            .ToList();

        var subDirs = Directory.GetDirectories(itemDir)
            .Where(d =>
            {
                string n = Path.GetFileName(d);
                return !n.Contains("旧版", StringComparison.OrdinalIgnoreCase) &&
                       !n.Contains("弃用", StringComparison.OrdinalIgnoreCase) &&
                       !n.Contains("备份", StringComparison.OrdinalIgnoreCase) &&
                       !n.Contains("bak", StringComparison.OrdinalIgnoreCase) &&
                       !n.Contains("测试", StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(Path.GetFileName, StringComparer.CurrentCulture)
            .ToList();

        if (subDirs.Count == 0) return directJsons;

        var authorDirs = subDirs.Where(d => Path.GetFileName(d).Contains('@')).ToList();
        var nonAuthorDirs = subDirs.Where(d => !Path.GetFileName(d).Contains('@')).ToList();
        var routes = new List<string>(directJsons);

        if (authorDirs.Count > 1)
        {
            var primaryAuthors = authorDirs.Where(d =>
            {
                string n = Path.GetFileName(d);
                return !n.Contains("补充", StringComparison.OrdinalIgnoreCase) && !n.Contains("仅", StringComparison.OrdinalIgnoreCase);
            }).ToList();
            var supplementAuthors = authorDirs.Except(primaryAuthors).ToList();
            if (primaryAuthors.Count == 0)
            {
                primaryAuthors = authorDirs;
                supplementAuthors.Clear();
            }

            // 通用与草神双轨优先级：
            // 1. 账号无草神 (preferNahidaRoutes=false)：无草神(0) < 通用(1) < 其他单角色(2) < 草神专属(3)，且严禁把草神专属混拼到通用池！
            // 2. 账号有草神 (preferNahidaRoutes=true)：草神专属(0) < 通用/无草神(1) < 其他单角色(2)！
            var ranked = primaryAuthors
                .Select(d =>
                {
                    string name = Path.GetFileName(d);
                    bool isNoNahida = IsNoNahidaFolder(name);
                    bool isNahidaOnly = IsNahidaExclusiveFolder(name);
                    bool isOtherCharLocked = IsOtherSingleCharacterLockedFolder(name);
                    int priority = preferNahidaRoutes
                        ? (isNahidaOnly ? 0 : (isOtherCharLocked ? 2 : 1))
                        : (isNoNahida ? 0 : (!isNahidaOnly && !isOtherCharLocked ? 1 : (isOtherCharLocked ? 2 : 3)));
                    return new
                    {
                        Dir = d,
                        Name = name,
                        Priority = priority,
                        IsNahidaOnly = isNahidaOnly,
                        IsOtherCharLocked = isOtherCharLocked,
                        Files = Directory.GetFiles(d, "*.json", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.CurrentCulture).ToList()
                    };
                })
                .Where(x => x.Files.Count > 0)
                .OrderBy(x => x.Priority)
                .ThenByDescending(x => x.Files.Count)
                .ToList();

            var best = ranked.FirstOrDefault();
            if (best != null)
            {
                routes.AddRange(best.Files.Select(f => Path.GetRelativePath(autoRoot, f)));
                var covered = new HashSet<string>(best.Files.Select(ExtractRouteAreaKey).Where(k => !string.IsNullOrEmpty(k)), StringComparer.OrdinalIgnoreCase);

                // 若主路线是非锁定/非草神路线，绝不把单一限定角色或草神专属目录混拼进来，防止一半能采一半发呆！
                var extraPools = ranked.Skip(1)
                    .Where(x =>
                        (preferNahidaRoutes || !x.IsNahidaOnly || best.IsNahidaOnly) &&
                        (best.IsOtherCharLocked || !x.IsOtherCharLocked))
                    .Select(x => x.Files)
                    .Concat(supplementAuthors
                        .Where(d => preferNahidaRoutes || !IsNahidaExclusiveFolder(Path.GetFileName(d)))
                        .Select(d => Directory.GetFiles(d, "*.json", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.CurrentCulture).ToList()));

                foreach (var pool in extraPools)
                {
                    foreach (var f in pool)
                    {
                        string areaKey = ExtractRouteAreaKey(f);
                        if (!string.IsNullOrEmpty(areaKey))
                        {
                            if (covered.Add(areaKey)) routes.Add(Path.GetRelativePath(autoRoot, f));
                        }
                        else if (supplementAuthors.Any(sd => f.StartsWith(sd, StringComparison.OrdinalIgnoreCase)))
                        {
                            routes.Add(Path.GetRelativePath(autoRoot, f));
                        }
                    }
                }
            }
        }
        else
        {
            foreach (var d in authorDirs)
                routes.AddRange(Directory.GetFiles(d, "*.json", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.CurrentCulture).Select(f => Path.GetRelativePath(autoRoot, f)));
        }

        foreach (var d in nonAuthorDirs)
            routes.AddRange(Directory.GetFiles(d, "*.json", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.CurrentCulture).Select(f => Path.GetRelativePath(autoRoot, f)));

        return routes.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static readonly string[] OtherSingleCharLockMarkers =
    {
        "迪希雅", "钟离版", "钟离", "玛薇卡", "火神", "莉奈娅", "卡齐娜", "希诺宁", "雷泽", "早柚", "夜兰", "万叶", "温迪", "散兵", "流浪者"
    };

    private static bool IsNoNahidaFolder(string folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName)) return false;
        string prefix = folderName.Split('@')[0];
        return prefix.Contains("无草神", StringComparison.OrdinalIgnoreCase)
            || prefix.Contains("不用草神", StringComparison.OrdinalIgnoreCase)
            || prefix.Contains("非草神", StringComparison.OrdinalIgnoreCase)
            || prefix.Contains("不含草神", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNahidaExclusiveFolder(string folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName) || IsNoNahidaFolder(folderName)) return false;
        string prefix = folderName.Split('@')[0];
        return prefix.Contains("草神", StringComparison.OrdinalIgnoreCase)
            || prefix.Contains("纳西妲", StringComparison.OrdinalIgnoreCase)
            || prefix.Contains("nahida", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断子目录是否为“写死绑定除草神外特定角色”的专属路线（如迪希雅/钟离/玛薇卡单人专属矿路线）
    /// </summary>
    private static bool IsOtherSingleCharacterLockedFolder(string folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName)) return false;
        string prefix = folderName.Split('@')[0];
        if (string.IsNullOrWhiteSpace(prefix)) return false;
        foreach (string marker in OtherSingleCharLockMarkers)
        {
            if (prefix.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static string ExtractRouteAreaKey(string filePath)
    {
        string name = Path.GetFileNameWithoutExtension(filePath);
        string norm = Regex.Replace(name, @"[_—–－]", "-");
        var parts = norm.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrEmpty(p) && !Regex.IsMatch(p, @"^\d+$") && !Regex.IsMatch(p, @"^\d+\s*(?:个|只|颗|朵|块|株)$"))
            .ToList();
        return parts.Count >= 2 ? parts[^1] : string.Empty;
    }

    private static (bool HasDup, string Summary) DetectDuplicateAuthors(IReadOnlyList<string> routes)
    {
        if (routes.Count < 4) return (false, string.Empty);
        var byParent = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string r in routes)
        {
            var parts = r.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 1; i < parts.Length - 1; i++)
            {
                if (parts[i].Contains('@'))
                {
                    string parent = parts[i - 1];
                    if (!byParent.TryGetValue(parent, out var set)) byParent[parent] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    set.Add(parts[i]);
                }
            }
        }
        var dups = byParent.Where(kv => kv.Value.Count > 1).ToList();
        if (dups.Count == 0) return (false, string.Empty);
        return (true, string.Join("；", dups.Select(d => $"{d.Key}({d.Value.Count}个作者版)")));
    }

    private static string ReadGlobalAutoFightStrategy(string bgiRoot)
    {
        try
        {
            string cfgPath = Path.Combine(bgiRoot, "User", "config.json");
            if (!File.Exists(cfgPath)) return "未知";
            using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("autoFightConfig", out var af) &&
                af.TryGetProperty("strategyName", out var sn) &&
                !string.IsNullOrWhiteSpace(sn.GetString()))
            {
                return sn.GetString()!;
            }
        }
        catch { }
        return "根据队伍自动选择";
    }
}
