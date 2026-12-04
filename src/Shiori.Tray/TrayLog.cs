using System.Globalization;
using System.Runtime.CompilerServices;
using Shiori.Cli;

namespace Shiori.Tray;

/// <summary>Appends tray lifecycle events and errors to <c>logs\shiori-tray.log</c>.</summary>
internal static class TrayLog
{
    internal const string FileName = "shiori-tray.log";

    internal static void Info(string message,
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Write(Format(DateTimeOffset.Now, "I", message, file, line));

    internal static void Error(Exception exception,
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Write(Format(DateTimeOffset.Now, "E", $"{exception.GetType().Name}: {exception.Message}", file, line)
            + $" | Exception: {exception}");

    /// <summary>Formats one line as <c>date [level] [Tray] message file（line）</c>, matching the server log.</summary>
    internal static string Format(DateTimeOffset time, string level, string message, string file, int line) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{time:yyyy-MM-ddTHH:mm:ss.fffzzz} [{level}] [Tray] {message} {Path.GetFileName(file)}（{line}）");

    /// <summary>Describes a change of server state, or returns null when nothing worth logging changed.</summary>
    internal static string? DescribeTransition(ServerState? previous, ServerState current)
    {
        if (current == ServerState.Checking || previous == current)
        {
            return null;
        }
        return previous is null
            ? $"Server state: {current}."
            : $"Server state changed: {previous} -> {current}.";
    }

    private static void Write(string text)
    {
        try
        {
            var directory = InstallationLayout.GetDirectory("logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, FileName), text + Environment.NewLine);
        }
        catch (Exception logException) when (logException is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceError("Tray log failed: {0}", logException);
        }
    }
}
