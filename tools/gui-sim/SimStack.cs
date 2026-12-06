// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using Avalonia;
using Avalonia.Threading;
using LinFan.App.Controllers;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.App.UiTests;
using LinFan.App.Views;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Daemon;
using LinFan.Ipc;
using Microsoft.Extensions.Logging;

namespace LinFan.GuiSim;

/// <summary>
/// The daemon's control loop and the GUI in this process, wired as in production (as the end-to-end tests'
/// <c>GuiOverDaemon</c> does) and joined by the platform's IPC transport on an endpoint of their own: a socket in a fresh
/// temporary folder, or a named pipe with a random name. The GUI's client is built for that endpoint alone, never for
/// the endpoint list a normal client tries - on Windows that ends at the installed service's pipe. Every file either
/// side writes lives in the same folder; the hardware is <see cref="SimHardware"/>.
/// </summary>
internal sealed class SimStack : IAsyncDisposable
{
    private readonly IpcServer _server;
    private readonly ControlLoopService _daemon;
    private readonly IpcLiveMonitor _monitor;
    private readonly ILoggerFactory _logs;
    private readonly PacedAction _appearance;
    private readonly Action<string> _report;
    private bool _daemonStopped;
    private bool _wasConnected;

    private SimStack(Scenario scenario, SimOptions options, Action<string> report)
    {
        _report = report;
        Dir = Directory.CreateTempSubdirectory("linfan-sim-");
        // The daemon reads these for its log and config paths (and shows them on the GUI's diagnosis page); anything in
        // this process that falls back to a default path lands here, not in the user's or the service's folder.
        Environment.SetEnvironmentVariable("LINFAN_CONFIG", Path.Combine(Dir.FullName, "config.json"));
        Environment.SetEnvironmentVariable("LINFAN_LOG", Path.Combine(Dir.FullName, "daemon.log"));
        // A pipe name on Windows, a socket file elsewhere - short enough for the socket path limit (104/108 bytes).
        Endpoint = OperatingSystem.IsWindows()
            ? $"linfan-sim-{Guid.NewGuid():N}"
            : Path.Combine(Dir.FullName, "s.sock");

        Clock = new SimClock(options.Speed);
        Hardware = new SimHardware(scenario);
        var configStore = new JsonConfigStore(Path.Combine(Dir.FullName, "config.json"));
        if (scenario.BuildConfig() is { } config)
            configStore.Save(config);

        var logStream = new LogStreamProvider(Clock);
        _logs = LoggerFactory.Create(b =>
        {
            b.SetMinimumLevel(LogLevel.Debug);
            b.AddProvider(new FileLoggerProvider(Path.Combine(Dir.FullName, "daemon.log")));
            b.AddProvider(logStream);
        });

        // As DaemonHost wires the root daemon: the pump guard on the backend, the lock around both. Every wait the daemon
        // times (ticks, the calibration check, calibration/identify/coupling delays, the loop's smoothing) runs on the
        // simulator's clock, so a run of the assistant or the 70 s calibration check takes ticks, not minutes.
        PumpGuardFanController pumpGuard = PumpGuardFanController.Wrap(Hardware.Fake);
        _server = new IpcServer(Endpoint, log: _logs.CreateLogger<IpcServer>());
        _daemon = new ControlLoopService(
            Hardware, new SynchronizedFanController(pumpGuard), configStore, _server,
            _logs.CreateLogger<ControlLoopService>(), Clock.Second,
            calibrationFactory: (s, f) => new CalibrationService(s, f, Clock.Delay),
            identifyDelay: Clock.Delay,
            tachMappingFactory: (s, f) => new TachometerMappingService(s, f, Clock.Delay),
            // Writes like the root daemon - into the fake.
            dryRunOverride: false,
            // Readings up to max(4 simulated s, 1 wall-clock s) apart still count as one run (twice the interval given):
            // at a high speed a short stall of this process would otherwise restart the check's 70 s.
            calibrationPlausibility: new CalibrationPlausibility(TimeSpan.FromSeconds(Math.Max(2, options.Speed / 2)), Clock),
            pumpGuard: pumpGuard,
            loopTime: Clock,
            logStream: logStream,
            plausibilityTracePath: Path.Combine(Dir.FullName, "plausibility.log"),
            rescanInterval: TimeSpan.Zero, // SimHardware applies queued changes there, once per pass
            diagnoseSensorDrivers: () => null); // the default would probe this machine's sensor chips

        var book = new LogBook();
        GuiLog = new GuiErrorLog(Path.Combine(Dir.FullName, "gui.log"), book: book);
        _monitor = new IpcLiveMonitor(() => new IpcClient(Endpoint), 2 * Clock.Second, GuiLog, book);
        var uiStore = new UiSettingsStore(Path.Combine(Dir.FullName, "ui.json"));
        uiStore.Save(new UiSettings
        {
            Theme = ThemeChoice.Dark,
            Language = LanguageChoice.English,
            UpdateChecksEnabled = false,
            AutostartSeeded = true,
        });
        Settings = new SettingsController(uiStore);
        Controller = new MainController(_monitor, GuiLog, pollInterval: Clock.Second, settings: Settings,
            autostart: new FakeAutostart(), logBook: book, driverLoader: new NoDriverLoader());
        Controller.ErrorNotice.PropertyChanged += OnErrorNotice;
        Controller.PropertyChanged += OnControllerChanged;

        // What App does for its own controller: theme, accent and language follow the settings, the appearance paced.
        var app = (LinFan.App.App)Application.Current!;
        app.ApplyAppearance(Settings);
        Localizer.Instance.SetLanguage(Settings.Language);
        _appearance = new PacedAction(() => app.ApplyAppearance(Settings));
        Settings.PropertyChanged += OnSettingsChanged;
    }

    public DirectoryInfo Dir { get; }
    public string Endpoint { get; }
    public SimClock Clock { get; }
    public SimHardware Hardware { get; }
    public SettingsController Settings { get; }
    public MainController Controller { get; }
    public GuiErrorLog GuiLog { get; }
    public MainWindow? Window { get; private set; }

    /// <summary>The daemon's loop ended with an error - nothing ticks any more.</summary>
    public Exception? DaemonFailure => _daemon.ExecuteTask is { IsFaulted: true } t ? t.Exception : null;

    /// <summary>Starts the daemon on the scenario's hardware, then the GUI's controller (no window yet).</summary>
    public static async Task<SimStack> StartAsync(Scenario scenario, SimOptions options, Action<string> report)
    {
        var stack = new SimStack(scenario, options, report);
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

    public MainWindow ShowWindow()
    {
        Window = new MainWindow(Controller, new UiSettingsStore(Path.Combine(Dir.FullName, "window.json")));
        Window.Show();
        return Window;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (Window is { } window)
            {
                window.PrepareForShutdown(); // no unsaved-changes dialog may keep it open
                window.Close();
            }
            Settings.PropertyChanged -= OnSettingsChanged;
            _appearance.Dispose();
            Controller.Dispose();
            await _monitor.DisposeAsync();
        }
        finally
        {
            if (!_daemonStopped)
            {
                _daemonStopped = true;
                await _daemon.StopAsync(CancellationToken.None);
                await _server.DisposeAsync();
                _daemon.Dispose();
            }
            _logs.Dispose();
        }
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsController.Theme) or nameof(SettingsController.Accent)
            || e.PropertyName == nameof(SettingsController.AccentCustom) && Settings.Accent == AccentChoice.Custom)
            _appearance.Request();
        else if (e.PropertyName == nameof(SettingsController.Language))
            Localizer.Instance.SetLanguage(Settings.Language);
    }

    // The daemon runs in this process and never stops before the end: a connection lost is a fault worth failing on.
    private void OnControllerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainController.Connected))
            return;
        if (Controller.Connected)
            _wasConnected = true;
        else if (_wasConnected)
            _report($"gui-disconnected the GUI lost the daemon (daemon.log in {Dir.FullName} says why)");
    }

    // ApplyGuarded keeps the GUI running past an error and shows only a toast; the simulator says it on its output.
    private void OnErrorNotice(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TransientStatus.Text) && Controller.ErrorNotice.Text.Length > 0)
            _report($"gui-error {Controller.ErrorNotice.Text} (details: {GuiLog.FilePath})");
    }

    /// <summary>Reports an exception nobody caught on the UI thread, as App's error barrier does, and keeps going.</summary>
    public void OnUnhandled(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        Controller.ReportUnhandled(e.Exception);
        _report($"gui-unhandled {e.Exception.GetType().Name}: {e.Exception.Message}");
    }
}
