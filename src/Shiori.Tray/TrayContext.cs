using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Drawing.Drawing2D;
using Shiori.Cli;

namespace Shiori.Tray;

internal sealed class TrayContext : ApplicationContext
{
    private readonly NotifyIcon _icon;
    private readonly Bitmap _applicationImage;
    private Icon? _trayIcon;
    private ServerState? _trayIconState;
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _server = new(TrayText.Get("Server"));
    private readonly ToolStripMenuItem _status = new() { Enabled = false };
    private readonly ToolStripMenuItem _refresh = new(TrayText.Get("Refresh"));
    private readonly ToolStripMenuItem _start = new(TrayText.Get("Start"));
    private readonly ToolStripMenuItem _stop = new(TrayText.Get("Stop"));
    private readonly ToolStripMenuItem _indexes = new(TrayText.Get("Indexes"));
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 5000 };
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ServerController _controller;
    private bool _busy;
    private bool _initialized;
    private bool _disposed;
    private ServerState? _loggedState;
    private bool _probeFailed;
    // Set until a check at tray startup shows the server running or stopped; a timed-out check decides nothing.
    private bool _startPending = true;
    private bool _startRetryLogged;
    // The server can exit during sign-in while a drive or another dependency is not ready yet.
    private static readonly TimeSpan[] StartRetryDelays =
    [
        TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(40),
        TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60),
    ];
    private int _startFailures;
    private long _nextStartTick;

    /// <summary>Why the tray is closing, written to the tray log on exit.</summary>
    internal string ExitReason { get; private set; } = "the message loop ended without a recorded request";

    internal TrayContext(int port)
    {
        _controller = new ServerController(AppContext.BaseDirectory, port);
        _server.DropDownItems.AddRange([_status, _refresh, new ToolStripSeparator(), _start, _stop]);
        _menu.Items.Add(new ToolStripMenuItem($"Shiori {Assembly.GetExecutingAssembly().GetName().Version}") { Enabled = false });
        _menu.Items.Add(_server);
        // A placeholder keeps the submenu arrow; the list is read each time the submenu opens.
        _indexes.DropDownItems.Add(new ToolStripMenuItem(TrayText.Get("IndexNone")) { Enabled = false });
        _indexes.DropDownOpening += async (_, _) => await RefreshIndexesAsync();
        _menu.Items.Add(_indexes);
        AddFolder("Config", "config");
        AddFolder("Logs", "logs");
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(TrayText.Get("Exit"), null, (_, _) =>
        {
            ExitReason = "Exit was selected from the tray menu; the server is left running";
            TrayLog.Info("Exit selected from the tray menu.");
            ExitThread();
        });
        Microsoft.Win32.SystemEvents.SessionEnding += OnSessionEnding;
        _applicationImage = TrayIcons.LoadApplicationImage();
        _icon = new NotifyIcon { Text = "Shiori", ContextMenuStrip = _menu };
        UpdateTrayIcon(ServerState.Checking);
        _icon.Visible = true;
        _icon.DoubleClick += async (_, _) => await PerformAsync(RefreshAsync);
        _refresh.Click += async (_, _) => await PerformAsync(RefreshAsync);
        _start.Click += async (_, _) => await ChangeServerAsync(false);
        _stop.Click += async (_, _) => await ChangeServerAsync(true);
        _timer.Tick += async (_, _) => await PerformAsync(RefreshAsync);
        Application.Idle += OnFirstIdle;
        SetStatus(new ServerStatus(ServerState.Checking, false));
        _timer.Start();
    }

    private async void OnFirstIdle(object? sender, EventArgs eventArgs)
    {
        if (_initialized)
        {
            return;
        }
        _initialized = true;
        Application.Idle -= OnFirstIdle;
        await PerformAsync(RefreshAsync);
    }

    /// <summary>Starts the server once a startup check finds it stopped; an unresolved check is retried by the next refresh.</summary>
    private async Task<ServerStatus> ResolveStartupAsync(ServerStatus status)
    {
        switch (SelectStartupAction(_startPending, status.State, Environment.TickCount64 < _nextStartTick))
        {
            case StartupAction.Start:
                _startPending = false;
                TrayLog.Info("Server is not running at tray startup; starting it.");
                try
                {
                    await _controller.StartAsync(_shutdown.Token);
                }
                catch (ServerStateUnknownException)
                {
                    // The check inside the start failed before any process was launched; decide again at the next refresh.
                    _startPending = true;
                    TrayLog.Info("Server state became unknown before starting; checking again.");
                    return status with { State = ServerState.Error };
                }
                catch (ServerExitedException exception)
                {
                    _startFailures++;
                    if (GetStartRetryDelay(_startFailures) is not { } delay)
                    {
                        throw;
                    }
                    _startPending = true;
                    _nextStartTick = Environment.TickCount64 + (long)delay.TotalMilliseconds;
                    TrayErrors.Log(exception);
                    TrayLog.Info(string.Create(CultureInfo.InvariantCulture,
                        $"Automatic start attempt {_startFailures} of {StartRetryDelays.Length + 1} failed; trying again in {delay.TotalSeconds} seconds."));
                }
                return await _controller.ProbeAsync(_shutdown.Token);
            case StartupAction.Settle:
                _startPending = false;
                TrayLog.Info($"Server state at tray startup: {status.State}; not starting another process.");
                return status;
            case StartupAction.Retry:
                if (!_startRetryLogged)
                {
                    _startRetryLogged = true;
                    TrayLog.Info("Server state at tray startup is unknown (the check failed); checking again before starting.");
                }
                return status;
            default:
                return status;
        }
    }

    internal enum StartupAction { None, Start, Settle, Retry, Wait }

    /// <summary>Gets the wait before the next automatic start, or null when the attempts are used up.</summary>
    internal static TimeSpan? GetStartRetryDelay(int failures) =>
        failures <= StartRetryDelays.Length ? StartRetryDelays[failures - 1] : null;

    /// <summary>Decides the startup step: start only a stopped server whose retry wait is over, and retry when the check could not tell.</summary>
    internal static StartupAction SelectStartupAction(bool pending, ServerState probed, bool waiting) => !pending
        ? StartupAction.None
        : probed switch
        {
            ServerState.Stopped => waiting ? StartupAction.Wait : StartupAction.Start,
            ServerState.Running => StartupAction.Settle,
            _ => StartupAction.Retry,
        };

    private void OnSessionEnding(object? sender, Microsoft.Win32.SessionEndingEventArgs eventArgs)
    {
        ExitReason = $"the Windows session is ending ({eventArgs.Reason})";
        TrayLog.Info($"Windows session ending: {eventArgs.Reason}.");
    }

    private async Task ChangeServerAsync(bool stop)
    {
        if (_busy || MessageBox.Show(TrayText.Get(stop ? "ConfirmStop" : "ConfirmStart"), "Shiori",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            return;
        }
        TrayLog.Info(stop ? "Server stop requested from the tray menu." : "Server start requested from the tray menu.");
        // A user choice replaces the pending startup decision, so a stopped server is not restarted automatically.
        _startPending = false;
        await PerformAsync(async () =>
        {
            SetStatus(new ServerStatus(ServerState.Checking, false));
            if (stop)
            {
                await _controller.StopAsync(_shutdown.Token);
            }
            else
            {
                await _controller.StartAsync(_shutdown.Token);
            }
            await RefreshAsync();
        });
    }

    private async Task PerformAsync(Func<Task> action)
    {
        if (_busy || _disposed)
        {
            return;
        }
        _busy = true;
        _refresh.Enabled = _start.Enabled = _stop.Enabled = false;
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Exiting the tray cancels outstanding checks without stopping the server.
        }
        catch (Exception exception)
        {
            if (!_disposed)
            {
                SetStatus(new ServerStatus(ServerState.Error, false));
                TrayErrors.Report(exception);
            }
        }
        finally
        {
            _busy = false;
            if (!_disposed)
            {
                _refresh.Enabled = true;
            }
        }
    }

    private async Task RefreshAsync()
    {
        var status = await _controller.ProbeAsync(_shutdown.Token);
        if (_startPending && !_disposed)
        {
            status = await ResolveStartupAsync(status);
        }
        if (!_disposed)
        {
            var failedBefore = _probeFailed;
            _probeFailed = status.State == ServerState.Error;
            status = status with { State = SelectDisplayState(_loggedState, status.State, failedBefore) };
            if (TrayLog.DescribeTransition(_loggedState, status.State) is { } change)
            {
                TrayLog.Info(change);
                _loggedState = status.State;
            }
            SetStatus(status);
        }
    }

    /// <summary>Keeps showing a running server until two consecutive checks fail, since one can time out under heavy load.</summary>
    internal static ServerState SelectDisplayState(ServerState? shown, ServerState probed, bool failedBefore) =>
        probed == ServerState.Error && shown == ServerState.Running && !failedBefore ? ServerState.Running : probed;

    private void SetStatus(ServerStatus status)
    {
        _status.Text = TrayText.Get(status.State == ServerState.Error ? "ErrorState" : status.State.ToString());
        _icon.Text = $"Shiori — {_status.Text}";
        _start.Enabled = status.State == ServerState.Stopped;
        _stop.Enabled = status.CanStop && status.State != ServerState.Checking;
        _stop.ToolTipText = status.CanStop ? string.Empty : TrayText.Get("Unmanaged");
        var oldImage = _server.Image;
        _server.Image = CreateLamp(status.State);
        oldImage?.Dispose();
        UpdateTrayIcon(status.State);
    }

    /// <summary>Shows the server state as a lamp on the notification-area icon, rebuilding it only when the state changes.</summary>
    private void UpdateTrayIcon(ServerState state)
    {
        if (_trayIconState == state)
        {
            return;
        }
        var oldIcon = _trayIcon;
        _trayIcon = TrayIcons.Create(_applicationImage, SystemInformation.SmallIconSize, state);
        _trayIconState = state;
        _icon.Icon = _trayIcon;
        oldIcon?.Dispose();
    }

    internal static Bitmap CreateLamp(ServerState state)
    {
        var image = new Bitmap(20, 12);
        using var graphics = Graphics.FromImage(image);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var brush = new SolidBrush(TrayIcons.LampColor(state));
        using var outline = new Pen(Color.FromArgb(90, Color.Black));
        using var path = new GraphicsPath();
        path.AddArc(1, 1, 10, 10, 90, 180);
        path.AddArc(9, 1, 10, 10, 270, 180);
        path.CloseFigure();
        graphics.FillPath(brush, path);
        graphics.DrawPath(outline, path);
        return image;
    }

    private async Task RefreshIndexesAsync()
    {
        IReadOnlyList<ToolStripItem> items;
        try
        {
            var workspaces = await WorkspaceIndexOverview
                .ListAsync(cancellationToken: _shutdown.Token)
                .ConfigureAwait(true);
            items = workspaces.Count == 0
                ? [new ToolStripMenuItem(TrayText.Get("IndexNone")) { Enabled = false }]
                : workspaces.Select(CreateIndexItem).ToArray();
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            // A locked or missing database must not break the menu; details go to the tray log.
            TrayErrors.Log(exception);
            items = [new ToolStripMenuItem(TrayText.Get("IndexUnavailable")) { Enabled = false }];
        }

        if (_disposed)
        {
            return;
        }
        var previous = _indexes.DropDownItems.Cast<ToolStripItem>().ToArray();
        _indexes.DropDownItems.Clear();
        foreach (var item in previous)
        {
            item.Dispose();
        }
        _indexes.DropDownItems.AddRange(items.ToArray());
    }

    private static ToolStripMenuItem CreateIndexItem(WorkspaceIndexSummary workspace)
    {
        var item = new ToolStripMenuItem(FormatIndexLabel(workspace)) { ToolTipText = workspace.Path };
        item.Click += (_, _) =>
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(workspace.Path) { UseShellExecute = true });
            }
            catch (Exception exception)
            {
                TrayErrors.Report(exception);
            }
        };
        return item;
    }

    /// <summary>Formats a workspace root and its state, such as <c>E:（インデックス再構築中 45%）</c>.</summary>
    internal static string FormatIndexLabel(WorkspaceIndexSummary workspace)
    {
        var root = WorkspaceIndexOverview.FormatRoot(workspace.Path);
        var progress = workspace.ProgressPercent is { } percent
            ? string.Create(CultureInfo.InvariantCulture, $" {percent}%")
            : string.Empty;
        var state = workspace.State switch
        {
            WorkspaceIndexState.NotIndexed => TrayText.Get("IndexNotIndexed"),
            WorkspaceIndexState.Building => string.Format(CultureInfo.CurrentCulture, TrayText.Get("IndexBuilding"), progress),
            WorkspaceIndexState.Rebuilding => string.Format(CultureInfo.CurrentCulture, TrayText.Get("IndexRebuilding"), progress),
            WorkspaceIndexState.Interrupted => string.Format(CultureInfo.CurrentCulture, TrayText.Get("IndexInterrupted"), progress),
            _ => null,
        };
        return state is null
            ? root
            : string.Format(CultureInfo.CurrentCulture, TrayText.Get("IndexItem"), root, state);
    }

    private void AddFolder(string text, string directory)
    {
        _menu.Items.Add(TrayText.Get(text), null, (_, _) =>
        {
            try
            {
                var path = InstallationLayout.GetDirectory(directory);
                Directory.CreateDirectory(path);
                using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception exception)
            {
                TrayErrors.Report(exception);
            }
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            Application.Idle -= OnFirstIdle;
            Microsoft.Win32.SystemEvents.SessionEnding -= OnSessionEnding;
            _timer.Stop();
            _shutdown.Cancel();
            _icon.Visible = false;
            _icon.Dispose();
            _trayIcon?.Dispose();
            _applicationImage.Dispose();
            _server.Image?.Dispose();
            _menu.Dispose();
            _timer.Dispose();
            _controller.Dispose();
        }
        base.Dispose(disposing);
    }
}
