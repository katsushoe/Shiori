using System.Runtime.Versioning;
using System.Xml.Linq;
using Shiori.Cli;
using Xunit;

namespace Shiori.Core.Tests;

[SupportedOSPlatform("windows")]
public sealed class AutostartTaskTests
{
    private const string UserSid = "S-1-5-21-1-2-3-1001";
    private static readonly XNamespace Schema = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    [Fact]
    public void CreateDefinition_WhenPathNeedsEscaping_StartsTrayAtUserSignIn()
    {
        var trayPath = Path.Combine(Path.GetTempPath(), "A & B", "bin", "Shiori.Tray.exe");

        var task = XDocument.Parse(AutostartTask.CreateDefinition(trayPath, UserSid)).Root!;

        Assert.Equal(UserSid, task.Element(Schema + "Triggers")!.Element(Schema + "LogonTrigger")!
            .Element(Schema + "UserId")!.Value);
        var principal = task.Element(Schema + "Principals")!.Element(Schema + "Principal")!;
        Assert.Equal(UserSid, principal.Element(Schema + "UserId")!.Value);
        Assert.Equal("InteractiveToken", principal.Element(Schema + "LogonType")!.Value);
        Assert.Equal("LeastPrivilege", principal.Element(Schema + "RunLevel")!.Value);
        var action = task.Element(Schema + "Actions")!.Element(Schema + "Exec")!;
        Assert.Equal(trayPath, action.Element(Schema + "Command")!.Value);
        Assert.Equal(Path.GetDirectoryName(trayPath), action.Element(Schema + "WorkingDirectory")!.Value);
    }

    [Theory]
    [InlineData("ExecutionTimeLimit", "PT0S")]
    [InlineData("DisallowStartIfOnBatteries", "false")]
    [InlineData("StopIfGoingOnBatteries", "false")]
    [InlineData("MultipleInstancesPolicy", "IgnoreNew")]
    [InlineData("Priority", "5")]
    public void CreateDefinition_WhenCreated_KeepsTrayRunning(string setting, string expected)
    {
        var task = XDocument.Parse(AutostartTask.CreateDefinition("Shiori.Tray.exe", UserSid)).Root!;

        Assert.Equal(expected, task.Element(Schema + "Settings")!.Element(Schema + setting)!.Value);
    }

    [Fact]
    public void GetTaskName_WhenUsersDiffer_ReturnsDifferentNames() =>
        Assert.NotEqual(AutostartTask.GetTaskName(UserSid), AutostartTask.GetTaskName("S-1-5-21-1-2-3-1002"));

    [Fact]
    public async Task EnableAsync_WhenTrayIsMissing_ThrowsBeforeRegistering()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

        await Assert.ThrowsAsync<FileNotFoundException>(() => AutostartTask.EnableAsync(directory));
    }
}
