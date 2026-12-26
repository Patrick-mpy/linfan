// SPDX-License-Identifier: GPL-3.0-or-later

using System.Reflection;
using System.ServiceProcess;
using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LinFan.Daemon.Tests;

/// <summary>
/// Verdrahtungs-Test für den Daemon-Start. Stellt sicher, dass der DI-Container alles auflöst, was
/// <see cref="ControlLoopService"/> per Konstruktor braucht - insbesondere <see cref="IIpcServer"/>.
/// Fehlt diese Bindung, stürzt der privilegierte Daemon beim Start ab (kein Watchdog, keine Regelung,
/// Hardware unbeaufsichtigt). Die Service-Tests umgehen den Container (FakeIpcServer direkt im Ctor)
/// und würden einen solchen Wiring-Bruch nicht bemerken - dieser Test schließt die Lücke.
/// </summary>
public class DaemonHostTests
{
    [Fact]
    public async Task ConfigureServices_ControlLoopServiceIsActivatableWithIIpcServer()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILogger<ControlLoopService>>(NullLogger<ControlLoopService>.Instance);
        var hw = new FakeHardware();
        DaemonHost.ConfigureServices(services, hw, hw);

        // IpcServer ist nur IAsyncDisposable -> Provider asynchron entsorgen (wie der Generic Host).
        await using ServiceProvider sp = services.BuildServiceProvider();

        // IIpcServer muss aufgelöst werden und dieselbe Instanz wie die konkrete IpcServer sein
        // (der Host disposed genau diese eine Instanz).
        Assert.NotNull(sp.GetRequiredService<IIpcServer>());
        Assert.Same(sp.GetRequiredService<IpcServer>(), sp.GetRequiredService<IIpcServer>());

        // ControlLoopService muss mit allen Ctor-Abhängigkeiten aus dem Container aktivierbar sein.
        using var svc = ActivatorUtilities.CreateInstance<ControlLoopService>(sp);
        Assert.NotNull(svc);
    }

    /// <summary>
    /// The units set WatchdogSec=: if the hosted service did not get the notifier AddSystemd registers, nothing would
    /// report WATCHDOG=1 and systemd would kill the daemon every 30 s. Read from the field, not by starting the service -
    /// that would bind the default socket of the daemon running on this host.
    /// </summary>
    [Fact]
    public async Task ConfigureServices_HandsTheSystemdNotifierToTheControlLoop()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILogger<ControlLoopService>>(NullLogger<ControlLoopService>.Instance);
        var notifier = new NullNotifier();
        services.AddSingleton<ISystemdNotifier>(notifier); // what AddSystemd registers under systemd
        var hw = new FakeHardware();
        DaemonHost.ConfigureServices(services, hw, hw);
        await using ServiceProvider sp = services.BuildServiceProvider();

        ControlLoopService svc = sp.GetServices<IHostedService>().OfType<ControlLoopService>().Single();

        object? injected = typeof(ControlLoopService)
            .GetField("_systemd", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(svc);
        Assert.Same(notifier, injected);
    }

    /// <summary>
    /// Without the guard the loop's pump floor and "manual at full speed" silently do not run: the parameter is optional.
    /// </summary>
    [Fact]
    public async Task ConfigureServices_PutsThePumpGuardUnderTheWrapperAndHandsItToTheLoop()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILogger<ControlLoopService>>(NullLogger<ControlLoopService>.Instance);
        var hw = new FakeHardware();
        hw.AddFan("pump");
        DaemonHost.ConfigureServices(services, hw, hw);
        await using ServiceProvider sp = services.BuildServiceProvider();

        var guard = sp.GetRequiredService<PumpGuardFanController>();
        ControlLoopService svc = sp.GetServices<IHostedService>().OfType<ControlLoopService>().Single();

        object? injected = typeof(ControlLoopService)
            .GetField("_pumpGuard", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(svc);
        Assert.Same(guard, injected);

        // A write through the wrapper everything uses passes the guard.
        guard.SetPumps(new HashSet<string> { "pump" });
        sp.GetRequiredService<IFanController>().SetPwm(new FanId("pump"), 0);
        Assert.Equal(("pump", PumpProtection.MinPwm), hw.Writes.Single());
    }

    /// <summary>Outside the Windows service manager - a test runner, a daemon started by hand, Linux - no hang watchdog.</summary>
    [Fact]
    public async Task ConfigureServices_OutsideTheWindowsService_RegistersNoHangWatchdog()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILogger<ControlLoopService>>(NullLogger<ControlLoopService>.Instance);
        var hw = new FakeHardware();
        DaemonHost.ConfigureServices(services, hw, hw); // asks the real service check: false in a test runner
        await using ServiceProvider sp = services.BuildServiceProvider();

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(ILoopHeartbeat));
        ControlLoopService svc = sp.GetServices<IHostedService>().OfType<ControlLoopService>().Single();
        Assert.Null(Field(svc, "_heartbeat"));
    }

    /// <summary>
    /// Under the Windows service manager the loop gets the hang watchdog, over the same wrapped controller it writes
    /// through (latch, pump guard). Never started or beaten here: the real watchdog ends the process.
    /// </summary>
    [Fact]
    public async Task ConfigureServices_AsTheWindowsService_HandsTheHangWatchdogToTheLoop()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILogger<ControlLoopService>>(NullLogger<ControlLoopService>.Instance);
        var hw = new FakeHardware();
        DaemonHost.ConfigureServices(services, hw, hw, asWindowsService: true);

        if (!OperatingSystem.IsWindows())
        {
            // There is no Windows service anywhere else: nothing to watch, and no kernel32 to bind.
            Assert.DoesNotContain(services, d => d.ServiceType == typeof(ILoopHeartbeat));
            return;
        }

        Assert.Contains(services, d => d.ServiceType == typeof(ILoopHeartbeat));

        await using ServiceProvider sp = services.BuildServiceProvider();
        var watchdog = Assert.IsType<LoopHangWatchdog>(sp.GetRequiredService<ILoopHeartbeat>());
        Assert.Same(sp.GetRequiredService<IFanController>(), Field(watchdog, "_fans"));
        ControlLoopService svc = sp.GetServices<IHostedService>().OfType<ControlLoopService>().Single();
        Assert.Same(watchdog, Field(svc, "_heartbeat"));
    }

    /// <summary>
    /// Under the Windows service manager the lifetime tells the backend about Windows shutting down - only there can a
    /// shutdown be told from a Stop-Service. It still accepts both, so the hand-back runs at every stop.
    /// </summary>
    [Fact]
    public void ConfigureServices_AsTheWindowsService_UsesALifetimeThatPassesTheShutdownOn()
    {
        if (!OperatingSystem.IsWindows())
            return; // no Windows service lifetime elsewhere

        var builder = Host.CreateApplicationBuilder();
        builder.Services.Configure<WindowsServiceLifetimeOptions>(
            o => o.ServiceName = "LinFan"); // what AddWindowsService sets under the service manager
        // The base OnShutdown waits up to this long for the host to stop; this host never started.
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.Zero);
        var hw = new FakeHardware();
        DaemonHost.ConfigureServices(builder.Services, hw, hw, asWindowsService: true);
        using IHost host = builder.Build();

        var lifetime = Assert.IsType<SystemPowerServiceLifetime>(host.Services.GetRequiredService<IHostLifetime>());
        Assert.True(lifetime.CanShutdown);
        Assert.True(lifetime.CanStop);
        Assert.False(hw.SystemShutdownNoticed);

        typeof(SystemPowerServiceLifetime)
            .GetMethod("OnShutdown", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(lifetime, null); // what the SCM's shutdown control calls

        Assert.True(hw.SystemShutdownNoticed);
    }

    /// <summary>
    /// A wake-up reaches the backend; the other power events (going to sleep, a user is back, the mains plug) do not.
    /// </summary>
    [Fact]
    public void TheWindowsServiceLifetime_PassesAWakeUpOn()
    {
        if (!OperatingSystem.IsWindows())
            return; // no Windows service lifetime elsewhere

        var builder = Host.CreateApplicationBuilder();
        builder.Services.Configure<WindowsServiceLifetimeOptions>(o => o.ServiceName = "LinFan");
        var hw = new FakeHardware();
        DaemonHost.ConfigureServices(builder.Services, hw, hw, asWindowsService: true);
        using IHost host = builder.Build();
        var lifetime = Assert.IsType<SystemPowerServiceLifetime>(host.Services.GetRequiredService<IHostLifetime>());
        Assert.True(lifetime.CanHandlePowerEvent); // else the SCM sends none
        void PowerEvent(PowerBroadcastStatus status) =>
            typeof(SystemPowerServiceLifetime)
                .GetMethod("OnPowerEvent", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(lifetime, [status]);

        PowerEvent(PowerBroadcastStatus.Suspend);
        PowerEvent(PowerBroadcastStatus.ResumeSuspend);
        PowerEvent(PowerBroadcastStatus.PowerStatusChange);
        Assert.False(hw.ResumedSinceLastCheck());

        PowerEvent(PowerBroadcastStatus.ResumeAutomatic);
        Assert.True(hw.ResumedSinceLastCheck());
        Assert.False(hw.ResumedSinceLastCheck()); // once
    }

    /// <summary>Outside the service manager the host keeps its own lifetime: nothing there sends a shutdown control.</summary>
    [Fact]
    public void ConfigureServices_OutsideTheWindowsService_KeepsTheHostsLifetime()
    {
        if (!OperatingSystem.IsWindows())
            return; // the service lifetime exists only there
        var builder = Host.CreateApplicationBuilder();
        var hw = new FakeHardware();
        DaemonHost.ConfigureServices(builder.Services, hw, hw, asWindowsService: false);
        using IHost host = builder.Build();

        Assert.IsNotType<SystemPowerServiceLifetime>(host.Services.GetRequiredService<IHostLifetime>());
    }

    private static object? Field(object owner, string name) =>
        owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner);

    private sealed class NullNotifier : ISystemdNotifier
    {
        public bool IsEnabled => false;
        public void Notify(ServiceState state) { }
    }

    [Theory]
    [InlineData(false, false, false, 0)]
    [InlineData(false, false, true, DaemonHost.FailureExitCode)]
    [InlineData(false, true, true, DaemonHost.AnotherDaemonExitCode)]
    [InlineData(true, false, false, DaemonHost.RestartToTakeOverExitCode)]
    [InlineData(true, true, true, DaemonHost.RestartToTakeOverExitCode)]
    public void ExitCodeOf_PrefersTheMostSpecificOutcome(bool restartToTakeOver, bool anotherDaemon, bool failed, int expected) =>
        Assert.Equal(expected, DaemonHost.ExitCodeOf(restartToTakeOver, anotherDaemon, failed));
}
