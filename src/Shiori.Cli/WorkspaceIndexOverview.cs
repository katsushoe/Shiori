using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Shiori.Cli;

/// <summary>Index state of a registered workspace, as shown in the tray.</summary>
internal enum WorkspaceIndexState
{
    Ready,
    NotIndexed,
    Building,
    Rebuilding,
    Interrupted,
}

/// <summary>One registered workspace root and its index state.</summary>
internal sealed record WorkspaceIndexSummary(
    string Path,
    WorkspaceIndexState State,
    int? ProgressPercent);

/// <summary>
/// Reads registered workspaces and their index state without changing the database, so it
/// can run while an index build holds the write lock.
/// </summary>
internal static class WorkspaceIndexOverview
{
    /// <summary>A build whose last directory completed longer ago than this is shown as interrupted.</summary>
    internal static readonly TimeSpan StaleBuildThreshold = TimeSpan.FromMinutes(10);

    internal static async Task<IReadOnlyList<WorkspaceIndexSummary>> ListAsync(
        string? dataRoot = null,
        DateTimeOffset? now = null,
        CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(dataRoot ?? WorkspaceRegistry.GetDataRoot());
        var databasePath = Path.Combine(root, "shiori.db");
        if (!File.Exists(databasePath))
        {
            return [];
        }

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 5,
        }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT workspace.path,
                   state.status,
                   state.active_generation,
                   state.staging_total_directories,
                   state.staging_completed_directories,
                   (SELECT max(progress.completed_at)
                    FROM index_directory_progress AS progress
                    WHERE progress.workspace_id = workspace.id
                      AND progress.generation_id = state.staging_generation),
                   workspace.id
            FROM Workspaces AS workspace
            LEFT JOIN index_state_v2 AS state ON state.workspace_id = workspace.id
            ORDER BY workspace.path COLLATE NOCASE;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var current = now ?? DateTimeOffset.UtcNow;
        var workspaces = new List<WorkspaceIndexSummary>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var status = reader.IsDBNull(1) ? null : reader.GetString(1);
            var hasActiveIndex = !reader.IsDBNull(2);
            long? total = reader.IsDBNull(3) ? null : reader.GetInt64(3);
            long? completed = reader.IsDBNull(4) ? null : reader.GetInt64(4);
            DateTimeOffset? lastProgress = reader.IsDBNull(5)
                ? null
                : DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            var buildRunning = status == "indexing" ? IndexBuildLock.IsHeld(root, reader.GetString(6)) : false;
            workspaces.Add(Summarize(
                reader.GetString(0), status, hasActiveIndex, total, completed, lastProgress, current, buildRunning));
        }

        return workspaces;
    }

    internal static WorkspaceIndexSummary Summarize(
        string path,
        string? status,
        bool hasActiveIndex,
        long? totalDirectories,
        long? completedDirectories,
        DateTimeOffset? lastProgressAt,
        DateTimeOffset now,
        bool? buildRunning = null)
    {
        if (status != "indexing")
        {
            return new WorkspaceIndexSummary(
                path,
                hasActiveIndex ? WorkspaceIndexState.Ready : WorkspaceIndexState.NotIndexed,
                null);
        }

        int? percent = totalDirectories is > 0
            ? (int)Math.Clamp((completedDirectories ?? 0) * 100 / totalDirectories.Value, 0, 100)
            : null;
        // The engine's build lock tells directly whether a build runs. Where it cannot be read,
        // progress rows written recently mean a build runs; a build without any completed
        // directory has just started.
        var stale = buildRunning is { } running
            ? !running
            : lastProgressAt is not null && now - lastProgressAt.Value > StaleBuildThreshold;
        var state = stale
            ? WorkspaceIndexState.Interrupted
            : hasActiveIndex ? WorkspaceIndexState.Rebuilding : WorkspaceIndexState.Building;
        return new WorkspaceIndexSummary(path, state, percent);
    }

    /// <summary>Formats a stored workspace path for display, such as <c>e:/</c> as <c>E:</c>.</summary>
    internal static string FormatRoot(string path)
    {
        var display = path.Replace('/', '\\');
        if (display.Length is 2 or 3 && char.IsAsciiLetter(display[0]) && display[1] == ':' &&
            (display.Length == 2 || display[2] == '\\'))
        {
            return $"{char.ToUpperInvariant(display[0])}:";
        }
        return display.Length > 3 ? display.TrimEnd('\\') : display;
    }
}
