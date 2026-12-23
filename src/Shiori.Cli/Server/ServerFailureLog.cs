using Microsoft.Extensions.Logging;
using Shiori.Core.Logging;

namespace Shiori.Cli.Server;

/// <summary>Records why the HTTP server ended, including failures before its own logging is configured.</summary>
internal static class ServerFailureLog
{
    /// <summary>Writes the failure to the daily server log without hiding the original error.</summary>
    internal static void Write(Exception exception, string logDirectory)
    {
        try
        {
            using var provider = new FileLoggerProvider(logDirectory);
            provider.CreateLogger(nameof(ShioriHttpServer))
                .LogError(exception, "Server ended with an error: {Reason}", exception.Message);
        }
        catch (Exception logException) when (logException is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Server log failed: {logException.Message}");
        }
    }
}
