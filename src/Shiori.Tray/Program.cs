using Shiori.Cli;

namespace Shiori.Tray;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, eventArgs) => TrayErrors.Report(eventArgs.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
            TrayErrors.Report(eventArgs.ExceptionObject as Exception ?? new Exception("Unhandled exception."));
        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            TrayErrors.Report(eventArgs.Exception);
            eventArgs.SetObserved();
        };
        try
        {
            ApplicationCulture.Apply();
            var port = TrayArguments.ParsePort(args);
            using var mutex = new Mutex(true, @"Local\" + Shiori.Core.Control.ServerControl.GetPipeName(
                InstallationLayout.GetInstallRoot(), port) + "-tray", out var firstInstance);
            if (!firstInstance)
            {
                TrayLog.Info(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"Another tray is already running for port {port}; process {Environment.ProcessId} exits."));
                return 0;
            }
            TrayLog.Info(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"Tray started: version {typeof(Program).Assembly.GetName().Version}, process {Environment.ProcessId}, port {port}, system uptime {Environment.TickCount64 / 1000} s."));
            var exitReason = "an unexpected error ended the tray";
            try
            {
                ApplicationConfiguration.Initialize();
                using var context = new TrayContext(port);
                Application.Run(context);
                exitReason = context.ExitReason;
            }
            finally
            {
                mutex.ReleaseMutex();
                TrayLog.Info($"Tray exited: {exitReason}.");
            }
            return 0;
        }
        catch (Exception exception)
        {
            TrayErrors.Report(exception);
            return 1;
        }
    }
}
