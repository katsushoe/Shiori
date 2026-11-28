using Shiori.Cli;

namespace Shiori.Tray;

internal static class TrayErrors
{
    internal static void Log(Exception exception)
    {
        try
        {
            var directory = InstallationLayout.GetDirectory("logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "shiori-tray.log"),
                $"{DateTimeOffset.UtcNow:O} {exception}{Environment.NewLine}");
        }
        catch (Exception logException) when (logException is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceError("Tray log failed: {0}", logException);
        }
    }

    internal static void Report(Exception exception)
    {
        Log(exception);
        MessageBox.Show(TrayText.Get(exception is TimeoutException ? "StartupTimeout" : "Error"), "Shiori",
            MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
