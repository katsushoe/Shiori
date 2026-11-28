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
                return 0;
            }
            try
            {
                ApplicationConfiguration.Initialize();
                using var context = new TrayContext(port);
                Application.Run(context);
            }
            finally
            {
                mutex.ReleaseMutex();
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
