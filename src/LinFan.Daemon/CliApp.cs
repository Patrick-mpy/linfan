// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc;
using LinFan.Ipc.Messages;
using LinFan.Ipc.Transport;

namespace LinFan.Daemon;

/// <summary>
/// The daemon's command line: lists sensors and fans, shows speeds live, sets a fan by hand (with a temperature watchdog),
/// calibrates, puts fans back on hardware auto, and talks to a running daemon over IPC.
/// </summary>
internal static class CliApp
{
    /// <summary>
    /// <c>calibrate</c> ran, but discarded its measurement (the speed did not follow the PWM, the system slept). Not 3: that one means
    /// refused or aborted - next to a daemon, over-temperature, no control - before a usable series existed.
    /// </summary>
    internal const int MeasurementDiscardedExit = 4;

    private const double SafetyLimitC = 90.0; // fail-safe ceiling for manual changes

    /// <summary>
    /// This many cycles in a row without a readable temperature end the manual hold safely (fail-safe): a fixed PWM must
    /// not be held without an active watchdog. As <c>ControlLoop.MaxBlindTicks</c> /
    /// <see cref="TemperatureGuard.MaxBlindGuards"/>.
    /// </summary>
    private const int MaxBlindHolds = 3;

    public static Task<int> RunAsync(string[] args) =>
        args.Length > 0 && args[0].Equals("hwdump", StringComparison.OrdinalIgnoreCase)
            ? Task.FromResult(HwDump())
            : RunAsync(args, BackendFactory.Create, IpcEndpoint.ClientCandidates());

    // Read-only and daemon-independent: loads its own LHM instance, writes no control, so it needs none of the
    // refusal or restore logic of the fan commands.
    private static int HwDump()
    {
        // Without administrator rights LHM loads no driver: no SuperIO fans, no CPU readings - a misleading dump.
        if (!Privileges.IsElevated())
            Console.Error.WriteLine("Warning: without administrator rights the mainboard's sensors and fans are missing; "
                + "run it again in an administrator console.");
        try
        {
            BackendFactory.DumpInventory(Console.Out);
            return 0;
        }
        catch (PlatformNotSupportedException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"hwdump failed (needs administrator rights): {ex.Message}");
            return 1;
        }
    }

    /// <param name="args">The command line.</param>
    /// <param name="createBackends">The hardware backends - created only once the command may run (a test seam).</param>
    /// <param name="daemonEndpoints">Where a running daemon could be (see <see cref="RefusedNextToDaemon"/>).</param>
    internal static async Task<int> RunAsync(
        string[] args, Func<(ISensorBackend Sensors, IFanController Fans)> createBackends,
        IReadOnlyList<string> daemonEndpoints)
    {
        // Set on every way out, after the restore: a closing console window holds its signal handler until then (see
        // ConsoleCloseHold). Never disposed - the handler may still be waiting on it.
        var finished = new ManualResetEventSlim();
        try
        {
            return await RunCoreAsync(args, createBackends, daemonEndpoints, finished);
        }
        finally
        {
            finished.Set();
        }
    }

    private static async Task<int> RunCoreAsync(
        string[] args, Func<(ISensorBackend Sensors, IFanController Fans)> createBackends,
        IReadOnlyList<string> daemonEndpoints, ManualResetEventSlim finished)
    {
        string command = args.Length > 0 ? args[0].ToLowerInvariant() : "list";

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;   // end cleanly instead of a hard abort → the finally runs → fail-safe
            cts.Cancel();
        };
        // Ctrl+C is not the only way out: `kill` (SIGTERM), a closed terminal or dropped SSH session (SIGHUP) and Ctrl+\
        // (SIGQUIT) would end the process without the finally below - leaving a fan that `set`/`calibrate` drove on its
        // manual value. Every command watches the token or ends on its own.
        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            cts.Cancel();
            // A closed console window (SIGHUP on Windows) ends the process as soon as this returns: wait for the restore.
            ConsoleCloseHold.Hold(context, finished);
        }
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        using var sighup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Stop);
        using var sigquit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, Stop);

        // IPC client commands only talk to the daemon - no hardware backend of their own.
        switch (command)
        {
            case "monitor-ipc": return await MonitorIpcAsync(cts.Token);
            case "reload": return await ReloadAsync(cts.Token);
            // Loads a kernel module and touches no fan: also next to a running daemon, whose rescan then finds the chip.
            case "load-driver": return BackendFactory.LoadSensorDriver(cts.Token);
            case "help" or "-h" or "--help": return Help();
        }

        // Before any backend exists: a refused command must not restore the fans of the daemon it stepped back for.
        if (RefusedNextToDaemon(command, daemonEndpoints))
            return 3;
        if (cts.IsCancellationRequested)
        {
            Console.Error.WriteLine("Canceled - nothing written."); // Ctrl+C while the probe waited
            return 1;
        }

        ISensorBackend sensors;
        IFanController fans;
        try
        {
            (sensors, fans) = createBackends();
        }
        catch (PlatformNotSupportedException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        catch (Exception ex)
        {
            // As in DaemonHost: an exit code, not an unhandled exception and its core dump - `restore` runs as the units'
            // ExecStopPost and must end cleanly when the backend cannot start either.
            Console.Error.WriteLine($"The hardware backend cannot start: {ex.Message}");
            return 1;
        }

        // The same pump guard the daemon has, from the saved config: a pump is never written below its floor and never
        // handed to firmware auto here either. Best-effort - an unreadable config means the pump channels are unknown.
        fans = GuardPumps(fans, command);

        // E.g. another LinFan process of this boot wrote the fans (Windows): explains why they end on 100 %.
        if (sensors is IBackendDiagnostics diagnostics)
            diagnostics.RuntimeWarning += message => Console.Error.WriteLine($"Warning: {message}");

        // The fail-safe restore only after commands that really change a PWM. A blanket RestoreDefaults after read-only
        // commands (`list`/`monitor`/`init`) would put EVERY fan on hardware auto for a moment - next to a running daemon
        // that broke its curve control.
        // The backend's Dispose below keeps to that too: it restores only if this process wrote a fan.
        bool touchesPwm = CommandTouchesPwm(command);
        try
        {
            return command switch
            {
                "list" => List(sensors, fans),
                "monitor" => await MonitorAsync(sensors, cts.Token),
                "init" => Init(sensors, fans),
                "calibrate" => await CalibrateAsync(fans, sensors, args, cts.Token),
                "set" => await SetAsync(fans, sensors, args, cts.Token),
                "auto" => Auto(fans, args),
                "restore" => Restore(fans),
                _ => Unknown(command),
            };
        }
        finally
        {
            if (touchesPwm)
                fans.RestoreDefaults();      // fail-safe: back to auto after `set`/`calibrate`
            (sensors as IDisposable)?.Dispose();
        }
    }

    private static IFanController GuardPumps(IFanController fans, string command)
    {
        var guard = PumpGuardFanController.Wrap(fans);
        try
        {
            guard.SetPumps(PumpProtection.PumpIds(ConfigSanitizer.Sanitize(new JsonConfigStore().Load(), out _)));
        }
        catch (Exception ex)
        {
            if (CommandTouchesPwm(command) || command == "restore")
                Console.Error.WriteLine(
                    $"Warning: the config is not readable ({ex.Message}) - the pump channels are unknown, pumps are not protected.");
        }
        return guard;
    }

    /// <summary>
    /// Does the command change a PWM (and so need the fail-safe restore on its way out)? Only <c>set</c> (manual PWM) and
    /// <c>calibrate</c> (ramp) write; <c>list</c>/<c>monitor</c>/<c>init</c> are read-only, and <c>auto</c> puts exactly
    /// one fan on auto itself (no restore of all needed).
    /// </summary>
    internal static bool CommandTouchesPwm(string command) => command is "set" or "calibrate";

    /// <summary>
    /// Refuses <c>set</c>, <c>calibrate</c> and <c>init</c> while a daemon holds one of <paramref name="endpoints"/> -
    /// every endpoint a client would try, not only the one this process would bind: a <c>LINFAN_SOCKET</c> in the CLI's
    /// environment (<c>sudo -E</c>, <c>su</c> without <c>-</c>) or a CLI without root that may write the fans anyway must
    /// not miss the service. Next to the daemon <c>set</c>/<c>calibrate</c> would fight its loop for the fan, and both
    /// put every fan on hardware auto when they end. <c>init</c> would replace the config the daemon owns - on Windows
    /// the service's own file, whose curves are gone at its next start, unless its next save overwrites
    /// <c>init</c>'s first. <c>auto</c> and <c>restore</c> stay: they only move fans toward the safe state, and
    /// <c>restore</c> is the emergency brake.
    /// </summary>
    internal static bool RefusedNextToDaemon(string command, IEnumerable<string> endpoints)
    {
        const string stopTheService = "Stop the service first (Linux: systemctl stop linfan-daemon, Windows: Stop-Service LinFan)";
        string? why = command switch
        {
            _ when CommandTouchesPwm(command) => "would work against its control and put every fan on hardware auto when "
                + "it ends. " + stopTheService + ", or use the GUI's manual mode for a test. 'auto' and 'restore' still "
                + "run, but next to the daemon they only last until its next write.",
            "init" => "writes a new config - while the daemon runs, it is the config's only writer. Set up curves and "
                + "assignments in the GUI (Settings › \"Reset to factory defaults\" starts the setup again). "
                + stopTheService + ".",
            _ => null,
        };
        if (why is null || endpoints.FirstOrDefault(IpcTransportFactory.IsEndpointHeld) is not { } held)
            return false;

        Console.Error.WriteLine($"Refused: a LinFan daemon already runs at {held} - '{command}' {why}");
        return true;
    }

    private static async Task<int> MonitorIpcAsync(CancellationToken ct)
    {
        await using var client = new IpcClient();
        try
        {
            await client.ConnectAsync(ct);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"No daemon reachable ({string.Join(", ", IpcEndpoint.ClientCandidates())}): {ex.Message}");
            Console.Error.WriteLine("Start 'run' in another terminal first (as root to control the fans).");
            return 2;
        }

        Console.WriteLine($"Connected to {client.ConnectedPath} - Ctrl+C ends.");
        try
        {
            await foreach (IpcSnapshot? snap in client.ReadSnapshotsAsync(ct))
            {
                if (snap is null)
                {
                    Console.WriteLine($"── {DateTime.Now:HH:mm:ss} · snapshot not readable (another version of the service?)");
                    continue;
                }

                var sb = new StringBuilder();
                sb.AppendLine($"── {DateTime.Now:HH:mm:ss} · {snap.Status} · max {Fmt(snap.HottestTempC, "°C")}");
                foreach (IpcFan f in snap.Fans)
                {
                    string rpm = f.Rpm is { } r ? Fmt(r, "RPM") : "n/a";
                    // Names are peer-authored (any client may rename a fan): never let them steer this terminal.
                    sb.AppendLine($"  {UntrustedText.Escape(f.Name),-22} {rpm,-12} pwm {f.Pwm} ({f.Pwm * 100 / 255}%) · "
                                  + UntrustedText.Escape(f.Mode));
                }
                Console.Write(sb.ToString());
                Console.Out.Flush(); // visible at once, also when a signal ends the process
            }
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C
        }
        return 0;
    }

    private static async Task<int> ReloadAsync(CancellationToken ct)
    {
        await using var client = new IpcClient();
        try
        {
            await client.ConnectAsync(ct);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"No daemon reachable ({string.Join(", ", IpcEndpoint.ClientCandidates())}): {ex.Message}");
            return 2;
        }

        await client.SendCommandAsync(new IpcCommand(IpcCommand.Reload), ct);
        Console.WriteLine("reload sent - the daemon reads its config again.");
        return 0;
    }

    /// <summary>
    /// A channel's control column in <c>list</c>: the reason the backend gives for a read-only one, since root only helps
    /// a channel that lacks write access - not one without a control interface (an SMC channel without target and mode
    /// keys, for instance) or a driver lock.
    /// </summary>
    internal static string ControlText(FanDescriptor fan, bool elevated) => fan.CanControl ? "controllable" : fan.ReadOnlyReason switch
    {
        FanReadOnlyReason.NoWriteAccess when !elevated => $"read-only ({Privileges.ElevationTerm} needed)",
        FanReadOnlyReason.NoWriteAccess => "read-only (no write access)",
        FanReadOnlyReason.DriverLocked => "read-only (driver lock)",
        FanReadOnlyReason.NoControlInterface => "read-only (no control interface)",
        _ => "read-only",
    };

    private static int List(ISensorBackend sensors, IFanController fans)
    {
        Console.WriteLine($"LinFan · {Runtime()}");
        Console.WriteLine();

        var all = sensors.DiscoverSensors();
        var temps = all.Where(s => s.Kind == SensorKind.Temperature).ToList();
        var rpms = all.Where(s => s.Kind == SensorKind.FanRpm).ToList();

        Console.WriteLine($"Temperature sensors ({temps.Count}):");
        foreach (var s in temps)
            Console.WriteLine($"  {s.Name,-24} {Fmt(sensors.ReadValue(s.Id), "°C"),-12} [{s.Id}]");

        Console.WriteLine();
        Console.WriteLine($"Speed sensors ({rpms.Count}):");
        foreach (var s in rpms)
            Console.WriteLine($"  {s.Name,-24} {Fmt(sensors.ReadValue(s.Id), "RPM"),-12} [{s.Id}]");

        var fanList = fans.DiscoverFans();
        bool elevated = Privileges.IsElevated();
        Console.WriteLine();
        Console.WriteLine($"Fan channels ({fanList.Count}):");
        foreach (var f in fanList)
        {
            byte pwm = fans.GetPwm(f.Id);
            Console.WriteLine(
                $"  {f.Name,-24} pwm={pwm,3} ({Percent(pwm),3}%) mode={ModeText(fans, f.Id),-6} {ControlText(f, elevated)}  [{f.Id}]");
        }

        if (!elevated)
        {
            Console.WriteLine();
            Console.WriteLine("Note: without root only reads are possible. Run 'set' with sudo.");
        }

        if (sensors is IBackendDiagnostics { StartupWarning: { } warning })
        {
            Console.WriteLine();
            Console.WriteLine($"Warning: {warning}");
        }
        return 0;
    }

    private static async Task<int> MonitorAsync(ISensorBackend sensors, CancellationToken ct)
    {
        var all = sensors.DiscoverSensors();
        var temps = all.Where(s => s.Kind == SensorKind.Temperature).ToList();
        var rpms = all.Where(s => s.Kind == SensorKind.FanRpm).ToList();

        Console.WriteLine("Live monitor - Ctrl+C ends.");
        while (!ct.IsCancellationRequested)
        {
            var sb = new StringBuilder();
            sb.AppendLine();
            sb.AppendLine($"── {DateTime.Now:HH:mm:ss} ──────────────");
            foreach (var s in temps)
                sb.AppendLine($"  {s.Name,-24} {Fmt(sensors.ReadValue(s.Id), "°C")}");
            foreach (var s in rpms)
                sb.AppendLine($"  {s.Name,-24} {Fmt(sensors.ReadValue(s.Id), "RPM")}");
            Console.Write(sb.ToString());

            try { await Task.Delay(1000, ct); }
            catch (OperationCanceledException) { break; }
        }
        return 0;
    }

    internal static async Task<int> SetAsync(
        IFanController fans, ISensorBackend sensors, string[] args, CancellationToken ct,
        Func<int, CancellationToken, Task>? delay = null)
    {
        delay ??= Task.Delay;

        if (args.Length < 3 || !byte.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte pwm))
        {
            Console.Error.WriteLine("Usage: set <fanId> <0-255>");
            return 1;
        }

        var id = new FanId(args[1]);
        var fan = fans.DiscoverFans().FirstOrDefault(f => f.Id == id);
        if (fan is null)
        {
            Console.Error.WriteLine($"Unknown fan: {id}. 'list' shows the valid ids.");
            return 1;
        }

        // A pump is held by the daemon (floor, standstill fail-safe); this command has no standstill watch of its own.
        if (fans is PumpGuardFanController pumpGuard && pumpGuard.IsPumpChannel(id))
        {
            Console.Error.WriteLine(
                $"Refused: {fan.Name} is marked as a pump - only the daemon controls pumps (floor, standstill watch).");
            return 3;
        }

        if (!Privileges.IsElevated())
            Console.WriteLine($"Warning: not running as {Privileges.ElevationTerm} - writing will probably fail.");

        // Fail-safe before the change: at over-temperature never go manual in the first place.
        double hottest = SensorAggregator.Hottest(sensors);
        if (!double.IsNaN(hottest) && hottest >= SafetyLimitC)
        {
            Console.Error.WriteLine(
                $"Refused: {hottest:0.0} °C ≥ {SafetyLimitC} °C - fail-safe, no manual change.");
            return 3;
        }

        try
        {
            fans.SetMode(id, FanMode.Manual);
            fans.SetPwm(id, pwm);
            Console.WriteLine($"{fan.Name}: pwm={pwm} ({Percent(pwm)}%) set (Manual).");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or NotSupportedException)
        {
            Console.Error.WriteLine($"Write error: {ex.Message}");
            Console.Error.WriteLine(
                "ThinkPad: load thinkpad_acpi with 'fan_control=1'. Otherwise: run it as root.");
            return 3;
        }

        // Hold the value, show the live speed and watch the temperature (watchdog) until Ctrl+C.
        Console.WriteLine("Holding the value, watching speed and temperature … (Ctrl+C ends and puts the fan back on auto)");
        int blindHolds = 0;
        while (!ct.IsCancellationRequested)
        {
            double t = SensorAggregator.Hottest(sensors);
            string rpm = "-";
            if (fan.Tachometer is { } tach)
            {
                // Defensive like SensorAggregator.ReadOrNaN: a throwing tach channel (EIO or the like) must not break
                // the watchdog loop - else the blind-hold abort never fires while the tach is broken too. The value is
                // display only; the hold depends on `t` (defensive already).
                try { rpm = Fmt(sensors.ReadValue(tach), "RPM"); }
                catch { rpm = Fmt(double.NaN, "RPM"); }
            }
            Console.WriteLine($"  pwm={pwm} · {rpm} · max {Fmt(t, "°C")}");

            if (!double.IsNaN(t) && t >= SafetyLimitC)
            {
                Console.Error.WriteLine($"Over-temperature {t:0.0} °C - fail-safe: back to auto.");
                fans.RestoreDefaults();
                return 3;
            }

            // "Temperature unknown" is not "all fine": after a few blind cycles back to auto, instead of holding the
            // fixed PWM without a watchdog (as ControlLoop/IdentifyCoordinator do).
            if (double.IsNaN(t))
            {
                if (++blindHolds >= MaxBlindHolds)
                {
                    Console.Error.WriteLine(
                        $"No readable temperature for {blindHolds} cycles - fail-safe: back to auto.");
                    fans.RestoreDefaults();
                    return 3;
                }
            }
            else
            {
                blindHolds = 0;
            }

            try { await delay(1000, ct); }
            catch (OperationCanceledException) { break; }
        }
        return 0;
    }

    /// <summary>
    /// Puts one fan on hardware auto. A channel without one - no mode switch, or one shared with a fan that stays manual
    /// (a held pump) - gets full speed instead, the answer <see cref="IFanController.SetMode"/> asks of its callers: a
    /// safe state, not an error. Any other failure puts every channel in its safe state, as <c>restore</c> does. A process
    /// that wrote a fan still hands every channel back when the backend is disposed.
    /// </summary>
    internal static int Auto(IFanController fans, string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: auto <fanId>");
            return 1;
        }

        var id = new FanId(args[1]);
        try
        {
            fans.SetMode(id, FanMode.Auto);
            Console.WriteLine(fans is PumpGuardFanController pumpGuard && pumpGuard.IsPumpChannel(id)
                ? $"{id}: pump - stays manual at full speed (never firmware auto)."
                : $"{id}: hardware auto set.");
            return 0;
        }
        catch (KeyNotFoundException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
        catch (NotSupportedException ex) when (!CanControl(fans, id))
        {
            Console.Error.WriteLine($"Error: {ex.Message}"); // nothing this process can write on that channel
            return 1;
        }
        catch (NotSupportedException noAuto)
        {
            try
            {
                fans.SetPwm(id, byte.MaxValue);
                Console.WriteLine($"{id}: no hardware auto ({noAuto.Message}) - set to full speed instead.");
                return 0;
            }
            catch (Exception ex)
            {
                return EveryChannelToItsSafeState(fans, ex);
            }
        }
        catch (Exception ex)
        {
            return EveryChannelToItsSafeState(fans, ex);
        }
    }

    private static bool CanControl(IFanController fans, FanId id)
    {
        try { return fans.CanControl(id); }
        catch { return false; }
    }

    /// <summary>
    /// `auto` is what one reaches for after a crashed `set`: the fan may still sit at a low manual value. If it cannot be
    /// put on auto or full speed, every channel goes to its safe state (full speed where auto fails), as `restore` does.
    /// </summary>
    private static int EveryChannelToItsSafeState(IFanController fans, Exception error)
    {
        Console.Error.WriteLine($"Error: {error.Message}");
        if (!fans.DiscoverFans().Any(f => f.CanControl))
            return 1; // nothing this process could write (no root)
        fans.RestoreDefaults();
        foreach (string problem in (fans as IRestoreDiagnostics)?.LastRestoreProblems ?? [])
            Console.Error.WriteLine(problem);
        Console.Error.WriteLine("Every fan channel set to its safe state instead (as 'restore' does).");
        return 1;
    }

    /// <summary>
    /// Puts every fan on hardware auto (full speed where a channel has none). The systemd unit runs it as
    /// <c>ExecStopPost=</c>: it also reaches the fans after a SIGKILL, an OOM kill or a watchdog kill, when the daemon's
    /// own restore never ran. Fails (exit 1) if a channel could not be put in its safe state.
    /// </summary>
    private static int Restore(IFanController fans)
    {
        // Without the rights every channel reads as not controllable and the restore would skip them all - that must
        // not pass for success.
        if (!Privileges.IsElevated())
        {
            Console.Error.WriteLine($"restore needs {Privileges.ElevationTerm} rights - nothing was reset.");
            return 1;
        }
        // Also without a controllable channel: the restore still reports a read-only fan stuck on a manual level.
        List<FanId> controllable = fans.DiscoverFans().Where(f => f.CanControl).Select(f => f.Id).ToList();
        int pumps = fans is PumpGuardFanController guard ? controllable.Count(guard.IsPumpChannel) : 0;
        fans.RestoreDefaults();
        IReadOnlyList<string> problems = (fans as IRestoreDiagnostics)?.LastRestoreProblems ?? [];
        foreach (string problem in problems)
            Console.Error.WriteLine(problem);
        if (problems.Count > 0)
            return 1;
        Console.WriteLine(RestoreSummary(controllable.Count - pumps, pumps));
        return 0;
    }

    /// <summary>What <c>restore</c> reports: a pump is kept at full speed, so it is not counted as put back on auto.</summary>
    internal static string RestoreSummary(int handedBack, int pumps) => (handedBack, pumps) switch
    {
        (0, 0) => "No controllable fan channels - nothing to reset.",
        (_, 0) => $"{handedBack} fan channel(s) put back on hardware auto.",
        (0, _) => $"{pumps} pump channel(s) kept at full speed (a pump never goes to hardware auto).",
        _ => $"{handedBack} fan channel(s) put back on hardware auto, {pumps} pump channel(s) kept at full speed "
            + "(a pump never goes to hardware auto).",
    };

    private static int Init(ISensorBackend sensors, IFanController fans)
    {
        var temps = sensors.DiscoverSensors().Where(s => s.Kind == SensorKind.Temperature).ToList();
        if (temps.Count == 0)
        {
            Console.Error.WriteLine("No temperature sensors found - aborted.");
            return 1;
        }

        SensorDescriptor source = PickCpuTempSensor(sensors, temps);
        var curve = new CurveConfig
        {
            Id = "balanced",
            Name = "Balanced",
            SourceSensorIds = new[] { source.Id.Value },
            HysteresisC = 2.0,
            Points = new[]
            {
                new CurvePoint(30, 20),
                new CurvePoint(45, 30),
                new CurvePoint(60, 55),
                new CurvePoint(75, 80),
                new CurvePoint(85, 100),
            },
        };

        // No names, for fans and sensors alike: Name is the user's own, empty means none and the hardware label applies.
        // Writing the label in would freeze it as an own name - it would stay when the hardware behind the id changes.
        var discovered = fans.DiscoverFans();
        var fanConfigs = discovered
            .Select(f => new FanConfig { FanId = f.Id.Value, AssignedCurveId = curve.Id })
            .ToList();

        var config = new AppConfig
        {
            Sensors = temps.Select(t => new SensorConfig { SensorId = t.Id.Value }).ToList(),
            Fans = fanConfigs,
            Curves = new[] { curve },
        };

        var store = new JsonConfigStore();
        store.Save(config);

        Console.WriteLine($"Starting config written: {store.ConfigPath}");
        Console.WriteLine($"  Curve 'Balanced' ← source: {source.Name} [{source.Id}]");
        Console.WriteLine($"  {fanConfigs.Count} fan(s) assigned:");
        foreach (FanDescriptor f in discovered)
            Console.WriteLine($"    {f.Name}  [{f.Id.Value}]");
        Console.WriteLine();
        Console.WriteLine("Next:  dotnet run --project src/LinFan.Daemon -- run");
        return 0;
    }

    private static SensorDescriptor PickCpuTempSensor(ISensorBackend sensors, IReadOnlyList<SensorDescriptor> temps)
    {
        string[] preferred = { "tctl", "cpu", "package", "k10temp", "coretemp" };
        var readable = temps.Where(t => !double.IsNaN(sensors.ReadValue(t.Id))).ToList();
        var pool = readable.Count > 0 ? readable : temps;

        foreach (string key in preferred)
        {
            var hit = pool.FirstOrDefault(t => t.Name.Contains(key, StringComparison.OrdinalIgnoreCase));
            if (hit is not null)
                return hit;
        }
        return pool[0];
    }

    private static async Task<int> CalibrateAsync(
        IFanController fans, ISensorBackend sensors, string[] args, CancellationToken ct)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: calibrate <fanId>   (ids: see 'list')");
            return 1;
        }

        var id = new FanId(args[1]);
        var fan = fans.DiscoverFans().FirstOrDefault(f => f.Id == id);
        if (fan is null)
        {
            Console.Error.WriteLine($"Unknown fan: {id}. 'list' shows the valid ids.");
            return 1;
        }

        if (!Privileges.IsElevated())
            Console.WriteLine($"Warning: not running as {Privileges.ElevationTerm} - the calibration (writing the PWM) will probably fail.");

        // Load the config early: it gives the watchdog's ceiling and is reused below to save the result.
        var store = new JsonConfigStore();
        AppConfig config = store.Load();

        // Unlike the daemon the CLI has no second watchdog in a loop - so clamp the ceiling here with the same sanitizer
        // (a hand-edited 200 °C or NaN must not disarm the watchdog).
        AppConfig sanitized = ConfigSanitizer.Sanitize(config, out _);
        // The couplings too: the same speed sensor the daemon would measure with (one sensor, one fan).
        var options = new CalibrationOptions { FailSafeTempC = sanitized.FailSafeTempC, Couplings = sanitized.Fans };
        Console.WriteLine(
            $"Calibrating {fan.Name} … first a run-out at pwm=0 (until it stands for {options.StandstillTime.TotalSeconds:0}s, at most {options.RunOutTime.TotalSeconds:0}s; if it keeps turning there, pwm 3/5/8/13 are tried), then a ramp in " +
            $"steps of {options.StepSize}, {options.SettleTime.TotalSeconds:0}s to settle per step, then up to {options.MaxStabilizeTime.TotalSeconds:0}s until the speed is steady; " +
            $"below the step that starts it, it is measured again from standstill in steps of {CalibrationService.StartSearchStep} (Ctrl+C aborts).");

        FanCalibration result;
        try
        {
            result = await new CalibrationService(sensors, fans).CalibrateAsync(id, options, ct, new ConsoleCalibrationProgress());
        }
        catch (OverTemperatureException ex)
        {
            Console.Error.WriteLine($"Aborted: {ex.Message}");
            return 3;
        }
        catch (NoTemperatureReadingException ex)
        {
            Console.Error.WriteLine($"Aborted (no watchdog): {ex.Message}");
            return 3;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Aborted - the fan was handed back.");
            return 3;
        }
        catch (Exception ex) when (ex is NoSpeedResponseException or FanNeverTurnedException)
        {
            Console.Error.WriteLine($"Calibration discarded: {ex.Message}");
            return MeasurementDiscardedExit;
        }
        catch (Exception ex) when (ex is NotSupportedException or FanNotControllableException
            or NoTachometerException or UnauthorizedAccessException or IOException)
        {
            Console.Error.WriteLine($"Calibration failed: {ex.Message}");
            Console.Error.WriteLine("ThinkPad: load thinkpad_acpi with 'fan_control=1'. Otherwise: run it as root.");
            return 3;
        }

        // As in the daemon: after a sleep nobody knows what the fan did, so the series says nothing.
        if (sensors is IResumeDetection resume && resume.ResumedSinceLastCheck())
        {
            Console.Error.WriteLine("Calibration discarded: the system slept during the measurement.");
            return MeasurementDiscardedExit;
        }

        Console.WriteLine($"Result: starts at pwm={result.StartPwm}, speed {result.MinRpm}-{result.MaxRpm} RPM");
        foreach (CalibrationDrop drop in CalibrationQuality.FindDrops(result.Samples))
            Console.WriteLine(
                $"Warning: at pwm={drop.Sample.Pwm} only {drop.Sample.Rpm} RPM, at pwm={drop.Previous.Pwm} it was {drop.Previous.Rpm} - check the measurement.");

        // Start point and series into the config loaded above - through the daemon's fail-safe path: MinPwm is set only
        // for a real start point (ConfigMapper.SetsMinPwm), else StartPwm == 255 ("did not start") would force the fan to
        // full speed for good. A fan not configured yet is added first - without a name, as in ConfigMapper.NewFan: empty
        // means "no own name", the hardware label applies.
        AppConfig seeded = config.Fans.Any(f => f.FanId == id.Value)
            ? config
            : config with { Fans = config.Fans.Append(new FanConfig { FanId = id.Value }).ToList() };
        AppConfig calibrated = ConfigMapper.ApplyCalibration(seeded, id.Value, result, fan.Device);
        store.Save(calibrated);

        // A pump keeps a higher minimum the user set (PumpProtection.MinAfterCalibration): name what was stored.
        Console.WriteLine(ConfigMapper.SetsMinPwm(result)
            ? $"Saved to {store.ConfigPath} (MinPwm = {calibrated.Fans.First(f => f.FanId == id.Value).MinPwm})."
            : $"Saved to {store.ConfigPath} (no start point found - MinPwm unchanged).");
        return 0;
    }

    /// <summary>
    /// Prints each step as it is measured (synchronously, so the lines stay in order). The test script reads the ramp's
    /// <c>pwm=</c> lines; a probe carries its stage after the speed and a run-out its own line, both of which it leaves alone.
    /// </summary>
    private sealed class ConsoleCalibrationProgress : IProgress<CalibrationProgress>
    {
        public void Report(CalibrationProgress p)
        {
            if (p.Stage == CalibrationStage.RunOut)
            {
                Console.WriteLine($"  {CalibrationStepText.RunOut(p)}");
                return;
            }
            if (p.Stage == CalibrationStage.StartSearchBegins)
            {
                Console.WriteLine($"  {CalibrationStepText.StartSearchBegins(p)}");
                return;
            }
            string stage = p.Stage == CalibrationStage.Ramp ? "" : $"  {CalibrationStepText.Stage(p.Stage)}";
            Console.WriteLine(
                $"  pwm={p.Pwm,3} ({Percent((byte)p.Pwm),3}%) rpm={p.Rpm,5}{(p.Settled ? "" : "  not settled")}{stage}");
        }
    }

    private static int Help()
    {
        Console.WriteLine(
            """
            LinFan - daemon command line

            Commands:
              list                 show sensors and fans (default)
              hwdump               Windows: every device and sensor LibreHardwareMonitor finds, with its raw type (read-only, administrator)
              monitor              show temperatures and fan speeds live (Ctrl+C ends)
              init                 write a starting config from the hardware (curve + assignment; not next to 'run')
              run                  control loop + IPC server, continuously (a dry run without root/administrator; Ctrl+C)
              calibrate <fanId>    calibrate a fan: start point and speed range (root/administrator; not next to 'run')
              set <fanId> <0-255>  set a fan by hand (root/administrator, with a temperature watchdog; not next to 'run')
              auto <fanId>         put a fan back on hardware auto
              restore              put every fan back on hardware auto (root/administrator)
              load-driver          Linux: load the driver of the mainboard's sensor chip and record it for every boot (root;
                                   tries nct6775, it87, nct6683, w83627ehf, f71882fg - exit 4: none found a chip,
                                   5: the firmware holds the chip)

            IPC client (talks to a running 'run'):
              monitor-ipc          show the daemon's live snapshots (Ctrl+C ends)
              reload               make the daemon read its config again
              help                 this help

            Valid ids are in the [..] column of the 'list' output.
            Exit code of 'calibrate': 0 saved, 3 refused or aborted, 4 measurement discarded (the speed does not follow the PWM).
            """);
        return 0;
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"Unknown command: {command}. 'help' shows the commands.");
        return 1;
    }

    // --- Helpers --------------------------------------------------------------

    private static string Fmt(double v, string unit) =>
        double.IsNaN(v) ? "n/a" : string.Create(CultureInfo.InvariantCulture, $"{v:0.0} {unit}");

    private static int Percent(byte pwm) => pwm * 100 / 255;

    /// <summary>The fan's mode, or <c>?</c> when the backend cannot read it right now.</summary>
    private static string ModeText(IFanController fans, FanId id)
    {
        try
        {
            return fans.GetMode(id).ToString();
        }
        catch (IOException)
        {
            return "?";
        }
    }

    private static string Runtime() =>
        $"{RuntimeInformation.OSDescription.Trim()} · {(Privileges.IsElevated() ? Privileges.ElevationTerm.ToLowerInvariant() : "user")}";
}
