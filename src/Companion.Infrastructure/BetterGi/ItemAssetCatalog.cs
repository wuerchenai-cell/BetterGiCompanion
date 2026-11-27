using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Companion.Core.StateMachine;

namespace Companion.Infrastructure.BetterGi;

/// <summary>
/// 原神物品高清图标索引与同系列养成素材 3 合 1 折算引擎（纯数据路径层，零 WPF 耦合）：
/// 三级秒出图：本地 icons_cache 高清 PNG -> BetterGI 背包材料统计 690+ 本地 PNG / AutoPathing .ico -> 官方 PNG 静默缓存。
/// </summary>
public sealed class ItemAssetCatalog
{
    public sealed class ItemMeta
    {
        public int ItemId { get; init; }
        public string Name { get; init; } = string.Empty;
        public string MaterialType { get; init; } = string.Empty;
        public int QualityLevel { get; init; }
        public string? LocalIconPath { get; set; }
    }

    private sealed record SeriesDef(string SeriesName, string LowName, string MidName, string HighName);

    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly SemaphoreSlim DownloadGate = new(3, 3);

    private readonly string _cacheDir;
    private readonly Dictionary<string, ItemMeta> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<int, ItemMeta> _byId = new();
    private readonly List<SeriesDef> _seriesDefs = new();
    private readonly ConcurrentDictionary<int, byte> _downloading = new();
    private readonly ConcurrentDictionary<int, byte> _failed = new();

    private string _loadedBgiRoot = string.Empty;

    public ItemAssetCatalog(string dataDirectory)
    {
        _cacheDir = Path.Combine(dataDirectory, "icons_cache");
    }

    public void EnsureLoaded(string bgiRoot)
    {
        if (string.IsNullOrWhiteSpace(bgiRoot)) return;
        if (string.Equals(_loadedBgiRoot, bgiRoot, StringComparison.OrdinalIgnoreCase)) return;

        lock (_byName)
        {
            if (string.Equals(_loadedBgiRoot, bgiRoot, StringComparison.OrdinalIgnoreCase)) return;
            _loadedBgiRoot = bgiRoot;
            _byName.Clear();
            _byId.Clear();
            _seriesDefs.Clear();

            LoadItemCsv(Path.Combine(bgiRoot, "Assets", "Model", "ItemV2", "item.csv"));
            ScanLocalPngs(Path.Combine(bgiRoot, "User", "JsScript", "背包材料统计", "assets", "images"));
            ScanAutoPathingIcons(Path.Combine(bgiRoot, "User", "AutoPathing"));
            BuildSeriesDefs();
        }
    }

    public LootEntry CreateLootEntry(string name, int count, bool allowRemoteFetch = true)
    {
        ItemMeta? meta;
        lock (_byName) _byName.TryGetValue(name, out meta);

        string iconPath = ResolveIconFilePath(meta, allowRemoteFetch);
        return new LootEntry(
            Name: name,
            Count: count,
            ItemId: meta?.ItemId ?? 0,
            QualityLevel: meta?.QualityLevel ?? 0,
            MaterialType: meta?.MaterialType ?? string.Empty,
            IconFilePath: iconPath);
    }

    public List<MaterialSeriesSummary> ComputeSeriesSummaries(IReadOnlyDictionary<string, int> counts)
    {
        var result = new List<MaterialSeriesSummary>();
        if (counts.Count == 0) return result;

        List<SeriesDef> defs;
        lock (_byName) defs = _seriesDefs.ToList();

        foreach (var d in defs)
        {
            counts.TryGetValue(d.LowName, out int low);
            counts.TryGetValue(d.MidName, out int mid);
            counts.TryGetValue(d.HighName, out int high);
            int hits = (low > 0 ? 1 : 0) + (mid > 0 ? 1 : 0) + (high > 0 ? 1 : 0);
            if (hits >= 2 || (low + mid + high) >= 3)
            {
                result.Add(new MaterialSeriesSummary(d.SeriesName, low, mid, high, d.LowName, d.MidName, d.HighName));
            }
        }
        return result.OrderByDescending(s => s.EquivalentHigh).ToList();
    }

    private string ResolveIconFilePath(ItemMeta? meta, bool allowRemoteFetch)
    {
        if (meta == null) return string.Empty;

        if (meta.ItemId > 0)
        {
            string cached = Path.Combine(_cacheDir, $"{meta.ItemId}.png");
            if (File.Exists(cached)) return cached;
        }

        if (!string.IsNullOrWhiteSpace(meta.LocalIconPath) && File.Exists(meta.LocalIconPath))
        {
            if (allowRemoteFetch && meta.ItemId > 0 && !meta.LocalIconPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                QueueRemoteDownload(meta);
            return meta.LocalIconPath;
        }

        if (allowRemoteFetch && meta.ItemId > 0) QueueRemoteDownload(meta);
        return string.Empty;
    }

    private void LoadItemCsv(string csvPath)
    {
        if (!File.Exists(csvPath)) return;
        try
        {
            using var fs = new FileStream(csvPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            sr.ReadLine(); // skip header
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                if (line.Length < 10) continue;
                int cut = FindNthComma(line, 10);
                string[] cols = (cut > 0 ? line[..cut] : line).Split(',');
                if (cols.Length < 7) continue;

                string variantId = cols[0].Trim();
                string name = cols[2].Trim();
                if (string.IsNullOrWhiteSpace(name)) continue;

                bool isSpecialFood = variantId.EndsWith(":delicious", StringComparison.OrdinalIgnoreCase) ||
                                     variantId.EndsWith(":suspicious", StringComparison.OrdinalIgnoreCase);
                if (_byName.TryGetValue(name, out var exist) && (isSpecialFood || exist.ItemId > 0)) continue;

                string[] parts = variantId.Split(':');
                int itemId = parts.Length >= 2 && int.TryParse(parts[1], out int parsedId) ? parsedId : 0;
                int.TryParse(cols[5].Trim(), out int quality);

                var meta = new ItemMeta
                {
                    ItemId = itemId,
                    Name = name,
                    MaterialType = cols[3].Trim(),
                    QualityLevel = quality
                };
                _byName[name] = meta;
                if (itemId > 0 && !_byId.ContainsKey(itemId)) _byId[itemId] = meta;
            }
        }
        catch { }
    }

    private void ScanLocalPngs(string imagesRoot)
    {
        if (!Directory.Exists(imagesRoot)) return;
        try
        {
            foreach (var f in Directory.EnumerateFiles(imagesRoot, "*.png", SearchOption.AllDirectories))
            {
                string name = Path.GetFileNameWithoutExtension(f);
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (_byName.TryGetValue(name, out var m)) m.LocalIconPath = f;
                else _byName[name] = new ItemMeta { Name = name, MaterialType = "材料", LocalIconPath = f };
            }
        }
        catch { }
    }

    private void ScanAutoPathingIcons(string autoRoot)
    {
        if (!Directory.Exists(autoRoot)) return;
        try
        {
            foreach (var f in Directory.EnumerateFiles(autoRoot, "icon.*", SearchOption.AllDirectories))
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext is not (".png" or ".ico")) continue;
                string? folder = Path.GetFileName(Path.GetDirectoryName(f));
                if (string.IsNullOrWhiteSpace(folder)) continue;
                if (_byName.TryGetValue(folder, out var m)) m.LocalIconPath ??= f;
                else _byName[folder] = new ItemMeta { Name = folder, MaterialType = "采集/特产", LocalIconPath = f };
            }
        }
        catch { }
    }

    private void BuildSeriesDefs()
    {
        var items = _byId.Values
            .Where(m => m.ItemId is >= 112002 and <= 112999 && m.MaterialType == "角色与武器培养素材")
            .OrderBy(m => m.ItemId)
            .ToList();
        var used = new HashSet<int>();
        foreach (var low in items)
        {
            if (used.Contains(low.ItemId) || low.QualityLevel is not (1 or 2)) continue;
            if (_byId.TryGetValue(low.ItemId + 1, out var mid) &&
                _byId.TryGetValue(low.ItemId + 2, out var high) &&
                mid.QualityLevel == low.QualityLevel + 1 &&
                high.QualityLevel == low.QualityLevel + 2)
            {
                used.Add(low.ItemId); used.Add(mid.ItemId); used.Add(high.ItemId);
                _seriesDefs.Add(new SeriesDef(DeriveShortName(low.Name, mid.Name, high.Name), low.Name, mid.Name, high.Name));
            }
        }
    }

    private static string DeriveShortName(string low, string mid, string high)
    {
        int maxLen = Math.Min(low.Length, Math.Min(mid.Length, high.Length));
        int suf = 0;
        for (int i = 1; i <= maxLen; i++)
        {
            if (low[^i] == mid[^i] && low[^i] == high[^i]) suf++;
            else break;
        }
        if (suf >= 2)
        {
            string s = low[^suf..].TrimStart('的', '之');
            if (s.Length >= 2) return s;
        }
        int idx = low.LastIndexOf('的');
        if (idx >= 0 && idx + 1 < low.Length)
        {
            string tail = low[(idx + 1)..];
            if (tail.Length is >= 2 and <= 4) return tail;
        }
        return low.Length > 4 ? low[..4] : low;
    }

    private void QueueRemoteDownload(ItemMeta meta)
    {
        if (meta.ItemId <= 0 || _failed.ContainsKey(meta.ItemId) || !_downloading.TryAdd(meta.ItemId, 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                string pngPath = Path.Combine(_cacheDir, $"{meta.ItemId}.png");
                if (File.Exists(pngPath)) return;
                await DownloadGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (File.Exists(pngPath)) return;
                    Directory.CreateDirectory(_cacheDir);
                    foreach (var url in new[] { $"https://gi.yatta.moe/assets/UI/UI_ItemIcon_{meta.ItemId}.png", $"https://enka.network/ui/UI_ItemIcon_{meta.ItemId}.png" })
                    {
                        try
                        {
                            using var resp = await SharedHttp.GetAsync(url).ConfigureAwait(false);
                            if (!resp.IsSuccessStatusCode) continue;
                            byte[] bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                            if (bytes.Length >= 100 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                            {
                                string tmp = pngPath + ".tmp";
                                await File.WriteAllBytesAsync(tmp, bytes).ConfigureAwait(false);
                                File.Move(tmp, pngPath, overwrite: true);
                                return;
                            }
                        }
                        catch { }
                    }
                    _failed[meta.ItemId] = 1;
                }
                finally { DownloadGate.Release(); }
            }
            finally { _downloading.TryRemove(meta.ItemId, out _); }
        });
    }

    private static int FindNthComma(string s, int n)
    {
        int cnt = 0;
        for (int i = 0; i < s.Length; i++) if (s[i] == ',' && ++cnt == n) return i;
        return -1;
    }
}
