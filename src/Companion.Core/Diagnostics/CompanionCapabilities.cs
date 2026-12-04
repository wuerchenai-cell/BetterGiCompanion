using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Companion.Core.Diagnostics;

/// <summary>
/// 统一能力元数据条目（F02 单一数据源：同时驱动手机精简分页菜单、完整帮助手册与 AI 能力说明，杜绝多处漂移）
/// </summary>
public sealed record CompanionCapabilityEntry(
    int MobilePage,
    string Category,
    string Examples,
    string Summary,
    bool IsWriteAction,
    bool IsHighRisk = false);

/// <summary>
/// BetterGI Companion 全局能力注册表（F02 + H02）
/// </summary>
public static class CompanionCapabilities
{
    public const int TotalMobilePages = 3;

    public static IReadOnlyList<CompanionCapabilityEntry> All { get; } = new[]
    {
        // ==================== 第 1 页：状态透视、刷图与养成 ====================
        new CompanionCapabilityEntry(1, "状态、队列与统计", "状态 / 查队列 / 截屏 / 今日秘境 / 查配队 / 体检", "查看当前账号、实时队列（含待生效指令）、脱敏截屏与系统体检", IsWriteAction: false),
        new CompanionCapabilityEntry(1, "大世界采集与连刷", "刷 慕风蘑菇 / 刷 水晶块 30分钟 / 刷 慕风蘑菇 和 风车菊 / 跑 JS脚本", "支持特产/怪物/矿物/原生配置组与 JS 脚本；忙碌中自动先确认防冲撞", IsWriteAction: true),
        new CompanionCapabilityEntry(1, "正交时机与队列操控", "插队 风车菊 / 排队 钩钩果 / 删排队 1 / 清空排队 / 跳过 / 撤回", "「排队 / 插队 / 改刷」与全部任务正交组合，支持按稳定编号删队与撤回", IsWriteAction: true),
        new CompanionCapabilityEntry(1, "角色与武器养成", "养 阿罗夏 / 排队 养 仆人 / 养 仆人专武 / 排队 养 雾切 / 谁用 植绒草 / 查背包 植绒草", "联动区服 04:00 日历编排角色与 77 把武器突破材料及今日开放秘境", IsWriteAction: true),

        // ==================== 第 2 页：体力副本、6 场景配队与冷却 ====================
        new CompanionCapabilityEntry(2, "秘境、地脉与首领", "刷 虹灵的净土 4次 / 刷 摩拉花 4次 / 打 水形幻人 2次 / 打幽境危战 / 领历练点 / 一条龙", "参数化秘境/地脉/首领/历练点（默认严守绝不消耗脆弱树脂红线）", IsWriteAction: true),
        new CompanionCapabilityEntry(2, "6 场景队伍与草神路线", "换队 队伍名 / 设置挖矿队 / 设置打怪队 / 设置采集队 / 设置秘境队 / 设置首领队 / 设置好感队 / 本号无草神", "按账号独立保存 6 场景自动切队与草神路线偏好，运行中换队自动接力", IsWriteAction: true),
        new CompanionCapabilityEntry(2, "冷却账本与停启控制", "暂停 / 继续 / 停止 / 跑完停 / 冷却 / 清冷却", "破 F9+F10 死锁停止、单条路线完后暂停与分账号 48h 特产/怪物冷却", IsWriteAction: true),

        // ==================== 第 3 页：多号切换、全号巡航与预约电源 ====================
        new CompanionCapabilityEntry(3, "多账号免密与空号待命", "账号 / 换号 / 换号 养阿罗夏 / 切号 朋友 刷 植绒草 / 空号待命 / 换回我的号", "DPAPI 加密免密换号；纯「换号」安全进大世界待命，空号待命防顶号", IsWriteAction: true, IsHighRisk: true),
        new CompanionCapabilityEntry(3, "全号自动巡航", "全号清日常 / 全号清体力 / 全号清日常完后关机 / 取消巡航", "遍历免密保险箱顺序挂机，单号异常超时熔断跳过并推送联合战报", IsWriteAction: true, IsHighRisk: true),
        new CompanionCapabilityEntry(3, "定时预约与电源控制", "30分钟后暂停 / 每30分钟汇报 / 刷完关机 / 刷完休眠 / 取消关机", "预约定时暂停、进度播报或本次运行正常完成后 30 秒倒计时关机/休眠", IsWriteAction: true, IsHighRisk: true),
        new CompanionCapabilityEntry(3, "安全护栏与 AI 二次确认", "不要xxx（直接拦截） / 确认 / 取消", "否定句直拦不入 AI；AI 兜底仅自动放行只读查询，写操作必经主人「确认」", IsWriteAction: false)
    };

    /// <summary>
    /// 手机 QQ 友好精简分页菜单（H02：单页控制在 12 行左右，避免手机端刷屏）
    /// </summary>
    public static string BuildCompactMobileMenu(int page = 1, string? statusHeader = null)
    {
        if (page < 1) page = 1;
        if (page > TotalMobilePages) page = TotalMobilePages;

        string pageTitle = page switch
        {
            1 => "状态、刷图与养成",
            2 => "体力副本、配队与冷却",
            _ => "多号切换、巡航与电源"
        };

        var sb = new StringBuilder();
        sb.AppendLine($"BetterGI Companion {AppMetadata.DisplayVersion} 指令手册（第 {page}/{TotalMobilePages} 页：{pageTitle}）");
        if (!string.IsNullOrWhiteSpace(statusHeader))
            sb.AppendLine(statusHeader);

        foreach (var item in All.Where(x => x.MobilePage == page))
        {
            sb.AppendLine($"• 【{item.Category}】{item.Examples}");
            sb.AppendLine($"  {item.Summary}");
        }

        string nextHint = page switch
        {
            1 => "👉 手机分页：发「菜单 2」看副本/配队，「菜单 3」看多号/电源，「菜单」看完整手册",
            2 => "👉 手机分页：发「菜单 3」看多号/电源，「菜单 1」回常用，「菜单」看完整手册",
            _ => "👉 手机分页：发「菜单 1」回常用，「菜单 2」看副本/配队，「菜单」看完整手册"
        };
        sb.Append(nextHint);
        return sb.ToString();
    }

    /// <summary>
    /// 完整指令手册（F02：与手机分页菜单、AI 提示词严格同源，自动带程序集统一版本号）
    /// </summary>
    public static string BuildFullHelpGuide(string? statusHeader = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"BetterGI Companion {AppMetadata.DisplayVersion} 指令手册");
        if (!string.IsNullOrWhiteSpace(statusHeader))
            sb.AppendLine(statusHeader);
        sb.AppendLine();

        int idx = 1;
        foreach (var item in All)
        {
            sb.AppendLine($"{idx++}. {item.Category}");
            sb.AppendLine($"• {item.Examples}");
            sb.AppendLine($"  {item.Summary}");
        }
        sb.Append("\n提示：手机端可发「菜单 1 / 菜单 2 / 菜单 3」分页查看精简版；直接发送材料/秘境/角色/武器名也可自动识别。");
        return sb.ToString();
    }

    /// <summary>
    /// 供 AI 兜底提示词引用的能力边界摘要（F02 同源）
    /// </summary>
    public static string BuildAiCapabilitySummary()
    {
        var lines = All.Select(c => $"- {c.Category} ({(c.IsWriteAction ? (c.IsHighRisk ? "高危写操作,需用户二次确认" : "写操作,需用户二次确认") : "只读")}): {c.Examples}");
        return string.Join("\n", lines);
    }
}
