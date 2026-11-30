using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Companion.Application.Conversation;
using Companion.Core.Contracts;

namespace Companion.Desktop.ViewModels;

/// <summary>
/// 页面 4：手机远程 QQ 机器人网关 + 内置自然语言意图沙盒模拟器 + AI 大脑设置 ViewModel
/// </summary>
public sealed partial class RemoteBotViewModel : ObservableObject
{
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

    // 自然语言意图沙盒模拟器
    [ObservableProperty] private string _sandboxInput = "切号 朋友 刷 慕风蘑菇 30分钟，然后完后关机";
    [ObservableProperty] private string _sandboxParseResult = "在上方输入任意中文口语，点击「离线解析」即可透视 4 阶段 NLU 管道如何拆解你的指令；或点击「真实执行」直接下发！";

    // AI 大模型兜底配置
    [ObservableProperty] private bool _aiBrainEnabled;
    [ObservableProperty] private string _aiProviderPreset = "DeepSeek";
    [ObservableProperty] private string _aiApiBaseUrl = string.Empty;
    [ObservableProperty] private string _aiModelName = string.Empty;
    [ObservableProperty] private string _aiApiKey = string.Empty;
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
        AiBrainEnabled = s.AiBrainEnabled;
        AiProviderPreset = string.IsNullOrWhiteSpace(s.AiProviderPreset) ? "DeepSeek" : s.AiProviderPreset;
        AiApiBaseUrl = s.AiApiBaseUrl;
        AiModelName = s.AiModelName;
        AiApiKey = s.AiApiKey;
    }

    public void RefreshBotStatus()
    {
        IsBotEnabled = _bot.IsRunning;
        IsConnected = _bot.IsConnected;
        BotToggleButtonText = _bot.IsRunning ? "关闭手机遥控" : "开启手机遥控";
        BotStatusSummary = _bot.StatusSummary;
        MenuSyncStatus = _bot.MenuSyncStatus;
        HandledCommandCount = _bot.HandledCommandCount;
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

    [RelayCommand]
    private void ToggleBotConnection()
    {
        if (_bot.IsRunning)
        {
            _bot.Stop();
            _settings.Current.EnableQqRemoteControl = false;
            IsBotEnabled = false;
        }
        else
        {
            _settings.Current.EnableQqRemoteControl = true;
            IsBotEnabled = true;
            _bot.Start();
        }
        _settings.Save();
        RefreshBotStatus();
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
        s.EnableQqRemoteControl = IsBotEnabled;
        s.QqProactiveAlertEnabled = ProactiveAlertEnabled;
        s.QqAutoReportIntervalMinutes = Math.Clamp(AutoReportIntervalMinutes, 0, 240);
        s.AiBrainEnabled = AiBrainEnabled;
        s.AiProviderPreset = AiProviderPreset;
        s.AiApiBaseUrl = (AiApiBaseUrl ?? string.Empty).Trim();
        s.AiModelName = (AiModelName ?? string.Empty).Trim();
        s.AiApiKey = (AiApiKey ?? string.Empty).Trim();
        _settings.Save();

        if (IsBotEnabled && !_bot.IsRunning) _bot.Start();
        else if (!IsBotEnabled && _bot.IsRunning) _bot.Stop();
        RefreshBotStatus();
        Notify("已保存 QQ 远程控制与 AI 大脑配置！");
    }

    [RelayCommand]
    private void TryQuickExample(string? phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase)) return;
        SandboxInput = phrase;
        SimulateSandboxParse();
        Notify($"已试解析口令「{phrase}」（点下方进阶区可查看详情或真实执行；在手机 QQ 直接给机器人发这句话就能生效）。");
    }

    [RelayCommand]
    private void SimulateSandboxParse()
    {
        if (string.IsNullOrWhiteSpace(SandboxInput)) return;
        var report = _commander.SimulateParse(SandboxInput);
        var sb = new StringBuilder();
        sb.AppendLine($"【原文】{report.RawInput}");
        sb.AppendLine($"【清洗】{report.NormalizedText}");
        sb.AppendLine($"【识别意图数】{report.Intents.Count} 条");
        for (int i = 0; i < report.Intents.Count; i++)
        {
            var it = report.Intents[i];
            sb.AppendLine($"  #{i + 1} 意图={it.Kind} (置信度 {it.Confidence:P0}) | 命中规则={it.RuleMatched}");
            if (!string.IsNullOrWhiteSpace(it.Slots.FarmTargetQuery))
                sb.AppendLine($"       目标={it.Slots.FarmTargetQuery} | 限时={it.Slots.DurationMinutes}分 | 件数={it.Slots.TargetCount}");
            if (!string.IsNullOrWhiteSpace(it.Slots.PcTargetAccountQuery) || it.Slots.PcTargetSwitchOther)
                sb.AppendLine($"       换号目标={(it.Slots.PcTargetSwitchOther ? "自动切另一个号" : it.Slots.PcTargetAccountQuery)}");
            if (!string.IsNullOrWhiteSpace(it.Slots.PartyName))
                sb.AppendLine($"       换队目标={it.Slots.PartyName}");
            if (it.Slots.PostPowerAction.HasValue)
                sb.AppendLine($"       完后电源={it.Slots.PostPowerAction.Value}");
        }
        SandboxParseResult = sb.ToString().TrimEnd();
    }

    [RelayCommand]
    private async Task ExecuteSandboxCommandAsync()
    {
        if (string.IsNullOrWhiteSpace(SandboxInput)) return;
        SandboxParseResult = "正在真实执行中...";
        var reply = await _commander.ExecuteAsync(SandboxInput);
        SandboxParseResult = $"【执行结果】\n{reply.Text}";
    }
}
