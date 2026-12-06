// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.ServiceProcess;
using LinFan.Core.Abstractions;
using LinFan.Core.Services;
using LinFan.Ipc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;

namespace LinFan.Daemon;

/// <summary>
/// Generic-Host für den Dauerbetrieb (<c>run</c>): registriert Backend, ConfigStore und den
/// <see cref="ControlLoopService"/>. Vorstufe zum späteren systemd-Dienst mit IPC-Server (Teil 3).
/// </summary>
internal static class DaemonHost
{
    public static async Task<int> RunAsync(string[] args)
    {
        // Set on every way out, after the host and its services are disposed: a closing console window holds its signal
        // handler until then (see ConsoleCloseHold). Never disposed - the handler may still be waiting on it.
        var finished = new ManualResetEventSlim();
        try
        {
            return await RunCoreAsync(args, finished);
        }
        finally
        {
            finished.Set();
        }
    }

    private static async Task<int> RunCoreAsync(string[] args, ManualResetEventSlim finished)
    {
        ISensorBackend sensors;
        IFanController fans;
        try
        {
            (sensors, fans) = BackendFactory.Create();
        }
        catch (PlatformNotSupportedException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        catch (Exception ex)
        {
            // A backend that cannot start (driver or hardware library failing) ends with an exit code like a failed
            // start below, not with an unhandled exception and its core dump. No fan was written yet.
            Console.Error.WriteLine($"LinFan: the hardware backend cannot start: {ex.Message}");
            return 1;
        }

        var builder = Host.CreateApplicationBuilder(args);

        // Diagnose-Datei-Log neben der Konfiguration (v. a. für Windows, wo der Dienst nur ins Event-Log
        // schreibt). Zusätzlich zu den Default-Providern (Console/EventLog); über LINFAN_LOG abschaltbar.
        if (FileLoggerProvider.ResolveLogPath() is { } logPath)
            builder.Logging.AddProvider(new FileLoggerProvider(logPath));

        // The GUI's live log. Debug passes the host's filter for this provider alone: it keeps debug records only while
        // the user has switched them on, and they never reach the file or the journal.
        var logStream = new LogStreamProvider();
        builder.Logging.AddProvider(logStream);
        builder.Logging.AddFilter<LogStreamProvider>(null, LogLevel.Debug);
        builder.Services.AddSingleton(logStream);

        // The console logger queues records for a writer thread; once the queue is full it would block the caller -
        // the control loop logs every tick, and a stalled stdout (journald backed up) must not stall the watchdog.
        builder.Services.Configure<ConsoleLoggerOptions>(o => o.QueueFullMode = ConsoleLoggerQueueFullMode.DropWrite);

        // Als Dienst integrieren: Windows-Service- bzw. systemd-Lebenszyklus. Beide sind No-op, wenn der
        // Prozess nicht unter dem jeweiligen Dienstmanager läuft (z. B. interaktiv per `run`) - also unbedingt
        // aufrufbar, der Konsolenbetrieb bleibt unverändert.
        // Same name as in packaging/windows/Install-LinFan.ps1; the GUI's offline banner tells users to run
        // `Get-Service LinFan` (ConnectionController.DiagnosticCommandFor) - rename all three together.
        builder.Services.AddWindowsService(options => options.ServiceName = "LinFan");
        builder.Services.AddSystemd();

        // Below systemd's TimeoutStopSec=20 (the default 30 s is not): the host must finish stopping - and
        // with it the final fail-safe RestoreDefaults - before systemd SIGKILLs the daemon.
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(15));

        ConfigureServices(builder.Services, sensors, fans);

        using IHost host = builder.Build();
        // The host's own lifetimes miss signals that end a daemon run by hand: neither stops on SIGHUP (closed terminal,
        // dropped SSH session), and the systemd one - chosen whenever the parent process is systemd, also for a
        // `setsid`-started daemon - only on SIGTERM. Without a stop there is no restore: the fans would stay on their
        // last curve value with no watchdog. The unit sends none of these, so its stop stays SIGTERM.
        IHostApplicationLifetime lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            lifetime.StopApplication();
            // A closed console window (SIGHUP on Windows) ends the process as soon as this returns - before StopAsync has
            // handed the fans back. Wait for the shutdown instead (the service has no console, so it never gets here).
            ConsoleCloseHold.Hold(context, finished);
        }
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var sigquit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, Stop);
        using var sighup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Stop);
        // The first record of every start, so a log that ends in a failed start still names the build.
        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LinFan.Startup")
            .LogInformation("LinFan {Version}", BuildVersion.Current);
        LogStartupDiagnostics(host, sensors);
        // The outcome is asked here, not from an exception: the host (Hosting 10 and later) runs all of ExecuteAsync in the
        // background, so a failed start or loop ends the run normally instead of throwing out of RunAsync.
        ControlLoopService loop = host.Services.GetServices<IHostedService>().OfType<ControlLoopService>().Single();
        // A stop the host starts itself is reported to the service manager as a clean SERVICE_STOPPED carrying the
        // service's exit code - only a non-zero one lets the failure actions restart it (failureflag, Install-LinFan.ps1).
        // Stopping fires before the lifetime reports the stop. Set only here: a stop the service manager asks for must
        // report 0, or failureflag would count every Stop-Service as a failure - and at this point its loop has not
        // ended yet, so it reads as no failure.
        lifetime.ApplicationStopping.Register(() =>
        {
            int code = ExitCodeFor(loop, hostFailed: false);
            if (code != 0 && OperatingSystem.IsWindows() && host.Services.GetService<IHostLifetime>() is ServiceBase service)
                service.ExitCode = code;
        });
        bool hostFailed = false;
        try
        {
            await host.RunAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // stopped (SIGTERM) while still starting
        }
        catch (Exception ex)
        {
            // The host itself failed to start or stop (the loop's own failures end the run normally, see above). End with
            // an exit code: an unhandled exception would abort with a core dump.
            Console.Error.WriteLine($"LinFan: {ex.Message}");
            hostFailed = true;
        }
        return ExitCodeFor(loop, hostFailed);
    }

    private static int ExitCodeFor(ControlLoopService loop, bool hostFailed) =>
        ExitCodeOf(loop.RestartToTakeOver, loop.AnotherDaemonHoldsTheEndpoint, loop.Failed || hostFailed);

    /// <summary>
    /// The exit code of a run, most specific first: a restart to take over (4), another daemon holding the endpoint (3),
    /// a failure (1); 0 only for a run that ended because it was asked to.
    /// </summary>
    internal static int ExitCodeOf(bool restartToTakeOver, bool anotherDaemonHoldsTheEndpoint, bool failed) =>
        restartToTakeOver ? RestartToTakeOverExitCode
        : anotherDaemonHoldsTheEndpoint ? AnotherDaemonExitCode
        : failed ? FailureExitCode
        : 0;

    /// <summary>Exit code of a daemon whose start or control loop failed: the service manager starts it again.</summary>
    internal const int FailureExitCode = 1;

    /// <summary>
    /// Exit code of a daemon that ended because another one holds the IPC endpoint. The systemd units name it in
    /// <c>RestartPreventExitStatus=</c> and skip their <c>ExecStopPost=</c> restore for it: the fans are the other's.
    /// </summary>
    internal const int AnotherDaemonExitCode = 3;

    /// <summary>
    /// Exit code of the Windows service after it waited for another daemon to end (see <see cref="EndpointHolderWait"/>):
    /// non-zero, so the service manager's failure actions start it again - freshly, to take over the fans.
    /// </summary>
    internal const int RestartToTakeOverExitCode = 4;

    /// <summary>
    /// Exit code of the Windows service ended by <see cref="LoopHangWatchdog"/> because its control loop hung. The service
    /// manager sees a crash either way and restarts it.
    /// </summary>
    internal const int LoopHangExitCode = 5;

    /// <summary>
    /// Logs the backend's start diagnosis, if any (e.g. PawnIO missing, only GPU sensors found) - through
    /// <see cref="AddWindowsService"/> it lands in the Windows event log, otherwise in journald/stderr. Opt-in by pattern
    /// match, so no platform logic leaks into the neutral daemon.
    /// </summary>
    private static void LogStartupDiagnostics(IHost host, ISensorBackend sensors)
    {
        if (sensors is not IBackendDiagnostics diagnostics)
            return;

        var loggers = host.Services.GetRequiredService<ILoggerFactory>();
        if (diagnostics.StartupWarning is { } warning)
            loggers.CreateLogger("LinFan.Startup").LogWarning("{Warning}", warning);

        // Subscribed before RunAsync, so a condition found by the start-restore is logged too.
        ILogger runtime = loggers.CreateLogger("LinFan.Backend");
        diagnostics.RuntimeWarning += message => runtime.LogWarning("{Warning}", message);
    }

    /// <summary>
    /// Registers the backend, config store, IPC server and the <see cref="ControlLoopService"/>. A method of its own so a
    /// test can check the wiring (that <see cref="IIpcServer"/> resolves, say) without starting the host.
    /// </summary>
    /// <param name="asWindowsService">Test seam: whether this process runs under the Windows service manager (default: asks).</param>
    internal static void ConfigureServices(
        IServiceCollection services, ISensorBackend sensors, IFanController fans, bool? asWindowsService = null)
    {
        services.AddSingleton(sensors);                       // backend (reading)

        // The backend (control) wrapped thread-safe: the control loop and calibration run on different threads.
        // Through the DI factory, so the wrapper gets an ILogger for its write latency measurement (without that
        // binding - in the wiring test, say - it falls back to NullLogger).
        // The pump guard sits directly on the backend, inside the wrapper: the wrapper's own type checks
        // (IManualWriteLatch, the stalled-gate test) must still find their wrapper, and every writer - loop,
        // calibration, identification, coupling - passes the guard.
        var pumpGuard = PumpGuardFanController.Wrap(fans);
        services.AddSingleton(pumpGuard);
        services.AddSingleton<IFanController>(sp =>
            new SynchronizedFanController(pumpGuard, sp.GetService<ILogger<SynchronizedFanController>>()));
        services.AddSingleton<IConfigStore>(new JsonConfigStore());
        // The logger passed on: the privileged IPC server needs an audit and error trail (diagnosing DoS or bad
        // commands). Without the binding (wiring test) it falls back to NullLogger.
        services.AddSingleton(sp => new IpcServer(log: sp.GetService<ILogger<IpcServer>>())); // IPC server (disposed by the host)
        services.AddSingleton<IIpcServer>(sp => sp.GetRequiredService<IpcServer>()); // the same instance behind the interface
        if (EndpointHolderWait.ForThisProcess() is { } holderWait)
            services.AddSingleton(holderWait);
        // Only the service: on Linux the unit's WatchdogSec= does this, and a daemon started by hand has someone watching.
        // Windows checked first, so the test seam cannot bind kernel32 on another platform.
        if (OperatingSystem.IsWindows() && (asWindowsService ?? WindowsServiceHelpers.IsWindowsService()))
        {
            AddLoopHangWatchdog(services);
            if (fans is ISystemShutdownNotice notice)
                AddSystemShutdownLifetime(services, notice);
        }
        services.AddHostedService<ControlLoopService>();
    }

    /// <summary>
    /// Replaces the lifetime <c>AddWindowsService</c> registered (the last <see cref="IHostLifetime"/> wins). The notice
    /// goes to the raw backend: the wrappers around it only pass writes on.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void AddSystemShutdownLifetime(IServiceCollection services, ISystemShutdownNotice notice) =>
        services.AddSingleton<IHostLifetime>(sp => ActivatorUtilities.CreateInstance<SystemShutdownServiceLifetime>(sp, notice));

    /// <summary>
    /// Over the same wrapper the loop writes through, so its latch and pump guard apply to the watchdog's restore.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void AddLoopHangWatchdog(IServiceCollection services) =>
        services.AddSingleton<ILoopHeartbeat>(sp => LoopHangWatchdog.ForWindowsService(
            sp.GetRequiredService<IFanController>(), sp.GetService<ILogger<LoopHangWatchdog>>()));
}
