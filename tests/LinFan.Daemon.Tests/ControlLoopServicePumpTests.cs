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

public partial class ControlLoopServiceTests
{
    /// <summary>
    /// The start restore hands every fan back to firmware auto - a pump a predecessor left at full speed included, unless
    /// the backend already knows which channels are pumps. So the config, and the pump set from it, come first.
    /// </summary>
    [Fact]
    public async Task Start_TellsTheBackendWhichChannelsArePumps_BeforeTheStartRestore()
    {
        var hw = FanRig();
        var recorder = new OrderRecorder(hw);
        PumpGuardFanController guard = PumpGuardFanController.Wrap(recorder);
        var store = new FakeConfigStore
        {
            Stored = AppConfig.Empty with { Fans = new[] { new FanConfig { FanId = "p", IsPump = true } } },
        };
        var ipc = new FakeIpcServer();
        using var service = new ControlLoopService(hw, guard, store, ipc, NullLogger<ControlLoopService>.Instance,
            FastTick, dryRunOverride: false, pumpGuard: guard);
        using var cts = new CancellationTokenSource();

        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        await service.StopAsync(cts.Token);

        List<string> events = recorder.Events.ToList();
        int held = events.IndexOf("held:p");
        int firstRestore = events.IndexOf("restore");
        Assert.True(held >= 0, "the backend was never told about the pump");
        Assert.True(firstRestore > held, $"restore came before the pump set: {string.Join(", ", events)}");
    }

    private static AppConfig PumpConfig() => AppConfig.Empty with
    {
        FailSafeTempC = 90,
        Curves = new[]
        {
            new CurveConfig
            {
                Id = "c", Name = "c", SourceSensorIds = new[] { "t" }, HysteresisC = 0, SmoothingSeconds = 0,
                Points = new[] { new CurvePoint(30, 0), new CurvePoint(80, 100) },
            },
        },
        Fans = new[]
        {
            new FanConfig { FanId = "p", Name = "p", IsPump = true, RpmSource = "tp", AssignedCurveId = "c" },
            new FanConfig { FanId = "f", Name = "f", AssignedCurveId = "c" },
        },
    };

    private static FakeHardware PumpRig()
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 40);
        hw.AddFanSensor("tp", 2500);
        hw.AddFan("p", canControl: true, tachId: "tp");
        hw.AddFan("f", canControl: true);
        return hw;
    }

    /// <summary>
    /// Starts a writing service on <see cref="PumpRig"/> whose loop clock moves one second per read, lets the pump stand
    /// until the hold trips and turn until it is latched.
    /// </summary>
    private static async Task<ControlLoopService> StartWithLatchedPumpAsync(
        FakeHardware hw, FakeConfigStore store, FakeIpcServer ipc, CancellationToken ct, string? tracePath = null)
    {
        var service = new ControlLoopService(hw, hw, store, ipc, NullLogger<ControlLoopService>.Instance, FastTick,
            dryRunOverride: false, loopTime: new SteppingClock(TimeSpan.FromSeconds(1)), plausibilityTracePath: tracePath);
        await StartAndWaitReadyAsync(service, ipc, ct);

        hw.Values["tp"] = 0;
        await WaitUntilAsync(() => LastSnapshot(ipc)?.FailSafe == nameof(FailSafeState.PumpStopped));
        hw.Values["tp"] = 2500;
        await WaitUntilAsync(() => LastSnapshot(ipc)?.LatchedPumps?.Contains("p") == true);
        return service;
    }

    private static string? ControlOf(FakeIpcServer ipc, string fanId) =>
        LastSnapshot(ipc)?.Fans.FirstOrDefault(f => f.Id == fanId)?.ControlState;

    [Fact]
    public async Task APumpThatStood_StaysAtFullSpeed_UntilTheUserAcknowledges()
    {
        FakeHardware hw = PumpRig();
        var store = new FakeConfigStore { Stored = PumpConfig() };
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();

        ControlLoopService service = await StartWithLatchedPumpAsync(hw, store, ipc, cts.Token);
        await WaitUntilAsync(() => ControlOf(ipc, "f") == nameof(FanControlState.Curve));

        Assert.Equal(nameof(FanControlState.FailSafe), ControlOf(ipc, "p"));
        Assert.Equal(byte.MaxValue, hw.Pwm["p"]);

        ipc.Emit(new IpcCommand(IpcCommand.AcknowledgePumpStop, Target: "p"));
        await WaitUntilAsync(() => LastSnapshot(ipc) is { LatchedPumps: null } && ControlOf(ipc, "p") == nameof(FanControlState.Curve));

        await service.StopAsync(cts.Token);
        service.Dispose();
    }

    /// <summary>
    /// The standstill trips the fail-safe again every tick it holds: the log names it once, not once a tick - a line a
    /// second would flood the file and push the debug detail out of the live log - also while the reading in its reason
    /// moves. A new standstill after the first ended is named again.
    /// </summary>
    [Fact]
    public async Task AHeldPumpStandstill_IsLoggedOnce_AndAgainOnlyForTheNextOne()
    {
        FakeHardware hw = PumpRig();
        var store = new FakeConfigStore { Stored = PumpConfig() };
        var ipc = new FakeIpcServer();
        var stream = new LogStreamProvider();
        using ILoggerFactory factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(stream));
        using var cts = new CancellationTokenSource();
        var service = new ControlLoopService(hw, hw, store, ipc, factory.CreateLogger<ControlLoopService>(), FastTick,
            dryRunOverride: false, loopTime: new SteppingClock(TimeSpan.FromSeconds(1)), logStream: stream);
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        int FailSafeLines() => stream.Records().Count(r => r.Message.StartsWith("FAIL-SAFE (", StringComparison.Ordinal));

        hw.Values["tp"] = 0;
        await WaitUntilAsync(() => LastSnapshot(ipc)?.FailSafe == nameof(FailSafeState.PumpStopped));
        // Ten more ticks with the pump standing, its reading moving below the standstill limit: the reason's numbers
        // change, its wording does not.
        foreach (double rpm in new[] { 40.0, 0, 70, 0, 20 })
        {
            hw.Values["tp"] = rpm;
            int ticks = ipc.Broadcasts.Count;
            await WaitUntilAsync(() => ipc.Broadcasts.Count >= ticks + 2);
        }
        Assert.Equal(nameof(FailSafeState.PumpStopped), LastSnapshot(ipc)?.FailSafe);
        Assert.Equal(1, FailSafeLines());

        hw.Values["tp"] = 2500;
        await WaitUntilAsync(() => LastSnapshot(ipc)?.LatchedPumps?.Contains("p") == true);
        ipc.Emit(new IpcCommand(IpcCommand.AcknowledgePumpStop, Target: "p"));
        await WaitUntilAsync(() => LastSnapshot(ipc) is { LatchedPumps: null, FailSafe: null or nameof(FailSafeState.None) });
        hw.Values["tp"] = 0;
        await WaitUntilAsync(() => LastSnapshot(ipc)?.FailSafe == nameof(FailSafeState.PumpStopped));
        await WaitUntilAsync(() => FailSafeLines() == 2);

        await service.StopAsync(cts.Token);
        service.Dispose();
    }

    /// <summary>
    /// A watched pump that stalls during its calibration and keeps standing while the calibration holds it at full speed
    /// (ARCHITECTURE §7.4): the pump monitor trips the standstill fail-safe during the hold, which cancels the calibration
    /// and discards the measurement. From the stall on the pump only ever gets full speed - from the hold, the restore
    /// and the fail-safe - and the fail-safe is logged once, on entry, however many ticks it holds. Once it turns again it
    /// stays latched at full speed.
    /// </summary>
    [Fact]
    public async Task APumpThatStallsDuringItsCalibration_AndKeepsStanding_IsHeldAtFullSpeed_AndTheCalibrationDiscarded()
    {
        FakeHardware hw = PumpRig();
        PumpGuardFanController guard = PumpGuardFanController.Wrap(hw);
        var store = new FakeConfigStore { Stored = PumpConfig() };
        var ipc = new FakeIpcServer();
        var stream = new LogStreamProvider();
        using ILoggerFactory factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(stream));
        // The pump turns until the ramp writes it below 200, then stands for good - at full speed too. Every wait after
        // the stall parks until it is cancelled: only the pump monitor's fail-safe can end the calibration's hold.
        bool stalled = false;
        Func<TimeSpan, CancellationToken, Task> delay = (_, ct) =>
        {
            if (stalled)
                return Task.Delay(Timeout.Infinite, ct);
            if (hw.Pwm.GetValueOrDefault("p") < 200)
            {
                hw.Values["tp"] = 0;
                stalled = true;
            }
            return Task.CompletedTask;
        };
        using var cts = new CancellationTokenSource();
        var service = new ControlLoopService(hw, guard, store, ipc, factory.CreateLogger<ControlLoopService>(), FastTick,
            calibrationFactory: (s, f) => new CalibrationService(s, f, delay), dryRunOverride: false, pumpGuard: guard,
            loopTime: new SteppingClock(TimeSpan.FromSeconds(1)), logStream: stream);
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        int FailSafeLines() => stream.Records().Count(r => r.Message.StartsWith("FAIL-SAFE (", StringComparison.Ordinal));
        await WaitUntilAsync(() => ControlOf(ipc, "p") == nameof(FanControlState.Curve));

        ipc.Emit(new IpcCommand(IpcCommand.StartCalibration, Target: "p"));

        await WaitUntilAsync(() => LastSnapshot(ipc)?.FailSafe == nameof(FailSafeState.PumpStopped));
        // Ended, by the fail-safe's cancel - not by its status: the held fail-safe cancels again every tick, and a cancel
        // with no run clears a finished status, mostly before a snapshot carries it.
        await WaitUntilAsync(() => ipc.Broadcasts.Any(b => b.Calibration is { Running: true })
            && LastSnapshot(ipc) is { Calibration: null or { Running: false } });
        int ticks = ipc.Broadcasts.Count;
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= ticks + 5); // the pump still stands
        Assert.Equal(nameof(FailSafeState.PumpStopped), LastSnapshot(ipc)?.FailSafe);
        Assert.Equal((byte)255, hw.Pwm["p"]);
        Assert.Equal((byte)255, hw.Pwm["f"]);
        Assert.Equal(1, FailSafeLines());

        hw.Values["tp"] = 2500;
        await WaitUntilAsync(() => LastSnapshot(ipc)?.LatchedPumps?.Contains("p") == true);
        Assert.Equal((byte)255, hw.Pwm["p"]);
        await service.StopAsync(cts.Token);
        service.Dispose();

        Assert.Equal(1, FailSafeLines());
        Assert.DoesNotContain(ipc.Broadcasts, b => b.Calibration is { Phase: CalibrationPhase.Done });
        Assert.DoesNotContain(store.Saves, c => c.Fans.Any(f => f.FanId == "p" && f.Calibration is not null));
        // The ramp in steps of 32: 255, 223, then 191 stalls it. Before it the loop drove the pump on its curve.
        List<byte> pump = hw.Writes.Where(w => w.Fan == "p").Select(w => w.Pwm).ToList();
        int stall = Enumerable.Range(2, Math.Max(0, pump.Count - 2))
            .FirstOrDefault(i => (pump[i - 2], pump[i - 1], pump[i]) == (255, 223, 191), -1);
        Assert.True(stall >= 0, $"the ramp never reached the stall: {string.Join(", ", pump)}");
        Assert.All(pump.Skip(stall + 1), pwm => Assert.Equal((byte)255, pwm));
        // Never firmware auto for a pump (§7.4), the restore on stop included.
        Assert.DoesNotContain(hw.ModeWrites, w => w == ("p", FanMode.Auto));
    }

    [Fact]
    public async Task APumpThatStood_GoesBackToItsCurve_WithTheNextConfigChange()
    {
        FakeHardware hw = PumpRig();
        var store = new FakeConfigStore { Stored = PumpConfig() };
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();

        ControlLoopService service = await StartWithLatchedPumpAsync(hw, store, ipc, cts.Token);

        ipc.Emit(new IpcCommand(IpcCommand.Reload));
        await WaitUntilAsync(() => LastSnapshot(ipc) is { LatchedPumps: null } && ControlOf(ipc, "p") == nameof(FanControlState.Curve));

        await service.StopAsync(cts.Token);
        service.Dispose();
    }

    [Fact]
    public async Task AChangeThatReplacesThePumpsSpeedSensor_KeepsTheLatch_UntilAcknowledged()
    {
        FakeHardware hw = PumpRig();
        hw.AddFanSensor("tq", 2500);
        var store = new FakeConfigStore { Stored = PumpConfig() };
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        ControlLoopService service = await StartWithLatchedPumpAsync(hw, store, ipc, cts.Token);

        store.Stored = PumpConfig() with
        {
            Fans = PumpConfig().Fans.Select(f => f.FanId == "p" ? f with { RpmSource = "tq" } : f).ToArray(),
        };
        ipc.Emit(new IpcCommand(IpcCommand.Reload));
        await WaitUntilAsync(() => store.LoadCount >= 2 && ipc.Broadcasts.Count(b => b.Config?.Fans.Any(f => f.FanId == "p" && f.RpmSource == "tq") == true) >= 3);

        Assert.Equal(new[] { "p" }, LastSnapshot(ipc)!.LatchedPumps);
        ipc.Emit(new IpcCommand(IpcCommand.AcknowledgePumpStop, Target: "p"));
        await WaitUntilAsync(() => LastSnapshot(ipc) is { LatchedPumps: null });

        await service.StopAsync(cts.Token);
        service.Dispose();
    }

    [Fact]
    public async Task MarkingAFanAsPump_CancelsARunningCouplingAndIdentification()
    {
        var hw = FanRig();
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var service = NewService(hw, store, ipc, identifyDelay: (_, ct) => Task.Delay(Timeout.Infinite, ct));
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);

        ipc.Emit(new IpcCommand(IpcCommand.Identify, Target: "hwmon7/pwm1"));
        await WaitUntilAsync(() => LastSnapshot(ipc)?.Identify is { Running: true });
        MarkAsPump(store, ipc);
        await WaitUntilAsync(() => LastSnapshot(ipc) is { Identify: null });

        ipc.Emit(new IpcCommand(IpcCommand.StartTachMapping, Target: "hwmon7/pwm1")); // real settle times: still running
        await WaitUntilAsync(() => LastSnapshot(ipc)?.TachMapping is { Running: true });
        store.Stored = AppConfig.Empty; // unmarked again
        ipc.Emit(new IpcCommand(IpcCommand.Reload));
        await WaitUntilAsync(() => LastSnapshot(ipc)?.TachMapping is { FailReason: TachMappingFailReason.Canceled });

        await service.StopAsync(cts.Token);
        service.Dispose();
    }

    [Fact]
    public async Task AChangeThatLeavesThePumpsAlone_KeepsARunningCalibration()
    {
        var hw = FanRig();
        hw.AddFan("other", canControl: true);
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var service = NewService(hw, store, ipc, calibrationDelay: (_, ct) => Task.Delay(Timeout.Infinite, ct));
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        ipc.Emit(new IpcCommand(IpcCommand.StartCalibration, Target: "hwmon7/pwm1"));
        await WaitUntilAsync(() => LastSnapshot(ipc)?.Calibration is { Running: true });

        // A reload with the same (empty) pump set, then another fan marked: neither concerns the calibrated fan.
        int loads = store.LoadCount;
        ipc.Emit(new IpcCommand(IpcCommand.Reload));
        await WaitUntilAsync(() => store.LoadCount > loads);
        store.Stored = AppConfig.Empty with { Fans = new[] { new FanConfig { FanId = "other", IsPump = true } } };
        ipc.Emit(new IpcCommand(IpcCommand.Reload));
        await WaitUntilAsync(() => store.LoadCount > loads + 1);
        int seen = ipc.Broadcasts.Count;
        await WaitUntilAsync(() => ipc.Broadcasts.Count > seen + 2);

        Assert.True(LastSnapshot(ipc)?.Calibration is { Running: true });
        await service.StopAsync(cts.Token);
        service.Dispose();
    }

    private static void MarkAsPump(FakeConfigStore store, FakeIpcServer ipc)
    {
        store.Stored = AppConfig.Empty with
        {
            Fans = new[] { new FanConfig { FanId = "hwmon7/pwm1", Name = "Pumpe", IsPump = true, RpmSource = "hwmon7/fan1" } },
        };
        ipc.Emit(new IpcCommand(IpcCommand.Reload));
    }

    [Fact]
    public async Task MarkingAFanAsPump_CancelsItsRunningCalibration_WithoutAResult()
    {
        var hw = FanRig();
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        // Every step waits until it is cancelled: the calibration is still running when the marking changes.
        var service = NewService(hw, store, ipc, calibrationDelay: (_, ct) => Task.Delay(Timeout.Infinite, ct));
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        ipc.Emit(new IpcCommand(IpcCommand.StartCalibration, Target: "hwmon7/pwm1"));
        await WaitUntilAsync(() => LastSnapshot(ipc)?.Calibration is { Running: true });
        store.ClearSaves();

        MarkAsPump(store, ipc);

        await WaitUntilAsync(() => LastSnapshot(ipc)?.Calibration is { FailReason: CalibrationFailReason.Canceled });
        await service.StopAsync(cts.Token);
        Assert.DoesNotContain(store.Saves, c => c.Fans.Any(f => f.Calibration is not null));
        service.Dispose();
    }

    private sealed class OrderRecorder : IFanController, IHeldChannels
    {
        private readonly IFanController _inner;
        private readonly List<string> _events = new();

        public OrderRecorder(IFanController inner) => _inner = inner;

        public IReadOnlyList<string> Events
        {
            get { lock (_events) return _events.ToList(); }
        }

        private void Log(string e)
        {
            lock (_events) _events.Add(e);
        }

        public void SetHeldChannels(IReadOnlySet<string> fanIds) => Log("held:" + string.Join(",", fanIds));
        public void RestoreDefaults()
        {
            Log("restore");
            _inner.RestoreDefaults();
        }

        public IReadOnlyList<FanDescriptor> DiscoverFans() => _inner.DiscoverFans();
        public bool CanControl(FanId id) => _inner.CanControl(id);
        public FanMode GetMode(FanId id) => _inner.GetMode(id);
        public void SetMode(FanId id, FanMode mode) => _inner.SetMode(id, mode);
        public byte GetPwm(FanId id) => _inner.GetPwm(id);
        public void SetPwm(FanId id, byte value) => _inner.SetPwm(id, value);
        public void Dispose() => _inner.Dispose();
    }
}
