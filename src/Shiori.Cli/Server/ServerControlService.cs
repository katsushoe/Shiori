using System.IO.Pipes;
using Shiori.Core.Control;

namespace Shiori.Cli.Server;

/// <summary>Accepts local control requests from the same Windows user.</summary>
internal sealed class ServerControlService(string pipeName, IHostApplicationLifetime lifetime,
    ILogger<ServerControlService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                var command = new byte[1];
                await pipe.ReadExactlyAsync(command, requestTimeout.Token).ConfigureAwait(false);
                if (command[0] is not (1 or 2))
                {
                    logger.LogWarning("Rejected an unknown local control command.");
                    continue;
                }
                await pipe.WriteAsync(BitConverter.GetBytes(Environment.ProcessId), requestTimeout.Token).ConfigureAwait(false);
                await pipe.FlushAsync(requestTimeout.Token).ConfigureAwait(false);
                if (command[0] == 2)
                {
                    lifetime.StopApplication();
                    return;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException)
            {
                logger.LogWarning(exception, "Local server control request failed.");
            }
        }
    }
}
