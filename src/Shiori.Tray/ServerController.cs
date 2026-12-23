using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using Shiori.Core.Control;

namespace Shiori.Tray;

internal enum ServerState { Checking, Running, Stopped, Error }

internal sealed record ServerStatus(ServerState State, bool CanStop);

/// <summary>Thrown before any process is launched when the health check cannot tell whether a server is running.</summary>
internal sealed class ServerStateUnknownException()
    : InvalidOperationException("Server health must be resolved before starting another process.");

/// <summary>Thrown when the launched server process ends before it becomes healthy; the server log holds the reason.</summary>
internal sealed class ServerExitedException(int exitCode)
    : InvalidOperationException($"Server exited with code {exitCode}.");

internal sealed class ServerController(string binaryDirectory, int port) : IDisposable
{
    private readonly HttpClient _http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(5),
    };
    private readonly string _pipeName = ServerControl.GetPipeName(Shiori.Cli.InstallationLayout.GetInstallRoot(binaryDirectory), port);

    internal async Task<ServerStatus> ProbeAsync(CancellationToken cancellationToken)
    {
        var canStop = false;
        try
        {
            _ = await ServerControl.SendAsync(_pipeName, false, cancellationToken).ConfigureAwait(false);
            canStop = true;
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Missing control pipes are expected for stopped servers and older installations.
        }
        try
        {
            using var response = await _http.GetAsync($"http://127.0.0.1:{port}/health", cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return new ServerStatus(document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("status", out var status) &&
                status.ValueKind == JsonValueKind.String && status.GetString() == "ok"
                    ? ServerState.Running : ServerState.Error, canStop);
        }
        catch (HttpRequestException exception) when (!canStop && exception.InnerException is SocketException socket &&
            socket.SocketErrorCode == SocketError.ConnectionRefused)
        {
            return new ServerStatus(ServerState.Stopped, false);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TrayErrors.Log(exception);
            return new ServerStatus(ServerState.Error, canStop);
        }
    }

    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        var status = await ProbeAsync(cancellationToken).ConfigureAwait(false);
        if (status.State == ServerState.Running)
        {
            return;
        }
        if (status.State != ServerState.Stopped)
        {
            throw new ServerStateUnknownException();
        }
        var start = new ProcessStartInfo(Path.Combine(binaryDirectory, "shiori.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = binaryDirectory,
        };
        start.ArgumentList.Add("serve");
        start.ArgumentList.Add("--port");
        start.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Server process did not start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        try
        {
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (process.HasExited)
                {
                    throw new ServerExitedException(process.ExitCode);
                }
                if ((await ProbeAsync(timeout.Token).ConfigureAwait(false)).State == ServerState.Running)
                {
                    return;
                }
                await Task.Delay(250, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Server startup did not complete within 120 seconds.", exception);
        }
    }

    internal async Task StopAsync(CancellationToken cancellationToken)
    {
        var processId = await ServerControl.SendAsync(_pipeName, false, cancellationToken).ConfigureAwait(false);
        Process process;
        try
        {
            process = Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            return; // The server already exited after the status response.
        }
        using (process)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            _ = await ServerControl.SendAsync(_pipeName, true, timeout.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
    }

    public void Dispose() => _http.Dispose();
}
