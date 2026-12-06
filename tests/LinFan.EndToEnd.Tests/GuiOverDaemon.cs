// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using Avalonia.Threading;
using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.App.UiTests;
using LinFan.App.Views;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Daemon;
using LinFan.Daemon.Tests;
using LinFan.Ipc;
using LinFan.Ipc.Messages;
using Microsoft.Extensions.Logging.Abstractions;

namespace LinFan.EndToEnd.Tests;

/// <summary>
/// The daemon and the GUI in this process, wired as in production and joined by the platform's own IPC transport
/// (Unix socket, Windows named pipe) on an endpoint of their own. Only the hardware is a fake. Every file this stack
/// writes - config, GUI settings, GUI log - lives in a temporary folder, so a daemon running on this machine is never
/// touched; the service log path (only read, on request) and the update check's settings still point at the real
/// locations. Build it on the UI thread (an <c>[AvaloniaFact]</c>): the controller polls through the dispatcher.
/// </summary>
internal sealed class GuiOverDaemon : IAsyncDisposable
{
    private static readonly TimeSpan DefaultTick = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly DirectoryInfo _dir;
    private readonly string _endpoint;
    private readonly IpcServer _server;
    private readonly ControlLoopService _daemon;
    private readonly IpcLiveMonitor _monitor;
    private readonly GuiErrorLog _guiLog;
    private readonly List<MainWindow> _windows = new();
    private readonly List<DaemonObserver> _observers = new();
    private bool _daemonStopped;

    private GuiOverDaemon(FakeHardware hardware, AppConfig config, TimeSpan? tick,
        Func<TimeSpan, CancellationToken, Task>? calibrationDelay)
    {
        _dir = Directory.CreateTempSubdirectory("linfan-e2e-");
        // A pipe name on Windows, a socket file elsewhere - short enough for the socket path limit (104/108 bytes).
        string endpoint = _endpoint = OperatingSystem.IsWindows()
            ? $"linfan-e2e-{Guid.NewGuid():N}"
            : Path.Combine(_dir.FullName, "linfan.sock");

        var configStore = new JsonConfigStore(Path.Combine(_dir.FullName, "config.json"));
        configStore.Save(config);

        // As DaemonHost.ConfigureServices wires the root daemon: the pump guard on the backend, the lock around both.
        PumpGuardFanController pumpGuard = PumpGuardFanController.Wrap(hardware);
        _server = new IpcServer(endpoint);
        _daemon = new ControlLoopService(
            hardware, new SynchronizedFanController(pumpGuard), configStore, _server,
            NullLogger<ControlLoopService>.Instance, tick ?? DefaultTick,
            calibrationFactory: calibrationDelay is null ? null : (s, f) => new CalibrationService(s, f, calibrationDelay),
            dryRunOverride: false, // writes like the root daemon - into the fake, whoever runs the tests
            pumpGuard: pumpGuard,
            plausibilityTracePath: Path.Combine(_dir.FullName, "plausibility.log"),
            diagnoseSensorDrivers: () => null); // the default would probe this machine's sensor chips

        var book = new LogBook();
        _guiLog = new GuiErrorLog(Path.Combine(_dir.FullName, "gui.log"), book: book);
        _monitor = new IpcLiveMonitor(() => new IpcClient(endpoint), TimeSpan.FromMilliseconds(100), _guiLog, book);
        Controller = new MainController(_monitor, _guiLog, pollInterval: TimeSpan.FromMilliseconds(20),
            settings: new SettingsController(UiStore()), autostart: new FakeAutostart(), logBook: book);
        // ApplyGuarded keeps the GUI running past an error and only shows a toast: here that fails the test.
        // The same guard as UiTestHelpers.NewController - change both together.
        Controller.ErrorNotice.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(TransientStatus.Text) || Controller.ErrorNotice.Text.Length == 0)
                return;
            throw new InvalidOperationException($"The GUI caught an error:{Environment.NewLine}{GuiLog()}");
        };
    }

    public MainController Controller { get; }

    /// <summary>
    /// Starts the daemon on <paramref name="hardware"/> with <paramref name="config"/> saved, then the GUI.
    /// <paramref name="tick"/> is the daemon's tick (50 ms by default). The GUI's connection reads its snapshots on the
    /// UI thread, as in the app, and the daemon drops a connection that leaves 4 of them unread: a test whose window
    /// builds heavy parts while it waits (the first layout of a settings section) takes a slower tick, so that a UI pause
    /// does not cost it the connection - and with it a command sent meanwhile.
    /// <paramref name="calibrationDelay"/> replaces the calibration's waits (settle times of seconds) - e.g. one that only
    /// ends when cancelled, to hold a calibration running for as long as a test needs.
    /// </summary>
    public static async Task<GuiOverDaemon> StartAsync(FakeHardware hardware, AppConfig config, TimeSpan? tick = null,
        Func<TimeSpan, CancellationToken, Task>? calibrationDelay = null)
    {
        var stack = new GuiOverDaemon(hardware, config, tick, calibrationDelay);
        try
        {
            await stack._daemon.StartAsync(CancellationToken.None);
        }
        catch
        {
            await stack.DisposeAsync();
            throw;
        }
        return stack;
    }

    /// <summary>The fan as the daemon's last snapshot reports it - the daemon's word, not the GUI's optimistic one.</summary>
    public FanReading? DaemonReports(string fanId) => _monitor.Read().Fans.SingleOrDefault(f => f.Id == fanId);

    /// <summary>
    /// A second connection that reads the daemon's snapshots (see <see cref="DaemonObserver"/>); closed when the stack goes.
    /// </summary>
    public async Task<DaemonObserver> ObserveAsync()
    {
        DaemonObserver observer = await DaemonObserver.ConnectAsync(_endpoint, Timeout);
        _observers.Add(observer);
        return observer;
    }

    /// <summary>
    /// Ends the GUI as the app does on its exit: the controller goes, and with it - the app's controller owns its
    /// monitor - the connection, without waiting for what the controller still sends.
    /// </summary>
    public void DisposeGuiAsTheAppDoes()
    {
        Controller.Dispose();
        _ = _monitor.DisposeAsync();
    }

    /// <summary>The main window over the controller, shown; closed again when the stack goes.</summary>
    public MainWindow ShowWindow()
    {
        var window = new MainWindow(Controller, UiStore());
        _windows.Add(window);
        window.Show();
        return window;
    }

    /// <summary>
    /// Pumps the dispatcher until <paramref name="condition"/> holds. The daemon ticks on the thread pool, so waiting
    /// here holds nothing up but the GUI. A daemon that failed ends the wait at once: its logs go nowhere, and the GUI
    /// would only show it as never connecting.
    /// </summary>
    public void PumpUntil(Func<bool> condition, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (_daemon.ExecuteTask is { IsFaulted: true } failed)
                throw new InvalidOperationException($"The daemon failed while waiting for: {what}", failed.Exception);
            if (sw.Elapsed > Timeout)
                throw new TimeoutException(
                    $"Not reached within {Timeout.TotalSeconds:0} s: {what}{Environment.NewLine}GUI log:{Environment.NewLine}{GuiLog()}");
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Ends the daemon as its host does on a stop: the loop with its final restore, then the IPC server. Afterwards
    /// nothing writes the fake any more, so a test may read its lists.
    /// </summary>
    public async Task StopDaemonAsync()
    {
        if (_daemonStopped)
            return;
        _daemonStopped = true;
        await _daemon.StopAsync(CancellationToken.None);
        await _server.DisposeAsync();
        // StopAsync gives up on a loop that does not end in time without saying so.
        if (_daemon.ExecuteTask is { IsCompleted: false })
            throw new InvalidOperationException("The daemon's loop still runs after its stop.");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (MainWindow window in _windows)
            {
                window.PrepareForShutdown(); // no unsaved-changes dialog may keep it open
                window.Close();
            }
            Controller.Dispose();
            await _monitor.DisposeAsync();
            foreach (DaemonObserver observer in _observers)
                await observer.DisposeAsync();
        }
        finally
        {
            try
            {
                await StopDaemonAsync();
                _daemon.Dispose();
            }
            finally
            {
                try { _dir.Delete(recursive: true); }
                catch (IOException) { } // a leftover temp folder harms nothing
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private string GuiLog() => File.Exists(_guiLog.FilePath) ? File.ReadAllText(_guiLog.FilePath) : "(nothing recorded)";

    private UiSettingsStore UiStore() => new(Path.Combine(_dir.FullName, "ui.json"));
}
