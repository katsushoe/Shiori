using Shiori.Cli.Server;
using Xunit;

namespace Shiori.Core.Tests;

public sealed class ServerFailureLogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "shiori-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Write_MissingLogDirectory_CreatesErrorLineWithReason()
    {
        ServerFailureLog.Write(new InvalidOperationException("Registered workspace is unavailable: x:/"), _root);

        var line = File.ReadAllText(Assert.Single(Directory.GetFiles(_root, "shiori-*.log")));
        Assert.Contains("[E] Server ended with an error: Registered workspace is unavailable: x:/", line);
        Assert.Contains("| Exception: System.InvalidOperationException", line);
    }

    [Fact]
    public void Write_UnusableLogDirectory_DoesNotThrow()
    {
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "occupied");
        File.WriteAllText(file, string.Empty);

        Assert.Null(Record.Exception(() => ServerFailureLog.Write(new InvalidOperationException("x"), file)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
