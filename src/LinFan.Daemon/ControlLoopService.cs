// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc;
using LinFan.Ipc.Messages;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Logging;

namespace LinFan.Daemon;

/// <summary>
/// Hintergrunddienst, der den <see cref="ControlLoop"/> periodisch tickt, jeden Tick eine
/// <see cref="IpcSnapshot"/> an verbundene GUI-Clients broadcastet und <c>reload</c>-Kommandos
/// verarbeitet (Config neu einlesen, ohne Neustart). Ohne Root im Dry-Run.
/// </summary>
internal sealed partial class ControlLoopService : BackgroundService
{
    /// <summary>
    /// Default-Obergrenze, die <see cref="StopAsync"/> je Coordinator-Stop aufwendet. Knapp gehalten und
    /// weit unter dem systemd-<c>TimeoutStopSec</c> der Unit, damit das abschließende Fail-Safe-
    /// RestoreDefaults garantiert vor einem SIGKILL läuft (siehe <c>packaging/linfan-daemon.service</c>).
    /// </summary>
    private static readonly TimeSpan DefaultCoordinatorStopTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Upper bound <see cref="StopAsync"/> waits for <see cref="ExecuteAsync"/> to finish, so a loop wedged in a
    /// hardware call cannot delay the final RestoreDefaults past systemd's <c>TimeoutStopSec=20</c> and its SIGKILL.
    /// Budget against the host's ShutdownTimeout (15 s, set in <c>DaemonHost</c>): coordinators exclude each other,
    /// so one stop (3 s) + this (5 s) + two restores' gate waits (2 × 0.5 s) take about 9 s; even all three stops
    /// timing out (9 s) end at about 15 s, still below systemd's 20 s.
    /// </summary>
    private static readonly TimeSpan DefaultExecuteStopTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// What a tick that threw reports: the watchdog did not run, the fans were put on firmware auto. Without a
    /// snapshot for it the GUI would keep showing the last good tick for as long as the ticks fail.
    /// </summary>
    private static readonly ControlTick FailedTick =
        new(FailSafeTriggered: true, double.NaN, Array.Empty<FanAction>(), "tick failed", FailSafeState.Error);

    // Sent after every tick in which the watchdog ran; a unit with WatchdogSec= restarts a daemon whose loop hangs.
    private static readonly ServiceState WatchdogPing = new("WATCHDOG=1");

    private readonly ISensorBackend _sensors;
    private readonly IFanController _fans;
    private readonly IConfigStore _store;
    // Where the file log goes (DaemonHost adds it from the same environment), null when off - reported to the GUI.
    private readonly string? _logPath = FileLoggerProvider.ResolveLogPath();

    // Read once: the setup assistant's suggestion for the case type (firmware chassis type), never a control input.
    private readonly CaseType? _suggestedCaseType = BackendFactory.DetectCaseType();
    private readonly CpuThermal? _cpu = DetectCpu();
    // Why the mainboard's sensor chip is missing, read again with each rescan: the setup assistant's load-driver (run as
    // root outside this sandbox) makes the chip appear while the daemon runs. Set in the constructor (needs the backend).
    private IpcSensorDriver? _sensorDriver;
    private readonly Func<SensorDriverHint?> _diagnoseSensorDrivers; // the platform's own diagnosis (Linux); tests replace it
    private readonly LogStreamProvider? _logStream; // the GUI's live log; null where the host has none (tests)
    private readonly IIpcServer _ipc;
    private readonly ILogger<ControlLoopService> _log;

    private volatile bool _reloadRequested;
    // Set when StopAsync begins: fans are already back on hardware auto, so a calibration or tach-mapping
    // result finishing now may have been measured against firmware control and must not be persisted.
    private volatile bool _stopping;
    private IpcConfig? _pendingSave;   // von der GUI gesendete Config (per Interlocked übergeben)
    // An import (the config that replaces the current one wholesale) and a factory reset from the GUI, each with the
    // request id its answer goes out under (ConfigResults). One slot each, last one wins - the one it replaces is told.
    private PendingReplace? _pendingReplace;
    private PendingReset? _pendingReset;
    private readonly ConfigResultLog _configResults = new();
    private string? _pendingActiveProfile;
    // Over-temperature limit from the GUI in whole °C, 0 = none pending (last one wins).
    private int _pendingFailSafeTemp;
    // Curve on/off from the dashboard, buffered per tick. One slot per curve (last value wins) rather than a queue, so
    // quick toggles of different curves are all kept while a client cannot pile up entries - only curves of the live
    // config get in. Drained on the loop thread.
    private readonly ConcurrentDictionary<string, bool> _pendingCurveToggles = new(StringComparer.Ordinal);
    // Tacho-Zuordnung(en) (manuell / Auto-Kopplung): je Lüfter das RpmSource-Override setzen/löschen.
    // One slot per fan (last value wins) rather than a queue: the onboarding can still assign several fans in a
    // row, while a client can no longer pile up entries - only discovered fans get in. Drained on the loop thread.
    private readonly ConcurrentDictionary<string, string?> _pendingTachAssignments = new(StringComparer.Ordinal);

    // Hardware changes the user resolved (acceptHardware / forgetHardware), one slot per change key (last command wins).
    // Only keys of the last reported changes get in. Drained on the loop thread, which resolves each key afresh.
    private readonly ConcurrentDictionary<string, (bool Forget, bool ResetSensorNames)> _pendingHardware =
        new(StringComparer.Ordinal);

    // The hardware changes the last snapshot reported (written on the loop thread, read by OnCommand).
    private volatile IReadOnlyList<HardwareChange> _reportedChanges = [];
    // Change keys already logged this run, and whether detecting them failed (loop thread only).
    private readonly HashSet<string> _loggedHardwareChanges = new(StringComparer.Ordinal);
    private bool _hardwareChangesFailed;

    // Whether the calibration check failed this run (loop thread only) - logged once.
    private bool _calibrationCheckFailed;

    // Fans and fan-speed sensors the backend discovered, read at start and again on the loop thread after a rescan found
    // new hardware (RescanHardware) - the IPC thread must not wait on the hardware gate per command. Swapped as a whole.
    private volatile Discovery _discovery = Discovery.None;

    // A backend whose hardware can show up later, and when it was last asked to look (loop thread only).
    private readonly IHardwareRescan? _rescan;
    // Its own wall clock, not the loop's: a test's stepping loop clock must not advance twice per tick because of it.
    private long _lastRescan;
    // Notices that the system slept (loop thread only); null where the backend cannot.
    private readonly IResumeDetection? _resumeDetection;
    private static readonly TimeSpan DefaultRescanInterval = TimeSpan.FromSeconds(5);
    private readonly TimeSpan _rescanInterval; // test seam: TimeSpan.Zero rescans every tick
    // Fans that appeared without a config entry and still wait for their hand-back (loop thread only).
    private readonly Dictionary<string, PendingHandBack> _pendingHandBacks = new(StringComparer.Ordinal);

    /// <param name="StateUnknown"><see cref="HardwareRescan.AppearedStateUnknown"/> of the rescan that found it.</param>
    /// <param name="FailureLogged">Whether a failed hand-back was logged already.</param>
    private readonly record struct PendingHandBack(bool StateUnknown, bool FailureLogged);
    // Fans a rescan reported lost and not back since, for the snapshot (loop thread only).
    private readonly HashSet<string> _goneFans = new(StringComparer.Ordinal);
    // Whether the last rescan threw (loop thread only) - logged once per run of failures.
    private bool _rescanFailed;
    // Rescan in the next pass whatever is left of the interval: the system slept, no rescan went through since (loop thread only).
    private bool _rescanDue;
    // Set on the ExecuteAsync thread, read by IPC commands and by a StopAsync that may run while the setup still does.
    private volatile ControlLoop? _loop;
    private volatile CalibrationCoordinator? _calibration;
    private volatile IdentifyCoordinator? _identify;
    private volatile TachMappingCoordinator? _tachMapping;
    private volatile AppConfig? _config;  // Live-Config (Referenz-Swap atomar) - u. a. für den Kalibrier-Watchdog

    // Why the config found at start is not the one in use, for the snapshot - until the next saved change. Only the
    // loop thread (and the start before it) touches these.
    private ConfigLoadProblem? _configProblem;
    private string? _configSetAsidePath;

    private readonly object _calLock = new();
    private (string FanId, FanCalibration Cal)? _pendingCalibration;
    // The last coupling a measurement queued into _pendingTachAssignments, told apart from one the user chose - after a
    // sleep only the measured one is dropped. Under _calLock.
    private KeyValuePair<string, string?>? _measuredCoupling;

    // Serialisiert die wechselseitig ausschließenden Lüfter-Aktionen (Kalibrierung ⇄ Identifikation):
    // OnCommand kann pro IPC-Client nebenläufig laufen, daher muss „prüfen-dann-starten" atomar sein.
    private readonly object _controlLock = new();

    // Bereits gemeldete unbekannte Kurven-Quellen - dedup, damit je ID nur einmal pro Daemon-Lauf gewarnt wird.
    private readonly HashSet<string> _warnedUnknownSensors = new();

    // Fans handed back at full speed and reported (loop thread only) - a transient auto failure repeats every tick until
    // auto can be set again; cleared by the fan's next action that is no failure, so a channel flapping between full
    // speed and a failed write is not reported again at every flip.
    private readonly HashSet<string> _fullSpeedFans = new(StringComparer.Ordinal);

    // Fans whose last action failed and was reported (loop thread only) - cleared by the next action that does not fail.
    private readonly HashSet<string> _failingFans = new(StringComparer.Ordinal);

    // The value each fan was last logged at, driven by its curve or a manual setting (loop thread only). A fan written
    // the same value again every tick (manual, a curve without hysteresis) logs it at debug: at information it would put
    // one record a second into the journal and the file and push the warnings out of the live log. Dropped when the fan
    // leaves curve or manual control, so its return is logged again.
    private readonly Dictionary<string, (FanActionKind Kind, byte Pwm)> _loggedPwm = new(StringComparer.Ordinal);

    // The fail-safe the log last named, and the ticks it has held since (loop thread only). A fail-safe that holds trips
    // again every tick (a pump standstill, an over-temperature that persists): one line a tick would flood the file and
    // push the debug detail out of the live log's buffer. Named again when its kind or the wording of its reason changes
    // (another pump, a failed monitor, a sensor lost instead of none readable) - the numbers in a reason, readings that
    // change every tick, do not count -, after it ended or a tick failed, and every FailSafeLogEveryTicks ticks while it
    // holds.
    private (FailSafeState State, string? Reason) _loggedFailSafe = (FailSafeState.None, null);
    private int _failSafeTicksUnlogged;

    /// <summary>Ticks a held fail-safe goes without its line repeated - about a minute at the default interval.</summary>
    internal const int FailSafeLogEveryTicks = 60;

    [GeneratedRegex("[0-9]+")]
    private static partial Regex Digits();

    // Pumps held at full speed after a standstill as the last logged tick reported them (loop thread only).
    private HashSet<string> _latchedPumps = new(StringComparer.Ordinal);

    // Fans whose restart from a silent stop failed, as the last logged tick reported them (loop thread only).
    private HashSet<string> _restartFailed = new(StringComparer.Ordinal);

    // Set while ticks keep failing (loop thread only): the failure is logged as an error once per run.
    private bool _ticksFailing;

    // Set once a stretch without a watching client ended manual control and that was logged (loop thread only).
    private bool _unwatchedReleaseLogged;

    // Test-Seam: überschreibt das aus der Config abgeleitete Tick-Intervall (Default: aus der Config).
    private readonly TimeSpan? _tickIntervalOverride;

    // Test-Seam: injizierbare CalibrationService-Factory (Default: echte Delays), analog zum
    // bereits vorhandenen Factory-Parameter des CalibrationCoordinator.
    private readonly Func<ISensorBackend, IFanController, CalibrationService>? _calibrationFactory;

    // Test-Seam: injizierbare Warte-Funktion des Identifikations-Pulses (Default: echtes Task.Delay).
    private readonly Func<TimeSpan, CancellationToken, Task>? _identifyDelay;

    // Test-Seam: injizierbare TachometerMappingService-Factory (Default: echte Delays), analog zur
    // CalibrationService-Factory - lässt einen Test die Auto-Kopplung ohne echte Settle-Wartezeit prüfen.
    private readonly Func<ISensorBackend, IFanController, TachometerMappingService>? _tachMappingFactory;

    // Test-Seam: Obergrenze je Coordinator-Stop im Shutdown (Default: DefaultCoordinatorStopTimeout).
    // Erlaubt einem Test, den „hängender Stop"-Pfad ohne echte 3-s-Wartezeit zu prüfen.
    private readonly TimeSpan _coordinatorStopTimeout;

    // Test seam: bound on waiting for ExecuteAsync in StopAsync (default: DefaultExecuteStopTimeout).
    private readonly TimeSpan _executeStopTimeout;

    // Without root the daemon only computes and never writes - no restore and no device action either: such an
    // instance (e.g. a dev build) would otherwise act on the fans of a live daemon wherever udev makes the PWM files
    // group-writable. Test seam dryRunOverride: tests run with or without root depending on the runner (the CI
    // container runs as root); in production the real privilege check decides.
    private readonly bool _dryRun;

    // Restores wait until it is settled that no other daemon holds the IPC endpoint: until then the fans may be another
    // daemon's, so a stop that comes first (SIGTERM before ExecuteAsync runs, or while it still claims the endpoint)
    // restores nothing in StopAsync - a setup that claims it after all restores in its own finally, and under systemd
    // ExecStopPost covers the rest. A start that fails for any other reason settles
    // it as ours, so whatever a predecessor left goes back to auto.
    private volatile bool _fansAreOurs;
    private volatile bool _anotherDaemonHoldsTheEndpoint;
    // ExecuteAsync ended with an error that no stop caused (exit code 1, see DaemonHost).
    private volatile bool _failed;

    // Set only for the Windows service: it waits while another daemon holds the endpoint (see EndpointHolderWait), then
    // stops the host through _lifetime - required with it, so a missing wiring fails at start, not after the wait.
    private readonly EndpointHolderWait? _holderWait;
    private readonly IHostApplicationLifetime? _lifetime;
    private volatile bool _restartToTakeOver;

    private readonly ISystemdNotifier? _systemd;

    // Windows service only (see LoopHangWatchdog): ends the process when the loop stops beating. Never armed in a dry run,
    // which has nothing to restore.
    private readonly ILoopHeartbeat? _heartbeat;

    // Test seam: replaces HardwareChanges.Detect over the discovery read at start (default: that).
    private readonly Func<AppConfig, IReadOnlyList<HardwareChange>>? _detectHardwareChanges;

    // Test seam: the calibration check with its own clock and tolerances (default: system clock, the tick interval).
    private readonly CalibrationPlausibility? _calibrationPlausibility;

    // The guard under the synchronizing wrapper that keeps pump channels from being stopped; told which channels are
    // pumps before the first tick of every config (null in tests that do not wire it).
    private readonly PumpGuardFanController? _pumpGuard;

    // Where the calibration check's trace goes when AppConfig.PlausibilityTrace is on (beside the log; null without one),
    // the writer made on first use, and whether the last tick traced - so the switch is logged once per change.
    private readonly string? _plausibilityTracePath;
    private PlausibilityTraceWriter? _plausibilityTrace;
    private bool _plausibilityTracing;

    // A pending setPlausibilityTrace for the next tick, applied like the over-temperature limit: 0 = none.
    private const int TraceOff = 1, TraceOn = 2;
    private int _pendingPlausibilityTrace;

    // The clock of the control loop's timed checks (pump monitor, smoothing); the system clock outside tests.
    private readonly TimeProvider? _loopTime;


    /// <summary>
    /// The processor for the fail-safe suggestion. Only a suggestion: whatever goes wrong reading it must never keep the
    /// service - and with it the start restore - from starting.
    /// </summary>
    private static CpuThermal? DetectCpu()
    {
        try
        {
            return BackendFactory.DetectCpu();
        }
        catch (Exception)
        {
            return null;
        }
    }
    public ControlLoopService(
        ISensorBackend sensors, IFanController fans, IConfigStore store, IIpcServer ipc,
        ILogger<ControlLoopService> log, TimeSpan? tickInterval = null,
        Func<ISensorBackend, IFanController, CalibrationService>? calibrationFactory = null,
        Func<TimeSpan, CancellationToken, Task>? identifyDelay = null,
        TimeSpan? coordinatorStopTimeout = null,
        Func<ISensorBackend, IFanController, TachometerMappingService>? tachMappingFactory = null,
        bool? dryRunOverride = null,
        TimeSpan? executeStopTimeout = null,
        ISystemdNotifier? systemd = null,
        Func<AppConfig, IReadOnlyList<HardwareChange>>? detectHardwareChanges = null,
        CalibrationPlausibility? calibrationPlausibility = null,
        PumpGuardFanController? pumpGuard = null,
        TimeProvider? loopTime = null,
        LogStreamProvider? logStream = null,
        string? plausibilityTracePath = null,
        TimeSpan? rescanInterval = null,
        EndpointHolderWait? holderWait = null,
        IHostApplicationLifetime? lifetime = null,
        Func<SensorDriverHint?>? diagnoseSensorDrivers = null,
        ILoopHeartbeat? heartbeat = null)
    {
        if (holderWait is not null && lifetime is null)
            throw new ArgumentNullException(nameof(lifetime), "Waiting for another daemon needs the host's lifetime to stop it.");
        _holderWait = holderWait;
        _lifetime = lifetime;
        _rescanInterval = rescanInterval ?? DefaultRescanInterval;
        _plausibilityTracePath = plausibilityTracePath ?? PlausibilityTraceWriter.PathBeside(_logPath);
        _logStream = logStream;
        _pumpGuard = pumpGuard;
        _loopTime = loopTime;
        _sensors = sensors;
        _fans = fans;
        _rescan = sensors as IHardwareRescan; // the raw backend; the fan side is wrapped (guard, synchronizer)
        _resumeDetection = sensors as IResumeDetection;
        _diagnoseSensorDrivers = diagnoseSensorDrivers ?? BackendFactory.DiagnoseSensorDrivers;
        _sensorDriver = SensorDriverReport();
        _store = store;
        _ipc = ipc;
        _log = log;
        _tickIntervalOverride = tickInterval;
        _calibrationFactory = calibrationFactory;
        _identifyDelay = identifyDelay;
        _coordinatorStopTimeout = coordinatorStopTimeout ?? DefaultCoordinatorStopTimeout;
        _tachMappingFactory = tachMappingFactory;
        _dryRun = dryRunOverride ?? !Privileges.IsElevated();
        _heartbeat = heartbeat;
        _executeStopTimeout = executeStopTimeout ?? DefaultExecuteStopTimeout;
        _systemd = systemd;
        _detectHardwareChanges = detectHardwareChanges;
        _calibrationPlausibility = calibrationPlausibility;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // The whole setup sits inside the try, so the finally - and with it RestoreDefaults - runs on a failing setup too.
        try
        {
            var loop = new ControlLoop(_sensors, _fans, _dryRun, _loopTime);
            _loop = loop; // IPC commands (manual/auto) go through the loop's thread-safe methods
            var calibration = new CalibrationCoordinator(
                _sensors, _fans, _log, (fan, owner) => SuspendForCalibration(loop, fan, owner), loop.Resume,
                QueueCalibrationResult, ct, _calibrationFactory,
                failSafeTempC: CurrentFailSafeTemp, couplings: CurrentCouplings);
            _calibration = calibration;
            var identify = new IdentifyCoordinator(
                _sensors, _fans, _log, loop.Suspend, loop.Resume, ct, _identifyDelay,
                failSafeTempC: CurrentFailSafeTemp, pumps: CurrentPumps, quietPwm: CurrentQuietPwm);
            _identify = identify;
            var tachMapping = new TachMappingCoordinator(
                _sensors, _fans, _log, loop.Suspend, loop.Resume,
                QueueTachMappingResult,
                ct, _tachMappingFactory,
                failSafeTempC: CurrentFailSafeTemp, pumps: CurrentPumps, quietPwm: CurrentQuietPwm);
            _tachMapping = tachMapping;

            // A stop can overlap this setup (the host runs it in the background), and its restores must not hand a pump
            // to firmware auto before the config below has named the pumps.
            PreloadPumps();

            // The endpoint first: if another daemon answers there, the fans are its - this instance must not even run
            // the start restore below (see _fansAreOurs, StandDown). Until the handlers are set further down, the server
            // drops what a client sends; the daemon has not taken on the fans yet either.
            // The diagnosis ZIP's copy of the log file, set before the server starts so no request finds it missing.
            // Only the read runs off this loop (on a thread of the IPC server's); the answer is serialized with a
            // snapshot, on this loop.
            string? logPath = _logPath;
            _ipc.ServiceLogHandler = () => ServiceLogReader.Read(logPath);
            try
            {
                await _ipc.StartAsync(ct).ConfigureAwait(false);
            }
            catch (IpcEndpointInUseException ex) when (_holderWait is not null)
            {
                await WaitForHolderAsync(_holderWait, ex, ct).ConfigureAwait(false);
                return;
            }
            catch (IpcEndpointInUseException ex)
            {
                _anotherDaemonHoldsTheEndpoint = true;
                StandDown(ex);
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // stopped while claiming or probing the endpoint: not settled whose the fans are
            }
            catch
            {
                _fansAreOurs = true;
                throw;
            }
            _fansAreOurs = true;

            // Whatever a predecessor left behind (SIGKILL, crash) goes back to hardware auto before the first tick:
            // a fan the loaded config does not regulate would otherwise keep that PWM, and with no fan under
            // control the watchdog's blind-sensor check is off too. This holds where the backend writes the auto
            // mode outright (Linux); the Windows backend can only restore what it changed itself in this process,
            // so if another LinFan writer of this boot left a restore marker (crashed or still running) it puts the
            // fans on 100 % instead.
            // Not in a dry run (see _dryRun) - TryRestoreDefaults skips it there.
            // The config first, and the pump set from it: a pump a predecessor left at full speed must not be handed to
            // firmware auto by this restore. Loading touches no fan, and a failure here still reaches the finally restore.
            AppConfig config = LoadOrStartFresh();
            _config = config;
            _pumpGuard?.SetPumps(PumpProtection.PumpIds(config));
            TryRestoreDefaults("Start RestoreDefaults");
            WarnAboutUnknownSources(config);
            int interval = Math.Max(ConfigSanitizer.MinPollIntervalMs, config.PollIntervalMs);
            RememberDiscovery();
            _lastRescan = TimeProvider.System.GetTimestamp();

            _ipc.CommandHandler = OnCommand;
            _ipc.ClientsChanged = OnClientsChanged;
            _log.LogInformation("IPC server listening on {Path}", _ipc.Path);
            _log.LogInformation(
                "ControlLoop running · dryRun={DryRun} · {Fans} fans, {Curves} curves · interval {Interval} ms · config: {Path}",
                _dryRun, config.Fans.Count, config.Curves.Count, interval, _store.ConfigPath);
            LogDiscovery(config); // diagnosis: what the backend sees + which tach belongs to which fan

            // The config as last mapped for the snapshot, its index and its revision: mapped again only when the loop
            // swaps in a new config object (every change makes one), so clients can be sent the config only when it
            // changed.
            AppConfig? mappedConfig = null;
            IpcConfig ipcConfig = IpcConfig.Empty;
            var configIndex = new SnapshotConfigIndex(config);
            long configRevision = 0;
            IReadOnlyList<IpcHardwareChange>? hardwareChanges = null;

            TimeSpan tickInterval = _tickIntervalOverride ?? TimeSpan.FromMilliseconds(interval);
            CalibrationPlausibility plausibility = _calibrationPlausibility ?? new CalibrationPlausibility(tickInterval);
            using var timer = new PeriodicTimer(tickInterval);
            // Armed before the first pass, not after it: that pass can already write a silent stop and then hang.
            if (!_dryRun)
                _heartbeat?.Beat();
            do
            {
                // Outside the tick and never throwing: a failed rescan (or hand-back) costs only itself, never the tick.
                // After a sleep the rescan comes first - the channels may sit behind other paths now -, then the restore,
                // then the tick, whose curves take over only from sources that read again.
                bool resumed = ResumedFromSleep();
                _rescanDue |= resumed;
                bool discoveryChanged = RescanHardware(config);
                if (resumed)
                    StartOverAfterSleep(config);

                // A single failed tick must never end the daemon (it controls hardware).
                // Each stage has its own guard: a config change that fails to apply (possibly re-sent by a
                // client every few ms) must never skip loop.Tick, which carries the over-temperature watchdog.
                try
                {
                    AppConfig updated = ApplyPendingConfigChanges(config, out bool settingOnly);
                    if (!ReferenceEquals(updated, config))
                    {
                        if (updated.FailSafeTempC != config.FailSafeTempC)
                            _log.LogWarning("Fail-safe limit changed: {Old:0.#} °C → {New:0.#} °C.",
                                config.FailSafeTempC, updated.FailSafeTempC);
                        IReadOnlySet<string> pumps = PumpProtection.PumpIds(updated);
                        IReadOnlySet<string> previousPumps = PumpProtection.PumpIds(config);
                        AppConfig previous = config;
                        config = updated;
                        _config = updated; // Live-Config aktuell halten (Kalibrier-Watchdog liest sie)
                        _pumpGuard?.SetPumps(pumps); // before the first tick that uses it
                        if (!pumps.SetEquals(previousPumps))
                            CancelMeasurementsForPumpChange(previousPumps, pumps);
                        // A pump held after a standstill waits for the user; a daemon setting is no acknowledgement.
                        if (!settingOnly)
                            ReleasePumpLatches(loop, previous, updated);
                        // Every changed config has been saved (or, on reload, read back from the file) by now: the file
                        // from the start is gone or replaced, or now in use.
                        _configProblem = null;
                        _configSetAsidePath = null;
                        loop.ConfigChanged(); // apply the new curves at once, not only once the temperature drifts
                        WarnAboutUnknownSources(updated); // e.g. after a profile switch to curves with a dead source
                    }
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Changing the configuration failed - the previous configuration stays active.");
                }

                ControlTick tick;
                bool tickFailed = false;
                bool restoreFailed = false;
                bool watched = true;
                bool releasedUnwatched = false;
                try
                {
                    // No watching client, no manual control (see OnClientsChanged). Checked here rather than on the
                    // disconnect event: a command still buffered from a client that has just gone can arrive after it.
                    watched = _ipc.HasWatchingClients;
                    if (!watched)
                        releasedUnwatched = loop.ClearAllManualOverrides();

                    tick = loop.Tick(config);

                    // A write wedged in the driver holds the hardware gate: the loop's writes time out, so its curves
                    // can no longer raise a fan. Handled like a failed tick - every fan to hardware auto, past the
                    // gate - until the gate is free again.
                    if (_fans is SynchronizedFanController { GateStalled: true })
                        throw new TimeoutException("Hardware gate blocked (hanging write) - no control possible.");

                    // Fail-Safe (Übertemperatur/blind) bricht laufende Kalibrierung UND Identifikation
                    // sofort ab, damit deren Writes den sicheren Zustand nicht gleich wieder übertrampeln.
                    if (tick.FailSafeTriggered)
                    {
                        calibration.Cancel();
                        identify.Cancel();
                        tachMapping.Cancel();
                    }
                }
                catch (Exception ex)
                {
                    // A failed tick is an internal daemon error and must lead to the safe state (ARCHITECTURE
                    // §7): otherwise fans keep their last manual PWM with no watchdog for as long as it fails.
                    // Restore before logging: a blocked logger must not hold up the safe state.
                    Exception? restoreFailure = null;
                    try { ReturnAllFansToSafeAuto(); }
                    catch (Exception restoreEx) { restoreFailure = restoreEx; }
                    // Once per run of failing ticks - a cause that persists would otherwise log a trace every tick.
                    LogLevel level = _ticksFailing ? LogLevel.Debug : LogLevel.Error;
                    _log.Log(level, ex, "Tick failed - fail-safe: fans to hardware auto.");
                    if (restoreFailure is not null)
                        _log.Log(level, restoreFailure, "Fail-safe after the failed tick failed.");
                    _ticksFailing = true;
                    _loggedPwm.Clear(); // every fan went to hardware auto
                    _loggedFailSafe = (FailSafeState.None, null); // a fail-safe after the failure is named again
                    tick = FailedTick;
                    tickFailed = true;
                    restoreFailed = restoreFailure is not null;
                }

                if (!tickFailed && _ticksFailing)
                {
                    _ticksFailing = false;
                    _log.LogInformation("Control tick runs again.");
                }

                if (!tickFailed)
                    PingSystemdWatchdog();
                // Also after a failed tick whose fail-safe restore went through (a restore that hangs stops the beats
                // anyway) - not after one whose restore threw: that pass did not reach the safe state, and a loop that
                // keeps failing like that is better restarted.
                if (!_dryRun && !restoreFailed)
                    _heartbeat?.Beat();

                try
                {
                    if (!tickFailed)
                    {
                        LogTick(tick);
                        LogTickDetail(tick);
                    }
                    LogUnwatchedRelease(watched, releasedUnwatched);
                    if (!ReferenceEquals(mappedConfig, config))
                    {
                        ipcConfig = ConfigMapper.ToIpc(config);
                        configIndex = new SnapshotConfigIndex(config);
                        hardwareChanges = ReportHardwareChanges(config); // never throws: reporting must not cost the snapshot
                        mappedConfig = config;
                        configRevision++;
                    }
                    else if (discoveryChanged)
                    {
                        hardwareChanges = ReportHardwareChanges(config); // an entry found missing may be back
                    }
                    DaemonStatus status = _dryRun ? DaemonStatus.DryRun : DaemonStatus.Active;
                    IpcSnapshot snapshot = SnapshotBuilder.Build(
                        _sensors, _fans, status, _dryRun, tick, configIndex, ipcConfig, configRevision,
                        loop.ManualFanIds(), calibration.Status, identify.Status, tachMapping.Status,
                        _configProblem, _configSetAsidePath, hardwareChanges, _configResults.Current,
                        _store.ConfigPath, _logPath, _suggestedCaseType, _cpu, _sensorDriver, _goneFans);
                    // Never throws: a notice must not cost the snapshot.
                    LogPlausibilityTraceSwitch(config.PlausibilityTrace);
                    // Without a log folder there is nowhere to trace to: reported like a daemon without the switch.
                    snapshot = snapshot with
                    {
                        PlausibilityTrace = _plausibilityTracePath is null ? null : config.PlausibilityTrace,
                        ServesServiceLog = _ipc.ServiceLogHandler is not null,
                    };
                    plausibility.RecordReadings = config.PlausibilityTrace && _plausibilityTracePath is not null;
                    snapshot = WithCalibrationMismatches(snapshot, plausibility, tick, configIndex);
                    if (_logStream is not null)
                    {
                        // The records only for a client that asked for them: copying them every tick for nobody (a
                        // service without a GUI) is wasted work.
                        snapshot = snapshot with
                        {
                            Log = _ipc.HasLogStreamClients ? _logStream.Records() : null,
                            VerboseLogUntil = _logStream.VerboseUntil,
                        };
                    }
                    await _ipc.BroadcastAsync(snapshot).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Snapshot broadcast failed - skipped.");
                }
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // normal shutdown
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Includes a cancellation that no stop caused: the loop would otherwise end while the host runs on.
            _failed = true;
            throw;
        }
        finally
        {
            TryRestoreDefaults("End-of-loop RestoreDefaults");
            // After the restore: a loop that ended on its own (an error) beats no more, so a restore that hangs - behind
            // a backend lock, say - still trips the watchdog; one that is only slow finishes long before its threshold.
            // After a stop it was disarmed already (StopAsync).
            _heartbeat?.Disarm();
            if (_fansAreOurs)
                _log.LogInformation(_dryRun
                    ? "ControlLoop stopped (dry run, fans untouched)."
                    : "ControlLoop stopped - fail-safe RestoreDefaults done.");
        }
    }

    /// <summary>
    /// Tells systemd the loop is alive. Only after a tick in which the watchdog ran: a loop stuck in a hardware call
    /// or failing every tick stops pinging, and the unit's WatchdogSec= restarts the daemon (its ExecStopPost= puts
    /// the fans on hardware auto in between). Never lets a notification problem reach the loop.
    /// </summary>
    private void PingSystemdWatchdog()
    {
        try
        {
            if (_systemd is { IsEnabled: true })
                _systemd.Notify(WatchdogPing);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "systemd watchdog notification failed.");
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // From the stop request on, only the safe state may reach the hardware: a loop or coordinator write
        // that wakes up late - after the bounded waits below gave up on it - must not undo the final
        // restore. Restoring right away also reaches the safe state in ~0.5 s instead of after the waits.
        _stopping = true;
        (_fans as IManualWriteLatch)?.BlockManualWrites();
        TryRestoreDefaults("Immediate RestoreDefaults");

        try
        {
            // A running calibration ends cleanly first (its ramp stops, the fans go back to auto), BEFORE the finally
            // of ExecuteAsync runs the closing RestoreDefaults - a ramp still running could otherwise undo the safe
            // state.
            //
            // Fail-safe: each stop is waited for only for a bounded time. A coordinator stop that hangs (behind a
            // hardware write stuck in the EC or driver, say) would otherwise keep both base.StopAsync (which cancels
            // the stop token) and the finally RestoreDefaults in ExecuteAsync from ever running - systemd would SIGKILL
            // after TimeoutStopSec and skip every fail-safe restore. After the (possibly abandoned) waits base.StopAsync
            // cancels the token; the cancelled coordinator run then ends itself and the finally restores the safe state.
            if (_calibration is not null)
                await StopBoundedAsync(_calibration.StopAsync, "Calibration").ConfigureAwait(false);
            if (_identify is not null)
                await StopBoundedAsync(_identify.StopAsync, "Identification").ConfigureAwait(false);
            if (_tachMapping is not null)
                await StopBoundedAsync(_tachMapping.StopAsync, "Tach coupling").ConfigureAwait(false);

            // The hang watchdog stays armed up to here, after the restore above: the loop keeps passing during the
            // bounded waits, so a slow stop does not trip it, while a loop that hung already - and with it, behind the
            // LHM backend's lock, the restore above - still ends the process instead of lingering with the fans at
            // the hung values. From here on the loop ends on purpose.
            _heartbeat?.Disarm();

            // base.StopAsync returns (without throwing) once this token fires, even if ExecuteAsync is stuck.
            using var executeStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            executeStop.CancelAfter(_executeStopTimeout);
            await base.StopAsync(executeStop.Token).ConfigureAwait(false);
        }
        finally
        {
            // Closes the remaining window (fail-safe audit): an orphaned coordinator write that wakes up late, after
            // the stop timeout, could still overwrite the finally RestoreDefaults with a ramp value. An idempotent
            // closing restore as the VERY LAST step makes sure the last write in effect is hardware auto - in a
            // finally, so that nothing thrown above can skip it.
            TryRestoreDefaults("Final RestoreDefaults");
        }
    }

    /// <summary>
    /// Another daemon holds the IPC endpoint, so the fans are its. One that serves keeps them as they are. One that holds
    /// the endpoint without sending anything (stopped, stuck) may have left them on a low manual value with no watchdog:
    /// they go to hardware auto - the safe direction, since that daemon takes them back with its next write if it
    /// resumes. Either way this instance ends.
    /// </summary>
    private void StandDown(IpcEndpointInUseException ex)
    {
        if (ex.Serving)
        {
            _log.LogCritical("A LinFan daemon ({Holder}) already runs on {Path} - this instance ends without touching a "
                + "fan.", DescribeHolder(ex), ex.Endpoint);
            return;
        }

        _log.LogCritical("A LinFan daemon ({Holder}) holds {Path} but sends nothing (stopped or stuck?) - fans to hardware "
            + "auto, this instance ends. End the stuck process and restart the service.", DescribeHolder(ex), ex.Endpoint);
        RestoreAnotherDaemonsFans("RestoreDefaults for the stuck daemon");
    }

    private static string DescribeHolder(IpcEndpointInUseException ex) =>
        ex.HolderProcessId is { } pid ? $"process {pid}" : "process unknown";

    /// <summary>
    /// Hardware auto for fans that are not settled as this instance's (<see cref="_fansAreOurs"/>), in the cases where
    /// that is the safe direction; never in a dry run. <see cref="TryRestoreDefaults"/> covers this instance's own.
    /// </summary>
    private void RestoreAnotherDaemonsFans(string step)
    {
        if (_dryRun)
            return;
        try { _fans.RestoreDefaults(); }
        catch (Exception ex) { _log.LogError(ex, "{Step} failed.", step); }
    }

    /// <summary>Whether this instance ended because another daemon holds the IPC endpoint (exit code, see DaemonHost).</summary>
    internal bool AnotherDaemonHoldsTheEndpoint => _anotherDaemonHoldsTheEndpoint;

    /// <summary>Whether the run ended with an error that no stop caused (exit code 1, see DaemonHost).</summary>
    internal bool Failed => _failed;

    /// <summary>
    /// The Windows service's alternative to <see cref="StandDown"/> (see <see cref="EndpointHolderWait"/>): the same
    /// hands-off - hardware auto only for a holder that sends nothing, once per episode - but this instance stays until
    /// the holder is gone and then stops the host for a fresh start. Only a stop ends it otherwise, touching no fan.
    /// Every other way out - the wait failing included - starts over too: a service that ended cleanly here would leave
    /// nobody to take the fans over.
    /// </summary>
    private async Task WaitForHolderAsync(EndpointHolderWait wait, IpcEndpointInUseException ex, CancellationToken ct)
    {
        _log.LogWarning("Another LinFan daemon ({Holder}) holds {Path} - the service waits without touching a fan and "
            + "takes over once it ends.", DescribeHolder(ex), ex.Endpoint);
        if (!ex.Serving)
            HandSilentHolderFansToHardware();

        bool holderGone = false;
        try
        {
            bool probeFailureLogged = false;
            await wait.UntilGoneAsync(ex.Endpoint, ex.HolderProcessId, silentHandled: !ex.Serving,
                HandSilentHolderFansToHardware,
                probeEx =>
                {
                    if (probeFailureLogged)
                        return;
                    probeFailureLogged = true;
                    _log.LogWarning(probeEx, "Probing the other LinFan daemon failed - counted as no answer.");
                },
                ct).ConfigureAwait(false);
            holderGone = true;
        }
        catch (Exception waitEx) when (!ct.IsCancellationRequested)
        {
            _log.LogError(waitEx, "Waiting for the other LinFan daemon failed - the service starts over.");
        }

        // The holder is gone, so the fans are nobody's until the fresh process takes them: back to hardware auto (or
        // 100 % after a crashed holder, see the backend's markers) - also in case the restart does not happen.
        if (holderGone)
        {
            RestoreAnotherDaemonsFans("RestoreDefaults before the restart");
            // Hand the hardware back now, not when the host is disposed after reporting the stop: the restore armed this
            // process (its crash marker), and the service manager starts the successor 3 s after that report - it must
            // find the marker gone and the hardware library closed. Disposing again later is a no-op.
            if (!_dryRun)
            {
                try { _fans.Dispose(); }
                catch (Exception disposeEx) { _log.LogError(disposeEx, "Releasing the hardware before the restart failed."); }
            }
        }
        if (ct.IsCancellationRequested)
            return; // a stop asked for meanwhile: it ends with 0, the service manager must not start the service again
        _log.LogWarning("The service restarts to take over the fans (exit code 4). That relies on its failure actions "
            + "counting a stop with a non-zero exit code (sc failureflag LinFan 1, set by the installer): if the service "
            + "stays stopped, start it again.");
        _restartToTakeOver = true;
        _lifetime!.StopApplication(); // set whenever _holderWait is (constructor)
    }

    /// <summary>
    /// A holder that sends nothing (stopped, stuck) may have left a fan on a low manual value with no watchdog: hardware
    /// auto, the safe direction - that daemon takes them back with its next write if it resumes.
    /// </summary>
    private void HandSilentHolderFansToHardware()
    {
        _log.LogCritical("The LinFan daemon holding the endpoint sends nothing (stopped or stuck?) - fans to hardware "
            + "auto. End that process to get the fans regulated again.");
        RestoreAnotherDaemonsFans("RestoreDefaults for the silent daemon");
    }

    /// <summary>Whether this instance waited for another daemon to end and must now start over (exit code, see DaemonHost).</summary>
    internal bool RestartToTakeOver => _restartToTakeOver;

    /// <summary>
    /// The pump set from the config file, read only (no set-aside, no save - the endpoint may still turn out to be another
    /// daemon's). The setup sets it again from the config it loads; a file that cannot be read leaves it empty until then.
    /// </summary>
    private void PreloadPumps()
    {
        if (_pumpGuard is null)
            return;
        try { _pumpGuard.SetPumps(PumpProtection.PumpIds(ConfigSanitizer.Sanitize(_store.Load(), out _))); }
        catch (Exception ex) { _log.LogDebug(ex, "Reading the pump set ahead of the start failed."); }
    }

    /// <summary>RestoreDefaults is gate-bounded and does not throw by contract - the catch is a last guard.</summary>
    private void TryRestoreDefaults(string step)
    {
        if (_dryRun || !_fansAreOurs)
            return;
        try { _fans.RestoreDefaults(); }
        catch (Exception ex) { _log.LogWarning(ex, "{Step} failed.", step); }
    }

    /// <summary>
    /// Waits at most <see cref="_coordinatorStopTimeout"/> for a coordinator stop and goes on otherwise (fail-safe: the
    /// shutdown must not block behind a hanging stop). The final RestoreDefaults in <see cref="ExecuteAsync"/> restores
    /// the safe state either way.
    /// </summary>
    private async Task StopBoundedAsync(Func<Task> stop, string label)
    {
        try
        {
            // Task.Run: stop() cancels synchronously, so the coordinator's cleanup (hardware writes) can run
            // inline before stop() even returns a task - the timeout would then never get to apply.
            await Task.Run(stop).WaitAsync(_coordinatorStopTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _log.LogWarning(
                "{Coordinator} stop not done after {Ms} ms - the shutdown goes on; the finally RestoreDefaults "
                + "restores the safe state.",
                label, _coordinatorStopTimeout.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "{Coordinator} stop failed during the shutdown - the shutdown goes on.", label);
        }
    }

    /// <summary>
    /// Führt vor einem Reset/Import alle Lüfter in den sicheren Firmware-Auto-Zustand zurück: laufende
    /// Kalibrierung/Identifikation abbrechen (ihr Ergebnis ist danach gegenstandslos, und die Rampe würde
    /// sonst gegen <see cref="IFanController.RestoreDefaults"/> schreiben), GUI-Manual-Overrides fallen lassen
    /// und Hardware-Auto wiederherstellen. Ohne das bliebe ein zuvor kurvengeregelter Lüfter, der in der
    /// neuen Config fehlt, im Manual-Zustand hängen - ohne Kurve, ohne Firmware-Regelung (Fail-Safe-Lücke).
    /// Läuft auf dem Loop-Thread, wie alle anderen Hardware-Writes (dasselbe Cancel-Muster wie der Übertemp-
    /// Fail-Safe in <see cref="ExecuteAsync"/>).
    /// </summary>
    private void ReturnAllFansToSafeAuto()
    {
        try
        {
            _calibration?.Cancel();
            _identify?.Cancel();
            _tachMapping?.Cancel();
            _loop?.ClearAllManualOverrides();
        }
        finally
        {
            try
            {
                if (!_dryRun)
                    _fans.RestoreDefaults(); // the safe state must not depend on the steps before it succeeding
            }
            finally
            {
                // Every fan is on firmware auto now: without this the hysteresis would keep the curves from
                // writing again until the temperature drifts (after a failed tick there is no config change
                // that would reset it).
                _loop?.ResetFilters();
            }
        }
    }

    /// <summary>
    /// Every config change is the user's (a save, switch, calibration, coupling, reload): a pump held at full speed after
    /// a standstill goes back to its curve - a new standstill latches it again. Not a pump whose speed sensor the same
    /// change took away or replaced: back on the curve that stalled it, a new standstill might go unseen. That one waits
    /// for the user's acknowledgement.
    /// </summary>
    private static void ReleasePumpLatches(ControlLoop loop, AppConfig previous, AppConfig updated)
    {
        foreach (FanConfig fan in updated.Fans)
        {
            if (!fan.IsPump || PumpProtection.WatchedSensor(fan) is not { } sensor)
                continue;
            FanConfig? before = previous.Fans.FirstOrDefault(f => f.FanId == fan.FanId);
            if (before is not null && PumpProtection.WatchedSensor(before) == sensor)
                loop.ReleasePumpLatch(fan.FanId);
        }
    }

    /// <summary>
    /// A calibration measures its own fan, a coupling the target against the fans it throttles; once the guard floors
    /// another set than they started with, their result would be wrong - a calibration only when its own fan's marking
    /// changed. Both also discard a result whose marking changed in the last moments (see there). Identification persists
    /// nothing but wrote its throttled fans once: cancelling it lets its restore put a newly marked pump on full speed
    /// through the guard, instead of leaving it at 0 until its pulse ends.
    /// </summary>
    private void CancelMeasurementsForPumpChange(IReadOnlySet<string> before, IReadOnlySet<string> after)
    {
        var changed = new HashSet<string>(before, StringComparer.Ordinal);
        changed.SymmetricExceptWith(after);
        if (_calibration?.IsRunning == true && (_calibration.RunningFanId is not { } target || changed.Contains(target)))
        {
            _log.LogWarning("Pump marking changed - running calibration canceled.");
            _calibration.Cancel();
        }
        if (_tachMapping?.IsRunning == true)
        {
            _log.LogWarning("Pump marking changed - running tach coupling canceled.");
            _tachMapping.Cancel();
        }
        if (_identify?.IsRunning == true)
        {
            _log.LogWarning("Pump marking changed - running identification canceled.");
            _identify.Cancel();
        }
    }

    /// <summary>Applies a config the GUI sent, or one read again on request.</summary>
    /// <param name="current">The config in use.</param>
    /// <param name="settingOnly">
    /// Whether the change returned set only a daemon setting (over-temperature limit, plausibility trace): it releases no
    /// latched pump.
    /// </param>
    private AppConfig ApplyPendingConfigChanges(AppConfig current, out bool settingOnly)
    {
        settingOnly = false;
        // Kalibrier-Ergebnis (vom Coordinator-Thread) → Anlaufpunkt + Messreihe persistieren.
        (string FanId, FanCalibration Cal)? cal;
        lock (_calLock)
        {
            cal = _pendingCalibration;
            _pendingCalibration = null;
        }
        if (cal is { } c)
        {
            HardwareDevice? device = _discovery.Fans?.FirstOrDefault(f => f.Id.Value == c.FanId)?.Device;
            AppConfig merged = Sanitized(ConfigMapper.ApplyCalibration(current, c.FanId, c.Cal, device));
            _store.Save(merged);
            if (ConfigMapper.SetsMinPwm(c.Cal))
                _log.LogInformation("Calibration applied: {Fan} · MinPwm={Pwm}.", c.FanId,
                    merged.Fans.FirstOrDefault(f => f.FanId == c.FanId)?.MinPwm ?? c.Cal.StartPwm);
            else
                _log.LogInformation("Calibration applied: {Fan} · no start point found, MinPwm unchanged.", c.FanId);
            return merged;
        }

        // GUI hat eine Konfiguration gesendet → autoritativ zusammenführen, persistieren, übernehmen.
        // The last profile or curve command wins, whichever order they arrive in: a full config carries the
        // ActiveProfileId and every curve's Enabled flag, so OnCommand drops a profile switch or curve toggle still
        // pending from before it. Whatever is pending next to it therefore arrived later and has to build on it -
        // hence the save goes first, ahead of the switch and the toggles (a switch may also name a profile that only
        // this config adds).
        if (Interlocked.Exchange(ref _pendingSave, null) is { } incoming)
        {
            AppConfig candidate = ConfigMapper.Merge(current, incoming);
            if (ExceedsLimits(candidate, "Config from the GUI"))
                return current;
            AppConfig merged = Normalize(candidate);
            _store.Save(merged);
            _log.LogInformation("Config from the GUI applied & saved ({Fans} fans, {Curves} curves).",
                merged.Fans.Count, merged.Curves.Count);
            return merged;
        }

        if (Interlocked.Exchange(ref _pendingFailSafeTemp, 0) is var limit and > 0 && limit != current.FailSafeTempC)
        {
            AppConfig limited = Sanitized(current with { FailSafeTempC = limit });
            _store.Save(limited);
            settingOnly = true;
            return limited; // the loop logs the change
        }

        if (Interlocked.Exchange(ref _pendingPlausibilityTrace, 0) is var trace and > 0
            && (trace == TraceOn) != current.PlausibilityTrace)
        {
            AppConfig traced = current with { PlausibilityTrace = trace == TraceOn };
            _store.Save(traced);
            settingOnly = true;
            return traced; // the tick logs the switch
        }

        // Hardware changes the user resolved. Unlike a profile switch or toggle, a later save, import, reset or reload
        // does not supersede them: each key is resolved against the config as it is now instead.
        if (!_pendingHardware.IsEmpty)
            return ApplyHardwareCommands(current);

        // Profilwechsel (Quick-Command) → Profil-Zuordnungen anwenden, persistieren.
        if (Interlocked.Exchange(ref _pendingActiveProfile, null) is { } profileId)
        {
            // An unknown id would be persisted as the active profile, and the next start would silently fall
            // back to whichever profile comes first.
            if (!current.Profiles.Any(p => p.Id == profileId))
            {
                _log.LogWarning("Profile switch refused: unknown profile {Profile}.", profileId);
                return current;
            }
            AppConfig switched = Sanitized(ProfileService.Apply(current, profileId));
            _store.Save(switched);
            _log.LogInformation("Profile activated: {Profile}.", profileId);
            return switched;
        }

        // Curve on/off (dashboard quick command) → set the Enabled flag and persist it. A disabled curve hands its fans
        // to hardware auto in the next tick (ControlLoop); re-enabling takes effect at once (ConfigChanged after the
        // config swap in ExecuteAsync).
        if (!_pendingCurveToggles.IsEmpty)
        {
            var toggles = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (string curveId in _pendingCurveToggles.Keys)
            {
                if (_pendingCurveToggles.TryRemove(curveId, out bool enabled))
                    toggles[curveId] = enabled;
            }
            AppConfig toggled = Sanitized(ApplyCurveToggles(current, toggles));
            _store.Save(toggled);
            _log.LogInformation("Curves on/off applied: {Toggles}.",
                string.Join(", ", toggles.Select(t => $"{t.Key}={(t.Value ? "on" : "off")}")));
            return toggled;
        }

        // Tacho-Zuordnung(en) (manuell / Auto-Kopplung) → RpmSource-Override je Lüfter setzen/löschen,
        // einmal persistieren. Nur Config-Zustand, kein Hardware-Eingriff.
        if (!_pendingTachAssignments.IsEmpty)
        {
            AppConfig updated = current;
            var applied = new List<string>();
            foreach (string fanId in _pendingTachAssignments.Keys)
            {
                if (!_pendingTachAssignments.TryRemove(fanId, out string? rpmSource))
                    continue;
                updated = ConfigMapper.ApplyTachometer(updated, fanId, rpmSource, out string? previous);
                applied.Add($"{fanId}={(string.IsNullOrWhiteSpace(rpmSource) ? "(none)" : rpmSource)}"
                            + (previous is null ? "" : $" (previously on {previous})"));
            }
            AppConfig saved = Sanitized(updated);
            _store.Save(saved);
            _log.LogInformation("Tach assignment applied: {Assignments}.", string.Join(", ", applied));
            return saved;
        }

        // GUI hat einen Import geschickt → bestehende Config VOLLSTÄNDIG ersetzen (kein Merge), persistieren.
        if (Interlocked.Exchange(ref _pendingReplace, null) is { } toReplace)
        {
            int corrections;
            AppConfig replaced;
            try
            {
                AppConfig candidate = ConfigMapper.Replace(current, toReplace.Config);
                if (ExceedsLimits(candidate, "Import"))
                {
                    _configResults.Add(toReplace.RequestId, ConfigChangeOutcome.OverLimits);
                    return current;
                }
                replaced = Normalize(candidate, out corrections);
                _store.Save(replaced);
            }
            catch
            {
                // Answered, then handled as before: the caller logs it and keeps the running config.
                _configResults.Add(toReplace.RequestId, ConfigChangeOutcome.Failed);
                throw;
            }
            // Fail-Safe: zuvor kurvengeregelte Lüfter, die im Import fehlen, würden sonst im Manual-Zustand
            // hängen bleiben (nicht mehr in config.Fans → nie auf Auto zurückgestellt). Alle auf sicheres
            // Firmware-Auto; der Tick nach dem Swap regelt die im Import enthaltenen Lüfter sofort wieder.
            ReleaseAllFansAfterSave("Import");
            _log.LogInformation("Config imported & fully replaced ({Fans} fans, {Curves} curves).",
                replaced.Fans.Count, replaced.Curves.Count);
            _configResults.Add(toReplace.RequestId,
                corrections > 0 ? ConfigChangeOutcome.Corrected : ConfigChangeOutcome.Applied, corrections);
            return replaced;
        }

        // GUI hat einen Reset ausgelöst → auf Werkszustand zurück (alles leer). Die Hardware bleibt entdeckt
        // (Backends sind config-unabhängig); ohne Overrides zeigt der Snapshot rohe Hardware-Namen. Onboarding
        // wird bewusst NICHT erzwungen (OnboardingCompleted=true) - dafür gibt es den eigenen Menüpunkt.
        if (Interlocked.Exchange(ref _pendingReset, null) is { } reset)
        {
            AppConfig fresh;
            try
            {
                fresh = Normalize(ConfigMapper.Reset(current));
                _store.Save(fresh);
            }
            catch
            {
                _configResults.Add(reset.RequestId, ConfigChangeOutcome.Failed);
                throw;
            }
            // Fail-Safe: leere Config ⇒ keine Lüfter mehr in config.Fans ⇒ ein zuvor kurvengeregelter Lüfter
            // würde ohne Rückstellung im Manual-Zustand (fixer PWM) hängen. Daher alle auf Firmware-Auto.
            ReleaseAllFansAfterSave("Reset");
            _log.LogInformation("Config reset to factory defaults.");
            _configResults.Add(reset.RequestId, ConfigChangeOutcome.Applied);
            return fresh;
        }

        if (_reloadRequested)
        {
            _reloadRequested = false;
            AppConfig reloaded = LoadAndMigrate();
            _log.LogInformation("Config reloaded ({Fans} fans, {Curves} curves).",
                reloaded.Fans.Count, reloaded.Curves.Count);
            return reloaded;
        }

        return current;
    }

    /// <summary>
    /// Rejects a config from a client that exceeds <see cref="ConfigLimits"/>, before any per-entry work: the
    /// current config stays and the fans are not touched.
    /// </summary>
    private bool ExceedsLimits(AppConfig candidate, string what)
    {
        if (ConfigLimits.Check(candidate) is not { } violation)
            return false;
        _log.LogWarning("{What} refused: {Violation} - the previous config stays active.", what, violation);
        return true;
    }

    /// <summary>
    /// Returns every fan to hardware auto once an import or reset is persisted - only then, so a command that is
    /// rejected or fails to save leaves the fans (and their manual overrides) alone. A failure here must not undo
    /// the swap either: the new config is already on disk.
    /// </summary>
    private void ReleaseAllFansAfterSave(string what)
    {
        try
        {
            ReturnAllFansToSafeAuto();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "{What}: fans not fully returned to hardware auto.", what);
        }
    }

    /// <summary>
    /// Applies the pending hardware commands in one save. Each key is resolved against <paramref name="current"/> and the
    /// discovery: the entries a change covers now count, never the ones the GUI saw - one that left the change since
    /// (a calibration recorded the new device) stays, and a key that no longer resolves or changes nothing saves
    /// nothing. Fans whose entries are removed go back to hardware auto in the next tick, once the change is saved.
    /// </summary>
    private AppConfig ApplyHardwareCommands(AppConfig current)
    {
        AppConfig updated = current;
        var handBack = new List<string>();
        var applied = new List<string>();
        foreach (string key in _pendingHardware.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList())
        {
            if (!_pendingHardware.TryRemove(key, out (bool Forget, bool ResetSensorNames) command))
                continue;
            HardwareChange? change = DetectHardwareChanges(updated).FirstOrDefault(c => c.Key == key);
            if (change is null)
            {
                _log.LogInformation("Hardware change {Key} no longer exists - nothing applied.", key);
                continue;
            }

            AppConfig next = command.Forget
                ? HardwareChanges.Forget(updated, change)
                : HardwareChanges.Accept(updated, change, command.ResetSensorNames);
            if (ReferenceEquals(next, updated))
            {
                _log.LogInformation("Hardware change {Key}: nothing to apply ({Kind}).", key, change.Kind);
                continue;
            }
            updated = next;
            applied.Add(Describe(change, command.Forget, command.ResetSensorNames));
            // A dry run touches no fan, not even to hand it back.
            if (command.Forget && !_dryRun)
                handBack.AddRange(change.FanIds.Where(id => _discovery.FanIds.Contains(id) && CanControl(id)));
        }

        if (ReferenceEquals(updated, current))
            return current;
        AppConfig resolved = Normalize(updated);
        _store.Save(resolved);
        if (handBack.Count > 0)
            _loop?.HandBackToAuto(handBack);
        _log.LogInformation("Hardware change saved: {Changes}.", string.Join("; ", applied));
        return resolved;
    }

    private static string Describe(HardwareChange change, bool forget, bool resetSensorNames)
    {
        string entries = $"{change.FanIds.Count} fans, {change.SensorIds.Count} sensors";
        if (forget)
            return $"{DeviceText(change.Old)} forgotten ({entries} removed)";
        return $"{DeviceText(change.Old)} → {DeviceText(change.New)} accepted ({entries}"
               + (resetSensorNames ? ", sensor names reset)" : ")");
    }

    // The fingerprint only where it says more than the name: on Windows both are LHM's hardware name.
    private static string DeviceText(HardwareDevice? device) =>
        device is null ? "(no device)"
        : device.Fingerprint is null ? $"{device.Name} (no fingerprint)"
        : device.Fingerprint == device.Name ? device.Name
        : $"{device.Name} ({device.Fingerprint})";

    /// <summary>
    /// Setzt das <see cref="CurveConfig.Enabled"/>-Flag der genannten Kurven - sowohl in den aktiven
    /// <c>config.Curves</c> als auch in den Kurven des aktiven Profils, damit ein späterer Profilwechsel
    /// (<see cref="ProfileService.Apply"/>) den Stand nicht wieder überschreibt. Reine Funktion (testbar).
    /// </summary>
    internal static AppConfig ApplyCurveToggles(AppConfig config, IReadOnlyDictionary<string, bool> desired)
    {
        CurveConfig Flip(CurveConfig c) =>
            desired.TryGetValue(c.Id, out bool e) && e != c.Enabled ? c with { Enabled = e } : c;

        return config with
        {
            Curves = config.Curves.Select(Flip).ToList(),
            Profiles = config.Profiles
                .Select(p => p.Id == config.ActiveProfileId ? p with { Curves = p.Curves.Select(Flip).ToList() } : p)
                .ToList(),
        };
    }

    /// <summary>Loads, sanitizes and migrates the profiles; saves once when the migration changed something.</summary>
    private AppConfig LoadAndMigrate() => LoadAndMigrate(_store.Load());

    private AppConfig LoadAndMigrate(AppConfig loaded)
    {
        // A file past the limits (an older version let a client inflate it, or a hand edit) is not used; at start
        // LoadOrStartFresh sets it aside and keeps its daemon-owned limits.
        if (ConfigLimits.Check(loaded) is { } violation)
            throw new InvalidOperationException($"Config exceeds the limits: {violation}.");
        // First-Run-Signal VOR dem Speichern festhalten: existiert noch keine Config-Datei,
        // ist dies eine frische Installation (der Daemon selbst legt die Datei gleich an).
        bool existed = _store.Exists;
        AppConfig upgraded = SchemaMigration.Upgrade(loaded, out int shown);
        if (upgraded.SchemaVersion != loaded.SchemaVersion)
            _log.LogInformation("Config raised to schema {Version}: {Count} hidden fans with a curve shown again - they stay on "
                                + "their curve; the firmware controls hidden fans without a curve.",
                upgraded.SchemaVersion, shown);
        AppConfig clean = WithHardwareStamps(
            WithoutHardwareLabels(WithMovedSensorIds(Sanitized(upgraded), out int movedIds), out int labels), out int stamped);
        bool migrate = upgraded.SchemaVersion != loaded.SchemaVersion
                       || movedIds > 0
                       || labels > 0
                       || stamped > 0 // the first start after an update records the devices
                       || clean.Profiles.Count == 0
                       || clean.Profiles.Any(p => p.Curves.Count == 0)
                       || !clean.Profiles.Any(p => p.Id == clean.ActiveProfileId)
                       || clean.OnboardingCompleted is null;   // Flag muss einmalig gesetzt & persistiert werden.

        AppConfig ensured = ProfileService.EnsureProfiles(clean);

        // Onboarding-Status erstmalig festlegen: frische Installation (keine Datei) ⇒ Assistent zeigen (false);
        // bestehende Config ohne Feld (Altbestand) ⇒ als abgeschlossen behandeln (true), damit niemand genervt wird.
        if (ensured.OnboardingCompleted is null)
            ensured = ensured with { OnboardingCompleted = existed };

        if (migrate)
        {
            try
            {
                _store.Save(ensured);
                _log.LogInformation("Config migrated/initialized ({Count} profiles).", ensured.Profiles.Count);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Profile migration could not be saved.");
            }
        }
        return ensured;
    }

    /// <summary>
    /// Loads the config for the start. One the daemon cannot use must not keep it from starting: no client could
    /// then reach it to repair or reset the config, and only root could fix the file. That file is set aside for
    /// inspection and the daemon starts without curves - the start already returned every fan to hardware auto,
    /// so the firmware keeps them, and the watchdog runs as always. If the file at least parsed, its daemon-owned
    /// limits carry over: an operator's stricter over-temperature limit must not fall back to the default just
    /// because, say, a curve list was over the limits.
    /// <para>
    /// A file that could not be read at all (I/O error, access denied) is different: its content may be fine, so
    /// it stays where it is, nothing is saved, and the next start reads it again.
    /// </para>
    /// </summary>
    private AppConfig LoadOrStartFresh()
    {
        AppConfig? parsed = null;
        try
        {
            parsed = _store.Load();
            return LoadAndMigrate(parsed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogError(ex, "Config {Path} not readable - the daemon runs without curves (fans on hardware auto); "
                              + "the file stays untouched until a change from the GUI overwrites it.",
                _store.ConfigPath);
            _configProblem = ConfigLoadProblem.NotLoaded;
            return Normalize(ConfigMapper.Reset(parsed ?? AppConfig.Empty));
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Config {Path} unusable - the daemon starts without curves (fans on hardware auto).",
                _store.ConfigPath);
        }

        // Not onboarded: as on a first install, the GUI offers the setup assistant.
        AppConfig fresh = Normalize(ConfigMapper.Reset(parsed ?? AppConfig.Empty)) with { OnboardingCompleted = false };
        if (parsed is null)
            _log.LogError("Fail-safe limit of the unusable config not readable - the default {Limit:0.#} °C applies.",
                fresh.FailSafeTempC);
        _configProblem = ConfigLoadProblem.NotLoaded; // until the file is out of the way
        try
        {
            string aside = _store.SetAside();
            (_configProblem, _configSetAsidePath) = (ConfigLoadProblem.SetAside, aside);
            _log.LogWarning("Unusable config set aside: {Path}.", aside);
            _store.Save(fresh);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Replacement config in memory only - the next change from the GUI writes the file.");
        }
        return fresh;
    }

    /// <summary>
    /// The one order every config from outside goes through - IPC, import, reset, and the file at start: sanitize, then
    /// clear names that are just the hardware label, record the devices of new entries, then apply the active profile,
    /// whose curves and assignments are sanitized by then too.
    /// </summary>
    private AppConfig Normalize(AppConfig raw) => Normalize(raw, out _);

    /// <param name="corrections">
    /// How many corrections the sanitizer made (each is logged). Cleared hardware labels and recorded devices do not
    /// count: they keep what the config means.
    /// </param>
    private AppConfig Normalize(AppConfig raw, out int corrections) =>
        ProfileService.EnsureProfiles(WithHardwareStamps(
            WithoutHardwareLabels(WithMovedSensorIds(Sanitized(raw, out corrections), out _), out _), out _));

    // Old id → new id of every sensor WithMovedSensorIds moved in this run (it runs on the loop and the IPC threads).
    private readonly Dictionary<string, string> _movedSensorIds = new(StringComparer.Ordinal);

    /// <summary>
    /// Moves entries of sensors whose id changed to the id the backend reports now for the same device
    /// (<see cref="SensorIdMigration"/>) - after the sanitizer (no null lists left), before the stamps, which would
    /// otherwise record nothing for the new ids and report the old ones missing. Best effort and never throws, like
    /// <see cref="WithHardwareStamps"/>.
    /// </summary>
    private AppConfig WithMovedSensorIds(AppConfig config, out int moved)
    {
        moved = 0;
        try
        {
            IReadOnlyList<SensorDescriptor> sensors = _sensors.DiscoverSensors();
            AppConfig result = SensorIdMigration.Migrate(config, sensors, out var map);
            foreach ((string from, string to) in map)
                _log.LogInformation("Sensor {From} is now {To} (same device, stable id).", from, to);
            moved = map.Count;
            // A GUI that still had the old ids (open across the update) saves them again, as entries without a device
            // the migration cannot match: the moves of this run follow them by id.
            lock (_movedSensorIds)
            {
                foreach ((string from, string to) in map)
                    _movedSensorIds[from] = to;
                var detected = sensors.Select(d => d.Id.Value).ToHashSet(StringComparer.Ordinal);
                var stale = _movedSensorIds.Where(m => !detected.Contains(m.Key)).ToDictionary(m => m.Key, m => m.Value);
                return SensorIdMigration.Rename(result, stale);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Sensor ids not migratable - the entries keep their old ids.");
            return config;
        }
    }

    /// <summary>
    /// Records the device behind each detected entry that has none yet (<see cref="HardwareStamps"/>). Best effort and
    /// never throws: on the load path an exception here would get the user's config set aside - the entries then
    /// simply stay without a device until the next try.
    /// </summary>
    private AppConfig WithHardwareStamps(AppConfig config, out int stamped)
    {
        try
        {
            AppConfig result = HardwareStamps.Stamp(config, _fans.DiscoverFans(), _sensors.DiscoverSensors(), out stamped);
            if (stamped > 0)
                _log.LogInformation("Detected device recorded for {Count} entries.", stamped);
            return result;
        }
        catch (Exception ex)
        {
            stamped = 0;
            _log.LogWarning(ex, "Devices of the entries not determinable - they stay without a device for now.");
            return config;
        }
    }

    /// <summary>
    /// Clears own names that are just the current hardware label (<see cref="OwnNames"/>) - older GUIs and the CLI saved
    /// the label as the name, and it stayed when the hardware behind the id changed. Best effort: without a discovery the
    /// names stay as they are.
    /// </summary>
    private AppConfig WithoutHardwareLabels(AppConfig config, out int cleared)
    {
        cleared = 0;
        try
        {
            AppConfig result = OwnNames.WithoutHardwareLabels(
                config, _sensors.DiscoverSensors(), _fans.DiscoverFans(), out cleared);
            if (cleared > 0)
                _log.LogInformation("{Count} names removed that were just the hardware label.", cleared);
            return result;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Hardware labels for the name check not readable.");
            return config;
        }
    }

    private AppConfig Sanitized(AppConfig config) => Sanitized(config, out _);

    private AppConfig Sanitized(AppConfig config, out int corrections)
    {
        AppConfig clean = ConfigSanitizer.Sanitize(config, out IReadOnlyList<string> warnings);
        foreach (string warning in warnings)
            _log.LogWarning("Config corrected: {Warning}", warning);
        corrections = warnings.Count;
        return clean;
    }

    private void OnCommand(IpcCommand command)
    {
        // Before anything logs the strings: a peer's control characters would forge log or journal records.
        if (!IsWellFormed(command.Command) || !IsWellFormed(command.Target) || !IsWellFormed(command.RpmSource)
            || !IsWellFormed(command.RequestId))
        {
            _log.LogWarning("IPC command dropped: control/format characters or more than {Max} characters in Command, Target, "
                            + "RpmSource or RequestId.", ConfigLimits.MaxTextLength);
            return;
        }

        switch (command.Command)
        {
            case IpcCommand.Reload:
                _reloadRequested = true;
                break;
            case IpcCommand.SaveConfig when command.Config is { } cfg:
                // Supersedes an older pending switch and toggles (see ApplyPendingConfigChanges): a GUI builds every
                // config after its own switches and toggles, so this one already carries their result.
                Interlocked.Exchange(ref _pendingActiveProfile, null);
                _pendingCurveToggles.Clear();
                Interlocked.Exchange(ref _pendingSave, cfg);
                break;
            case IpcCommand.ReplaceConfig when command.Config is { } cfg:
                if (Interlocked.Exchange(ref _pendingReplace, new PendingReplace(cfg, command.RequestId)) is { } replacedImport)
                {
                    _log.LogWarning("Import dropped: a newer import arrived before it was applied.");
                    _configResults.Add(replacedImport.RequestId, ConfigChangeOutcome.Superseded);
                }
                break;
            case IpcCommand.ResetConfig:
                if (Interlocked.Exchange(ref _pendingReset, new PendingReset(command.RequestId)) is { } replacedReset)
                {
                    _log.LogInformation("Reset merged: another one arrived before the first was applied.");
                    _configResults.Add(replacedReset.RequestId, ConfigChangeOutcome.Superseded);
                }
                break;
            case IpcCommand.SetManualPwm when command.Target is { } fan && command.Value is { } pwm:
                SetManualPwm(fan, pwm);
                break;
            case IpcCommand.SetFanAuto when command.Target is { } fan:
                _loop?.SetManualOverride(fan, null);
                _log.LogInformation("Manual off: {Fan} → back to curve/auto", fan);
                break;
            case IpcCommand.StartCalibration or IpcCommand.Identify or IpcCommand.StartTachMapping when _dryRun:
                // These drive a fan themselves, past the loop's dry run (see _dryRun).
                _log.LogWarning("{Command} refused: dry run - without root the daemon controls no fan.", command.Command);
                break;
            case IpcCommand.StartCalibration when command.Target is { } fan:
                StartDeviceAction(fan, CalibrationAction, f => _calibration?.Start(f), f => _calibration?.ReportBusy(f));
                break;
            case IpcCommand.Identify when command.Target is { } fan:
                StartDeviceAction(fan, IdentifyAction, f => _identify?.Start(f), refuse: null);
                break;
            case IpcCommand.StartTachMapping when command.Target is { } fan:
                StartDeviceAction(fan, CouplingAction, f => _tachMapping?.Start(f), f => _tachMapping?.ReportBusy(f));
                break;
            case IpcCommand.CancelTachMapping:
                _tachMapping?.Cancel();
                break;
            case IpcCommand.CancelCalibration:
                _calibration?.Cancel();
                break;
            case IpcCommand.SetFanTachometer when command.Target is { } fan:
                // Fail-safe-neutral (kein Antreiben): nur das RpmSource-Override in der Config setzen/löschen.
                // Each accepted id becomes a persisted fan entry, so only discovered fans and speed sensors count.
                Discovery discovery = _discovery;
                if (!discovery.FanIds.Contains(fan)
                    || (!string.IsNullOrWhiteSpace(command.RpmSource) && !discovery.RpmSensorIds.Contains(command.RpmSource.Trim())))
                {
                    _log.LogWarning("Tach assignment refused: fan or speed sensor not detected.");
                    break;
                }
                // One sensor, one fan: the GUI offers no sensor another detected fan is coupled to. A measured coupling
                // (QueueTachMappingResult) takes the sensor over instead - the measurement outranks an earlier choice.
                if (CoupledToOtherDetectedFan(fan, command.RpmSource) is { } holder)
                {
                    _log.LogWarning("Tach assignment refused: {Sensor} is already assigned to {Holder}.",
                        command.RpmSource!.Trim(), holder);
                    break;
                }
                lock (_calLock)
                {
                    if (_measuredCoupling?.Key == fan)
                        _measuredCoupling = null; // the user's now, even if it names the same sensor
                    _pendingTachAssignments[fan] = command.RpmSource;
                }
                _log.LogInformation("Tach assignment: {Fan} → {Sensor}", fan,
                    string.IsNullOrWhiteSpace(command.RpmSource) ? "(none)" : command.RpmSource);
                break;
            case IpcCommand.SetActiveProfile when command.Target is { } profileId:
                Interlocked.Exchange(ref _pendingActiveProfile, profileId);
                break;
            case IpcCommand.SetCurveEnabled when command.Target is { } curveId && command.Value is { } flag:
                if (_config?.Curves.Any(c => c.Id == curveId) != true)
                {
                    _log.LogWarning("Curve on/off refused: no curve with this id in the active config.");
                    break;
                }
                _pendingCurveToggles[curveId] = flag != 0;
                break;
            case IpcCommand.AcceptHardware or IpcCommand.ForgetHardware when command.Target is { } key:
                QueueHardwareCommand(command.Command == IpcCommand.ForgetHardware, key, command.Value);
                break;
            case IpcCommand.SetFailSafeTemp when command.Value is { } limit:
                if (limit is < IpcCommand.MinFailSafeTempC or > IpcCommand.MaxFailSafeTempC)
                {
                    _log.LogWarning("Fail-safe limit refused: {Limit} °C is outside {Min}-{Max} °C.",
                        limit, IpcCommand.MinFailSafeTempC, IpcCommand.MaxFailSafeTempC);
                    break;
                }
                Interlocked.Exchange(ref _pendingFailSafeTemp, limit);
                break;
            case IpcCommand.SetPlausibilityTrace when command.Value is 0 or 1 && _plausibilityTracePath is not null:
                Interlocked.Exchange(ref _pendingPlausibilityTrace, command.Value == 1 ? TraceOn : TraceOff);
                break;
            case IpcCommand.SetVerboseLog when command.Value is 0 or 1 && _logStream is not null:
                {
                    // Only a change is logged - a repeated command must not flood the journal or push records out of the
                    // stream. Logged before switching off and after switching on, so both ends show at debug's edge.
                    bool on = command.Value == 1, wasOn = _logStream.VerboseUntil is not null;
                    if (!on && wasOn)
                        _log.LogInformation("Verbose log off.");
                    _logStream.SetVerbose(on);
                    if (on && !wasOn)
                        _log.LogInformation("Verbose log on for {Minutes} minutes (live view only).",
                            IpcCommand.VerboseLogMinutes);
                    break;
                }
            case IpcCommand.AcknowledgePumpStop when command.Target is { } fan:
                _loop?.ReleasePumpLatch(fan);
                _log.LogInformation("Pump standstill acknowledged: {Fan}.", fan);
                break;
            default:
                // No branch matched: an unknown command (a typo, say) OR a known one with a missing/invalid
                // Target/Value/Config (the when guards). Reported instead of swallowed (AGENTS.md: report errors and
                // uncertainty). No payload (config) is logged - only whether one came along.
                _log.LogWarning(
                    "IPC command ignored (unknown or incomplete): {Command} "
                    + "(Target={Target}, Value={Value}, HasConfig={HasConfig}).",
                    command.Command, command.Target, command.Value, command.Config is not null);
                break;
        }
    }

    private const string CalibrationAction = "Calibration";
    private const string IdentifyAction = "Identification";
    private const string CouplingAction = "Tach coupling";

    /// <summary>
    /// Starts a device action (<paramref name="action"/>: one of the names above) on <paramref name="fan"/> unless the fan
    /// is not controllable or another of them runs. Checked and started under one lock: OnCommand runs per IPC client
    /// concurrently, so check-then-start must be atomic. The real run state (IsRunning) counts, not Status.Running - that
    /// flips to false while a run's finally still resumes its fans. A refusal because another action runs goes to
    /// <paramref name="refuse"/> (the action's coordinator reports it in its status, so no GUI waits out a timeout).
    /// Identification reports nothing: no GUI waits for its end, and a refused one is simply not flashed.
    /// </summary>
    private void StartDeviceAction(string fan, string action, Action<FanId> start, Action<FanId>? refuse)
    {
        lock (_controlLock)
        {
            if (!CanControl(fan))
            {
                _log.LogWarning("{Action} refused: {Fan} is not controllable.", action, fan);
                return;
            }
            string? running =
                action != CalibrationAction && _calibration?.IsRunning == true ? CalibrationAction
                : action != IdentifyAction && _identify?.IsRunning == true ? IdentifyAction
                : action != CouplingAction && _tachMapping?.IsRunning == true ? CouplingAction
                : null;
            if (running is not null)
            {
                _log.LogWarning("{Action} refused: {Running} is running.", action, running);
                refuse?.Invoke(new FanId(fan));
                return;
            }
            start(new FanId(fan));
        }
    }

    /// <summary>
    /// A manual value from a client. Refused for a fan its calibration measures: the calibration ended the manual value it
    /// found (<see cref="SuspendForCalibration"/>), and one set meanwhile would be written over the fresh curve once the
    /// fan is handed back. Under the lock the calibration starts in, so the two cannot interleave.
    /// </summary>
    private void SetManualPwm(string fan, int pwm)
    {
        byte value = (byte)Math.Clamp(pwm, 0, 255);
        if (!CanControl(fan))
        {
            _log.LogWarning("Manual refused: {Fan} is not controllable.", fan);
            return;
        }
        lock (_controlLock)
        {
            if (_calibration?.RunningFanId == fan)
            {
                _log.LogWarning("Manual refused: {Fan} is being calibrated.", fan);
                return;
            }
            _loop?.SetManualOverride(fan, value);
        }
        // Debug, not information: one slider drag sends many commands (despite the GUI throttle) - at information they
        // would flood the logs. The end state shows in the snapshot.
        _log.LogDebug("Manual: {Fan} → pwm {Pwm}", fan, value);
    }

    /// <summary>
    /// Takes <paramref name="fanId"/> off the loop for its calibration and ends a manual value on it: the loop would write
    /// that old value again once the calibration hands the fan back, over the curve the user just calibrated for. Every
    /// client follows from the snapshot (the overview's switch, manual control in the settings). Suspended first, so no
    /// tick in between drives the fan; releasing manual is the safe direction - after the calibration the curve (or
    /// hardware auto, see the loop's release of a manual fan) takes over. A new manual value for the fan is refused until
    /// the calibration ends (<see cref="OnCommand"/>). Identification and coupling keep a manual value: they are short,
    /// and the fan goes back to what the user set.
    /// </summary>
    private void SuspendForCalibration(ControlLoop loop, string fanId, FanControlState owner)
    {
        loop.Suspend(fanId, owner);
        if (loop.ClearManualOverride(fanId))
            _log.LogInformation("Manual off: {Fan} → calibration takes over, then the curve/auto", fanId);
    }

    private static bool IsWellFormed(string? field) =>
        field is null || (field.Length <= ConfigLimits.MaxTextLength && UntrustedText.IsClean(field));

    /// <summary>Übergibt ein Kalibrier-Ergebnis (vom Coordinator-Thread) zur Persistenz an den Tick-Loop.</summary>
    private void QueueCalibrationResult(string fanId, FanCalibration cal)
    {
        if (_stopping)
            return;
        lock (_calLock)
            _pendingCalibration = (fanId, cal);
    }

    /// <summary>Übergibt eine Auto-Kopplung (vom Coordinator-Thread) zur Persistenz an den Tick-Loop.</summary>
    private void QueueTachMappingResult(string fanId, string? tachId)
    {
        if (_stopping)
            return;
        lock (_calLock)
        {
            _measuredCoupling = new(fanId, tachId);
            _pendingTachAssignments[fanId] = tachId;
        }
    }

    /// <summary>
    /// Queues <c>acceptHardware</c>/<c>forgetHardware</c> for a change the last snapshot reported. A forget is refused
    /// while a device action runs on one of the change's fans or its result waits to be saved: that result would put the
    /// fan's entry right back, and the fan belongs to the action until it ends. Checked and queued under the lock the
    /// starts of those actions take.
    /// </summary>
    private void QueueHardwareCommand(bool forget, string key, int? value)
    {
        string what = forget ? "Forget device" : "Accept device";
        if (value is not (null or 0 or 1))
        {
            _log.LogWarning("{What} refused: value {Value} is neither 0 nor 1.", what, value);
            return;
        }
        HardwareChange? change = _reportedChanges.FirstOrDefault(c => c.Key == key);
        if (change is null)
        {
            _log.LogWarning("{What} refused: no reported hardware change with this key.", what);
            return;
        }

        lock (_controlLock)
        {
            if (forget && DeviceActionOn(change.FanIds) is { } action)
            {
                _log.LogWarning("Forget device refused: {Action} on an affected fan.", action);
                return;
            }
            _pendingHardware[key] = (forget, value == 1);
        }
        _log.LogInformation("{What}: {Key} queued.", what, key);
    }

    /// <summary>The device action that runs, or whose result waits, on one of <paramref name="fanIds"/>; <c>null</c> if none.</summary>
    private string? DeviceActionOn(IReadOnlyList<string> fanIds)
    {
        if (fanIds.Count == 0)
            return null;
        if (_calibration is { IsRunning: true } calibration
            && (calibration.RunningFanId is not { } calibrating || fanIds.Contains(calibrating)))
            return "calibration running";
        lock (_calLock)
        {
            if (_pendingCalibration is { } result && fanIds.Contains(result.FanId))
                return "calibration being saved";
        }
        // Identification and coupling take every controllable fan, not only their target.
        if (fanIds.Any(_discovery.FanIds.Contains))
        {
            if (_identify?.IsRunning == true)
                return "identification running";
            if (_tachMapping?.IsRunning == true)
                return "tach coupling running";
        }
        return null;
    }

    private IReadOnlyList<HardwareChange> DetectHardwareChanges(AppConfig config)
    {
        if (_detectHardwareChanges is { } detect)
            return detect(config);
        return _discovery is { Fans: { } fans, Sensors: { } sensors }
            ? HardwareChanges.Detect(config, fans, sensors, _dryRun)
            : [];
    }

    /// <summary>
    /// The hardware changes of <paramref name="config"/> for the snapshot, <c>null</c> when there are none. Logs each
    /// change once per run. Never throws: a failure reports none (and is logged once), the tick and its snapshot go on.
    /// </summary>
    private IReadOnlyList<IpcHardwareChange>? ReportHardwareChanges(AppConfig config)
    {
        try
        {
            IReadOnlyList<HardwareChange> changes = DetectHardwareChanges(config);
            List<IpcHardwareChange> reported = changes.Select(SnapshotBuilder.ToIpc).ToList();
            _reportedChanges = changes;
            foreach (HardwareChange change in changes)
            {
                if (!_loggedHardwareChanges.Add(change.Key))
                    continue;
                string fans = change.FanIds.Count == 0 ? "-" : string.Join(", ", change.FanIds);
                if (change.Kind == HardwareChangeKind.Replaced)
                    _log.LogWarning("Device replaced: {Old} → {New} · fans: {Fans} · {Sensors} sensors - the GUI asks whether "
                                    + "the entries are kept or set up anew.",
                        DeviceText(change.Old), DeviceText(change.New), fans, change.SensorIds.Count);
                else
                    _log.LogInformation("Device not found: {Old} · fans: {Fans} · {Sensors} sensors.",
                        DeviceText(change.Old), fans, change.SensorIds.Count);
            }
            return reported.Count == 0 ? null : reported;
        }
        catch (Exception ex)
        {
            _reportedChanges = [];
            if (!_hardwareChangesFailed)
                _log.LogWarning(ex, "Hardware changes not determinable - none are reported.");
            _hardwareChangesFailed = true;
            return null;
        }
    }

    /// <summary>
    /// Adds the calibration check's findings to the snapshot (<see cref="SnapshotBuilder.WithCalibrationMismatches"/>).
    /// A notice must not cost the snapshot: if the check fails, the snapshot goes out without findings, logged once per
    /// run. The check only reads what the snapshot read, so the tick is long done and nothing here reaches a fan.
    /// </summary>
    private IpcSnapshot WithCalibrationMismatches(
        IpcSnapshot snapshot, CalibrationPlausibility plausibility, ControlTick tick, SnapshotConfigIndex config)
    {
        try
        {
            IpcSnapshot checkedSnapshot = SnapshotBuilder.WithCalibrationMismatches(snapshot, plausibility, tick, config, _dryRun);
            TracePlausibility(plausibility); // here: only a check that ran has readings of this tick
            return checkedSnapshot;
        }
        catch (Exception ex)
        {
            if (!_calibrationCheckFailed)
                _log.LogWarning(ex, "Calibration not comparable with the speed - no deviations are reported.");
            _calibrationCheckFailed = true;
            return snapshot;
        }
    }

    /// <summary>Logs a switch of <see cref="AppConfig.PlausibilityTrace"/> once per change.</summary>
    private void LogPlausibilityTraceSwitch(bool enabled)
    {
        if (enabled == _plausibilityTracing)
            return;
        _plausibilityTracing = enabled;
        if (!enabled)
            _log.LogInformation("Plausibility trace off.");
        else if (_plausibilityTracePath is null)
            _log.LogWarning("Plausibility trace requested, but there is no log folder - nothing is written.");
        else
            _log.LogInformation("Plausibility trace on: {Path}", _plausibilityTracePath);
    }

    /// <summary>
    /// Writes the readings the check just compared to the trace file when <see cref="AppConfig.PlausibilityTrace"/> is on.
    /// A diagnostic only: it never throws and never touches what the tick did.
    /// </summary>
    private void TracePlausibility(CalibrationPlausibility plausibility)
    {
        if (!plausibility.RecordReadings)
            return;
        try
        {
            (_plausibilityTrace ??= new PlausibilityTraceWriter(_plausibilityTracePath!, _loopTime)).Write(plausibility.Readings);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Plausibility trace not writable.");
        }
    }

    private void RememberDiscovery()
    {
        try
        {
            List<FanDescriptor> fans = _fans.DiscoverFans().ToList();
            List<SensorDescriptor> sensors = _sensors.DiscoverSensors().ToList();
            _discovery = new Discovery(
                fans.Select(f => f.Id.Value).ToHashSet(StringComparer.Ordinal),
                sensors.Where(s => s.Kind == SensorKind.FanRpm).Select(s => s.Id.Value).ToHashSet(StringComparer.Ordinal),
                fans, sensors);
        }
        catch (Exception ex)
        {
            // Without it no tach assignment is accepted and no hardware change reported - degraded, but the daemon keeps
            // running.
            _log.LogWarning(ex, "Discovery not readable - tach assignments are refused, hardware changes not "
                                + "reported.");
        }
    }

    /// <summary>What the backend discovered, as the IPC thread reads it; the descriptors are null until read, or if discovery failed.</summary>
    private sealed record Discovery(
        IReadOnlySet<string> FanIds, IReadOnlySet<string> RpmSensorIds,
        IReadOnlyList<FanDescriptor>? Fans, IReadOnlyList<SensorDescriptor>? Sensors)
    {
        public static readonly Discovery None = new(new HashSet<string>(), new HashSet<string>(), null, null);
    }

    /// <summary>
    /// Every <see cref="DefaultRescanInterval"/> asks the backend for hardware that came or went (<see cref="IHardwareRescan"/>);
    /// <c>true</c> if something did. Then the discovery the IPC thread checks against is read again and the change is
    /// logged. A fan that is new or came back is in an unknown state: without a config entry it is handed back like the
    /// start restore does (<see cref="HandBackPending"/>); with one the loop forgets its hysteresis, so its curve writes it
    /// in the next tick instead of holding a value the hardware may no longer have. Not while the hardware gate is stalled.
    /// Never throws: a failing rescan is logged once per run of failures and costs only itself. One a sleep asked for
    /// (<see cref="_rescanDue"/>) is tried again in the next pass: until then the writes may go to another chip's files.
    /// </summary>
    private bool RescanHardware(AppConfig config)
    {
        if (_rescan is null || _fans is SynchronizedFanController { GateStalled: true })
            return false;
        bool changed = false;
        if (_rescanDue || TimeProvider.System.GetElapsedTime(_lastRescan) >= _rescanInterval)
        {
            _lastRescan = TimeProvider.System.GetTimestamp();
            changed = TryRescan(config);
            _rescanDue &= _rescanFailed;
            _sensorDriver = SensorDriverReport();
        }
        HandBackPending(config); // also a hand-back that failed before: tried again every tick
        return changed;
    }

    /// <summary>
    /// Whether the system slept since the last pass. Not asked while the hardware gate is stalled: the answer is given once,
    /// and the loop puts every fan on hardware auto then anyway. Never throws.
    /// </summary>
    private bool ResumedFromSleep()
    {
        if (_resumeDetection is null || _fans is SynchronizedFanController { GateStalled: true })
            return false;
        try
        {
            return _resumeDetection.ResumedSinceLastCheck();
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Asking the backend about a resume failed.");
            return false;
        }
    }

    /// <summary>
    /// After a sleep the loop starts over like the daemon does: the chips lost their power, so nobody knows what the fans
    /// do. Running device actions end, manual values go, every fan gets its safe state; the tick that follows applies the
    /// curves from scratch, a fan whose sources do not read yet stays on the firmware, and the blind watchdog counts as
    /// always. A result measured across the sleep is dropped. A channel the restore may have missed is handed back again:
    /// one without a config entry here (<see cref="HandBackPending"/>), the others by the loop. Never throws.
    /// </summary>
    private void StartOverAfterSleep(AppConfig config)
    {
        Exception? failure = null;
        try { ReturnAllFansToSafeAuto(); }
        catch (Exception ex) { failure = ex; }
        try
        {
            bool stateUnknown = _resumeDetection!.ResumedStateUnknown;
            _loop?.ResumedFromSleep(stateUnknown ? config.Fans.Select(f => f.FanId) : []);
            if (!_dryRun)
            {
                foreach (FanDescriptor fan in _discovery.Fans ?? [])
                {
                    if (fan.CanControl && !config.Fans.Any(f => f.FanId == fan.Id.Value))
                        _pendingHandBacks[fan.Id.Value] = new PendingHandBack(stateUnknown, false);
                }
            }
            string? dropped = DropMeasuredResults();
            _loggedPwm.Clear(); // every fan went to hardware auto
            _log.LogInformation("Resumed from sleep: every fan starts over from hardware auto, then its curve takes over.");
            if (dropped is not null)
                _log.LogWarning("Discarded after the sleep, measure again: {Results}.", dropped);
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }
        if (failure is not null)
            _log.LogError(failure, "Starting over after a sleep failed in part - the tick goes on.");
    }

    /// <summary>
    /// Drops the results of a calibration or coupling that wait to be saved, after both were canceled (a canceled run
    /// publishes nothing more): one that ended since the resume was measured across the sleep. Returns what was dropped.
    /// </summary>
    private string? DropMeasuredResults()
    {
        var dropped = new List<string>();
        lock (_calLock)
        {
            if (_pendingCalibration is { } calibration)
                dropped.Add($"calibration of {calibration.FanId}");
            _pendingCalibration = null;
            if (_measuredCoupling is { } coupling && _pendingTachAssignments.TryRemove(coupling))
                dropped.Add($"speed sensor of {coupling.Key}");
            _measuredCoupling = null;
        }
        return dropped.Count == 0 ? null : string.Join(", ", dropped);
    }

    /// <summary>
    /// The snapshot's driver hint: a load command only where loading may help (none loaded yet). It is this daemon's own
    /// executable - <c>dotnet LinFan.Daemon.dll</c> for a framework-dependent install - so the GUI runs no path of its own.
    /// Without a platform diagnosis (Windows) the backend's own, from when it opened, stands - a driver installed since
    /// needs a restart of the service, so the hint stays until then.
    /// </summary>
    private IpcSensorDriver? SensorDriverReport()
    {
        SensorDriverHint? hint;
        try
        {
            hint = _diagnoseSensorDrivers() ?? (_sensors as IBackendDiagnostics)?.MissingDriver;
        }
        catch (Exception)
        {
            return null; // a report: it must never cost the tick it runs in
        }
        return SensorDriverReport(hint, Environment.ProcessPath, typeof(ControlLoopService).Assembly.Location);
    }

    /// <summary>Test seam: the report for <paramref name="hint"/> from a daemon run as <paramref name="process"/>.</summary>
    internal static IpcSensorDriver? SensorDriverReport(SensorDriverHint? hint, string? process, string assembly)
    {
        if (hint is null)
            return null;
        IReadOnlyList<string>? command = null;
        if (hint.Problem == SensorDriverProblem.NotLoaded && process is not null)
            command = Path.GetFileNameWithoutExtension(process) == "dotnet" ? [process, assembly, "load-driver"] : [process, "load-driver"];
        return new IpcSensorDriver(hint.Problem.ToString(), hint.Driver, command);
    }

    private bool TryRescan(AppConfig config)
    {
        HardwareRescan? found;
        try
        {
            found = _rescan!.Rescan();
            _rescanFailed = false;
        }
        catch (Exception ex)
        {
            if (!_rescanFailed)
                _log.LogWarning(ex, "Hardware rescan failed - newly plugged fans and sensors appear only after a successful "
                                    + "rescan or a restart of the service.");
            _rescanFailed = true;
            return false;
        }
        if (found is null)
            return false;

        // Before anything below can throw: a rescan reports each change once, a missed return would stay gone for good.
        foreach (FanId id in found.Lost)
            _goneFans.Add(id.Value);
        foreach (FanId id in found.Appeared)
            _goneFans.Remove(id.Value);

        try
        {
            Discovery before = _discovery;
            RememberDiscovery();
            foreach (FanId id in found.Lost)
                _pendingHandBacks.Remove(id.Value); // its writes fail now; it comes back as appeared
            foreach (FanId id in found.Appeared)
            {
                if (config.Fans.Any(f => f.FanId == id.Value))
                    _loop?.ChannelAppeared(id.Value, found.AppearedStateUnknown);
                else if (!_dryRun && _discovery.Fans?.FirstOrDefault(f => f.Id == id)?.CanControl == true) // a dry run touches no fan
                    _pendingHandBacks.TryAdd(id.Value, new PendingHandBack(found.AppearedStateUnknown, false));
            }
            LogRescan(found, before, _discovery); // after the hand-backs: a log that fails must not cost them
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Result of the hardware rescan not processable.");
        }
        return true;
    }

    private void LogRescan(HardwareRescan found, Discovery before, Discovery after)
    {
        foreach (SensorDescriptor sensor in after.Sensors?.Where(s => before.Sensors?.Any(o => o.Id == s.Id) != true) ?? [])
            _log.LogInformation("Newly detected: sensor {Sensor} ({Name}).", sensor.Id, sensor.Name);
        foreach (FanDescriptor fan in after.Fans ?? [])
        {
            FanDescriptor? old = before.Fans?.FirstOrDefault(o => o.Id == fan.Id);
            if (old is null)
                _log.LogInformation("Newly detected: fan {Fan} ({Name}) · controllable={CanControl} · speed sensor {Tach}.",
                    fan.Id, fan.Name, fan.CanControl, fan.Tachometer?.Value ?? "-");
            else if (found.Appeared.Contains(fan.Id))
                _log.LogInformation("Fan {Fan} is back.", fan.Id);
            else if (old.Tachometer != fan.Tachometer)
                _log.LogInformation("Fan {Fan}: speed sensor {Tach} detected.", fan.Id, fan.Tachometer?.Value ?? "-");
        }
        foreach (FanId id in found.Lost)
            _log.LogWarning("Fan {Fan} is gone (device removed or driver unloaded) - it stays listed until it comes back or "
                            + "the service restarts.", id);
        foreach ((string chip, string ids) in ByChip(found.SensorsLost, after))
            _log.LogWarning("Sensors of {Chip} are gone (device removed or driver unloaded) - they read n/a until the device "
                            + "comes back: {Sensors}.", chip, ids);
        foreach ((string chip, string ids) in ByChip(found.SensorsBack, after))
            _log.LogInformation("Sensors of {Chip} are back: {Sensors}.", chip, ids);
    }

    /// <summary>Sensors grouped by the device they belong to (a sensor whose backend names none stands alone), for one log line each.</summary>
    private static IEnumerable<(string Chip, string Ids)> ByChip(IReadOnlyList<SensorId> sensors, Discovery discovery) =>
        sensors
            .GroupBy(id => discovery.Sensors?.FirstOrDefault(s => s.Id == id)?.Device is { Name.Length: > 0 } device
                ? device.Name
                : id.Value)
            .Select(g => (g.Key, string.Join(", ", g.Select(id => id.Value))));

    /// <summary>
    /// Hands back the fans that appeared without a config entry: hardware auto, a channel without one full speed unless the
    /// backend knows it untouched (<see cref="HardwareRescan.AppearedStateUnknown"/>) - the safe state the start restore
    /// gives every fan. One that fails stays pending and is tried again; one that got an entry
    /// meanwhile is the loop's. Held while an identification or coupling runs: those throttle every controllable fan for
    /// their measurement, a hand-back in between could skew it, and they restore every fan when they end. So is a fan that is
    /// being calibrated or has a manual value: it is driven, and handed back by whoever drives it.
    /// </summary>
    private void HandBackPending(AppConfig config)
    {
        if (_pendingHandBacks.Count == 0 || _identify?.IsRunning == true || _tachMapping?.IsRunning == true)
            return;
        foreach ((string fanId, PendingHandBack pending) in _pendingHandBacks.ToList())
        {
            if (config.Fans.Any(f => f.FanId == fanId))
            {
                _pendingHandBacks.Remove(fanId);
                continue;
            }
            if (_calibration?.RunningFanId == fanId || _loop?.HasManualOverride(fanId) == true)
                continue;
            var id = new FanId(fanId);
            try
            {
                try
                {
                    _fans.SetMode(id, FanMode.Auto);
                }
                catch (NotSupportedException)
                {
                    if (pending.StateUnknown)
                        _fans.SetPwm(id, byte.MaxValue); // no auto mode; one the backend knows untouched is left as it is
                }
                _pendingHandBacks.Remove(fanId);
            }
            catch (Exception ex)
            {
                // Auto did not go through: full speed meanwhile, like the backends' own restore - auto is tried again.
                try { _fans.SetPwm(id, byte.MaxValue); }
                catch { /* stays pending either way */ }
                if (!pending.FailureLogged)
                    _log.LogWarning(ex, "Fan {Fan} could not be set to hardware auto - full speed, will be tried again.", fanId);
                _pendingHandBacks[fanId] = pending with { FailureLogged = true };
            }
        }
    }

    /// <summary>The detected fan other than <paramref name="fanId"/> coupled to <paramref name="sensorId"/>, or <c>null</c>.</summary>
    private string? CoupledToOtherDetectedFan(string fanId, string? sensorId)
    {
        if (string.IsNullOrWhiteSpace(sensorId))
            return null;
        string sensor = sensorId.Trim();
        return CurrentCouplings().FirstOrDefault(f =>
            f.FanId != fanId && f.RpmSource == sensor && _discovery.FanIds.Contains(f.FanId))?.FanId;
    }

    /// <summary>The live config's over-temperature limit, for the device actions' own watchdogs.</summary>
    private double CurrentFailSafeTemp() => _config?.FailSafeTempC ?? CalibrationOptions.DefaultFailSafeTempC;

    /// <summary>The PWM that holds a fan slowest by its calibration in the live config, for the device actions that throttle it.</summary>
    private byte CurrentQuietPwm(string fanId) =>
        CalibrationService.QuietPwm(_config?.Fans.FirstOrDefault(f => f.FanId == fanId)?.Calibration);

    /// <summary>The live config's pump channels, which the device actions leave as they are.</summary>
    private IReadOnlySet<string> CurrentPumps() =>
        _config is { } config ? PumpProtection.PumpIds(config) : new HashSet<string>();

    /// <summary>
    /// The live config's fans with the tach assignments still waiting for the next tick laid over them (without taking
    /// them out): the onboarding starts a calibration right after a coupling reports its match, and a second
    /// assignment of the same sensor must see the first.
    /// </summary>
    private IReadOnlyList<FanConfig> CurrentCouplings()
    {
        AppConfig config = _config ?? AppConfig.Empty;
        foreach ((string fanId, string? rpmSource) in _pendingTachAssignments)
            config = ConfigMapper.ApplyTachometer(config, fanId, rpmSource, out _);
        return config.Fans;
    }

    /// <summary>
    /// Diagnostic dump at start: what the backend discovers (the devices behind the channels, temperature and speed
    /// sensors with their current value) and - most important for diagnosing "no tach signal" remotely - which speed
    /// sensor each fan channel is read from (<see cref="FanTachometers"/>: its own coupling, else the backend's pairing
    /// unless another fan is coupled to it, else none). Best effort - a failure here is purely diagnostic.
    /// </summary>
    private void LogDiscovery(AppConfig config)
    {
        try
        {
            var sensors = _sensors.DiscoverSensors();
            var temps = sensors.Where(s => s.Kind == SensorKind.Temperature).ToList();
            var rpms = sensors.Where(s => s.Kind == SensorKind.FanRpm).ToList();
            var fans = _fans.DiscoverFans();

            _log.LogInformation("Discovery: {Temps} temp sensors, {Rpms} speed sensors, {Fans} fan channels.",
                temps.Count, rpms.Count, fans.Count);
            string devices = string.Join(", ", sensors.Select(s => s.Device).Concat(fans.Select(f => f.Device))
                .OfType<HardwareDevice>()
                .Distinct()
                .OrderBy(d => d.Name, StringComparer.Ordinal).ThenBy(d => d.Fingerprint, StringComparer.Ordinal)
                .Select(DeviceText));
            if (devices.Length > 0)
                _log.LogInformation("  Devices: {Devices}", devices);
            foreach (SensorDescriptor s in temps)
                _log.LogInformation("  Temp [{Id}] '{Name}' = {Value} °C", s.Id.Value, s.Name, Fmt(_sensors.ReadValue(s.Id)));
            foreach (SensorDescriptor s in rpms)
                _log.LogInformation("  RPM  [{Id}] '{Name}' = {Value}", s.Id.Value, s.Name, Fmt(_sensors.ReadValue(s.Id)));

            var rpmIds = rpms.Select(s => s.Id.Value).ToHashSet();
            var tachometers = new FanTachometers(config.Fans);
            foreach (FanDescriptor f in fans)
            {
                string tach;
                if (tachometers.Of(f) is { } t)
                    tach = !tachometers.HasOwnCoupling(f) ? $"{t.Value} (heuristic)"
                        : rpmIds.Contains(t.Value) ? $"{t.Value} (assigned)"
                        : $"{t.Value} (assigned, not detected)";
                else
                    tach = f.Tachometer is { } paired ? $"- no tach ({paired.Value} is assigned to another fan)" : "- no tach";
                _log.LogInformation("  Fan  [{Id}] '{Name}' controllable={Ctl} · tach={Tach}",
                    f.Id.Value, f.Name, f.CanControl, tach);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Discovery dump failed (not critical).");
        }
    }

    private static string Fmt(double v) => double.IsNaN(v) ? "n/a" : v.ToString("0.#", CultureInfo.InvariantCulture);

    private bool CanControl(string fanId)
    {
        try { return _fans.CanControl(new FanId(fanId)); }
        catch { return false; } // unbekannter/fehlerhafter Kanal → nicht steuerbar
    }

    // Once no client watches - the last GUI disconnected, or every one left is paused in the tray - the daemon keeps
    // regulating through the curves, but a manual value a GUI set must not stay unattended: the loop drops every manual
    // override before each tick while nobody watches (ExecuteAsync) - overrides only take effect in the tick, so that is
    // the one place that needs to. The IPC server logs each connection with its peer; the count is a detail.
    private void OnClientsChanged(int count) => _log.LogDebug("IPC clients connected: {Count}.", count);

    /// <summary>
    /// Names it once per stretch without a watching client when that ended manual control - a fan the user set by hand
    /// goes back to its curve with nobody looking. Reporting only, outside the tick.
    /// </summary>
    private void LogUnwatchedRelease(bool watched, bool released)
    {
        if (watched)
        {
            _unwatchedReleaseLogged = false;
            return;
        }
        if (released && !_unwatchedReleaseLogged)
        {
            _unwatchedReleaseLogged = true;
            _log.LogInformation("No client is watching the fans - manual control ended.");
        }
    }

    private void LogTick(ControlTick tick)
    {
        if (tick.FailSafeTriggered)
        {
            _loggedPwm.Clear(); // the fans left their curves and manual values
            var named = (tick.FailSafe, tick.FailSafeReason is { } reason ? Digits().Replace(reason, "#") : null);
            if (named == _loggedFailSafe && ++_failSafeTicksUnlogged < FailSafeLogEveryTicks)
                return;
            _loggedFailSafe = named;
            _failSafeTicksUnlogged = 0;
            _log.LogWarning(tick.FailSafe == FailSafeState.PumpStopped
                    ? "FAIL-SAFE ({Reason}) - all fans to full speed."
                    : "FAIL-SAFE ({Reason}) - fans to hardware auto.",
                tick.FailSafeReason ?? $"{tick.HottestTempC:0.0} °C");
            return;
        }
        if (tick.FailSafe == FailSafeState.None)
            _loggedFailSafe = (FailSafeState.None, null);

        LogLatchedPumps(tick.LatchedPumps);
        LogFailedRestarts(tick.SilentStop);
        foreach (FanAction a in tick.Actions)
        {
            if (a.Kind != FanActionKind.Failed)
                _failingFans.Remove(a.FanId);
            if (a.Kind is not (FanActionKind.FullSpeed or FanActionKind.Failed))
                _fullSpeedFans.Remove(a.FanId);

            // Held keeps the value it was logged at; every other kind leaves curve and manual control.
            if (a.Kind is not (FanActionKind.Applied or FanActionKind.DryRun or FanActionKind.Manual or FanActionKind.Held))
                _loggedPwm.Remove(a.FanId);

            switch (a.Kind)
            {
                case FanActionKind.Applied:
                case FanActionKind.DryRun:
                    _log.Log(PwmLogLevel(a), "{Fan}: {Temp:0.0} °C → pwm {Pwm} ({Pct}%) [{Kind}]",
                        a.FanId, a.TemperatureC, a.Pwm, a.Pwm * 100 / 255, a.Kind);
                    break;
                case FanActionKind.Manual:
                    _log.Log(PwmLogLevel(a), "{Fan}: manual → pwm {Pwm} ({Pct}%)", a.FanId, a.Pwm, a.Pwm * 100 / 255);
                    break;
                case FanActionKind.Held:
                    _log.LogDebug("{Fan}: held ({Temp:0.0} °C)", a.FanId, a.TemperatureC);
                    break;
                case FanActionKind.Skipped:
                    _log.LogDebug("{Fan}: skipped ({Note})", a.FanId, a.Note);
                    break;
                case FanActionKind.Failed:
                    // Once per fan until it recovers (a fan that is gone fails every tick), and never during shutdown,
                    // where the latch turns away every manual write on purpose.
                    // A hand-back after repeated failures is warned each time: the fan leaves its curve for a while.
                    if (!_stopping && (_failingFans.Add(a.FanId) | a.HandedBack))
                        _log.LogWarning("{Fan}: write failed ({Note})", a.FanId, a.Note);
                    else
                        _log.LogDebug("{Fan}: write failed ({Note})", a.FanId, a.Note);
                    break;
                case FanActionKind.FullSpeed:
                    // The note says whether the channel has no auto mode at all or setting it failed this time.
                    if (_fullSpeedFans.Add(a.FanId))
                        _log.LogWarning("{Fan}: hardware auto not settable ({Note}) - full speed instead.", a.FanId, a.Note);
                    else
                        _log.LogDebug("{Fan}: full speed instead of hardware auto", a.FanId);
                    break;
            }
        }
    }

    /// <summary>Information when the fan's value or the kind of control changed since it was last logged, else debug.</summary>
    private LogLevel PwmLogLevel(FanAction action)
    {
        (FanActionKind Kind, byte Pwm) value = (action.Kind, action.Pwm);
        if (_loggedPwm.TryGetValue(action.FanId, out var logged) && logged == value)
            return LogLevel.Debug;
        _loggedPwm[action.FanId] = value;
        return LogLevel.Information;
    }

    /// <summary>
    /// With debug detail on (<see cref="IpcCommand.SetVerboseLog"/>): one record per tick with what it did to each fan -
    /// the live view's answer to "why does this fan run like that". Runs after the tick, in its own guard: a failure here
    /// costs the record, never the tick or the snapshot.
    /// </summary>
    private void LogTickDetail(ControlTick tick)
    {
        if (!_log.IsEnabled(LogLevel.Debug))
            return;
        try
        {
            LogTickDetailCore(tick);
        }
        catch
        {
            // the record is lost, not the snapshot
        }
    }

    private void LogTickDetailCore(ControlTick tick)
    {
        string fans = tick.Actions.Count == 0
            ? "no action"
            : string.Join("; ", tick.Actions.Select(a => a.Kind switch
            {
                FanActionKind.Applied or FanActionKind.DryRun or FanActionKind.Held => string.Create(CultureInfo.InvariantCulture,
                    $"{a.FanId} {a.State}{(a.CurveId is null ? "" : " " + a.CurveId)} {a.TemperatureC:0.0} °C → {a.Pwm * 100 / 255} % (pwm {a.Pwm})"),
                FanActionKind.Manual => string.Create(CultureInfo.InvariantCulture, $"{a.FanId} manual → {a.Pwm * 100 / 255} % (pwm {a.Pwm})"),
                _ => $"{a.FanId} {a.Kind}" + (a.Note is null ? "" : $" ({a.Note})"),
            }));
        _log.LogDebug("Tick: hottest sensor {Hottest:0.0} °C, fail-safe {FailSafe}; {Fans}",
            tick.HottestTempC, tick.FailSafe, fans);
    }

    /// <summary>Warns once when a kick did not start a fan the silent stop had stopped; notes when its silent stop is back.</summary>
    private void LogFailedRestarts(IReadOnlyDictionary<string, SilentStopPhase> silentStop)
    {
        var now = new HashSet<string>(
            silentStop.Where(p => p.Value == SilentStopPhase.RestartFailed).Select(p => p.Key), StringComparer.Ordinal);
        if (_restartFailed.SetEquals(now))
            return; // nothing changed - the common case, every tick
        foreach (string fanId in now.Except(_restartFailed))
            _log.LogWarning("{Fan}: did not start again after a silent stop - full speed until it turns; silent stop is "
                            + "off for this fan until it is recalibrated or the service restarts.", fanId);
        foreach (string fanId in _restartFailed.Except(now))
            _log.LogInformation("{Fan}: silent stop is allowed again.", fanId);
        _restartFailed = now;
    }

    /// <summary>Logs when a pump starts or stops being held at full speed after a standstill.</summary>
    private void LogLatchedPumps(IReadOnlyList<string>? latched)
    {
        if (_latchedPumps.SetEquals(latched ?? []))
            return; // nothing changed - the common case, every tick
        var now = new HashSet<string>(latched ?? [], StringComparer.Ordinal);
        foreach (string fanId in now.Except(_latchedPumps))
            _log.LogWarning("Pump {Fan} turns again - it stays at full speed until the user acknowledges or a change is "
                            + "applied that keeps its speed sensor.", fanId);
        foreach (string fanId in _latchedPumps.Except(now))
            _log.LogInformation("Pump {Fan} follows its curve again.", fanId);
        _latchedPumps = now;
    }

    /// <summary>
    /// Warns (once per id) about curve sources the backend does not know (any more) - typically after a hardware change
    /// or when a device is no longer detected. Control goes on without that source (<see cref="SensorAggregator"/> →
    /// NaN, no crash); without this warning the cause would stay invisible.
    /// </summary>
    private void WarnAboutUnknownSources(AppConfig config)
    {
        try
        {
            foreach (string id in UnknownSourceIds(config, _sensors.DiscoverSensors()))
            {
                if (!_warnedUnknownSensors.Add(id))
                    continue; // already reported in this daemon run
                _log.LogWarning(
                    "Curve source {Sensor} is unknown to the backend (hardware changed or not detected?) - the affected "
                    + "curve(s) control without this source. Please assign the curve's source again.",
                    id);
            }
        }
        catch (Exception ex)
        {
            // A diagnostic: it runs before IPC is up at start and must not take the daemon down with it.
            _log.LogWarning(ex, "Checking the curve sources failed (not critical).");
        }
    }

    /// <summary>
    /// Liefert die in den aktiven Kurven als Quelle referenzierten Sensor-IDs, die nicht in der Discovery
    /// vorkommen (dedupliziert). Reine Funktion - testbar ohne laufenden Dienst.
    /// </summary>
    internal static IReadOnlyList<string> UnknownSourceIds(AppConfig config, IEnumerable<SensorDescriptor> discovered)
    {
        var known = discovered.Select(s => s.Id.Value).ToHashSet(StringComparer.Ordinal);
        return config.Curves
            .SelectMany(c => c.SourceSensorIds)
            .Distinct(StringComparer.Ordinal)
            .Where(id => !known.Contains(id))
            .ToList();
    }

    private sealed record PendingReplace(IpcConfig Config, string? RequestId);

    private sealed record PendingReset(string? RequestId);
}
