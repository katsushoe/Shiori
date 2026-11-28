using System.Diagnostics;
using System.Threading.Channels;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Shiori.Core.Logging;

namespace Shiori.Cli.Server;

/// <summary>
/// Logs every MCP tool call and saves it to the database in the background, so a busy
/// index writer never delays a tool response.
/// </summary>
internal sealed class ToolUsageRecorder(ToolUsageStore store, ILogger<ToolUsageRecorder> logger) : BackgroundService
{
    private const int MaxPendingEvents = 10_000;
    private const int MaxBatchSize = 200;

    private readonly Channel<ToolUsageEvent> _pending = Channel.CreateBounded<ToolUsageEvent>(
        new BoundedChannelOptions(MaxPendingEvents)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });

    /// <summary>Wraps the call-tool pipeline to measure and record each call.</summary>
    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, cancellationToken) =>
        {
            var recorder = context.Services?.GetService<ToolUsageRecorder>();
            if (recorder is null)
            {
                return await next(context, cancellationToken).ConfigureAwait(false);
            }

            var tool = context.Params?.Name ?? "(unknown)";
            var client = context.Server.ClientInfo;
            var startedAt = DateTimeOffset.UtcNow;
            var stopwatch = Stopwatch.StartNew();
            var outcome = ToolUsageOutcome.Error;
            try
            {
                var result = await next(context, cancellationToken).ConfigureAwait(false);
                outcome = result.IsError == true ? ToolUsageOutcome.Error : ToolUsageOutcome.Success;
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                outcome = ToolUsageOutcome.Cancelled;
                throw;
            }
            finally
            {
                stopwatch.Stop();
                recorder.Record(new ToolUsageEvent(
                    tool,
                    startedAt,
                    stopwatch.Elapsed.TotalMilliseconds,
                    outcome,
                    client?.Name,
                    client?.Version));
            }
        };

    /// <summary>Writes the call to the log and queues it for the database.</summary>
    internal void Record(ToolUsageEvent usage)
    {
        logger.LogToolCompleted(
            usage.Tool, usage.Outcome, usage.ElapsedMilliseconds, usage.ClientName, usage.ClientVersion);
        _pending.Writer.TryWrite(usage);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<ToolUsageEvent>(MaxBatchSize);
        try
        {
            while (await _pending.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
            {
                await FlushAsync(batch, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        // Save calls that completed while the server was stopping.
        _pending.Writer.TryComplete();
        await FlushAsync(batch, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task FlushAsync(List<ToolUsageEvent> batch, CancellationToken cancellationToken)
    {
        while (true)
        {
            batch.Clear();
            while (batch.Count < MaxBatchSize && _pending.Reader.TryRead(out var usage))
            {
                batch.Add(usage);
            }
            if (batch.Count == 0)
            {
                return;
            }

            try
            {
                await store.AddAsync(batch, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Statistics are best effort; a database failure must not stop the server.
                logger.LogToolUsageWriteFailed(batch.Count, exception);
            }
        }
    }
}
