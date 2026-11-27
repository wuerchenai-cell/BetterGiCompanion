using System;
using System.Collections.Generic;

namespace Companion.Core.Diagnostics;

/// <summary>
/// 企业级统一操作结果模型（携带结构化错误码与追踪 ID）
/// </summary>
public sealed record OperationResult(
    bool Ok,
    string Message,
    string ErrorCode = "",
    string TraceId = "")
{
    public static OperationResult Success(string message, string traceId = "") =>
        new(true, message, string.Empty, traceId);

    public static OperationResult Fail(string message, string errorCode = "ERR_GENERAL", string traceId = "") =>
        new(false, message, errorCode, traceId);
}

public sealed record OperationResult<T>(
    bool Ok,
    T? Data,
    string Message,
    string ErrorCode = "",
    string TraceId = "")
{
    public static OperationResult<T> Success(T data, string message = "", string traceId = "") =>
        new(true, data, message, string.Empty, traceId);

    public static OperationResult<T> Fail(string message, string errorCode = "ERR_GENERAL", string traceId = "") =>
        new(false, default, message, errorCode, traceId);
}

/// <summary>
/// 结构化审计日志级别
/// </summary>
public enum AuditLevel
{
    Debug = 0,
    Info = 1,
    Warning = 2,
    Error = 3
}

/// <summary>
/// 插件自身结构化事件记录（按日写入 JSONL，同时提供给主控台诊断视图实时展示）
/// </summary>
public sealed record AuditEvent(
    DateTime Timestamp,
    AuditLevel Level,
    string Category,
    string Message,
    string TraceId = "",
    Dictionary<string, string>? Fields = null)
{
    public string TimeText => Timestamp.ToString("HH:mm:ss.fff");
    public string LevelTag => Level switch
    {
        AuditLevel.Error => "ERR",
        AuditLevel.Warning => "WRN",
        AuditLevel.Debug => "DBG",
        _ => "INF"
    };
}

/// <summary>
/// 系统健康体检单项结果
/// </summary>
public sealed record HealthCheckItem(
    string Id,
    string Title,
    bool IsHealthy,
    string Severity,
    string Detail,
    string Recommendation = "",
    bool CanAutoFix = false);

/// <summary>
/// 结构化审计日志记录器端口
/// </summary>
public interface IAuditLogger
{
    event Action<AuditEvent>? EventLogged;
    void Log(AuditLevel level, string category, string message, string traceId = "", Dictionary<string, string>? fields = null);
    IReadOnlyList<AuditEvent> GetRecentEvents(int maxCount = 300);
    string GetLogDirectory();
}

public static class AuditLoggerExtensions
{
    public static void Info(this IAuditLogger logger, string category, string message, string traceId = "", Dictionary<string, string>? fields = null) =>
        logger.Log(AuditLevel.Info, category, message, traceId, fields);

    public static void Warn(this IAuditLogger logger, string category, string message, string traceId = "", Dictionary<string, string>? fields = null) =>
        logger.Log(AuditLevel.Warning, category, message, traceId, fields);

    public static void Error(this IAuditLogger logger, string category, string message, string traceId = "", Dictionary<string, string>? fields = null) =>
        logger.Log(AuditLevel.Error, category, message, traceId, fields);
}
