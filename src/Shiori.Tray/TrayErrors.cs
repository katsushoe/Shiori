using System.Runtime.CompilerServices;

namespace Shiori.Tray;

internal static class TrayErrors
{
    internal static void Log(Exception exception,
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        TrayLog.Error(exception, file, line);

    internal static void Report(Exception exception,
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        Log(exception, file, line);
        MessageBox.Show(TrayText.Get(exception is TimeoutException ? "StartupTimeout" : "Error"), "Shiori",
            MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
