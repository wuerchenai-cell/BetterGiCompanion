using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;

namespace Companion.Infrastructure.BetterGi;

/// <summary>
/// 官方地图路线与脚本库一键同步服务：
/// 1. 离线保底：先部署软件自带 V8 调度引擎 + 3 套自研通用战斗策略（零联网即可开箱运行）；
/// 2. 在线一键补齐：优先从腾讯 CNB 国内高速镜像直连拉取 BetterGI 官方公开脚本仓库（失败自动切 GitHub 官方源），
///    安全提取 repo/pathing -> User/AutoPathing、repo/combat -> User/AutoFight、repo/js -> User/JsScript，
///    严禁覆盖本软件的 HudTimeScheduler 调度引擎，也绝不触碰用户个人配置与账号文件！
/// </summary>
public sealed class ScriptRepoSyncService : IScriptRepoSyncService
{
    private static readonly (string Name, string Url)[] OfficialArchiveMirrors =
    {
        ("CNB 官方国内高速源", "https://cnb.cool/bettergi/bettergi-scripts-list/-/archive/main/bettergi-scripts-list-main.zip"),
        ("GitHub 官方源", "https://api.github.com/repos/babalae/bettergi-scripts-list/zipball/main")
    };

    private readonly ISchedulerEngineBridge _bridge;
    private readonly ITargetCatalogProvider _catalog;
    private readonly IAuditLogger _logger;
    private readonly HttpClient _http;
    private int _isSyncing;

    public ScriptRepoSyncService(
        ISchedulerEngineBridge bridge,
        ITargetCatalogProvider catalog,
        IAuditLogger logger,
        HttpClient? httpClient = null)
    {
        _bridge = bridge;
        _catalog = catalog;
        _logger = logger;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(4) };
    }

    public ScriptLibraryStatus InspectLibraryStatus(string bgiRoot)
    {
        if (string.IsNullOrWhiteSpace(bgiRoot) || !Directory.Exists(bgiRoot))
            return new ScriptLibraryStatus(0, 0, 0, false, false);

        int pathingCount = SafeCountFiles(Path.Combine(bgiRoot, "User", "AutoPathing"), "*.json", SearchOption.AllDirectories);
        int combatCount = SafeCountFiles(Path.Combine(bgiRoot, "User", "AutoFight"), "*.txt", SearchOption.AllDirectories);
        int jsDirCount = SafeCountDirectories(Path.Combine(bgiRoot, "User", "JsScript"));

        bool hasScheduler = File.Exists(Path.Combine(bgiRoot, "User", "JsScript", SchedulerEngineBridge.JsFolderName, "main.js"));
        bool hasBundledCombat = SchedulerEngineBridge.BundledAutoFightFiles.All(f =>
            File.Exists(Path.Combine(bgiRoot, "User", "AutoFight", f)));

        return new ScriptLibraryStatus(pathingCount, combatCount, jsDirCount, hasScheduler, hasBundledCombat);
    }

    public async Task<ScriptRepoSyncResult> SyncOfficialRepositoryAsync(
        string bgiRoot,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(bgiRoot) || !BetterGiEnvironmentService.IsValidBgiRoot(bgiRoot))
        {
            return new ScriptRepoSyncResult(false, 0, 0, 0, string.Empty,
                "还没找到有效的 BetterGI 文件夹，请先在「检查与设置」中选中 BetterGI.exe 所在目录。");
        }

        if (Interlocked.CompareExchange(ref _isSyncing, 1, 0) != 0)
        {
            return new ScriptRepoSyncResult(false, 0, 0, 0, string.Empty,
                "正在后台下载和解压官方脚本库，请稍候片刻不要重复点击。");
        }

        string tempZip = Path.Combine(Path.GetTempPath(), $"bgi_scripts_sync_{Guid.NewGuid():N}.zip");
        try
        {
            progress?.Report("第 1/3 步：正在部署软件自带调度引擎与通用战斗脚本...");
            _bridge.EnsureEngineDeployed(bgiRoot, forceOverwriteScript: false);

            string? usedSource = null;
            Exception? lastErr = null;

            foreach (var (name, url) in OfficialArchiveMirrors)
            {
                try
                {
                    progress?.Report($"第 2/3 步：正在从「{name}」下载官方最新地图路线与脚本库...");
                    await DownloadArchiveAsync(url, tempZip, name, progress, ct).ConfigureAwait(false);
                    usedSource = name;
                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastErr = ex;
                    _logger.Warn("ScriptSync", $"从 {name} 下载官方脚本库失败，将尝试备用源：{ex.Message}");
                    TryDeleteFile(tempZip);
                }
            }

            if (usedSource == null || !File.Exists(tempZip))
            {
                string detail = lastErr != null ? $"（原因：{lastErr.Message}）" : string.Empty;
                return new ScriptRepoSyncResult(false, 0, 0, 0, string.Empty,
                    $"下载官方脚本库失败{detail}。提示：软件自带的调度引擎与 3 套通用战斗脚本已就绪，请检查网络后再点一次，或在 BetterGI 内部「脚本仓库」点击更新。");
            }

            progress?.Report("第 3/3 步：正在安全解压全套地图追踪路线、战斗与实用脚本到 BetterGI...");
            var (pathingCnt, combatCnt, jsCnt) = await Task.Run(
                () => ExtractOfficialArchive(tempZip, bgiRoot, ct), ct).ConfigureAwait(false);

            // 再次确认内置引擎与内置战斗脚本完整无损
            _bridge.EnsureEngineDeployed(bgiRoot, forceOverwriteScript: false);
            _catalog.InvalidateCache();

            string okMsg = $"✅ 已通过「{usedSource}」一键装齐官方脚本库！同步了 {pathingCnt} 条地图采集路线、{combatCnt} 套战斗脚本、{jsCnt} 个实用 JS 文件（同时保留了软件自带引擎与全部个人配置）。";
            _logger.Info("ScriptSync", okMsg);
            return new ScriptRepoSyncResult(true, pathingCnt, combatCnt, jsCnt, usedSource, okMsg);
        }
        catch (OperationCanceledException)
        {
            return new ScriptRepoSyncResult(false, 0, 0, 0, string.Empty, "已取消脚本库下载。");
        }
        catch (Exception ex)
        {
            _logger.Error("ScriptSync", $"同步官方脚本库异常：{ex.Message}");
            return new ScriptRepoSyncResult(false, 0, 0, 0, string.Empty, $"同步官方脚本库出错：{ex.Message}");
        }
        finally
        {
            TryDeleteFile(tempZip);
            Interlocked.Exchange(ref _isSyncing, 0);
        }
    }

    /// <summary>
    /// 纯函数安全解压官方仓库 ZIP：
    /// 仅提取 repo/pathing -> User/AutoPathing、repo/combat -> User/AutoFight、repo/js -> User/JsScript；
    /// 严格防御 Zip-Slip 路径穿越，并强制保护本软件核心目录 HudTimeScheduler 不被覆盖！
    /// </summary>
    public static (int PathingFiles, int CombatFiles, int JsFiles) ExtractOfficialArchive(
        string zipPath,
        string bgiRoot,
        CancellationToken ct = default)
    {
        string autoPathingRoot = Path.GetFullPath(Path.Combine(bgiRoot, "User", "AutoPathing"));
        string autoFightRoot = Path.GetFullPath(Path.Combine(bgiRoot, "User", "AutoFight"));
        string jsScriptRoot = Path.GetFullPath(Path.Combine(bgiRoot, "User", "JsScript"));
        Directory.CreateDirectory(autoPathingRoot);
        Directory.CreateDirectory(autoFightRoot);
        Directory.CreateDirectory(jsScriptRoot);

        int pathingCnt = 0, combatCnt = 0, jsCnt = 0;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name)) continue; // 跳过目录项

            string norm = entry.FullName.Replace('\\', '/');
            int repoIdx = norm.IndexOf("/repo/", StringComparison.OrdinalIgnoreCase);
            string afterRepo;
            if (repoIdx >= 0)
                afterRepo = norm[(repoIdx + "/repo/".Length)..];
            else if (norm.StartsWith("repo/", StringComparison.OrdinalIgnoreCase))
                afterRepo = norm["repo/".Length..];
            else
                continue;

            string? destRoot = null;
            string relPath = string.Empty;
            int bucket = 0; // 1=pathing, 2=combat, 3=js

            if (afterRepo.StartsWith("pathing/", StringComparison.OrdinalIgnoreCase))
            {
                destRoot = autoPathingRoot;
                relPath = afterRepo["pathing/".Length..];
                bucket = 1;
            }
            else if (afterRepo.StartsWith("combat/", StringComparison.OrdinalIgnoreCase))
            {
                destRoot = autoFightRoot;
                relPath = afterRepo["combat/".Length..];
                bucket = 2;
            }
            else if (afterRepo.StartsWith("js/", StringComparison.OrdinalIgnoreCase))
            {
                destRoot = jsScriptRoot;
                relPath = afterRepo["js/".Length..];
                // 严禁覆盖伴随软件自带的 HudTimeScheduler 核心调度引擎目录
                if (relPath.StartsWith(SchedulerEngineBridge.JsFolderName + "/", StringComparison.OrdinalIgnoreCase))
                    continue;
                bucket = 3;
            }

            if (destRoot == null || string.IsNullOrWhiteSpace(relPath)) continue;

            // 防 Zip-Slip 路径穿越安全护栏
            string osRel = relPath.Replace('/', Path.DirectorySeparatorChar);
            string fullDest = Path.GetFullPath(Path.Combine(destRoot, osRel));
            string rootWithSep = destRoot.EndsWith(Path.DirectorySeparatorChar)
                ? destRoot
                : destRoot + Path.DirectorySeparatorChar;
            if (!fullDest.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                continue;

            string? parentDir = Path.GetDirectoryName(fullDest);
            if (!string.IsNullOrWhiteSpace(parentDir))
                Directory.CreateDirectory(parentDir);

            entry.ExtractToFile(fullDest, overwrite: true);
            if (bucket == 1) pathingCnt++;
            else if (bucket == 2) combatCnt++;
            else if (bucket == 3) jsCnt++;
        }

        return (pathingCnt, combatCnt, jsCnt);
    }

    private async Task DownloadArchiveAsync(
        string url,
        string destFile,
        string sourceName,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "BetterGI-Companion-Studio/2.2");
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long? totalBytes = resp.Content.Headers.ContentLength;
        await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fileStream = new FileStream(destFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        byte[] buf = new byte[81920];
        long downloaded = 0;
        long nextReportBytes = 512 * 1024;
        int read;
        while ((read = await netStream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            await fileStream.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
            downloaded += read;
            if (downloaded >= nextReportBytes)
            {
                nextReportBytes = downloaded + 1024 * 1024;
                string mb = $"{downloaded / (1024.0 * 1024.0):F1} MB";
                string totalHint = totalBytes is > 0
                    ? $" / {totalBytes.Value / (1024.0 * 1024.0):F1} MB"
                    : string.Empty;
                progress?.Report($"第 2/3 步：正在从「{sourceName}」下载官方脚本与路线库 ({mb}{totalHint})...");
            }
        }
    }

    private static int SafeCountFiles(string dir, string pattern, SearchOption option)
    {
        try
        {
            return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, pattern, option).Count() : 0;
        }
        catch { return 0; }
    }

    private static int SafeCountDirectories(string dir)
    {
        try
        {
            return Directory.Exists(dir) ? Directory.EnumerateDirectories(dir).Count() : 0;
        }
        catch { return 0; }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
