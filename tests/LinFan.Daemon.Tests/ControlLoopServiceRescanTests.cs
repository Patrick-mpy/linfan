// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Daemon;
using LinFan.Ipc.Messages;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>
/// Hardware that shows up while the daemon runs (<see cref="IHardwareRescan"/>): it reaches the snapshot, the commands
/// that only accept detected hardware, and the hardware-change report; a new fan the config does not drive goes to
/// hardware auto once, like every fan at start.
/// </summary>
public partial class ControlLoopServiceTests
{
    /// <summary>Rescans every tick.</summary>
    private static ControlLoopService RescanService(FakeHardware hw, FakeConfigStore store, FakeIpcServer ipc, bool dryRun) =>
        new(hw, hw, store, ipc, NullLogger<ControlLoopService>.Instance, FastTick,
            identifyDelay: NoDelay, dryRunOverride: dryRun, rescanInterval: TimeSpan.Zero);

    [Fact]
    public async Task Rescan_NewFanWithoutEntry_ReachesTheSnapshot_IsHandedToAutoOnce_AndAcceptsACoupling()
    {
        var hw = FanRig();
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var service = RescanService(hw, store, ipc, dryRun: false);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);

        hw.AppearAtRescan.Enqueue(h =>
        {
            h.AddFanSensor("usb/fan1", 900);
            h.AddFan("usb/pwm1", tachId: "usb/fan1");
        });

        await WaitUntilAsync(() => LastSnapshot(ipc)?.Fans.Any(f => f.Id == "usb/pwm1") == true);
        await TwoMoreTicksAsync(ipc);
        Assert.Equal([("usb/pwm1", FanMode.Auto)], hw.ModeWrites.Where(w => w.Fan == "usb/pwm1"));
        Assert.Contains(LastSnapshot(ipc)!.Sensors, s => s.Id == "usb/fan1");

        ipc.Emit(new IpcCommand(IpcCommand.SetFanTachometer, Target: "usb/pwm1", RpmSource: "usb/fan1"));
        await WaitUntilAsync(() => store.Saves.Any(s => s.Fans.Any(f => f.FanId == "usb/pwm1" && f.RpmSource == "usb/fan1")));

        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task ADriverTheBackendOpenedWithout_ReachesTheSnapshot_AndStaysAcrossRescans()
    {
        // Windows without PawnIO: the backend's own diagnosis from when it opened. Installing PawnIO later shows the chip
        // only after a restart of the service, so a rescan must not drop the hint. No platform diagnosis (as on Windows).
        var hw = FanRig();
        hw.MissingDriver = new SensorDriverHint(SensorDriverProblem.NotInstalled, "PawnIO");
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var service = new ControlLoopService(hw, hw, store, ipc, NullLogger<ControlLoopService>.Instance, FastTick,
            identifyDelay: NoDelay, dryRunOverride: true, rescanInterval: TimeSpan.Zero, diagnoseSensorDrivers: () => null);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);

        await WaitUntilAsync(() => LastSnapshot(ipc) is not null);
        await TwoMoreTicksAsync(ipc);

        IpcSensorDriver driver = LastSnapshot(ipc)!.SensorDriver!;
        Assert.Equal(("NotInstalled", "PawnIO"), (driver.Problem, driver.Driver));
        Assert.Null(driver.LoadCommand); // nothing for the GUI to run - the user installs it
        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task ThePlatformsOwnDiagnosis_WinsOverTheBackends()
    {
        var hw = FanRig();
        hw.MissingDriver = new SensorDriverHint(SensorDriverProblem.NotInstalled, "PawnIO");
        var ipc = new FakeIpcServer();
        var service = new ControlLoopService(hw, hw, new FakeConfigStore(), ipc, NullLogger<ControlLoopService>.Instance,
            FastTick, identifyDelay: NoDelay, dryRunOverride: true,
            diagnoseSensorDrivers: () => new SensorDriverHint(SensorDriverProblem.NotLoaded));
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);

        await WaitUntilAsync(() => LastSnapshot(ipc) is not null);

        Assert.Equal("NotLoaded", LastSnapshot(ipc)!.SensorDriver!.Problem);
        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task Rescan_InADryRun_ReportsTheNewFan_ButTouchesIt_Not()
    {
        var hw = FanRig();
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var service = RescanService(hw, store, ipc, dryRun: true);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);

        hw.AppearAtRescan.Enqueue(h => h.AddFan("usb/pwm1"));

        await WaitUntilAsync(() => LastSnapshot(ipc)?.Fans.Any(f => f.Id == "usb/pwm1") == true);
        await TwoMoreTicksAsync(ipc);
        Assert.DoesNotContain(hw.ModeWrites, w => w.Fan == "usb/pwm1");
        Assert.DoesNotContain(hw.Writes, w => w.Fan == "usb/pwm1");

        await service.StopAsync(cts.Token);
    }

    /// <summary>Like the start restore: a channel without an auto mode goes to full speed.</summary>
    [Fact]
    public async Task Rescan_NewFanWithoutAutoMode_GoesToFullSpeed()
    {
        var hw = FanRig();
        hw.NoAutoMode.Add("usb/pwm1");
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var service = RescanService(hw, store, ipc, dryRun: false);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);

        hw.AppearAtRescan.Enqueue(h => h.AddFan("usb/pwm1"));

        await WaitUntilAsync(() => hw.Writes.Contains(("usb/pwm1", (byte)255)));
        await service.StopAsync(cts.Token);
    }

    /// <summary>
    /// Windows: a channel the backend lists late was never touched (<see cref="HardwareRescan.AppearedStateUnknown"/>
    /// false) - one without an auto mode is left as it is, like at the start.
    /// </summary>
    [Fact]
    public async Task Rescan_NewFanWithoutAutoMode_TheBackendKnowsUntouched_IsLeftAsItIs()
    {
        var hw = FanRig();
        hw.NoAutoMode.Add("usb/pwm1");
        hw.AppearedStateUnknown = false;
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var service = RescanService(hw, store, ipc, dryRun: false);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);

        hw.AppearAtRescan.Enqueue(h => h.AddFan("usb/pwm1"));

        await WaitUntilAsync(() => LastSnapshot(ipc)?.Fans.Any(f => f.Id == "usb/pwm1") == true);
        await TwoMoreTicksAsync(ipc);
        Assert.DoesNotContain(hw.Writes, w => w.Fan == "usb/pwm1");
        await service.StopAsync(cts.Token);
    }

    /// <summary>
    /// The hotplug gap: a fan with a config entry but no curve that comes back without an auto mode (corsair-cpro,
    /// aquacomputer) is handed back at full speed once instead of keeping its power-on state - and only where the backend
    /// does not know it untouched.
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Rescan_FanWithAnEntryButNoCurve_ThatComesBackWithoutAutoMode_IsHandedBackAtFullSpeedOnce(
        bool stateUnknown, int expectedFullSpeedWrites)
    {
        var hw = FanRig();
        hw.AddFan("usb/pwm1");
        hw.NoAutoMode.Add("usb/pwm1");
        hw.AppearedStateUnknown = stateUnknown;
        var store = new FakeConfigStore
        {
            Stored = AppConfig.Empty with { Fans = [new FanConfig { FanId = "usb/pwm1", Name = "Front" }] },
        };
        var ipc = new FakeIpcServer();
        var service = RescanService(hw, store, ipc, dryRun: false);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        await TwoMoreTicksAsync(ipc);
        int before = hw.Writes.Count(w => w == ("usb/pwm1", (byte)255)); // the start restore's

        hw.LoseAtRescan.Enqueue("usb/pwm1");
        hw.ComeBackAtRescan.Enqueue("usb/pwm1");
        await TwoMoreTicksAsync(ipc);
        await TwoMoreTicksAsync(ipc);

        Assert.Equal(expectedFullSpeedWrites, hw.Writes.Count(w => w == ("usb/pwm1", (byte)255)) - before);
        Assert.Equal(before + expectedFullSpeedWrites, hw.Writes.Count(w => w.Fan == "usb/pwm1"));
        await service.StopAsync(cts.Token);
    }

    /// <summary>A hand-back that fails is tried again until it goes through - the fan is not new at the next rescan.</summary>
    [Fact]
    public async Task Rescan_FailedHandBack_IsTriedAgain()
    {
        var hw = FanRig();
        hw.FailAutoMode = true;
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var service = RescanService(hw, store, ipc, dryRun: false);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);

        hw.AppearAtRescan.Enqueue(h => h.AddFan("usb/pwm1"));
        await WaitUntilAsync(() => LastSnapshot(ipc)?.Fans.Any(f => f.Id == "usb/pwm1") == true);
        await TwoMoreTicksAsync(ipc);
        Assert.DoesNotContain(hw.ModeWrites, w => w.Fan == "usb/pwm1");
        Assert.Contains(("usb/pwm1", (byte)255), hw.Writes); // full speed meanwhile

        hw.FailAutoMode = false;
        await WaitUntilAsync(() => hw.ModeWrites.Contains(("usb/pwm1", FanMode.Auto)));
        await service.StopAsync(cts.Token);
    }

    /// <summary>A fan that comes back (driver reloaded) is in an unknown state: handed back again if no entry drives it.</summary>
    [Fact]
    public async Task Rescan_FanThatComesBack_IsHandedBackAgain()
    {
        var hw = FanRig();
        hw.AddFan("usb/pwm1");
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var service = RescanService(hw, store, ipc, dryRun: false);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        int before = hw.ModeWrites.Count(w => w.Fan == "usb/pwm1");

        hw.LoseAtRescan.Enqueue("usb/pwm1");
        hw.ComeBackAtRescan.Enqueue("usb/pwm1");

        await WaitUntilAsync(() => hw.ModeWrites.Count(w => w.Fan == "usb/pwm1" && w.Mode == FanMode.Auto) > before);
        await service.StopAsync(cts.Token);
    }

    /// <summary>
    /// A fan output that goes away stays listed: the snapshot says it is gone, so the GUI can tell it from a fan that only
    /// reads nothing, and stops saying so once it is back.
    /// </summary>
    [Fact]
    public async Task Rescan_FanThatIsGone_IsReportedGone_UntilItComesBack()
    {
        var hw = FanRig();
        hw.AddFan("usb/pwm1");
        var ipc = new FakeIpcServer();
        var service = RescanService(hw, new FakeConfigStore(), ipc, dryRun: true);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        IpcFan? Fan(string id) => LastSnapshot(ipc)?.Fans.FirstOrDefault(f => f.Id == id);
        await WaitUntilAsync(() => Fan("usb/pwm1") is not null);
        Assert.False(Fan("usb/pwm1")!.Gone);

        hw.LoseAtRescan.Enqueue("usb/pwm1");
        await WaitUntilAsync(() => Fan("usb/pwm1")?.Gone == true);
        Assert.False(Fan("hwmon7/pwm1")!.Gone);

        hw.ComeBackAtRescan.Enqueue("usb/pwm1");
        await WaitUntilAsync(() => Fan("usb/pwm1")?.Gone == false);
        await service.StopAsync(cts.Token);
    }

    /// <summary>
    /// The case behind the feature: LibreHardwareMonitor lists a fan's speed sensor only once it turned, so the fan is
    /// known without a tachometer at start. Once the rescan pairs one, the snapshot reports it without any config change.
    /// </summary>
    [Fact]
    public async Task Rescan_KnownFanGainsItsSpeedSensor_TheSnapshotReportsIt()
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 40);
        hw.AddFan("io/control/4");
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var service = RescanService(hw, store, ipc, dryRun: true);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        await WaitUntilAsync(() => LastSnapshot(ipc) is not null);
        Assert.Null(LastSnapshot(ipc)!.Fans.Single().Tachometer);
        long? revision = LastSnapshot(ipc)!.ConfigRevision;

        hw.AppearAtRescan.Enqueue(h =>
        {
            h.AddFanSensor("io/fan/4", 900);
            h.Fans[0] = h.Fans[0] with { Tachometer = new SensorId("io/fan/4") };
        });

        await WaitUntilAsync(() => LastSnapshot(ipc)?.Fans.Single().Tachometer == "io/fan/4");
        Assert.Equal(revision, LastSnapshot(ipc)!.ConfigRevision);
        Assert.Empty(hw.ModeWrites); // a known fan is not handed back
        await service.StopAsync(cts.Token);
    }

    /// <summary>
    /// A fan on its curve that comes back (driver reloaded) may have lost the value the loop holds inside its hysteresis
    /// band: its curve writes it again although the temperature did not move.
    /// </summary>
    [Fact]
    public async Task Rescan_FanWithACurveThatComesBack_IsWrittenAgain_InsideItsHysteresis()
    {
        var hw = GpuRig();
        var store = GpuStore(recorded: NewGpu);
        var ipc = new FakeIpcServer();
        var service = RescanService(hw, store, ipc, dryRun: false);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        await WaitUntilAsync(() => hw.Writes.Any(w => w.Fan == "amdgpu/pwm1"));
        await TwoMoreTicksAsync(ipc);
        int written = hw.Writes.Count(w => w.Fan == "amdgpu/pwm1"); // the curve holds it now

        hw.ComeBackAtRescan.Enqueue("amdgpu/pwm1");

        await WaitUntilAsync(() => hw.Writes.Count(w => w.Fan == "amdgpu/pwm1") > written);
        Assert.DoesNotContain(hw.ModeWrites, w => w.Fan == "amdgpu/pwm1" && w.Mode == FanMode.Auto);
        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task Rescan_ThatThrows_IsLoggedOnce_AndCostsNoTick()
    {
        var hw = FanRig();
        hw.FailRescan = true;
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var log = new CapturingLogger<ControlLoopService>();
        var service = new ControlLoopService(hw, hw, store, ipc, log, FastTick, identifyDelay: NoDelay,
            dryRunOverride: true, rescanInterval: TimeSpan.Zero);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);

        await TwoMoreTicksAsync(ipc);
        await TwoMoreTicksAsync(ipc);

        Assert.Single(log.Snapshot(), e => e.Message.StartsWith("Hardware rescan failed", StringComparison.Ordinal));
        Assert.DoesNotContain(ipc.Broadcasts, s => s.FailSafe == "Error");
        await service.StopAsync(cts.Token);
    }

    /// <summary>A fan the config already drives (plugged back in) is the loop's: its curve takes it, no hand-back first.</summary>
    [Fact]
    public async Task Rescan_FanWithACurve_IsDrivenByIt_WithoutAHandBack()
    {
        var hw = GpuRig();
        hw.Fans.Clear(); // the GPU fan is not there at start
        var store = GpuStore(recorded: NewGpu);
        var ipc = new FakeIpcServer();
        var service = RescanService(hw, store, ipc, dryRun: false);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        await ReportedAsync(ipc, "Missing");

        hw.AppearAtRescan.Enqueue(h => h.Fans.Add(new FanDescriptor(
            new FanId("amdgpu/pwm1"), "pwm", true, new SensorId("amdgpu/fan1"), "amdgpu/pwm1", Device: NewGpu)));

        await WaitUntilAsync(() => hw.Writes.Any(w => w.Fan == "amdgpu/pwm1" && w.Pwm == 153));
        Assert.DoesNotContain(hw.ModeWrites, w => w.Fan == "amdgpu/pwm1" && w.Mode == FanMode.Auto);
        // The entry reported missing is back: the report goes, although the config did not change.
        await WaitUntilAsync(() => LastSnapshot(ipc)?.HardwareChanges?.Any(c => c.Kind == "Missing" && c.FanIds.Contains("amdgpu/pwm1")) != true);

        await service.StopAsync(cts.Token);
    }

    /// <summary>Sensors that go or come back change no fan - they are logged, one line per device, or nothing would show a sensor-only chip.</summary>
    [Fact]
    public async Task Rescan_SensorsThatGoAndComeBack_AreLoggedOncePerDevice()
    {
        var hw = FanRig();
        var spd = new HardwareDevice("spd5118", null);
        foreach (string id in new[] { "spd5118/temp1", "spd5118/temp2" })
        {
            hw.Sensors.Add(new SensorDescriptor(new SensorId(id), "temp", SensorKind.Temperature, "°C", id, spd));
            hw.Values[id] = 30;
        }
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var log = new CapturingLogger<ControlLoopService>();
        var service = new ControlLoopService(hw, hw, store, ipc, log, FastTick, identifyDelay: NoDelay,
            dryRunOverride: true, rescanInterval: TimeSpan.Zero);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);

        hw.LoseSensorAtRescan.Enqueue("spd5118/temp1");
        hw.LoseSensorAtRescan.Enqueue("spd5118/temp2");
        await WaitUntilAsync(() => log.Snapshot().Any(e => e.Message.StartsWith("Sensors of spd5118 are gone", StringComparison.Ordinal)));
        hw.SensorBackAtRescan.Enqueue("spd5118/temp1");
        hw.SensorBackAtRescan.Enqueue("spd5118/temp2");
        await WaitUntilAsync(() => log.Snapshot().Any(e => e.Message.StartsWith("Sensors of spd5118 are back", StringComparison.Ordinal)));

        var lost = Assert.Single(log.Snapshot(), e => e.Message.StartsWith("Sensors of spd5118 are gone", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, lost.Level);
        Assert.Contains("spd5118/temp1, spd5118/temp2", lost.Message, StringComparison.Ordinal);
        var back = Assert.Single(log.Snapshot(), e => e.Message.StartsWith("Sensors of spd5118 are back", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, back.Level);
        await service.StopAsync(cts.Token);
    }
}
