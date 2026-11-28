using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Shiori.Core.Logging;

/// <summary>Structured log helpers for MCP tool usage history.</summary>
public static class ToolUsageLogExtensions
{
    private static readonly EventId ToolCompletedEvent = new(1101, "ToolCompleted");
    private static readonly EventId ToolUsageWriteFailedEvent = new(1102, "ToolUsageWriteFailed");

    /// <summary>Logs one completed tool call: tool, outcome, elapsed time, and calling client.</summary>
    public static void LogToolCompleted(
        this ILogger logger,
        string tool,
        string outcome,
        double elapsedMilliseconds,
        string? clientName,
        string? clientVersion,
        [CallerFilePath] string sourceFile = "",
        [CallerLineNumber] int sourceLine = 0)
    {
        if (!logger.IsEnabled(LogLevel.Information)) return;
        var client = clientName is null ? "(unknown)" : $"{clientName}/{clientVersion ?? "?"}";
        var message = string.Create(CultureInfo.InvariantCulture,
            $"[ToolUsage][{tool}] outcome={outcome} elapsedMs={elapsedMilliseconds:F1} client={client}");
        logger.Log(
            LogLevel.Information,
            ToolCompletedEvent,
            new SearchLogState(message, sourceFile, sourceLine),
            null,
            static (state, _) => state.Message);
    }

    /// <summary>Logs that tool usage rows could not be saved to the database.</summary>
    public static void LogToolUsageWriteFailed(
        this ILogger logger,
        int eventCount,
        Exception exception,
        [CallerFilePath] string sourceFile = "",
        [CallerLineNumber] int sourceLine = 0)
    {
        if (!logger.IsEnabled(LogLevel.Warning)) return;
        var message = string.Create(CultureInfo.InvariantCulture,
            $"[ToolUsage] failed to save {eventCount} usage record(s) to the database");
        logger.Log(
            LogLevel.Warning,
            ToolUsageWriteFailedEvent,
            new SearchLogState(message, sourceFile, sourceLine),
            exception,
            static (state, _) => state.Message);
    }
}
