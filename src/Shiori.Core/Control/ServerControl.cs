using System.Globalization;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace Shiori.Core.Control;

/// <summary>Defines the local, current-user server control protocol.</summary>
public static class ServerControl
{
    /// <summary>Gets a pipe name scoped to the installation, user and HTTP port.</summary>
    public static string GetPipeName(string installRoot, int port)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installRoot);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        var identity = Path.GetFullPath(installRoot).TrimEnd(Path.DirectorySeparatorChar);
        if (OperatingSystem.IsWindows())
        {
            identity = identity.ToUpperInvariant();
        }
        identity += $"|{Environment.UserDomainName}|{Environment.UserName}|{port.ToString(CultureInfo.InvariantCulture)}";
        return "shiori-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];
    }

    /// <summary>Sends a status or graceful stop request with a bounded timeout.</summary>
    public static async Task<int> SendAsync(string pipeName, bool stop, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
        await pipe.WriteAsync(new byte[] { stop ? (byte)2 : (byte)1 }, timeout.Token).ConfigureAwait(false);
        var response = new byte[sizeof(int)];
        await pipe.ReadExactlyAsync(response, timeout.Token).ConfigureAwait(false);
        var processId = BitConverter.ToInt32(response);
        return processId > 0 ? processId : throw new InvalidDataException("Invalid server control response.");
    }
}
