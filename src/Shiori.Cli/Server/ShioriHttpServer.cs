using System.Net;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;
using Shiori.Cli;
using Shiori.Core.Logging;
using Shiori.Core.Control;

namespace Shiori.Cli.Server;

internal static class ShioriHttpServer
{
    internal static async Task<int> RunAsync(int port)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);

        var token = new McpTokenStore().GetOrCreate();

        var registeredWorkspaces = await new WorkspaceRegistry().ListAsync().ConfigureAwait(false);
        var allowedWorkspaces = ValidateRegisteredWorkspaces(registeredWorkspaces);

        var options = new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(ShioriHttpServer).Assembly.FullName,
        };
        var builder = WebApplication.CreateBuilder(options);
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, port));
        builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1;[::1]";
        // The tray polls /health every few seconds; per-request information logs would fill the log file.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddProvider(new FileLoggerProvider(InstallationLayout.GetDirectory("logs")));
        builder.Services.AddSingleton(_ => new NativeEngineRegistry(
            allowedWorkspaces,
            ApplicationSettings.LoadEngineOptions()));
        builder.Services.AddSingleton<IWorkspaceEngineProvider>(serviceProvider =>
            serviceProvider.GetRequiredService<NativeEngineRegistry>());
        builder.Services.AddSingleton<WorkspaceCoordinator>();
        builder.Services.AddSingleton<IIndexTerminalLauncher, WindowsTerminalIndexLauncher>();
        builder.Services.AddHostedService<InterruptedIndexResumeService>();
        builder.Services.AddSingleton(_ => new ToolUsageStore());
        builder.Services.AddSingleton<ToolUsageRecorder>();
        builder.Services.AddHostedService(serviceProvider =>
            serviceProvider.GetRequiredService<ToolUsageRecorder>());
        if (OperatingSystem.IsWindows())
        {
            var pipeName = ServerControl.GetPipeName(InstallationLayout.GetInstallRoot(), port);
            builder.Services.AddHostedService(serviceProvider => new ServerControlService(pipeName,
                serviceProvider.GetRequiredService<IHostApplicationLifetime>(),
                serviceProvider.GetRequiredService<ILogger<ServerControlService>>()));
        }
        builder.Services.Configure<McpServerOptions>(options =>
            options.ServerInstructions = ShioriPrompts.ServerInstructions);
        builder.Services.AddMcpServer()
            .WithHttpTransport(transport => transport.Stateless = true)
            .WithRequestFilters(filters => filters.AddCallToolFilter(ToolUsageRecorder.Filter))
            .WithTools<ShioriTools>()
            .WithPrompts<ShioriPrompts>();

        var app = builder.Build();
        _ = app.Services.GetRequiredService<NativeEngineRegistry>();
        app.UseHostFiltering();
        app.UseWhen(
            context => context.Request.Path.StartsWithSegments("/mcp"),
            branch =>
            {
                branch.UseMiddleware<BearerTokenMiddleware>(token);
                branch.Use(ValidateOriginAsync);
            });
        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
        app.MapMcp("/mcp");
        await app.RunAsync().ConfigureAwait(false);
        return 0;
    }

    private static async Task ValidateOriginAsync(HttpContext context, RequestDelegate next)
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) && !IsLoopbackOrigin(origin))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        await next(context).ConfigureAwait(false);
    }

    private static bool IsLoopbackOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        return string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address);
    }

    private static string[] ValidateRegisteredWorkspaces(IReadOnlyList<Shiori.Core.Engine.WorkspaceInfo> workspaces)
    {
        foreach (var workspace in workspaces)
        {
            if (!Path.IsPathFullyQualified(workspace.Path) || !Directory.Exists(workspace.Path))
            {
                throw new InvalidOperationException($"Registered workspace is unavailable: {workspace.Path}");
            }
        }

        return workspaces.Select(workspace => workspace.Path).ToArray();
    }
}
