using Microsoft.Data.Sqlite;
using Shiori.Cli;
using Xunit;

namespace Shiori.Core.Tests;

public sealed class WorkspaceIndexOverviewTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), $"shiori-overview-{Guid.NewGuid():N}");

    [Fact]
    public async Task ListAsync_WithoutDatabase_ReturnsEmptyWithoutCreatingIt()
    {
        var workspaces = await WorkspaceIndexOverview.ListAsync(_dataRoot, Now, CancellationToken.None);

        Assert.Empty(workspaces);
        Assert.False(File.Exists(Path.Combine(_dataRoot, "shiori.db")));
    }

    [Fact]
    public async Task ListAsync_ReportsEachRegisteredRootAndState()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The build lock is read with Windows byte-range locks.
        }
        var registry = new WorkspaceRegistry(_dataRoot);
        _ = await registry.ListAsync(CancellationToken.None);
        await ExecuteAsync(registry.DatabasePath,
            """
            INSERT INTO Workspaces (id, path, name, created_at, updated_at) VALUES
                ('e', 'e:/', 'e:/', 'now', 'now'),
                ('f', 'f:/', 'f:/', 'now', 'now'),
                ('g', 'g:/work', 'work', 'now', 'now');
            INSERT INTO index_state_v2
                (workspace_id, active_generation, index_version, status,
                 staging_generation, staging_total_directories, staging_completed_directories) VALUES
                ('e', 'old', 3, 'indexing', 'next', 200, 50),
                ('f', 'current', 2, 'ready', NULL, NULL, 0),
                ('g', NULL, 0, 'not_indexed', NULL, NULL, 0);
            INSERT INTO index_directory_progress (workspace_id, generation_id, relative_path, completed_at)
                VALUES ('e', 'next', 'src', '2026-11-26T23:59:00.000Z');
            """);
        var lockPath = IndexBuildLock.GetPath(_dataRoot, "e");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        IReadOnlyList<WorkspaceIndexSummary> running;
        using (var held = new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            held.Lock(0, long.MaxValue);
            running = await WorkspaceIndexOverview.ListAsync(_dataRoot, Now, CancellationToken.None);
        }

        var released = await WorkspaceIndexOverview.ListAsync(_dataRoot, Now, CancellationToken.None);

        Assert.Equal(
            [
                new WorkspaceIndexSummary("e:/", WorkspaceIndexState.Rebuilding, 25),
                new WorkspaceIndexSummary("f:/", WorkspaceIndexState.Ready, null),
                new WorkspaceIndexSummary("g:/work", WorkspaceIndexState.NotIndexed, null),
            ],
            running);
        // Recent progress no longer matters once the build lock shows no running build.
        Assert.Equal(new WorkspaceIndexSummary("e:/", WorkspaceIndexState.Interrupted, 25), released[0]);
    }

    [Fact]
    public void IndexBuildLock_WithoutLockFile_IsNotHeld() =>
        Assert.Equal(false, IndexBuildLock.IsHeld(_dataRoot, "missing"));

    [Theory]
    [InlineData(true, 1, 3)]
    [InlineData(false, 1, 2)]
    [InlineData(true, 11, 4)]
    [InlineData(false, 11, 4)]
    public void Summarize_IndexingState_DependsOnActiveIndexAndRecentProgress(
        bool hasActiveIndex,
        int minutesSinceProgress,
        int expected)
    {
        var summary = WorkspaceIndexOverview.Summarize(
            "e:/", "indexing", hasActiveIndex, 3, 1, Now.AddMinutes(-minutesSinceProgress), Now);

        Assert.Equal(new WorkspaceIndexSummary("e:/", (WorkspaceIndexState)expected, 33), summary);
    }

    [Fact]
    public void Summarize_JustStartedBuild_IsNotInterrupted()
    {
        var summary = WorkspaceIndexOverview.Summarize("e:/", "indexing", false, 10, 0, null, Now);

        Assert.Equal(new WorkspaceIndexSummary("e:/", WorkspaceIndexState.Building, 0), summary);
    }

    [Theory]
    [InlineData("e:/", "E:")]
    [InlineData("E:\\", "E:")]
    [InlineData("f:/Workspace/Projects/", "f:\\Workspace\\Projects")]
    [InlineData("//server/share", "\\\\server\\share")]
    public void FormatRoot_ShowsDriveLetterOrPath(string path, string expected) =>
        Assert.Equal(expected, WorkspaceIndexOverview.FormatRoot(path));

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
        {
            Directory.Delete(_dataRoot, recursive: true);
        }
    }

    private static async Task ExecuteAsync(string databasePath, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        await connection.OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
