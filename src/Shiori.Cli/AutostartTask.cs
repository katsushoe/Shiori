using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace Shiori.Cli;

/// <summary>Manages the current user's Task Scheduler entry that starts the tray at sign-in.</summary>
/// <remarks>
/// The Task Scheduler service starts the tray, so sign-in works even when Explorer fails
/// before it processes the Run registry key.
/// </remarks>
[SupportedOSPlatform("windows")]
internal static class AutostartTask
{
    private const string TrayFileName = "Shiori.Tray.exe";
    private static readonly XNamespace Schema = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Gets the task name. Task names are shared by all users of the computer, so it contains the user's SID.</summary>
    internal static string GetTaskName(string userSid) => $"Shiori Tray {userSid}";

    /// <summary>Gets the SID of the current user.</summary>
    internal static string GetCurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new InvalidOperationException("The current user has no SID.");
    }

    /// <summary>Registers the task, replacing an existing one.</summary>
    internal static async Task EnableAsync(string? baseDirectory = null)
    {
        var trayPath = Path.Combine(Path.GetFullPath(baseDirectory ?? AppContext.BaseDirectory), TrayFileName);
        if (!File.Exists(trayPath))
        {
            throw new FileNotFoundException($"The tray application was not found: {trayPath}", trayPath);
        }
        var userSid = GetCurrentUserSid();
        var definitionPath = Path.Combine(Path.GetTempPath(), $"shiori-autostart-{Guid.NewGuid():N}.xml");
        try
        {
            // schtasks reads task definitions as UTF-16.
            await File.WriteAllTextAsync(definitionPath, CreateDefinition(trayPath, userSid), Encoding.Unicode)
                .ConfigureAwait(false);
            var (exitCode, error) = await RunAsync("/Create", "/TN", GetTaskName(userSid), "/XML", definitionPath, "/F")
                .ConfigureAwait(false);
            if (exitCode != 0)
            {
                throw new InvalidOperationException($"The autostart task could not be registered: {error}");
            }
        }
        finally
        {
            File.Delete(definitionPath);
        }
    }

    /// <summary>Removes the task. Returns false when it was not registered.</summary>
    internal static async Task<bool> DisableAsync()
    {
        if (!await IsEnabledAsync().ConfigureAwait(false))
        {
            return false;
        }
        var (exitCode, error) = await RunAsync("/Delete", "/TN", GetTaskName(GetCurrentUserSid()), "/F")
            .ConfigureAwait(false);
        return exitCode == 0
            ? true
            : throw new InvalidOperationException($"The autostart task could not be removed: {error}");
    }

    /// <summary>Reports whether the task is registered.</summary>
    internal static async Task<bool> IsEnabledAsync()
    {
        var (exitCode, _) = await RunAsync("/Query", "/TN", GetTaskName(GetCurrentUserSid())).ConfigureAwait(false);
        return exitCode == 0;
    }

    /// <summary>Creates the task definition for one user.</summary>
    internal static string CreateDefinition(string trayPath, string userSid)
    {
        var document = new XDocument(
            new XElement(Schema + "Task", new XAttribute("version", "1.2"),
                new XElement(Schema + "RegistrationInfo",
                    new XElement(Schema + "Description", "Starts the Shiori tray application when the user signs in.")),
                new XElement(Schema + "Triggers",
                    new XElement(Schema + "LogonTrigger",
                        new XElement(Schema + "Enabled", true),
                        new XElement(Schema + "UserId", userSid))),
                new XElement(Schema + "Principals",
                    new XElement(Schema + "Principal", new XAttribute("id", "Author"),
                        new XElement(Schema + "UserId", userSid),
                        new XElement(Schema + "LogonType", "InteractiveToken"),
                        new XElement(Schema + "RunLevel", "LeastPrivilege"))),
                new XElement(Schema + "Settings",
                    new XElement(Schema + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(Schema + "DisallowStartIfOnBatteries", false),
                    new XElement(Schema + "StopIfGoingOnBatteries", false),
                    new XElement(Schema + "IdleSettings",
                        new XElement(Schema + "StopOnIdleEnd", false),
                        new XElement(Schema + "RestartOnIdle", false)),
                    // No time limit: the tray runs until the user signs out.
                    new XElement(Schema + "ExecutionTimeLimit", "PT0S"),
                    // The default (7) would run the tray and the server it starts below normal priority.
                    new XElement(Schema + "Priority", 5)),
                new XElement(Schema + "Actions", new XAttribute("Context", "Author"),
                    new XElement(Schema + "Exec",
                        new XElement(Schema + "Command", trayPath),
                        new XElement(Schema + "WorkingDirectory", Path.GetDirectoryName(trayPath))))));
        return document.ToString();
    }

    private static async Task<(int ExitCode, string Error)> RunAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Task Scheduler could not be started.");
        using var timeout = new CancellationTokenSource(CommandTimeout);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await output.ConfigureAwait(false);
            return (process.ExitCode, (await error.ConfigureAwait(false)).Trim());
        }
        catch (OperationCanceledException exception)
        {
            process.Kill();
            throw new TimeoutException("Task Scheduler did not respond in time.", exception);
        }
    }
}
