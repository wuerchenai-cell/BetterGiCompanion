using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Companion.Application.Conversation;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Operations;

namespace Companion.Bot.QQ;

/// <summary>
/// 腾讯官方 QQ 机器人双向 WebSocket 网关适配器（纯净解耦版）：
/// 1. 直接复用 BetterGI config.json 中已绑定的 qqAppId / qqClientSecret / qqOpenId，零服务器零公网 IP；
/// 2. 完整保留 Bug-02（仅 GROUP_AT_MESSAGE_CREATE + 主人 OpenId 双鉴权）、Bug-13（按钮降级递增 msg_seq）、Bug-28（异常路径回收僵尸心跳）与 Bug-29（op==9 按 d 判断可恢复）；
/// 3. 不包含任何业务逻辑，收到消息全部交给 NaturalLanguageCommander 统一执行并记录审计轨迹！
/// </summary>
public sealed class QqBotGatewayService : IRemoteBotGateway
{
    private const int IntentGroupAndC2c = 1 << 25;
    private const string ApiBaseUrl = "https://api.sgroup.qq.com";
    private const string C2cPanelRemark = "BgiHudPlugin QQ 控制面板";
    private const string GroupPanelRemark = "BgiHudPlugin QQ 群控制面板";

    public sealed record QqCredentials(string AppId, string ClientSecret, string OpenId, string GroupOpenId);

    private readonly NaturalLanguageCommander _commander;
    private readonly ITargetCatalogProvider _catalog;
    private readonly Func<string> _bgiRootResolver;
    private readonly IAuditLogger _logger;
    private readonly ISettingsStore? _settingsStore;
    private readonly IOperationLedgerStore? _ledgerStore;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private string _lastSyncedMenuGroupsSig = string.Empty;
    private int _menuRefreshScheduled;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _wsSendLock = new(1, 1);
    private readonly SemaphoreSlim _menuSyncLock = new(1, 1);
    private readonly object _lifecycleLock = new();
    private readonly object _dedupLock = new();
    private readonly Queue<string> _seenOrder = new();
    private readonly HashSet<string> _seenSet = new(StringComparer.Ordinal);

    private CancellationTokenSource? _runCts;
    private Task? _loopTask;
    private long _runGeneration;
    private bool _disposed;

    private QqCredentials? _creds;
    private string _accessToken = string.Empty;
    private DateTime _tokenExpireUtc = DateTime.MinValue;
    private string _sessionId = string.Empty;
    private long? _lastSeq;
    // V2-Bug-16 修复：主动消息序号从 0 起递增（首次=1），并记录 4.5 分钟内最近一条主人私聊 msg_id 优先走高成功率被动通道！
    private int _proactiveSeq = 0;
    private readonly object _replyCtxLock = new();
    private string _lastOwnerC2cMsgId = string.Empty;
    private string? _lastOwnerC2cEventId;
    private DateTime _lastOwnerC2cUtc = DateTime.MinValue;
    private int _lastOwnerC2cSeq = 10;
    private DateTime _lastMenuSyncUtc = DateTime.MinValue;
    private DateTime _lastCustomMenuPutUtc = DateTime.MinValue;
    private string _lastCustomMenuJson = string.Empty;
    private int _currentGroupMenuPage;
    private DateTime _keyboardDisabledUntilUtc = DateTime.MinValue;

    public bool IsRunning => _runCts != null && !_runCts.IsCancellationRequested;
    public bool IsConnected { get; private set; }
    public string BotName { get; private set; } = "BetterGI Companion";
    public string StatusSummary { get; private set; } = "未开启";
    public string MenuSyncStatus { get; private set; } = "未同步";
    public int HandledCommandCount { get; private set; }
    public string LastCommandLog { get; private set; } = string.Empty;
    public DateTime? LastOwnerRoundTripUtc { get; private set; }
    public string LastOwnerRoundTripSummary { get; private set; } = string.Empty;
    public DateTime? LastOwnerMessageReceivedUtc { get; private set; }
    public DateTime? LastOwnerReplySubmittedUtc { get; private set; }
    public string LastOwnerReplyError { get; private set; } = string.Empty;

    public QqBindingDiagnostic InspectBindingReadiness()
    {
        string bgiRoot = _bgiRootResolver();
        if (string.IsNullOrWhiteSpace(bgiRoot) || !File.Exists(Path.Combine(bgiRoot, "BetterGI.exe")))
        {
            return new QqBindingDiagnostic(false, false, false, "missing_host", "尚未选择有效的 BetterGI 安装目录");
        }
        string cfgPath = Path.Combine(bgiRoot, "User", "config.json");
        if (!File.Exists(cfgPath))
        {
            return new QqBindingDiagnostic(false, false, false, "missing_config", "未找到 BetterGI 配置文件（请先启动一次 BetterGI 生成配置）");
        }
        try
        {
            using var fs = new FileStream(cfgPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            if (!doc.RootElement.TryGetProperty("notificationConfig", out var nc))
            {
                return new QqBindingDiagnostic(true, false, false, "missing_app", "BetterGI 中尚未填写 QQ 机器人 AppID 与 AppSecret");
            }
            string appId = nc.TryGetProperty("qqAppId", out var a) ? (a.GetString() ?? "").Trim() : "";
            string secret = nc.TryGetProperty("qqClientSecret", out var s) ? (s.GetString() ?? "").Trim() : "";
            string openId = nc.TryGetProperty("qqOpenId", out var o) ? (o.GetString() ?? "").Trim() : "";
            if (string.IsNullOrEmpty(appId) || string.IsNullOrEmpty(secret))
            {
                return new QqBindingDiagnostic(true, false, false, "missing_app", "尚未填写 QQ 机器人 AppID / AppSecret（请先在 BetterGI「通知设置 → 启用 QQ 通知」填入机器人凭据）");
            }
            if (string.IsNullOrEmpty(openId))
            {
                return new QqBindingDiagnostic(true, true, false, "missing_owner", "已填写机器人应用资料，但尚未绑定你的 QQ 主人 OpenID（请在 BetterGI 通知页用要遥控的 QQ 私聊机器人发送验证码完成绑定）");
            }
            return new QqBindingDiagnostic(true, true, true, "ready", "BetterGI QQ 机器人应用资料与主人 OpenID 均已绑定就绪");
        }
        catch (Exception ex)
        {
            return new QqBindingDiagnostic(true, false, false, "read_error", $"读取 BetterGI 通知配置失败：{ex.Message}");
        }
    }

    public event Action? StatusChanged;
    public event Action<string>? RemoteCommandHandled;

    public QqBotGatewayService(
        NaturalLanguageCommander commander,
        ITargetCatalogProvider catalog,
        Func<string> bgiRootResolver,
        IAuditLogger logger,
        ISettingsStore? settingsStore = null,
        IOperationLedgerStore? ledgerStore = null)
    {
        _commander = commander;
        _catalog = catalog;
        _bgiRootResolver = bgiRootResolver;
        _logger = logger;
        _settingsStore = settingsStore;
        _ledgerStore = ledgerStore;
        _catalog.CatalogRefreshed += OnCatalogRefreshed;
    }

    /// <summary>
    /// 跨端 10：监听目录刷新，仅当可进入底部菜单的用户配置组清单真正发生变化时合并触发远程菜单同步！
    /// </summary>
    private void OnCatalogRefreshed(string reason)
    {
        if (_disposed || !IsConnected) return;
        if (Interlocked.CompareExchange(ref _menuRefreshScheduled, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500).ConfigureAwait(false);
                if (_disposed || !IsConnected) return;
                string newSig = BuildMenuGroupsSignature();
                if (!string.Equals(newSig, _lastSyncedMenuGroupsSig, StringComparison.Ordinal))
                {
                    await SyncRemoteMenusAsync(force: true).ConfigureAwait(false);
                }
            }
            catch { }
            finally { Interlocked.Exchange(ref _menuRefreshScheduled, 0); }
        });
    }

    private string BuildMenuGroupsSignature()
    {
        try
        {
            string[] names = _catalog.GetUnifiedTargets(_bgiRootResolver())
                .Where(t => t.IsUserScriptGroup)
                .Select(t => t.GroupName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return string.Join("|", names);
        }
        catch { return string.Empty; }
    }

    private void ClearAuthCache()
    {
        _creds = null;
        _accessToken = string.Empty;
        _tokenExpireUtc = DateTime.MinValue;
        _sessionId = string.Empty;
        _lastSeq = null;
        lock (_replyCtxLock)
        {
            _lastOwnerC2cMsgId = string.Empty;
            _lastOwnerC2cEventId = null;
            _lastOwnerC2cUtc = DateTime.MinValue;
        }
    }

    private QqCredentials? RefreshActiveCredentials()
    {
        var fresh = LoadCredentialsFromBgiConfig(_bgiRootResolver());
        if (fresh == null)
        {
            ClearAuthCache();
            return null;
        }

        if (_creds != null &&
            (!string.Equals(_creds.AppId, fresh.AppId, StringComparison.Ordinal) ||
             !string.Equals(_creds.OpenId, fresh.OpenId, StringComparison.OrdinalIgnoreCase) ||
             !string.Equals(_creds.ClientSecret, fresh.ClientSecret, StringComparison.Ordinal)))
        {
            // 凭据发生变化时清空旧 Token 与会话缓存，确保新旧授权绝不混用
            ClearAuthCache();
        }

        _creds = fresh;
        return fresh;
    }

    public static bool HasValidQqBotConfig(string bgiRoot) => LoadCredentialsFromBgiConfig(bgiRoot) != null;

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || IsRunning) return;
            // V2-Bug-16 修复：若上一次停止的循环尚未完全退出，多等一拍确认收尾再启动新世代循环
            if (_loopTask != null && !_loopTask.IsCompleted)
            {
                try { _loopTask.Wait(TimeSpan.FromMilliseconds(2000)); } catch { }
            }
            _creds = LoadCredentialsFromBgiConfig(_bgiRootResolver());
            if (_creds == null)
            {
                UpdateStatus(false, "未在 BetterGI 绑定 QQ 机器人");
                return;
            }

            _runCts = new CancellationTokenSource();
            var token = _runCts.Token;
            long gen = Interlocked.Increment(ref _runGeneration);
            UpdateStatus(false, "正在连接 QQ 官方网关...");
            _logger.Info("QqBot", "启动官方 QQ 机器人双向 WebSocket 网关");
            _loopTask = Task.Run(() => RunGatewayLoopAsync(gen, token), token);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (_lifecycleLock)
        {
            Interlocked.Increment(ref _runGeneration);
            cts = _runCts;
            loop = _loopTask;
            _runCts = null;
        }
        try { cts?.Cancel(); } catch { }
        bool finished = true;
        if (loop != null)
        {
            try { finished = loop.Wait(TimeSpan.FromMilliseconds(3500)); } catch { }
        }
        if (finished)
        {
            try { cts?.Dispose(); } catch { }
            lock (_lifecycleLock)
            {
                if (_loopTask == loop) _loopTask = null;
            }
        }
        else
        {
            _logger.Warn("QqBot", "停止网关时旧循环在 3.5 秒内未完全退出，已按世代号隔离防污染新连接");
        }
        ClearAuthCache();
        UpdateStatus(false, "已关闭");
        _logger.Info("QqBot", "已停止 QQ 机器人网关");
    }

    public async Task<bool> SendProactiveMessageAsync(string content)
    {
        if (_disposed || string.IsNullOrWhiteSpace(content)) return false;
        var creds = RefreshActiveCredentials();
        if (creds == null) return false;
        try
        {
            string? token = await GetAccessTokenAsync(creds, CancellationToken.None).ConfigureAwait(false);
            if (string.IsNullOrEmpty(token)) return false;

            // V2-Bug-16 修复：优先借用 4.5 分钟内最近一条主人私聊 msg_id 走免费高送达被动通道；过期再走主动推送且序号从 1 起算！
            string? reuseMsgId = null;
            string? reuseEventId = null;
            int seq;
            lock (_replyCtxLock)
            {
                if (!string.IsNullOrEmpty(_lastOwnerC2cMsgId) && (DateTime.UtcNow - _lastOwnerC2cUtc) < TimeSpan.FromMinutes(4.5))
                {
                    reuseMsgId = _lastOwnerC2cMsgId;
                    reuseEventId = _lastOwnerC2cEventId;
                    seq = ++_lastOwnerC2cSeq;
                }
                else
                {
                    seq = Interlocked.Increment(ref _proactiveSeq);
                    if (seq > 100000) seq = Interlocked.Exchange(ref _proactiveSeq, 1);
                }
            }

            bool ok = await PostTextMessageAsync(true, creds.OpenId, token, content, reuseMsgId, reuseEventId, seq, null, CancellationToken.None).ConfigureAwait(false);
            if (!ok && !string.IsNullOrEmpty(reuseMsgId))
            {
                // 被动回复额度用尽或过期时自动回落一次纯主动推送
                int fallbackSeq = Interlocked.Increment(ref _proactiveSeq);
                if (fallbackSeq > 100000) fallbackSeq = Interlocked.Exchange(ref _proactiveSeq, 1);
                ok = await PostTextMessageAsync(true, creds.OpenId, token, content, null, null, fallbackSeq, null, CancellationToken.None).ConfigureAwait(false);
            }
            if (!ok)
            {
                LastCommandLog = $"{DateTime.Now:HH:mm:ss} ⚠ 主动推送失败（可能超出平台每日主动额度）";
                StatusChanged?.Invoke();
            }
            return ok;
        }
        catch { return false; }
    }

    public async Task<bool> SendProactiveImageAlertAsync(string content, byte[]? jpegBytes)
    {
        var (textOk, imgOk, _) = await SendProactiveImageAlertDetailedAsync(content, jpegBytes).ConfigureAwait(false);
        return jpegBytes is { Length: > 0 } ? (textOk && imgOk) : textOk;
    }

    /// <summary>
    /// 跨端 09 修复：完整保留文字与图片（含重试后）的各自平台受理结果，绝不丢弃第二次发图返回值或用文字成功冒充图片送达！
    /// </summary>
    public async Task<(bool TextSubmitted, bool ImageSubmitted, string Detail)> SendProactiveImageAlertDetailedAsync(string content, byte[]? jpegBytes)
    {
        if (_disposed || string.IsNullOrWhiteSpace(content))
            return (false, false, "网关已释放或内容为空");
        if (jpegBytes == null || jpegBytes.Length == 0)
        {
            bool okOnly = await SendProactiveMessageAsync(content).ConfigureAwait(false);
            return (okOnly, false, okOnly ? "纯文字已提交" : "纯文字提交失败");
        }

        var creds = RefreshActiveCredentials();
        if (creds == null) return (false, false, "未检测到 QQ 机器人凭据");

        try
        {
            string? token = await GetAccessTokenAsync(creds, CancellationToken.None).ConfigureAwait(false);
            if (string.IsNullOrEmpty(token)) return (false, false, "AccessToken 获取失败");

            string? reuseMsgId = null;
            string? reuseEventId = null;
            int imgSeq, txtSeq;
            lock (_replyCtxLock)
            {
                if (!string.IsNullOrEmpty(_lastOwnerC2cMsgId) && (DateTime.UtcNow - _lastOwnerC2cUtc) < TimeSpan.FromMinutes(4.5))
                {
                    reuseMsgId = _lastOwnerC2cMsgId;
                    reuseEventId = _lastOwnerC2cEventId;
                    imgSeq = ++_lastOwnerC2cSeq;
                    txtSeq = ++_lastOwnerC2cSeq;
                }
                else
                {
                    imgSeq = Interlocked.Increment(ref _proactiveSeq);
                    txtSeq = Interlocked.Increment(ref _proactiveSeq);
                    if (txtSeq > 100000) Interlocked.Exchange(ref _proactiveSeq, 1);
                }
            }

            bool textOk = await PostTextMessageAsync(true, creds.OpenId, token, content, reuseMsgId, reuseEventId, txtSeq, null, CancellationToken.None).ConfigureAwait(false);
            if (!textOk && !string.IsNullOrEmpty(reuseMsgId))
            {
                int fbSeq = Interlocked.Increment(ref _proactiveSeq);
                textOk = await PostTextMessageAsync(true, creds.OpenId, token, content, null, null, fbSeq, null, CancellationToken.None).ConfigureAwait(false);
            }

            var (imgOk, imgErr) = await PostImageMessageAsync(true, creds.OpenId, token, jpegBytes, reuseMsgId, reuseEventId, imgSeq, CancellationToken.None).ConfigureAwait(false);
            if (!imgOk && !string.IsNullOrEmpty(reuseMsgId))
            {
                int fbImgSeq = Interlocked.Increment(ref _proactiveSeq);
                (imgOk, imgErr) = await PostImageMessageAsync(true, creds.OpenId, token, jpegBytes, null, null, fbImgSeq, CancellationToken.None).ConfigureAwait(false);
            }

            string detail = (textOk, imgOk) switch
            {
                (true, true) => "文字与图片均已提交至 QQ 平台",
                (true, false) => $"文字已提交，但图片提交失败：{imgErr}",
                (false, true) => "图片已提交，但文字说明提交失败",
                _ => $"图文均提交失败：{imgErr}"
            };
            if (!textOk || !imgOk)
            {
                LastCommandLog = $"{DateTime.Now:HH:mm:ss} ⚠ {detail}";
                StatusChanged?.Invoke();
            }
            return (textOk, imgOk, detail);
        }
        catch (Exception ex)
        {
            bool textFb = await SendProactiveMessageAsync(content).ConfigureAwait(false);
            return (textFb, false, textFb ? $"文字已提交，图片异常：{ex.Message}" : $"图文提交异常：{ex.Message}");
        }
    }

    /// <summary>
    /// 跨端 09 群内截屏重定向私聊的精确四格回执（绝不将图片失败误报成已发送，且绝不回落群内发原图）。
    /// </summary>
    public static string BuildGroupScreenshotRedirectAck(bool textSubmitted, bool imageSubmitted, string? detail = null) =>
        (textSubmitted, imageSubmitted) switch
        {
            (true, true) => "🔒 实时截图与说明已提交至主人私聊（为保护画面与 UID 隐私，默认不在群内直接发图）。",
            (false, true) => "🔒 实时截图已提交至主人私聊（文字说明受限未送达；为保护隐私默认不在群内发图）。",
            (true, false) => "🔒 仅文字回执已提交至主人私聊，截图本身提交失败（未在群内发图）。请直接私聊机器人发送「截屏」查看。",
            _ => "🔒 为保护隐私，默认不在群内直接发图；当前私聊主动推送受限未能送达，请直接私聊机器人发送「截屏」查看。"
        };

    public async Task<(bool Ok, string Message)> SyncRemoteMenusAsync(int? groupMenuPage = null, bool force = false, CancellationToken ct = default)
    {
        if (_disposed) return (false, "QQ 服务已释放。");
        var creds = RefreshActiveCredentials();
        if (creds == null) return (false, "未在 BetterGI 配置中检测到 QQ 机器人凭据。");
        if (!force && groupMenuPage == null && (DateTime.UtcNow - _lastMenuSyncUtc) < TimeSpan.FromMinutes(10))
            return (true, "QQ 快捷菜单与指令面板近期已同步。");

        await _menuSyncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string? token = await GetAccessTokenAsync(creds, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(token))
            {
                MenuSyncStatus = "Token 获取失败";
                return (false, "获取 QQ AccessToken 失败。");
            }

            string[] groupNames = _catalog.GetUnifiedTargets(_bgiRootResolver())
                .Where(t => t.IsUserScriptGroup)
                .Select(t => t.GroupName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            int pageSize = groupNames.Length > 4 ? 3 : 4;
            int pageCount = Math.Max(1, (groupNames.Length + pageSize - 1) / pageSize);
            int page = groupNames.Length == 0 ? 0 : Math.Clamp(groupMenuPage ?? _currentGroupMenuPage, 0, pageCount - 1);

            bool menuOk = false, panelOk = false;
            try
            {
                await UpdateCustomMenuAsync(token, groupNames, page, ct).ConfigureAwait(false);
                _currentGroupMenuPage = page;
                menuOk = true;
            }
            catch { }

            try
            {
                await UpdateCommandPanelAsync(token, creds.GroupOpenId, ct).ConfigureAwait(false);
                panelOk = true;
            }
            catch { }

            // Bug-29：仅至少一项成功才记冷却，同时缓存已同步配置组签名供跨端 10 增量对比
            if (menuOk || panelOk)
            {
                _lastMenuSyncUtc = DateTime.UtcNow;
                _lastSyncedMenuGroupsSig = string.Join("|", groupNames);
            }

            MenuSyncStatus = (menuOk, panelOk) switch
            {
                (true, true) => $"已同步(配置组第{page + 1}/{pageCount}页)",
                (true, false) => "底部菜单已同步(面板受限)",
                (false, true) => "指令面板已同步(菜单受限)",
                _ => "权限受限(纯文本模式)"
            };
            StatusChanged?.Invoke();
            return (menuOk || panelOk, $"菜单同步结果：{MenuSyncStatus}");
        }
        finally { _menuSyncLock.Release(); }
    }

    private async Task RunGatewayLoopAsync(long generation, CancellationToken ct)
    {
        int backoffSec = 3;
        while (!ct.IsCancellationRequested && generation == Interlocked.Read(ref _runGeneration))
        {
            ClientWebSocket? ws = null;
            CancellationTokenSource? hbCts = null;
            Task? heartbeatTask = null;
            try
            {
                // E08 修复：重连前严格重读配置，若配置已删除/解绑则立即清除旧凭据缓存并保持断开，绝不沿用历史授权！
                var freshCreds = RefreshActiveCredentials();
                if (freshCreds == null)
                {
                    UpdateStatus(false, "未绑定 QQ 机器人（旧授权已清空）");
                    await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                    continue;
                }

                string? accessToken = await GetAccessTokenAsync(freshCreds, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(accessToken))
                {
                    UpdateStatus(false, "Token 获取失败，稍后重试");
                    await Task.Delay(TimeSpan.FromSeconds(backoffSec), ct).ConfigureAwait(false);
                    backoffSec = Math.Min(30, backoffSec * 2);
                    continue;
                }

                string gatewayUrl = await FetchGatewayUrlAsync(accessToken, ct).ConfigureAwait(false);
                ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
                await ws.ConnectAsync(new Uri(gatewayUrl), ct).ConfigureAwait(false);
                hbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

                var recvBuffer = new byte[16 * 1024];
                using var ms = new MemoryStream();
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(new ArraySegment<byte>(recvBuffer), ct).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close) break;
                        if (result.Count > 0) ms.Write(recvBuffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close) break;
                    string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    if (string.IsNullOrWhiteSpace(json)) continue;

                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    int op = root.TryGetProperty("op", out var opEl) && opEl.TryGetInt32(out int opv) ? opv : -1;
                    if (generation != Interlocked.Read(ref _runGeneration)) break;
                    if (root.TryGetProperty("s", out var sEl) && sEl.ValueKind == JsonValueKind.Number && sEl.TryGetInt64(out long sv))
                        _lastSeq = sv;

                    if (op == 10)
                    {
                        int hbMs = 40000;
                        if (root.TryGetProperty("d", out var dEl) && dEl.TryGetProperty("heartbeat_interval", out var hbEl) &&
                            hbEl.TryGetInt32(out int parsedHb) && parsedHb >= 5000)
                            hbMs = parsedHb;

                        object authPayload = !string.IsNullOrEmpty(_sessionId) && _lastSeq.HasValue
                            ? new { op = 6, d = new { token = $"QQBot {accessToken}", session_id = _sessionId, seq = _lastSeq.Value } }
                            : new
                            {
                                op = 2,
                                d = new
                                {
                                    token = $"QQBot {accessToken}",
                                    intents = IntentGroupAndC2c,
                                    shard = new[] { 0, 1 },
                                    properties = new Dictionary<string, string> { ["$os"] = "windows", ["$browser"] = "bgicompanion", ["$device"] = "bgicompanion" }
                                }
                            };
                        await SendWsJsonAsync(ws, authPayload, ct).ConfigureAwait(false);
                        var hbTok = hbCts.Token;
                        heartbeatTask = Task.Run(() => RunHeartbeatLoopAsync(ws, hbMs, hbTok), hbTok);
                    }
                    else if (op == 0)
                    {
                        string evType = root.TryGetProperty("t", out var tEl) ? (tEl.GetString() ?? string.Empty) : string.Empty;
                        string? evId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                        if (evType == "READY")
                        {
                            backoffSec = 3;
                            if (root.TryGetProperty("d", out var dEl))
                            {
                                if (dEl.TryGetProperty("session_id", out var sid)) _sessionId = sid.GetString() ?? string.Empty;
                                if (dEl.TryGetProperty("user", out var uEl) && uEl.TryGetProperty("username", out var unEl))
                                    BotName = unEl.GetString() ?? BotName;
                            }
                            UpdateStatus(true, $"在线 ({BotName})");
                            _logger.Info("QqBot", $"QQ 网关连接就绪：{BotName}");
                            _ = Task.Run(() => SyncRemoteMenusAsync(null, false, ct), ct);
                        }
                        else if (evType == "RESUMED")
                        {
                            backoffSec = 3;
                            UpdateStatus(true, $"在线 ({BotName})");
                        }
                        else if (evType == "C2C_MESSAGE_CREATE" && root.TryGetProperty("d", out var c2cEl))
                        {
                            HandleIncomingMessage(true, c2cEl, evId, _creds, ct);
                        }
                        else if (evType == "GROUP_AT_MESSAGE_CREATE" && root.TryGetProperty("d", out var grpEl))
                        {
                            HandleIncomingMessage(false, grpEl, evId, _creds, ct);
                        }
                    }
                    else if (op == 7) break;
                    else if (op == 9)
                    {
                        bool resumable = root.TryGetProperty("d", out var dRes) && dRes.ValueKind == JsonValueKind.True;
                        if (!resumable && generation == Interlocked.Read(ref _runGeneration)) { _sessionId = string.Empty; _lastSeq = null; }
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _logger.Warn("QqBot", $"WebSocket 断开，准备退避重连：{ex.Message}"); }
            finally
            {
                // Bug-28：无论正常还是异常退出，必须先取消并等心跳结束再 Dispose
                if (hbCts != null) try { hbCts.Cancel(); } catch { }
                if (heartbeatTask != null) try { await heartbeatTask.ConfigureAwait(false); } catch { }
                hbCts?.Dispose();
                if (ws != null)
                {
                    try { if (ws.State == WebSocketState.Open) await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "reconnect", CancellationToken.None).ConfigureAwait(false); } catch { }
                    ws.Dispose();
                }
            }

            if (ct.IsCancellationRequested || generation != Interlocked.Read(ref _runGeneration)) break;
            UpdateStatus(false, $"断线重连中 ({backoffSec}s)...");
            try { await Task.Delay(TimeSpan.FromSeconds(backoffSec), ct).ConfigureAwait(false); } catch { break; }
            backoffSec = Math.Min(30, backoffSec * 2);
        }

        if (generation == Interlocked.Read(ref _runGeneration)) UpdateStatus(false, "已关闭");
    }

    /// <summary>
    /// 入口身份与来源鉴权（供网关与自动化安全测试共用）：
    /// 私聊必须精确匹配主人 OpenId；群聊必须同时匹配已配置 GroupOpenId 与主人 OpenId。
    /// </summary>
    public static bool TryAuthorizeIncomingEvent(bool isC2c, JsonElement dEl, QqCredentials? creds, out string targetOpenId)
    {
        targetOpenId = string.Empty;
        if (creds == null || string.IsNullOrWhiteSpace(creds.OpenId)) return false;

        if (isC2c)
        {
            string sender = ExtractAuthorOpenId(dEl, isGroup: false);
            if (!string.Equals(sender, creds.OpenId, StringComparison.OrdinalIgnoreCase)) return false;
            targetOpenId = creds.OpenId;
            return true;
        }

        string groupId = dEl.TryGetProperty("group_openid", out var goEl) ? (goEl.GetString() ?? string.Empty) : string.Empty;
        if (string.IsNullOrWhiteSpace(creds.GroupOpenId) || !string.Equals(groupId, creds.GroupOpenId, StringComparison.OrdinalIgnoreCase)) return false;
        string groupSender = ExtractAuthorOpenId(dEl, isGroup: true);
        if (!string.Equals(groupSender, creds.OpenId, StringComparison.OrdinalIgnoreCase)) return false;
        targetOpenId = groupId;
        return true;
    }

    /// <summary>
    /// 判断含图片的敏感回复是否应重定向至主人私聊（E09 修复：默认不在群内直接发送截图，防止群成员窥屏或泄露 UID）。
    /// </summary>
    public static (bool ImageToC2cOwner, string ImageTargetOpenId) ResolveImageReplyRoute(
        bool isC2cRequest,
        string requestTargetOpenId,
        string ownerOpenId,
        bool allowGroupScreenshots)
    {
        if (isC2cRequest || allowGroupScreenshots)
        {
            return (isC2cRequest, requestTargetOpenId);
        }
        return (true, ownerOpenId);
    }

    private void HandleIncomingMessage(bool isC2c, JsonElement dEl, string? eventId, QqCredentials? creds, CancellationToken ct)
    {
        // 每条消息处理前复核当前最新凭据（若主人已解绑配置，立刻拒收并清空授权）
        var activeCreds = RefreshActiveCredentials();
        if (activeCreds == null || creds == null || !string.Equals(activeCreds.OpenId, creds.OpenId, StringComparison.OrdinalIgnoreCase))
            return;

        if (!TryAuthorizeIncomingEvent(isC2c, dEl, activeCreds, out string targetOpenId)) return;

        string msgId = dEl.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? string.Empty) : string.Empty;
        string content = dEl.TryGetProperty("content", out var cEl) ? (cEl.GetString() ?? string.Empty) : string.Empty;

        if (!string.IsNullOrEmpty(msgId) && !TryMarkMessageSeen(msgId)) return;

        // 证据 3/4：独立记录“已收到主人手机消息”时间戳，让电脑界面真实呈现「等待手机消息 → 已收到 → 回复已提交」
        LastOwnerMessageReceivedUtc = DateTime.UtcNow;
        LastOwnerReplyError = string.Empty;
        StatusChanged?.Invoke();

        // 记录主人最新 C2C 消息上下文供后续 4.5 分钟内告警/播报优先复用被动通道
        if (isC2c && !string.IsNullOrEmpty(msgId))
        {
            lock (_replyCtxLock)
            {
                _lastOwnerC2cMsgId = msgId;
                _lastOwnerC2cEventId = eventId;
                _lastOwnerC2cUtc = DateTime.UtcNow;
                _lastOwnerC2cSeq = 10; // 为当前命令本身留出 1..9 的回复序号空间，绝不撞号！
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                string? token = await GetAccessTokenAsync(activeCreds, ct).ConfigureAwait(false);
                int seq = 1;
                int NextSeq() => Interlocked.Increment(ref seq) - 1;

                async Task AckAsync(string ackText)
                {
                    if (string.IsNullOrWhiteSpace(ackText) || string.IsNullOrEmpty(token)) return;
                    try { await PostTextMessageAsync(isC2c, targetOpenId, token, ackText, msgId, eventId, NextSeq(), null, ct, NextSeq).ConfigureAwait(false); } catch { }
                }

                var sessionCtx = isC2c
                    ? OperationSessionContext.QqPrivate(msgId)
                    : OperationSessionContext.QqGroup(targetOpenId, msgId);

                CommandReply reply;
                try
                {
                    reply = await _commander.ExecuteAsync(content, sessionCtx, AckAsync, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    reply = new CommandReply { Text = $"⚠ 指令执行遇到异常：{ex.Message}\n👉 可发「状态」或「截屏」检查画面。" };
                }

                HandledCommandCount++;
                LastCommandLog = $"{DateTime.Now:HH:mm:ss} {(isC2c ? "" : "[群]")}「{PrivacySanitizer.SanitizeFreeText(content, 40)}」→ {reply.NluReport?.Primary.Kind}";
                RemoteCommandHandled?.Invoke(LastCommandLog);
                StatusChanged?.Invoke();

                if (string.IsNullOrEmpty(token)) token = await GetAccessTokenAsync(activeCreds, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(token)) return;

                object? keyboard = BuildReplyKeyboardPayload(reply.ButtonRows);
                if (reply.ImageJpegBytes is { Length: > 0 })
                {
                    bool allowGroupImg = _settingsStore?.Current.QqAllowGroupScreenshots ?? false;
                    var (imgToC2c, imgTarget) = ResolveImageReplyRoute(isC2c, targetOpenId, activeCreds.OpenId, allowGroupImg);
                    if (!isC2c && imgToC2c)
                    {
                        // E09 + 跨端 09：群内请求截图改私聊发给主人，严格区分文字与图片各自平台回执，绝不把图失败说成已发！
                        var (txtSub, imgSub, detail) = await SendProactiveImageAlertDetailedAsync(reply.Text ?? "📸 实时画面截图（来自群指令私聊回传）", reply.ImageJpegBytes).ConfigureAwait(false);
                        string groupAck = BuildGroupScreenshotRedirectAck(txtSub, imgSub, detail);
                        await PostTextMessageAsync(false, targetOpenId, token, groupAck, msgId, eventId, NextSeq(), null, ct, NextSeq).ConfigureAwait(false);
                    }
                    else
                    {
                        var (ok, err) = await PostImageMessageAsync(imgToC2c, imgTarget, token, reply.ImageJpegBytes, msgId, eventId, NextSeq(), ct).ConfigureAwait(false);
                        string text = ok ? reply.Text : $"{reply.Text}\n（⚠ 图片发送失败：{err}）";
                        if (!string.IsNullOrWhiteSpace(text))
                            await PostTextMessageAsync(isC2c, targetOpenId, token, text, msgId, eventId, NextSeq(), keyboard, ct, NextSeq).ConfigureAwait(false);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(reply.Text))
                {
                    bool sentOk = await PostTextMessageAsync(isC2c, targetOpenId, token, reply.Text, msgId, eventId, NextSeq(), keyboard, ct, NextSeq).ConfigureAwait(false);
                    if (sentOk)
                    {
                        LastOwnerReplySubmittedUtc = DateTime.UtcNow;
                        LastOwnerReplyError = string.Empty;
                        LastOwnerRoundTripUtc = DateTime.UtcNow;
                        LastOwnerRoundTripSummary = $"{(isC2c ? "QQ私聊" : "QQ群")}「{PrivacySanitizer.SanitizeFreeText(content, 20)}」已回执";
                        StatusChanged?.Invoke();
                    }
                    else
                    {
                        LastOwnerReplyError = "平台拒绝或超时，回复未提交成功，请重试";
                        StatusChanged?.Invoke();
                    }
                }
            }
            catch { }
        }, ct);
    }

    private static string ExtractAuthorOpenId(JsonElement dEl, bool isGroup)
    {
        if (!dEl.TryGetProperty("author", out var a)) return string.Empty;
        if (isGroup && a.TryGetProperty("member_openid", out var mo)) return mo.GetString() ?? string.Empty;
        if (a.TryGetProperty("user_openid", out var uo)) return uo.GetString() ?? string.Empty;
        if (a.TryGetProperty("id", out var id)) return id.GetString() ?? string.Empty;
        return string.Empty;
    }

    private bool TryMarkMessageSeen(string msgId)
    {
        if (_ledgerStore != null && _ledgerStore.FindBySourceMessageId(msgId) != null)
            return false;
        lock (_dedupLock)
        {
            if (!_seenSet.Add(msgId)) return false;
            _seenOrder.Enqueue(msgId);
            while (_seenOrder.Count > 200) _seenSet.Remove(_seenOrder.Dequeue());
            return true;
        }
    }

    private async Task RunHeartbeatLoopAsync(ClientWebSocket ws, int intervalMs, CancellationToken ct)
    {
        int firstDelayMs = Math.Clamp(intervalMs / 3, 2500, 12000);
        bool first = true;
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            await Task.Delay(first ? firstDelayMs : intervalMs, ct).ConfigureAwait(false);
            first = false;
            if (ct.IsCancellationRequested || ws.State != WebSocketState.Open) break;
            await SendWsJsonAsync(ws, new { op = 1, d = _lastSeq }, ct).ConfigureAwait(false);
        }
    }

    private async Task SendWsJsonAsync(ClientWebSocket ws, object payload, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        await _wsSendLock.WaitAsync(ct).ConfigureAwait(false);
        try { if (ws.State == WebSocketState.Open) await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false); }
        finally { _wsSendLock.Release(); }
    }

    private async Task<string?> GetAccessTokenAsync(QqCredentials creds, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_accessToken) && DateTime.UtcNow < _tokenExpireUtc) return _accessToken;
        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrEmpty(_accessToken) && DateTime.UtcNow < _tokenExpireUtc) return _accessToken;
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://bots.qq.com/app/getAppAccessToken")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { appId = creds.AppId, clientSecret = creds.ClientSecret }), Encoding.UTF8, "application/json")
            };
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            string tok = doc.RootElement.TryGetProperty("access_token", out var t) ? (t.GetString() ?? "") : "";
            int exp = 7200;
            if (doc.RootElement.TryGetProperty("expires_in", out var e))
            {
                if (e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out int v)) exp = v;
                else if (e.ValueKind == JsonValueKind.String && int.TryParse(e.GetString(), out int vs)) exp = vs;
            }
            if (string.IsNullOrEmpty(tok)) return null;
            _accessToken = tok;
            _tokenExpireUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, exp - 300));
            return _accessToken;
        }
        finally { _tokenLock.Release(); }
    }

    private async Task<string> FetchGatewayUrlAsync(string accessToken, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{ApiBaseUrl}/gateway");
            req.Headers.TryAddWithoutValidation("Authorization", $"QQBot {accessToken}");
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                string? url = doc.RootElement.TryGetProperty("url", out var u) ? u.GetString() : null;
                if (!string.IsNullOrWhiteSpace(url)) return url;
            }
        }
        catch { }
        return "wss://api.sgroup.qq.com/websocket";
    }

    private async Task UpdateCustomMenuAsync(string token, string[] groupNames, int page, CancellationToken ct)
    {
        int pageSize = groupNames.Length > 4 ? 3 : 4;
        int pageCount = groupNames.Length == 0 ? 1 : (groupNames.Length + pageSize - 1) / pageSize;
        var grpItems = new List<object> { new { type = "send_message", name = "刷新配置组", send_message = "状态" } };
        for (int i = page * pageSize; i < Math.Min(groupNames.Length, (page + 1) * pageSize); i++)
            grpItems.Add(new { type = "send_message", name = Shorten($"{i + 1}.{groupNames[i]}", 14), send_message = $"刷 {groupNames[i]}" });

        var payload = new
        {
            menu = new
            {
                items = new object[]
                {
                    new { type = "menu", name = "⚡控台", sub_menu_items = new object[] {
                        new { type = "send_message", name = "全部玩法菜单", send_message = "菜单" },
                        new { type = "send_message", name = "运行状态", send_message = "状态" },
                        new { type = "send_message", name = "实时截屏", send_message = "截屏" },
                        new { type = "send_message", name = "暂停/继续", send_message = "暂停" },
                        new { type = "send_message", name = "停止任务", send_message = "停止" }
                    }},
                    new { type = "menu", name = "⚔刷图与配队", sub_menu_items = new object[] {
                        new { type = "send_message", name = "今日秘境日历", send_message = "今日秘境" },
                        new { type = "send_message", name = "一键一条龙", send_message = "一条龙" },
                        new { type = "send_message", name = "地脉摩拉花", send_message = "刷 摩拉花" },
                        new { type = "send_message", name = "领历练点奖励", send_message = "领历练点" },
                        new { type = "send_message", name = "查 6 场景配队", send_message = "查配队" }
                    }},
                    new { type = "menu", name = "👤多号与巡航", sub_menu_items = new object[] {
                        new { type = "send_message", name = "全号清日常", send_message = "全号清日常" },
                        new { type = "send_message", name = "自动换号", send_message = "换号" },
                        new { type = "send_message", name = "空号待命", send_message = "空号待命" },
                        new { type = "send_message", name = "换回原号", send_message = "换回我的号" },
                        new { type = "send_message", name = "刷完自动关机", send_message = "刷完关机" }
                    }},
                    new { type = "menu", name = "📂配置组", sub_menu_items = grpItems }
                }
            }
        };

        string serialized = JsonSerializer.Serialize(payload);
        if (string.Equals(_lastCustomMenuJson, serialized, StringComparison.Ordinal)) return;
        var wait = _lastCustomMenuPutUtc.AddSeconds(13) - DateTime.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
        _lastCustomMenuPutUtc = DateTime.UtcNow;
        await SendQqJsonApiAsync(HttpMethod.Put, "/v2/menu", token, payload, ct).ConfigureAwait(false);
        _lastCustomMenuJson = serialized;
    }

    private async Task UpdateCommandPanelAsync(string token, string groupOpenId, CancellationToken ct)
    {
        var items = new object[]
        {
            new { type = "command", name = "菜单", desc = "查看全部 7 大类口令与玩法手册", only_admin = false },
            new { type = "command", name = "状态", desc = "查看实时进度、战斗方案与收获", only_admin = false },
            new { type = "command", name = "截屏", desc = "回传当前原神/分身画面", only_admin = false },
            new { type = "command", name = "一条龙", desc = "启动 BetterGI 日常一条龙", only_admin = false },
            new { type = "command", name = "自动秘境", desc = "自动清体力打秘境", only_admin = false },
            new { type = "command", name = "查配队", desc = "查看本号挖矿/打怪/采花队与草神偏好", only_admin = false },
            new { type = "command", name = "冷却", desc = "查看本号特产/矿石 48h/72h 冷却", only_admin = false },
            new { type = "command", name = "体检", desc = "系统环境与脚本库一键体检", only_admin = false },
            new { type = "command", name = "暂停", desc = "暂停或继续挂机", only_admin = false },
            new { type = "command", name = "停止", desc = "破暂停死锁安全停止", only_admin = false },
            new { type = "command", name = "换号", desc = "全自动免密双号切换", only_admin = false },
            new { type = "command", name = "空号待命", desc = "关游戏 0 顶号风险待命", only_admin = false }
        };
        await UpsertPanelAsync(token, "c2c", "all", null, C2cPanelRemark, new { items, remark = C2cPanelRemark }, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(groupOpenId))
            await UpsertPanelAsync(token, "group", "specific", groupOpenId, GroupPanelRemark, new { items, remark = GroupPanelRemark }, ct).ConfigureAwait(false);
    }

    private async Task UpsertPanelAsync(string token, string scope, string targetType, string? grpId, string remark, object panel, CancellationToken ct)
    {
        string listJson = await SendQqJsonApiAsync(HttpMethod.Get, $"/v2/panels?scope={scope}&limit=50", token, null, ct).ConfigureAwait(false);
        string? panelId = null;
        using (var doc = JsonDocument.Parse(listJson))
        {
            if (doc.RootElement.TryGetProperty("records", out var recs) && recs.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in recs.EnumerateArray())
                {
                    string? rm = r.TryGetProperty("remark", out var rmEl) ? rmEl.GetString() : null;
                    if (string.Equals(rm, remark, StringComparison.Ordinal))
                    {
                        panelId = r.TryGetProperty("panel_id", out var pid) ? pid.GetString() : (r.TryGetProperty("id", out var id) ? id.GetString() : null);
                        break;
                    }
                }
            }
        }
        if (string.IsNullOrWhiteSpace(panelId))
        {
            object body = scope == "group" ? new { scope, target_type = targetType, group_openids = new[] { grpId }, panel } : new { scope, target_type = targetType, panel };
            await SendQqJsonApiAsync(HttpMethod.Post, "/v2/panels", token, body, ct).ConfigureAwait(false);
        }
        else
        {
            await SendQqJsonApiAsync(HttpMethod.Put, $"/v2/panels/{Uri.EscapeDataString(panelId)}", token, new { panel }, ct).ConfigureAwait(false);
        }
    }

    private async Task<string> SendQqJsonApiAsync(HttpMethod method, string path, string token, object? payload, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, ApiBaseUrl + path);
        req.Headers.TryAddWithoutValidation("Authorization", $"QQBot {token}");
        if (payload != null) req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string txt = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {txt}");
        return txt;
    }

    private object? BuildReplyKeyboardPayload(List<List<ActionButton>>? rows)
    {
        if (rows == null || rows.Count == 0 || DateTime.UtcNow < _keyboardDisabledUntilUtc) return null;
        var built = new List<object>();
        int seq = 0;
        foreach (var row in rows.Take(5))
        {
            var btns = new List<object>();
            foreach (var b in row.Take(5))
            {
                seq++;
                btns.Add(new
                {
                    id = $"cmp_btn_{seq}",
                    render_data = new { label = Shorten(b.Label, 14), visited_label = Shorten(b.Label, 14), style = 0 },
                    action = new { type = 2, permission = new { type = 2 }, data = b.Command, enter = b.EnterImmediately }
                });
            }
            if (btns.Count > 0) built.Add(new { buttons = btns });
        }
        return built.Count > 0 ? new { content = new { rows = built } } : null;
    }

    private async Task<bool> PostTextMessageAsync(
        bool isC2c, string targetOpenId, string token, string content, string? replyToMsgId, string? eventId, int msgSeq, object? keyboard, CancellationToken ct, Func<int>? nextSeq = null)
    {
        string url = isC2c ? $"{ApiBaseUrl}/v2/users/{targetOpenId}/messages" : $"{ApiBaseUrl}/v2/groups/{targetOpenId}/messages";
        var body = new Dictionary<string, object> { ["content"] = content, ["msg_type"] = 0, ["msg_seq"] = msgSeq };
        if (!string.IsNullOrWhiteSpace(replyToMsgId)) body["msg_id"] = replyToMsgId;
        if (!string.IsNullOrWhiteSpace(eventId)) body["event_id"] = eventId;
        if (keyboard != null) body["keyboard"] = keyboard;

        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        req.Headers.TryAddWithoutValidation("Authorization", $"QQBot {token}");
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.IsSuccessStatusCode) return true;

        // Bug-13：按钮降级重发必须递增 msg_seq
        if (keyboard != null)
        {
            _logger.Warn("QqBot", $"带按钮回复返回 HTTP {(int)resp.StatusCode}，已降级为纯文本并递增 msg_seq 重发");
            _keyboardDisabledUntilUtc = DateTime.UtcNow.AddMinutes(30);
            body.Remove("keyboard");
            body["msg_seq"] = nextSeq != null ? nextSeq() : (msgSeq + 1);
            using var fbReq = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
            fbReq.Headers.TryAddWithoutValidation("Authorization", $"QQBot {token}");
            using var fbResp = await _http.SendAsync(fbReq, ct).ConfigureAwait(false);
            if (!fbResp.IsSuccessStatusCode)
                _logger.Warn("QqBot", $"纯文本降级发送失败：HTTP {(int)fbResp.StatusCode}");
            return fbResp.IsSuccessStatusCode;
        }
        _logger.Warn("QqBot", $"发送 QQ 文本消息失败：HTTP {(int)resp.StatusCode}");
        return false;
    }

    private async Task<(bool Ok, string Error)> PostImageMessageAsync(
        bool isC2c, string targetOpenId, string token, byte[] jpeg, string? replyToMsgId, string? eventId, int msgSeq, CancellationToken ct)
    {
        try
        {
            string fileUrl = isC2c ? $"{ApiBaseUrl}/v2/users/{targetOpenId}/files" : $"{ApiBaseUrl}/v2/groups/{targetOpenId}/files";
            string msgUrl = isC2c ? $"{ApiBaseUrl}/v2/users/{targetOpenId}/messages" : $"{ApiBaseUrl}/v2/groups/{targetOpenId}/messages";

            using var upReq = new HttpRequestMessage(HttpMethod.Post, fileUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { file_type = 1, file_data = Convert.ToBase64String(jpeg), srv_send_msg = false }), Encoding.UTF8, "application/json")
            };
            upReq.Headers.TryAddWithoutValidation("Authorization", $"QQBot {token}");
            using var upResp = await _http.SendAsync(upReq, ct).ConfigureAwait(false);
            if (!upResp.IsSuccessStatusCode) return (false, $"上传图片 HTTP {(int)upResp.StatusCode}");

            using var upDoc = JsonDocument.Parse(await upResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            string fileInfo = upDoc.RootElement.TryGetProperty("file_info", out var fi) ? (fi.GetString() ?? "") : "";
            if (string.IsNullOrEmpty(fileInfo)) return (false, "未返回 file_info");

            var msgBody = new Dictionary<string, object> { ["msg_type"] = 7, ["media"] = new { file_info = fileInfo }, ["msg_seq"] = msgSeq };
            if (!string.IsNullOrWhiteSpace(replyToMsgId)) msgBody["msg_id"] = replyToMsgId;
            if (!string.IsNullOrWhiteSpace(eventId)) msgBody["event_id"] = eventId;

            using var msgReq = new HttpRequestMessage(HttpMethod.Post, msgUrl) { Content = new StringContent(JsonSerializer.Serialize(msgBody), Encoding.UTF8, "application/json") };
            msgReq.Headers.TryAddWithoutValidation("Authorization", $"QQBot {token}");
            using var msgResp = await _http.SendAsync(msgReq, ct).ConfigureAwait(false);
            return msgResp.IsSuccessStatusCode ? (true, "") : (false, $"发送富媒体 HTTP {(int)msgResp.StatusCode}");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static QqCredentials? LoadCredentialsFromBgiConfig(string bgiRoot)
    {
        try
        {
            string cfgPath = Path.Combine(bgiRoot, "User", "config.json");
            if (!File.Exists(cfgPath)) return null;
            using var fs = new FileStream(cfgPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            if (!doc.RootElement.TryGetProperty("notificationConfig", out var nc)) return null;
            string appId = nc.TryGetProperty("qqAppId", out var a) ? (a.GetString() ?? "").Trim() : "";
            string secret = nc.TryGetProperty("qqClientSecret", out var s) ? (s.GetString() ?? "").Trim() : "";
            string openId = nc.TryGetProperty("qqOpenId", out var o) ? (o.GetString() ?? "").Trim() : "";
            string grp = nc.TryGetProperty("qqGroupOpenId", out var g) ? (g.GetString() ?? "").Trim() : "";
            return (string.IsNullOrEmpty(appId) || string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(openId)) ? null : new QqCredentials(appId, secret, openId, grp);
        }
        catch { return null; }
    }

    private static string Shorten(string s, int maxW)
    {
        var sb = new StringBuilder();
        int w = 0;
        foreach (var r in s.EnumerateRunes())
        {
            int cw = r.IsAscii ? 1 : 2;
            if (w + cw > maxW) break;
            sb.Append(r.ToString());
            w += cw;
        }
        return sb.ToString();
    }

    private void UpdateStatus(bool connected, string summary)
    {
        IsConnected = connected;
        StatusSummary = summary;
        StatusChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _catalog.CatalogRefreshed -= OnCatalogRefreshed;
        Stop();
        _http.Dispose();
        _tokenLock.Dispose();
        _wsSendLock.Dispose();
        _menuSyncLock.Dispose();
    }
}
