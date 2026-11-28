using System.IO.Pipes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shiori.Cli.Server;
using Shiori.Core.Control;
using Xunit;

namespace Shiori.Core.Tests;

// The control client has a fixed 2-second deadline; running beside the CPU-heavy
// indexing tests can delay its thread-pool connect past that deadline.
[CollectionDefinition(nameof(ServerControlTests), DisableParallelization = true)]
public sealed class ServerControlTestsCollection;

[Collection(nameof(ServerControlTests))]
public sealed class ServerControlTests
{
    [Fact]
    public void PipeName_DifferentInstallationOrPort_IsIsolated()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var name = ServerControl.GetPipeName(root, 39473);
        Assert.Equal(name, ServerControl.GetPipeName(root + Path.DirectorySeparatorChar, 39473));
        Assert.NotEqual(name, ServerControl.GetPipeName(root, 39474));
        Assert.NotEqual(name, ServerControl.GetPipeName(root + "-other", 39473));
    }

    [Fact]
    public async Task LocalControl_StatusAndStop_StopsHostOnlyOnExplicitRequest()
    {
        var lifetime = new TestLifetime();
        var name = "shiori-test-" + Guid.NewGuid().ToString("N");
        using var service = new ServerControlService(name, lifetime, NullLogger<ServerControlService>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.StartAsync(timeout.Token);
        try
        {
            Assert.Equal(Environment.ProcessId, await ServerControl.SendAsync(name, false, timeout.Token));
            Assert.False(lifetime.Stopped);
            Assert.Equal(Environment.ProcessId, await ServerControl.SendAsync(name, true, timeout.Token));
            await lifetime.StopRequested.Task.WaitAsync(timeout.Token);
            Assert.True(lifetime.Stopped);
        }
        finally
        {
            await service.StopAsync(timeout.Token);
        }
    }

    [Fact]
    public async Task LocalControl_UnknownCommand_DoesNotStopHost()
    {
        var lifetime = new TestLifetime();
        var name = "shiori-test-" + Guid.NewGuid().ToString("N");
        using var service = new ServerControlService(name, lifetime, NullLogger<ServerControlService>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.StartAsync(timeout.Token);
        try
        {
            await using (var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await client.ConnectAsync(timeout.Token);
                await client.WriteAsync(new byte[] { 99 }, timeout.Token);
                var buffer = new byte[1];
                Assert.Equal(0, await client.ReadAsync(buffer, timeout.Token));
            }
            Assert.Equal(Environment.ProcessId, await ServerControl.SendAsync(name, false, timeout.Token));
            Assert.False(lifetime.Stopped);
        }
        finally
        {
            await service.StopAsync(timeout.Token);
        }
    }

    private sealed class TestLifetime : IHostApplicationLifetime
    {
        internal bool Stopped { get; private set; }
        internal TaskCompletionSource StopRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication()
        {
            Stopped = true;
            StopRequested.TrySetResult();
        }
    }
}
