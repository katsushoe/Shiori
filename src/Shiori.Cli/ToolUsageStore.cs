using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Shiori.Cli;

/// <summary>Outcome of one MCP tool call.</summary>
internal static class ToolUsageOutcome
{
    internal const string Success = "success";
    internal const string Error = "error";
    internal const string Cancelled = "cancelled";
}

/// <summary>One recorded MCP tool call. Tool arguments are not stored.</summary>
internal sealed record ToolUsageEvent(
    string Tool,
    DateTimeOffset StartedAt,
    double ElapsedMilliseconds,
    string Outcome,
    string? ClientName,
    string? ClientVersion);

/// <summary>Usage statistics of one MCP tool.</summary>
internal sealed record ToolUsageStatistics(
    string Tool,
    long Calls,
    long Errors,
    long Cancelled,
    double AverageMilliseconds,
    double P95Milliseconds,
    double MaxMilliseconds,
    DateTimeOffset FirstCalledAt,
    DateTimeOffset LastCalledAt);

/// <summary>Usage statistics of every MCP tool called within the reported period.</summary>
internal sealed record ToolUsageReport(
    DateTimeOffset? Since,
    long TotalCalls,
    IReadOnlyList<ToolUsageStatistics> Tools);

/// <summary>
/// Persists MCP tool calls in the unified Shiori database. The table is independent of the
/// index schema, so it does not change <c>PRAGMA user_version</c> and older versions ignore it.
/// </summary>
internal sealed class ToolUsageStore
{
    private readonly string _databasePath;

    internal ToolUsageStore(string? dataRoot = null)
    {
        var root = Path.GetFullPath(dataRoot ?? WorkspaceRegistry.GetDataRoot());
        Directory.CreateDirectory(root);
        _databasePath = Path.Combine(root, "shiori.db");
    }

    /// <summary>Appends tool calls in one transaction.</summary>
    internal async Task AddAsync(IReadOnlyCollection<ToolUsageEvent> events, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO tool_usage_events
                (tool_name, started_at, elapsed_ms, outcome, client_name, client_version)
            VALUES ($tool, $startedAt, $elapsed, $outcome, $clientName, $clientVersion);
            """;
        var tool = command.Parameters.Add("$tool", SqliteType.Text);
        var startedAt = command.Parameters.Add("$startedAt", SqliteType.Text);
        var elapsed = command.Parameters.Add("$elapsed", SqliteType.Real);
        var outcome = command.Parameters.Add("$outcome", SqliteType.Text);
        var clientName = command.Parameters.Add("$clientName", SqliteType.Text);
        var clientVersion = command.Parameters.Add("$clientVersion", SqliteType.Text);
        foreach (var usage in events)
        {
            tool.Value = usage.Tool;
            startedAt.Value = FormatTime(usage.StartedAt);
            elapsed.Value = usage.ElapsedMilliseconds;
            outcome.Value = usage.Outcome;
            clientName.Value = (object?)usage.ClientName ?? DBNull.Value;
            clientVersion.Value = (object?)usage.ClientVersion ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Aggregates calls per tool, optionally only those started at or after <paramref name="since"/>.</summary>
    internal async Task<ToolUsageReport> GetReportAsync(
        DateTimeOffset? since = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT tool_name, started_at, elapsed_ms, outcome
            FROM tool_usage_events
            WHERE $since IS NULL OR started_at >= $since
            ORDER BY tool_name, elapsed_ms;
            """;
        command.Parameters.AddWithValue("$since", since is null ? DBNull.Value : FormatTime(since.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<(string Tool, DateTimeOffset StartedAt, double Elapsed, string Outcome)>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add((
                reader.GetString(0),
                DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
                reader.GetDouble(2),
                reader.GetString(3)));
        }

        var tools = rows
            .GroupBy(row => row.Tool, StringComparer.Ordinal)
            .Select(group =>
            {
                // Rows are ordered by elapsed time, so the percentile is read directly.
                var elapsed = group.Select(row => row.Elapsed).ToArray();
                return new ToolUsageStatistics(
                    group.Key,
                    elapsed.Length,
                    group.LongCount(row => row.Outcome == ToolUsageOutcome.Error),
                    group.LongCount(row => row.Outcome == ToolUsageOutcome.Cancelled),
                    Math.Round(elapsed.Average(), 1),
                    Math.Round(Percentile(elapsed, 0.95), 1),
                    Math.Round(elapsed[^1], 1),
                    group.Min(row => row.StartedAt),
                    group.Max(row => row.StartedAt));
            })
            .OrderByDescending(statistics => statistics.Calls)
            .ThenBy(statistics => statistics.Tool, StringComparer.Ordinal)
            .ToArray();
        return new ToolUsageReport(since, rows.Count, tools);
    }

    /// <summary>Nearest-rank percentile of an ascending, non-empty array.</summary>
    internal static double Percentile(IReadOnlyList<double> ascending, double percentile)
    {
        var rank = (int)Math.Ceiling(percentile * ascending.Count);
        return ascending[Math.Clamp(rank - 1, 0, ascending.Count - 1)];
    }

    private static string FormatTime(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 30,
        }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS tool_usage_events (
                    id INTEGER PRIMARY KEY,
                    tool_name TEXT NOT NULL,
                    started_at TEXT NOT NULL,
                    elapsed_ms REAL NOT NULL,
                    outcome TEXT NOT NULL,
                    client_name TEXT,
                    client_version TEXT
                );
                CREATE INDEX IF NOT EXISTS tool_usage_events_started
                    ON tool_usage_events(started_at);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
