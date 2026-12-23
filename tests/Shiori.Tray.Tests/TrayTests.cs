using System.Drawing;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Shiori.Tray;
using Xunit;

namespace Shiori.Tray.Tests;

public sealed class TrayTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("abc")]
    public void ParsePort_InvalidPort_RejectsArguments(string value) =>
        Assert.Throws<ArgumentException>(() => TrayArguments.ParsePort(["--port", value]));

    [Fact]
    public void ParsePort_EmptyArguments_UsesMcpDefault() => Assert.Equal(39473, TrayArguments.ParsePort([]));

    [Fact]
    public void ParsePort_CustomPort_AcceptsValue() => Assert.Equal(42000, TrayArguments.ParsePort(["--port", "42000"]));

    [Theory]
    [InlineData("en-US", "MCP server")]
    [InlineData("ja-JP", "MCPサーバー")]
    public void Resources_ConfiguredLanguage_ProvidesAllMenuStrings(string language, string expected)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            Assert.Equal(expected, TrayText.Get("Server"));
            foreach (var key in new[] { "Refresh", "Start", "Stop", "Config", "Logs", "Exit", "Running",
                "Stopped", "Checking", "ErrorState", "Error", "StartupTimeout", "ConfirmStart", "ConfirmStop", "Unmanaged",
                "Indexes", "IndexNone", "IndexUnavailable", "IndexNotIndexed", "IndexBuilding", "IndexRebuilding",
                "IndexInterrupted", "IndexItem" })
            {
                Assert.False(string.IsNullOrWhiteSpace(TrayText.Get(key)));
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Theory]
    [InlineData("ja-JP", 3, 45, "E:（インデックス再構築中 45%）")]
    [InlineData("ja-JP", 0, null, "F:")]
    [InlineData("ja-JP", 2, 0, "E:（インデックス作成中 0%）")]
    [InlineData("ja-JP", 4, 30, "E:（インデックス作成中断 30%）")]
    [InlineData("ja-JP", 1, null, "E:（未作成）")]
    [InlineData("en-US", 3, 45, "E: (rebuilding index 45%)")]
    public void FormatIndexLabel_ShowsRootAndState(string language, int state, int? percent, string expected)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            var root = expected.StartsWith('F') ? "f:/" : "e:/";
            var label = TrayContext.FormatIndexLabel(
                new Shiori.Cli.WorkspaceIndexSummary(root, (Shiori.Cli.WorkspaceIndexState)state, percent));
            Assert.Equal(expected, label);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Theory]
    [InlineData(1, 40, 190, 70)]
    [InlineData(2, 150, 150, 150)]
    [InlineData(0, 240, 170, 30)]
    [InlineData(3, 215, 50, 45)]
    public void Lamp_ServerState_ShowsDistinctColor(int state, int red, int green, int blue)
    {
        using var lamp = TrayContext.CreateLamp((ServerState)state);
        var color = lamp.GetPixel(10, 6);
        Assert.Equal((red, green, blue), ((int)color.R, (int)color.G, (int)color.B));
    }

    [Fact]
    public async Task Probe_ClosedPort_ReportsStopped()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var controller = new ServerController(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "bin"), port);
        var result = await controller.ProbeAsync(CancellationToken.None);
        Assert.Equal(ServerState.Stopped, result.State);
        Assert.False(result.CanStop);
    }

    [Theory]
    [InlineData("{\"status\":\"ok\"}", true)]
    [InlineData("{\"status\":\"broken\"}", false)]
    [InlineData("not json", false)]
    [InlineData("[]", false)]
    public async Task Probe_HttpResponse_ValidatesHealthWithoutEnablingLegacyStop(string body, bool healthy)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var responder = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = client.GetStream();
            var buffer = new byte[4096];
            _ = await stream.ReadAsync(buffer, timeout.Token);
            var bytes = Encoding.UTF8.GetBytes(body);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), timeout.Token);
            await stream.WriteAsync(bytes, timeout.Token);
        }, timeout.Token);
        using var controller = new ServerController(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "bin"), port);
        var result = await controller.ProbeAsync(timeout.Token);
        await responder;
        Assert.Equal(healthy ? ServerState.Running : ServerState.Error, result.State);
        Assert.False(result.CanStop);
    }

    [Theory]
    [InlineData(1, 3, false, 1)]
    [InlineData(1, 3, true, 3)]
    [InlineData(3, 3, true, 3)]
    [InlineData(2, 3, false, 3)]
    [InlineData(null, 3, false, 3)]
    [InlineData(1, 2, false, 2)]
    [InlineData(3, 1, true, 1)]
    public void SelectDisplayState_ProbeResult_HidesOnlyFirstFailureWhileRunning(
        int? shown, int probed, bool failedBefore, int expected) =>
        Assert.Equal((ServerState)expected,
            TrayContext.SelectDisplayState((ServerState?)shown, (ServerState)probed, failedBefore));

    [Theory]
    [InlineData(true, 2, false, 1)]
    [InlineData(true, 1, false, 2)]
    [InlineData(true, 3, false, 3)]
    [InlineData(true, 0, false, 3)]
    [InlineData(false, 2, false, 0)]
    [InlineData(false, 3, false, 0)]
    [InlineData(true, 2, true, 4)]
    [InlineData(true, 1, true, 2)]
    [InlineData(true, 3, true, 3)]
    [InlineData(false, 2, true, 0)]
    public void SelectStartupAction_StartupCheck_StartsOnlyConfirmedStoppedServer(
        bool pending, int probed, bool waiting, int expected) =>
        Assert.Equal((TrayContext.StartupAction)expected,
            TrayContext.SelectStartupAction(pending, (ServerState)probed, waiting));

    [Theory]
    [InlineData(1, 10)]
    [InlineData(2, 20)]
    [InlineData(3, 40)]
    [InlineData(4, 60)]
    [InlineData(5, 60)]
    [InlineData(6, null)]
    public void GetStartRetryDelay_FailureCount_StopsAfterLimitedAttempts(int failures, int? expectedSeconds) =>
        Assert.Equal(expectedSeconds, (int?)TrayContext.GetStartRetryDelay(failures)?.TotalSeconds);

    [Fact]
    public void Format_LogLine_UsesServerLogLayout()
    {
        var time = new DateTimeOffset(2026, 12, 3, 8, 19, 19, 123, TimeSpan.FromHours(9));

        var line = TrayLog.Format(time, "I", "Tray started.", @"C:\src\Shiori.Tray\Program.cs", 42);

        Assert.Equal("2026-12-03T08:19:19.123+09:00 [I] [Tray] Tray started. Program.cs（42）", line);
    }

    [Fact]
    public void DescribeTransition_FirstState_ReportsState() =>
        Assert.Equal("Server state: Running.", TrayLog.DescribeTransition(null, ServerState.Running));

    [Fact]
    public void DescribeTransition_StateChanged_ReportsBothStates() =>
        Assert.Equal("Server state changed: Running -> Stopped.",
            TrayLog.DescribeTransition(ServerState.Running, ServerState.Stopped));

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 0)]
    [InlineData(null, 0)]
    public void DescribeTransition_UnchangedOrChecking_ReturnsNull(int? previous, int current) =>
        Assert.Null(TrayLog.DescribeTransition((ServerState?)previous, (ServerState)current));

    [Theory]
    [InlineData(1, 40, 190, 70)]
    [InlineData(2, 150, 150, 150)]
    [InlineData(0, 240, 170, 30)]
    [InlineData(3, 215, 50, 45)]
    public void DrawWithLamp_ServerState_DrawsLampInLowerRightCorner(int state, int red, int green, int blue)
    {
        // 32 px gives a ring wider than the anti-aliased edge, so (24, 17) is solid white.
        using var application = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(application))
        {
            graphics.Clear(Color.Blue);
        }

        using var image = TrayIcons.DrawWithLamp(application, new Size(32, 32),
            TrayIcons.LampColor((ServerState)state));

        var center = image.GetPixel(24, 24);
        Assert.Equal((red, green, blue), ((int)center.R, (int)center.G, (int)center.B));
        Assert.Equal(Color.Blue.ToArgb(), image.GetPixel(4, 4).ToArgb());
        var ring = image.GetPixel(24, 17);
        Assert.Equal((255, 255, 255), ((int)ring.R, (int)ring.G, (int)ring.B));
    }

    [Theory]
    [InlineData(10, 7f)]
    [InlineData(16, 8f)]
    [InlineData(24, 12f)]
    [InlineData(32, 16f)]
    public void LampDiameter_IconWidth_IsHalfWidthAndAtLeastSevenPixels(int width, float expected) =>
        Assert.Equal(expected, TrayIcons.LampDiameter(new Size(width, width)));

    [Fact]
    public void Create_EmbeddedApplicationIcon_ReturnsIconOfRequestedSize()
    {
        using var application = TrayIcons.LoadApplicationImage();

        using var icon = TrayIcons.Create(application, new Size(24, 24), ServerState.Running);

        Assert.Equal(new Size(24, 24), icon.Size);
    }
}
