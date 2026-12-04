using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Companion.Application.Conversation;
using Companion.Core.Contracts;
using Companion.Core.Diagnostics;
using Companion.Core.Nlu;

namespace Companion.Desktop.ViewModels;

/// <summary>
/// 页面 4：手机远程 QQ 机器人网关（分步绑定诊断 + 手机三步实测 + 玩家版指令手册）+ 零副作用沙盒 + AI 大脑设置 ViewModel
/// </summary>
public sealed partial class RemoteBotViewModel : ObservableObject
{
    public const string QqBotDocsUrl = "https://github.com/tencent-connect/bot-docs/blob/main/docs/README.md";

    private readonly IRemoteBotGateway _bot;
    private readonly NaturalLanguageCommander _commander;
    private readonly ISettingsStore _settings;
    private readonly IAiIntentClient? _aiClient;

    [ObservableProperty] private bool _isBotEnabled;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private string _botToggleButtonText = "开启手机遥控";
    [ObservableProperty] private string _botStatusSummary = "未开启";
    [ObservableProperty] private string _menuSyncStatus = "未同步";
    [ObservableProperty] private int _handledCommandCount;
    [ObservableProperty] private bool _proactiveAlertEnabled;
    [ObservableProperty] private int _autoReportIntervalMinutes;
    [ObservableProperty] private bool _qqMaskScreenshotUid = true;
    [ObservableProperty] private bool _qqAllowGroupScreenshots = false;

    // 证据 3：QQ 分步绑定诊断 + 手机三步往返状态
    [ObservableProperty] private string _bindingStageCode = string.Empty;
    [ObservableProperty] private string _bindingHeadline = "正在检查 QQ 绑定状态...";
    [ObservableProperty] private string _bindingGuidanceText = string.Empty;
    [ObservableProperty] private bool _needsBindingSetup;
    [ObservableProperty] private bool _showQqBotDocsButton;
    [ObservableProperty] private string _phoneVerifyPipelineText = "等待开启 QQ 网关后进行手机联调";
    [ObservableProperty] private bool _isWaitingPhoneTestMessage;
    [ObservableProperty] private string _phoneTestPromptText = "已连上 QQ 平台。现在用刚绑定的 QQ 私聊机器人，发「状态」，这一步不会启动游戏。";

    // 证据 4：独立玩家版完整指令手册（与离线解析模拟器彻底解耦！）
    [ObservableProperty] private bool _isCommandManualVisible;
    [ObservableProperty] private string _commandManualText = string.Empty;
    [ObservableProperty] private string _manualToggleButtonText = "查看完整指令手册";
    [ObservableProperty] private bool _hasQuickPreview;
    [ObservableProperty] private string _quickPreviewText = string.Empty;

    // 自然语言意图沙盒模拟器（H01：严格零副作用，与独立真实执行入口完全分离）
    [ObservableProperty] private string _sandboxInput = "先刷慕风蘑菇5个，再刷风车菊5个";
    [ObservableProperty] private string _sandboxParseResult = "在上方输入任意中文口语，点击「模拟这句话（不控制游戏）」即可查看电脑会如何理解它；本区不会控制游戏、不会换号、也不会改动任何任务。";
    [ObservableProperty] private string _liveCommandInput = string.Empty;
    [ObservableProperty] private string _livePreviewSummary = "如需从电脑端真实下发指令，请先点击「生成执行确认」，核对目标账号与影响后再确认执行。";
    [ObservableProperty] private string _pendingConfirmedLiveInput = string.Empty;
    [ObservableProperty] private bool _canConfirmLiveExecute;

    // AI 大模型兜底配置
    [ObservableProperty] private bool _aiBrainEnabled;
    [ObservableProperty] private string _aiProviderPreset = "DeepSeek";
    [ObservableProperty] private string _aiApiBaseUrl = string.Empty;
    [ObservableProperty] private string _aiModelName = string.Empty;
    [ObservableProperty] private string _aiApiKey = string.Empty;
    [ObservableProperty] private bool _aiSendHistoryEnabled = true;
    [ObservableProperty] private string _feedbackMessage = string.Empty;
    [ObservableProperty] private bool _hasFeedback;

    public IReadOnlyList<string> ProviderPresets { get; } = new[]
    {
        "DeepSeek", "硅基流动", "通义千问", "智谱 GLM", "Gemini (OpenAI兼容)", "本地 Ollama"
    };
    public ObservableCollection<string> RecentBotLogs { get; } = new();

    public RemoteBotViewModel(IRemoteBotGateway bot, NaturalLanguageCommander commander, ISettingsStore settings, IAiIntentClient? aiClient = null)
    {
        _bot = bot;
        _commander = commander;
        _settings = settings;
        _aiClient = aiClient;

        LoadFromSettings();
        RefreshBotStatus();
    }

    public void LoadFromSettings()
    {
        var s = _settings.Current;
        IsBotEnabled = s.EnableQqRemoteControl;
        ProactiveAlertEnabled = s.QqProactiveAlertEnabled;
        AutoReportIntervalMinutes = s.QqAutoReportIntervalMinutes;
        QqMaskScreenshotUid = s.QqMaskScreenshotUid;
        QqAllowGroupScreenshots = s.QqAllowGroupScreenshots;
        AiBrainEnabled = s.AiBrainEnabled;
        AiProviderPreset = string.IsNullOrWhiteSpace(s.AiProviderPreset) ? "DeepSeek" : s.AiProviderPreset;
        AiApiBaseUrl = s.AiApiBaseUrl;
        AiModelName = s.AiModelName;
        AiApiKey = s.AiApiKey;
        AiSendHistoryEnabled = s.AiSendHistoryEnabled;
    }

    partial void OnLiveCommandInputChanged(string value)
    {
        // 输入内容变更时自动撤销旧确认，防止先预览 A 再误执行 B
        if (!string.Equals(value?.Trim(), PendingConfirmedLiveInput, StringComparison.Ordinal))
        {
            PendingConfirmedLiveInput = string.Empty;
            CanConfirmLiveExecute = false;
        }
    }

    public void RefreshBotStatus()
    {
        IsBotEnabled = _bot.IsRunning;
        IsConnected = _bot.IsConnected;
        BotToggleButtonText = _bot.IsRunning ? "关闭手机遥控" : "开启手机遥控";
        BotStatusSummary = _bot.StatusSummary;
        MenuSyncStatus = _bot.MenuSyncStatus;
        HandledCommandCount = _bot.HandledCommandCount;

        var diag = _bot.InspectBindingReadiness();
        BindingStageCode = diag.StageCode;
        BindingHeadline = diag.Headline;
        BindingGuidanceText = diag.NextActionText;
        NeedsBindingSetup = !diag.IsReadyToStart;
        ShowQqBotDocsButton = diag.StageCode is "missing_app" or "missing_owner" or "missing_config";

        if (_bot.IsConnected)
        {
            if (_bot.LastOwnerMessageReceivedUtc.HasValue && _bot.LastOwnerRoundTripUtc.HasValue && string.IsNullOrWhiteSpace(_bot.LastOwnerReplyError))
            {
                IsWaitingPhoneTestMessage = false;
                PhoneVerifyPipelineText = $"① 等待手机消息 ✅ → ② 已收到({_bot.LastOwnerMessageReceivedUtc.Value.ToLocalTime():HH:mm:ss}) ✅ → ③ 回复已提交({_bot.LastOwnerRoundTripUtc.Value.ToLocalTime():HH:mm:ss} · {_bot.LastOwnerRoundTripSummary}) ✅";
            }
            else if (_bot.LastOwnerMessageReceivedUtc.HasValue && !string.IsNullOrWhiteSpace(_bot.LastOwnerReplyError))
            {
                IsWaitingPhoneTestMessage = true;
                PhoneVerifyPipelineText = $"① 等待手机消息 ✅ → ② 已收到({_bot.LastOwnerMessageReceivedUtc.Value.ToLocalTime():HH:mm:ss}) ✅ → ③ 回复提交失败 ❌";
                PhoneTestPromptText = $"已收到手机消息，但向 QQ 平台提交回复失败：{_bot.LastOwnerReplyError}。请在手机重新私聊发送「状态」重试。";
            }
            else if (_bot.LastOwnerMessageReceivedUtc.HasValue)
            {
                IsWaitingPhoneTestMessage = false;
                PhoneVerifyPipelineText = $"① 等待手机消息 ✅ → ② 已收到({_bot.LastOwnerMessageReceivedUtc.Value.ToLocalTime():HH:mm:ss}) ✅ → ③ 正在提交回复...";
            }
            else
            {
                IsWaitingPhoneTestMessage = true;
                PhoneVerifyPipelineText = "① 等待手机消息（进行中） → ② 已收到 → ③ 回复已提交";
                PhoneTestPromptText = "已连上 QQ 平台。现在用刚绑定的 QQ 私聊机器人，发「状态」，这一步不会启动游戏。";
            }
        }
        else if (_bot.IsRunning)
        {
            IsWaitingPhoneTestMessage = false;
            PhoneVerifyPipelineText = "正在连接 QQ 平台 WebSocket，连接成功后用手机私聊发送「状态」验证来回往返...";
        }
        else
        {
            IsWaitingPhoneTestMessage = false;
            PhoneVerifyPipelineText = diag.IsReadyToStart
                ? "凭据与主人绑定已就绪：点击右上角「开启手机遥控」连上 QQ 平台，再用手机私聊发送「状态」完成首次联调。"
                : $"待完成绑定：{diag.Headline}（{diag.NextActionText}）";
        }
    }

    [RelayCommand]
    private void OpenQqBotCreateDocs()
    {
        try { Process.Start(new ProcessStartInfo(QqBotDocsUrl) { UseShellExecute = true }); }
        catch (Exception ex) { Notify($"打开 QQ 机器人官方文档失败：{ex.Message}"); }
    }

    [RelayCommand]
    private void RedetectQqBinding()
    {
        RefreshBotStatus();
        var diag = _bot.InspectBindingReadiness();
        Notify(diag.IsReadyToStart
            ? "✅ QQ 凭据与主人 OpenID 已就绪！现在点击「开启手机遥控」即可上线并用手机发「状态」实测。"
            : $"当前绑定进度：{diag.Headline}。{diag.NextActionText}");
    }

    public void AppendCommandLog(string log)
    {
        if (string.IsNullOrWhiteSpace(log)) return;
        RecentBotLogs.Insert(0, log);
        while (RecentBotLogs.Count > 40) RecentBotLogs.RemoveAt(RecentBotLogs.Count - 1);
        RefreshBotStatus();
    }

    partial void OnAiProviderPresetChanged(string value)
    {
        switch (value)
        {
            case "DeepSeek":
                AiApiBaseUrl = "https://api.deepseek.com/v1";
                AiModelName = "deepseek-chat";
                break;
            case "硅基流动":
                AiApiBaseUrl = "https://api.siliconflow.cn/v1";
                AiModelName = "Qwen/Qwen2.5-7B-Instruct";
                break;
            case "通义千问":
                AiApiBaseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1";
                AiModelName = "qwen-turbo";
                break;
            case "智谱 GLM":
                AiApiBaseUrl = "https://open.bigmodel.cn/api/paas/v4";
                AiModelName = "glm-4-flash";
                break;
            case "Gemini (OpenAI兼容)":
                AiApiBaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai";
                AiModelName = "gemini-2.5-flash";
                break;
            case "本地 Ollama":
                AiApiBaseUrl = "http://127.0.0.1:11434/v1";
                AiModelName = "qwen2.5:7b";
                break;
        }
    }

    [RelayCommand]
    private async Task TestAiConnectionAsync()
    {
        if (_aiClient == null)
        {
            Notify("当前未注入 AI 客户端服务。");
            return;
        }
        Notify("正在测试外部大模型接口连通性...");
        var probe = new CompanionSettings
        {
            AiBrainEnabled = true,
            AiProviderPreset = AiProviderPreset,
            AiApiBaseUrl = (AiApiBaseUrl ?? string.Empty).Trim(),
            AiModelName = (AiModelName ?? string.Empty).Trim(),
            AiApiKey = (AiApiKey ?? string.Empty).Trim()
        };
        var (ok, msg) = await _aiClient.TestConnectionAsync(probe);
        Notify(ok ? $"[测试通过] {msg}" : $"[测试失败] {msg}");
    }

    private void Notify(string msg)
    {
        FeedbackMessage = msg;
        HasFeedback = !string.IsNullOrWhiteSpace(msg);
    }

    /// <summary>
    /// 证据 3 修复：缺少 BetterGI 通知凭据或主人 OpenID 绑定时绝不假开启、绝不把 EnableQqRemoteControl 持久化成 true！
    /// </summary>
    [RelayCommand]
    private void ToggleBotConnection()
    {
        if (_bot.IsRunning)
        {
            _bot.Stop();
            _settings.Current.EnableQqRemoteControl = false;
            IsBotEnabled = false;
            _settings.Save();
            RefreshBotStatus();
            Notify("已关闭手机 QQ 遥控网关。");
            return;
        }

        var diag = _bot.InspectBindingReadiness();
        if (!diag.IsReadyToStart)
        {
            IsBotEnabled = false;
            if (_settings.Current.EnableQqRemoteControl)
            {
                _settings.Current.EnableQqRemoteControl = false;
                _settings.Save();
            }
            RefreshBotStatus();
            Notify($"⚠ 暂无法开启手机遥控（{diag.Headline}）：{diag.NextActionText}");
            return;
        }

        _bot.Start();
        if (!_bot.IsRunning)
        {
            IsBotEnabled = false;
            _settings.Current.EnableQqRemoteControl = false;
            _settings.Save();
            RefreshBotStatus();
            Notify($"⚠ 开启手机遥控未成功：{_bot.StatusSummary}");
            return;
        }

        _settings.Current.EnableQqRemoteControl = true;
        IsBotEnabled = true;
        _settings.Save();
        RefreshBotStatus();
        Notify("正在连接 QQ 平台，上线后请用刚绑定的 QQ 私聊机器人发「状态」测试来回往返（不会启动游戏）。");
    }

    [RelayCommand]
    private async Task SyncMenusAsync()
    {
        Notify("正在同步 QQ 底部快捷菜单与 `/` 指令面板...");
        var (ok, msg) = await _bot.SyncRemoteMenusAsync(force: true);
        RefreshBotStatus();
        Notify(msg);
    }

    [RelayCommand]
    private void SaveRemoteAndAiSettings()
    {
        var s = _settings.Current;
        bool wantEnable = IsBotEnabled;
        string? enableBlockedNote = null;
        if (wantEnable)
        {
            var diag = _bot.InspectBindingReadiness();
            if (!diag.IsReadyToStart)
            {
                wantEnable = false;
                IsBotEnabled = false;
                enableBlockedNote = $"（手机遥控开关未启用：{diag.Headline}）";
            }
        }

        s.EnableQqRemoteControl = wantEnable;
        s.QqProactiveAlertEnabled = ProactiveAlertEnabled;
        s.QqAutoReportIntervalMinutes = Math.Clamp(AutoReportIntervalMinutes, 0, 240);
        s.QqMaskScreenshotUid = QqMaskScreenshotUid;
        s.QqAllowGroupScreenshots = QqAllowGroupScreenshots;
        s.AiBrainEnabled = AiBrainEnabled;
        s.AiProviderPreset = AiProviderPreset;
        s.AiApiBaseUrl = (AiApiBaseUrl ?? string.Empty).Trim();
        s.AiModelName = (AiModelName ?? string.Empty).Trim();
        s.AiApiKey = (AiApiKey ?? string.Empty).Trim();
        s.AiSendHistoryEnabled = AiSendHistoryEnabled;

        var saveRes = _settings.TrySave();
        if (!saveRes.Ok)
        {
            Notify($"⚠ 保存配置失败：{saveRes.Message}");
            return;
        }

        if (wantEnable && !_bot.IsRunning) _bot.Start();
        else if (!wantEnable && _bot.IsRunning) _bot.Stop();
        RefreshBotStatus();
        Notify($"已安全保存 QQ 远程控制、隐私护栏与 AI 大脑配置（API 密钥已通过 Windows DPAPI 加密落盘）。{enableBlockedNote}");
    }

    /// <summary>
    /// 证据 4 修复：「查看完整指令手册」直接展开玩家可读手册，绝不走离线解析器输出 意图=Menu、规则=ExactMenu！
    /// </summary>
    [RelayCommand]
    private void ShowCommandManual()
    {
        if (IsCommandManualVisible)
        {
            IsCommandManualVisible = false;
            ManualToggleButtonText = "查看完整指令手册";
            return;
        }

        CommandManualText = CompanionCapabilities.BuildFullHelpGuide(
            "玩家版完整指令手册（以下口令在手机 QQ 私聊机器人即可直接发送，本处纯查阅、不会启动游戏）");
        IsCommandManualVisible = true;
        ManualToggleButtonText = "收起完整指令手册";
        Notify("已展开玩家版完整指令手册（纯查阅，零副作用）。");
    }

    [RelayCommand]
    private void TryQuickExample(string? phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase)) return;
        SandboxInput = phrase;
        SimulateSandboxParse();
        QuickPreviewText = SandboxParseResult;
        HasQuickPreview = true;
        Notify($"已生成「{phrase}」的零副作用说明（仅演示电脑将如何理解这句话，不会控制游戏或改动任何任务）。");
    }

    /// <summary>
    /// H01 修复：模拟器区域严格只走离线无副作用解析（绝不触碰任何写端口或业务执行器）。
    /// </summary>
    [RelayCommand]
    private void SimulateSandboxParse()
    {
        if (string.IsNullOrWhiteSpace(SandboxInput)) return;
        SandboxParseResult = BuildZeroSideEffectPreview(SandboxInput);
    }

    /// <summary>
    /// 独立真实指令下发第 1 步：生成目标账号、识别意图与副作用预览，解锁二步确认按钮。
    /// </summary>
    [RelayCommand]
    private void PreviewLiveCommand()
    {
        string input = (LiveCommandInput ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(input))
        {
            LivePreviewSummary = "请先在真实指令输入框填写要下发的指令。";
            CanConfirmLiveExecute = false;
            return;
        }

        LivePreviewSummary = BuildZeroSideEffectPreview(input) +
            "\n\n⚠ 核对无误后，请点击右侧「确认真实控制本机」执行上述操作。";
        PendingConfirmedLiveInput = input;
        CanConfirmLiveExecute = true;
    }

    /// <summary>
    /// 独立真实指令下发第 2 步：仅在用户对完全相同的文本完成预览确认后，才调用正式执行器。
    /// </summary>
    [RelayCommand]
    private async Task ConfirmExecuteLiveCommandAsync()
    {
        string input = (LiveCommandInput ?? string.Empty).Trim();
        if (!CanConfirmLiveExecute || !string.Equals(input, PendingConfirmedLiveInput, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(input))
        {
            LivePreviewSummary = "请先点击「生成执行确认」预览当前指令的影响，再执行真实控制。";
            CanConfirmLiveExecute = false;
            return;
        }

        CanConfirmLiveExecute = false;
        PendingConfirmedLiveInput = string.Empty;
        LivePreviewSummary = "正在向正式执行器下发指令...";
        var reply = await _commander.ExecuteAsync(input, Companion.Core.Operations.OperationSessionContext.DesktopStudio);
        LivePreviewSummary = $"【真实执行回执】\n{reply.Text}";
    }

    private string BuildZeroSideEffectPreview(string input)
    {
        var report = _commander.SimulateParse(input);
        var sb = new StringBuilder();
        sb.AppendLine("【纯模拟预览 · 未控制电脑或游戏】");
        sb.AppendLine($"如果你在手机 QQ 发送：「{report.RawInput}」");
        if (report.Intents.Count == 0)
        {
            sb.Append("电脑暂时没看出可执行动作（不会改动任何运行中任务）。");
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine($"电脑会理解成以下 {report.Intents.Count} 步动作：");
        for (int i = 0; i < report.Intents.Count; i++)
        {
            var it = report.Intents[i];
            string actionZh = DescribeIntentPlayerAction(it);
            string impact = DescribeIntentSideEffect(it.Kind);
            sb.AppendLine($"  {i + 1}. {actionZh}");
            sb.AppendLine($"     影响范围：{impact}");
            if (!string.IsNullOrWhiteSpace(it.Slots.FarmTargetQuery))
            {
                string qty = it.Slots.TargetCount > 0 ? $" · 目标 {it.Slots.TargetCount} 个" : "";
                string dur = it.Slots.DurationMinutes > 0 ? $" · 限时 {it.Slots.DurationMinutes} 分钟" : "";
                sb.AppendLine($"     目标材料：{it.Slots.FarmTargetQuery}{qty}{dur}");
            }
            if (it.Slots.AutoReportIntervalMinutes.HasValue && it.Slots.AutoReportIntervalMinutes.Value > 0)
            {
                string scope = it.Slots.AutoReportScopeCurrentTaskOnly ? "仅限本单期间" : "全局定时设置";
                sb.AppendLine($"     定时汇报：每 {it.Slots.AutoReportIntervalMinutes.Value} 分钟一次（{scope}）");
            }
            if (it.Slots.NotifyOnCompleteRequested)
                sb.AppendLine("     完工提醒：本单完成后主动把结果发给你");
            if (!string.IsNullOrWhiteSpace(it.Slots.PcTargetAccountQuery) || it.Slots.PcTargetSwitchOther)
                sb.AppendLine($"     换号目标：{(it.Slots.PcTargetSwitchOther ? "自动切另一个已存账号" : it.Slots.PcTargetAccountQuery)}");
            if (!string.IsNullOrWhiteSpace(it.Slots.PartyName))
                sb.AppendLine($"     换队目标：{it.Slots.PartyName}");
            if (it.Slots.PostPowerAction.HasValue)
                sb.AppendLine($"     完后电源：{it.Slots.PostPowerAction.Value}");
            sb.AppendLine($"     （技术识别参考：{it.Kind} / {it.RuleMatched}，置信度 {it.Confidence:P0}）");
        }
        return sb.ToString().TrimEnd();
    }

    private static string DescribeIntentPlayerAction(ParsedIntent it) => it.Kind switch
    {
        IntentKind.GreetingOrOnboarding => "展示新手第一步与 3 个安全入口（不会启动游戏）",
        IntentKind.Status => "回报当前委托进展与电脑运行状态",
        IntentKind.QueryQueue => "列出当前排队与待生效指令",
        IntentKind.Menu => "显示手机 QQ 常用指令手册",
        IntentKind.Screenshot => "截取当前游戏画面并自动打码右下角 UID",
        IntentKind.QueryModifyStatus => "核对刚才改单请求是否已被引擎确认生效",
        IntentKind.SubscribeOperationResult => "订阅或立即查回本单的最终结算结果",
        IntentKind.ResumeOperationShortfall => "仅补采上一单未达标的剩余差额（不重刷已完成项）",
        IntentKind.ModifyDelegationStage => "向运行中的调度引擎提交修改阶段数量/时长请求（等引擎确认后生效）",
        IntentKind.FarmStart => "立即按你的要求开始采集或刷取目标",
        IntentKind.FarmInterrupt => "临时插队先刷指定目标，完成后自动返回原任务",
        IntentKind.FarmEnqueue => "把目标排进当前队列后面顺序接力",
        IntentKind.SwitchAccount => "停止当前任务并切换到指定游戏账号",
        IntentKind.SetAutoReport => "调整全局定时进度播报间隔",
        IntentKind.Pause => "暂停当前运行任务",
        IntentKind.Resume => "恢复当前暂停的任务",
        IntentKind.Stop => "立即停止当前任务",
        IntentKind.NegatedAction => "识别为否定指令，安全拦截不执行",
        IntentKind.Unknown => "未命中明确规则，引导你用更清晰的一句话说明目标",
        _ => $"执行 {it.Kind} 对应动作"
    };

    private static string DescribeIntentSideEffect(IntentKind kind) => kind switch
    {
        IntentKind.GreetingOrOnboarding or IntentKind.QueryModifyStatus or IntentKind.SubscribeOperationResult
            or IntentKind.Status or IntentKind.QueryQueue or IntentKind.Menu
            or IntentKind.QueryTodayDomains or IntentKind.ListCooldowns
            or IntentKind.ListAccounts or IntentKind.RunHealthDiagnostics
            or IntentKind.QueryCombatStrategy or IntentKind.QueryCharacterBuild
            or IntentKind.QueryWeaponBuild or IntentKind.QueryWhoUsesMaterial
            or IntentKind.BrowseCatalog or IntentKind.QueryAccountWho
            or IntentKind.QueryEta or IntentKind.QuerySingleLootCount
            or IntentKind.Screenshot
            => "只读查询（不改动运行任务、不换号、不启动游戏）",
        IntentKind.SwitchAccount or IntentKind.EnterRestorePrimaryAccount
            or IntentKind.LogoutToNoAccountStandby or IntentKind.StartMultiAccountAutopilot
            => "高影响操作：将停止当前任务并切换游戏账号 / 写入免密注册表",
        IntentKind.SetPostPowerAction
            => "高影响操作：将预约或取消系统关机/休眠",
        IntentKind.Stop or IntentKind.Pause or IntentKind.Resume
            or IntentKind.ClearQueue or IntentKind.RemoveQueueAt
            or IntentKind.ClearCooldown or IntentKind.ModifyDelegationStage
            => "控制操作：将暂停/停止/调整当前任务队列或单据参数",
        IntentKind.ResumeOperationShortfall
            => "补采操作：仅按差额新建下一单补齐缺口，不重刷已达标项",
        IntentKind.NegatedAction => "明确否定指令：已安全拦截，零副作用",
        IntentKind.Unknown => "未命中可执行规则（离线不执行任何写操作）",
        _ => "调度操作：将调整或派发 BetterGI 挂机任务"
    };
}
