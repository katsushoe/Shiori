using System.IO.Pipelines;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Shiori.Cli;
using Shiori.Cli.Server;
using Xunit;

namespace Shiori.Core.Tests;

public sealed class ToolUsageTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), $"shiori-usage-{Guid.NewGuid():N}");

    [Fact]
    public async Task GetReportAsync_AggregatesCallsPerTool()
    {
        var store = new ToolUsageStore(_dataRoot);
        await store.AddAsync(
            [
                Usage("search_files", Now.AddMinutes(-3), 10, ToolUsageOutcome.Success),
                Usage("search_files", Now.AddMinutes(-2), 30, ToolUsageOutcome.Error),
                Usage("search_files", Now.AddMinutes(-1), 20, ToolUsageOutcome.Cancelled),
                Usage("index_status", Now, 5, ToolUsageOutcome.Success),
            ],
            CancellationToken.None);

        var report = await store.GetReportAsync(cancellationToken: CancellationToken.None);

        Assert.Null(report.Since);
        Assert.Equal(4, report.TotalCalls);
        Assert.Equal(
            [
                new ToolUsageStatistics("search_files", 3, 1, 1, 20, 30, 30, Now.AddMinutes(-3), Now.AddMinutes(-1)),
                new ToolUsageStatistics("index_status", 1, 0, 0, 5, 5, 5, Now, Now),
            ],
            report.Tools);
    }

    [Fact]
    public async Task GetReportAsync_WithSince_ExcludesOlderCalls()
    {
        var store = new ToolUsageStore(_dataRoot);
        await store.AddAsync(
            [
                Usage("search_files", Now.AddDays(-8), 10, ToolUsageOutcome.Success),
                Usage("search_files", Now.AddDays(-1), 40, ToolUsageOutcome.Success),
            ],
            CancellationToken.None);

        var report = await store.GetReportAsync(Now.AddDays(-7), CancellationToken.None);

        Assert.Equal(1, report.TotalCalls);
        Assert.Equal(40, Assert.Single(report.Tools).AverageMilliseconds);
    }

    [Fact]
    public async Task GetReportAsync_WithNoCalls_ReturnsEmptyReportAndKeepsSchemaVersion()
    {
        var registry = new WorkspaceRegistry(_dataRoot);
        _ = await registry.ListAsync(CancellationToken.None);

        var report = await new ToolUsageStore(_dataRoot).GetReportAsync(cancellationToken: CancellationToken.None);

        Assert.Equal(0, report.TotalCalls);
        Assert.Empty(report.Tools);
        await using var connection = new SqliteConnection($"Data Source={registry.DatabasePath};Pooling=False");
        await connection.OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        Assert.Equal(5L, await command.ExecuteScalarAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(0.95, 19)]
    [InlineData(0.5, 10)]
    [InlineData(1.0, 20)]
    public void Percentile_UsesNearestRank(double percentile, double expected)
    {
        var values = Enumerable.Range(1, 20).Select(value => (double)value).ToArray();

        Assert.Equal(expected, ToolUsageStore.Percentile(values, percentile));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3651)]
    public void GetUsageSince_OutOfRange_Throws(int days)
    {
        Assert.Throws<McpException>(() => ShioriTools.GetUsageSince(days, Now));
    }

    [Fact]
    public void GetUsageSince_ReturnsStartOfPeriod()
    {
        Assert.Null(ShioriTools.GetUsageSince(null, Now));
        Assert.Equal(Now.AddDays(-7), ShioriTools.GetUsageSince(7, Now));
    }

    [Fact]
    public async Task Filter_RecordsSuccessfulAndFailedToolCallsWithClient()
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(new ToolUsageStore(_dataRoot));
        builder.Services.AddSingleton<ToolUsageRecorder>();
        builder.Services.AddHostedService(services => services.GetRequiredService<ToolUsageRecorder>());
        builder.Services.AddMcpServer()
            .WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream())
            .WithRequestFilters(filters => filters.AddCallToolFilter(ToolUsageRecorder.Filter))
            .WithTools(
            [
                McpServerTool.Create(() => "ok", new McpServerToolCreateOptions { Name = "ok_tool" }),
                McpServerTool.Create(
                    new Func<string>(() => throw new InvalidOperationException("failed")),
                    new McpServerToolCreateOptions { Name = "failing_tool" }),
            ]);
        using var host = builder.Build();
        await host.StartAsync(CancellationToken.None);

        await using (var client = await McpClient.CreateAsync(
            new StreamClientTransport(
                clientToServer.Writer.AsStream(),
                serverToClient.Reader.AsStream(),
                NullLoggerFactory.Instance),
            new McpClientOptions { ClientInfo = new Implementation { Name = "test-client", Version = "1.2.3" } },
            cancellationToken: CancellationToken.None))
        {
            var success = await client.CallToolAsync("ok_tool", cancellationToken: CancellationToken.None);
            var failure = await client.CallToolAsync("failing_tool", cancellationToken: CancellationToken.None);
            Assert.NotEqual(true, success.IsError);
            Assert.True(failure.IsError);
        }

        await host.StopAsync(CancellationToken.None);

        var report = await new ToolUsageStore(_dataRoot).GetReportAsync(cancellationToken: CancellationToken.None);
        Assert.Equal(2, report.TotalCalls);
        Assert.Equal(0, report.Tools.Single(tool => tool.Tool == "ok_tool").Errors);
        Assert.Equal(1, report.Tools.Single(tool => tool.Tool == "failing_tool").Errors);
        await using var connection = new SqliteConnection(
            $"Data Source={Path.Combine(_dataRoot, "shiori.db")};Pooling=False");
        await connection.OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT count(*) FROM tool_usage_events WHERE client_name = 'test-client' AND client_version = '1.2.3';";
        Assert.Equal(2L, await command.ExecuteScalarAsync(CancellationToken.None));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
        {
            Directory.Delete(_dataRoot, recursive: true);
        }
    }

    private static ToolUsageEvent Usage(string tool, DateTimeOffset startedAt, double elapsed, string outcome) =>
        new(tool, startedAt, elapsed, outcome, "client", "1.0");
}
