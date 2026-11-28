using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Shiori.Core.Engine;
using Shiori.Core.Integration;
using Shiori.Core.Logging;

namespace Shiori.Cli.Server;

[McpServerToolType]
internal sealed class ShioriTools
{
    [McpServerTool(Name = "get_version", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns the running Shiori MCP server name and version.")]
    public static ServerVersionInfo GetVersion()
    {
        var version = typeof(ShioriTools).Assembly.GetName().Version?.ToString()
            ?? typeof(ShioriTools).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? "unknown";
        return new ServerVersionInfo("Shiori", version);
    }

    [McpServerTool(Name = "workspace_list", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists configured Shiori workspaces and their persistent SQLite databases.")]
    public static IReadOnlyList<WorkspaceInfo> ListWorkspaces(NativeEngineRegistry registry) =>
        registry.ListWorkspaces();

    [McpServerTool(Name = "index_status", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns persistent index state, including indexed file and directory counts, for an allowed workspace.")]
    public static IndexStatus GetIndexStatus(
        [Description("Absolute path of the allowed workspace.")] string workspace,
        NativeEngineRegistry registry,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return registry.GetEngine(workspace).GetIndexStatus();
    }

    [McpServerTool(Name = "search_files", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Searches file names and paths across one, several, or all allowed workspaces. Specify query, nameStartsWith, nameEndsWith, or a combination; every supplied condition must match. Always present SummaryMarkdown and ElapsedMilliseconds to the user. If a workspace reports an index build or resume confirmation action, ask the user before calling index_build.")]
    public static async Task<WorkspaceSearchFilesResponse> SearchFiles(
        WorkspaceCoordinator coordinator,
        ILogger<ShioriTools> logger,
        [Description("Optional fragment anywhere in the file name or relative path.")] string? query = null,
        [Description("Optional text the file name must start with, case-insensitive for ASCII.")] string? nameStartsWith = null,
        [Description("Optional text the file name must end with, case-insensitive for ASCII, such as .cs.")] string? nameEndsWith = null,
        [Description("Optional absolute allowed workspace.")] string? workspace = null,
        [Description("Optional absolute allowed workspace paths.")] string[]? workspaces = null,
        [Description("Maximum number of results from 1 to 100.")] int limit = 20,
        CancellationToken cancellationToken = default)
    {
        FileSearchQuery search;
        try
        {
            search = FileSearchQuery.Create(query, nameStartsWith, nameEndsWith);
        }
        catch (ArgumentException exception)
        {
            // Invalid input is reported to the client instead of the SDK's generic tool error.
            throw new McpException(exception.Message, exception);
        }

        var label = search.ToString();
        var selected = MergeWorkspaceSelectors(workspace, workspaces);
        var workspaceLabel = selected is null ? null : string.Join(",", selected);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var response = await coordinator
                .SearchFilesAsync(search, selected, limit, cancellationToken)
                .ConfigureAwait(false);
            stopwatch.Stop();
            logger.LogSearchSucceeded(
                "search_files", label, workspaceLabel, response.Results.Count, response.ElapsedMilliseconds);
            if (response.Errors.Count > 0)
            {
                logger.LogSearchPartialErrors(
                    "search_files",
                    label,
                    response.Errors.Select(error => $"{error.Workspace}: {error.Message}").ToArray());
            }
            return response;
        }
        catch (Exception exception)
        {
            stopwatch.Stop();
            logger.LogSearchFailed(
                "search_files", label, workspaceLabel, stopwatch.Elapsed.TotalMilliseconds, exception);
            throw;
        }
    }

    [McpServerTool(Name = "workspace_add", ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Registers an existing absolute directory and starts its initial index with visible progress.")]
    public static async Task<WorkspaceIndexResponse> AddWorkspace(
        [Description("Existing absolute directory to register.")] string path,
        NativeEngineRegistry engines,
        IIndexTerminalLauncher terminalLauncher,
        CancellationToken cancellationToken = default)
    {
        var workspace = await new WorkspaceRegistry().AddAsync(path, cancellationToken).ConfigureAwait(false);
        engines.AllowWorkspace(workspace.Path);
        if (OperatingSystem.IsWindows())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentStatus = engines.GetEngine(workspace.Path).GetIndexStatus();
            terminalLauncher.Launch(workspace.Path);
            return new WorkspaceIndexResponse(workspace, currentStatus);
        }
        var status = await BuildIndexAsync(workspace.Path, engines, cancellationToken).ConfigureAwait(false);
        return new WorkspaceIndexResponse(workspace, status);
    }

    [McpServerTool(Name = "workspace_remove", ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Removes a registered workspace and all of its index rows.")]
    public static async Task<WorkspaceInfo> RemoveWorkspace(
        [Description("Workspace name, ID, or absolute path.")] string identifier,
        NativeEngineRegistry engines,
        CancellationToken cancellationToken = default)
    {
        var workspace = await new WorkspaceRegistry()
            .RemoveAsync(identifier, cancellationToken)
            .ConfigureAwait(false);
        engines.DisallowWorkspace(workspace.Path);
        return workspace;
    }

    [McpServerTool(Name = "index_build", ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Builds and atomically publishes the file index for a registered workspace.")]
    public static Task<IndexStatus> BuildIndex(
        [Description("Absolute path of the registered workspace.")] string workspace,
        NativeEngineRegistry engines,
        CancellationToken cancellationToken = default) =>
        BuildIndexAsync(workspace, engines, cancellationToken);

    [McpServerTool(Name = "index_rebuild", ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Rebuilds and atomically replaces the file index for a registered workspace.")]
    public static Task<IndexStatus> RebuildIndex(
        [Description("Absolute path of the registered workspace.")] string workspace,
        NativeEngineRegistry engines,
        CancellationToken cancellationToken = default) =>
        BuildIndexAsync(workspace, engines, cancellationToken);

    [McpServerTool(Name = "doctor", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Runs native engine, SQLite, directory, settings, token, and workspace diagnostics.")]
    public static Task<DoctorRunner.DoctorReport> Doctor(CancellationToken cancellationToken = default) =>
        DoctorRunner.GetReportAsync(cancellationToken);

    [McpServerTool(Name = "usage_stats", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns per-tool MCP usage statistics saved in the Shiori database: call, error, and cancellation counts, and average, 95th percentile, and maximum response times in milliseconds.")]
    public static Task<ToolUsageReport> GetUsageStats(
        ToolUsageStore store,
        [Description("Optional number of most recent days from 1 to 3650. Omit for all recorded calls.")] int? days = null,
        CancellationToken cancellationToken = default) =>
        store.GetReportAsync(GetUsageSince(days, DateTimeOffset.UtcNow), cancellationToken);

    /// <summary>Converts a day count to the start of the reported period.</summary>
    internal static DateTimeOffset? GetUsageSince(int? days, DateTimeOffset now)
    {
        if (days is null)
        {
            return null;
        }
        if (days is < 1 or > 3650)
        {
            throw new McpException("days must be from 1 to 3650.");
        }
        return now.AddDays(-days.Value);
    }

    [McpServerTool(Name = "config_claude", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Generates Claude Code MCP configuration that starts the Shiori stdio bridge without embedding the bearer token.")]
    public static string GenerateClaudeConfig(
        [Description("MCP server port from 1 to 65535.")] int port = 39473,
        [Description("MCP server name.")] string name = "shiori") =>
        ClaudeCodeConfigGenerator.Generate(port, name);

    [McpServerTool(Name = "config_codex", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Generates Codex MCP configuration that starts the Shiori stdio bridge without embedding the bearer token.")]
    public static string GenerateCodexConfig(
        [Description("MCP server port from 1 to 65535.")] int port = 39473,
        [Description("MCP server name.")] string name = "shiori") =>
        CodexConfigGenerator.Generate(port, name);

    private static async Task<IndexStatus> BuildIndexAsync(
        string workspace,
        NativeEngineRegistry engines,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var engine = engines.GetEngine(workspace);
        var totalDirectories = await Task.Run(engine.CountIndexDirectories, cancellationToken).ConfigureAwait(false);
        return await Task.Run(() => engine.BuildIndex(totalDirectories), cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyList<string>? MergeWorkspaceSelectors(string? workspace, string[]? workspaces)
    {
        if (string.IsNullOrWhiteSpace(workspace))
        {
            return workspaces;
        }
        if (workspaces is null || workspaces.Length == 0)
        {
            return [workspace];
        }
        return workspaces.Append(workspace).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
