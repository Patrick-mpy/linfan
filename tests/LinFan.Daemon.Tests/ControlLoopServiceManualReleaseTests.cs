// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Daemon;
using LinFan.Ipc.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>
/// A manually driven fan without a config entry (a fresh install has none) goes back to firmware auto when its
/// manual value is released - by the GUI or by the last GUI disconnecting - instead of keeping its manual PWM.
/// </summary>
public partial class ControlLoopServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleasedManualFan_WithoutConfigEntry_GoesBackToAuto(bool byDisconnect)
    {
        const string fan = "hwmon7/pwm1";
        var hw = FanRig();
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        var service = WritingService(hw, store, ipc);
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        await WaitUntilAsync(() => LastSnapshot(ipc) is not null);
        Assert.DoesNotContain(LastSnapshot(ipc)!.Config!.Fans, f => f.FanId == fan); // the daemon's live config

        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: fan, Value: 200));
        await WaitUntilAsync(() => LastSnapshot(ipc) is { } s && s.Fans.Any(f => f.Id == fan && f.ControlState == "Manual"));
        Assert.Contains((fan, (byte)200), hw.Writes.ToArray());

        if (byDisconnect)
            ipc.EmitClients(0);
        else
            ipc.Emit(new IpcCommand(IpcCommand.SetFanAuto, Target: fan));

        await WaitUntilAsync(() => LastSnapshot(ipc) is { } s
            && s.Fans.Any(f => f.Id == fan && f.ControlState == "HardwareAuto" && !f.ManualOverride));
        Assert.Equal(FanMode.Auto, hw.ModeLog[fan]);   // truthfully on firmware auto, not left at pwm 200

        await service.StopAsync(cts.Token);
    }

    /// <summary>
    /// A calibration ends the manual value of the fan it measures - not of any other fan: after the calibration the curve
    /// takes over, instead of the loop writing the old manual value again over what was just calibrated.
    /// </summary>
    [Fact]
    public async Task StartingACalibration_EndsTheManualValueOfItsFan_Only()
    {
        var hw = TwoFanRig();
        var ipc = new FakeIpcServer();
        var gate = new TaskCompletionSource(); // holds the calibration ramp
        var service = new ControlLoopService(
            hw, hw, new FakeConfigStore(), ipc, NullLogger<ControlLoopService>.Instance, FastTick,
            (s, f) => new CalibrationService(s, f, (_, ct) => gate.Task.WaitAsync(ct)), NoDelay,
            dryRunOverride: false);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: "A", Value: 95));
        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: "B", Value: 95));
        await WaitUntilAsync(() => FanIsManual(ipc, "A") && FanIsManual(ipc, "B"));

        ipc.Emit(new IpcCommand(IpcCommand.StartCalibration, Target: "A"));
        await WaitUntilAsync(() => LastSnapshot(ipc) is { } s && ControlOf(s, "A") == nameof(FanControlState.Calibrating));
        Assert.False(FanIsManual(ipc, "A"));
        Assert.True(FanIsManual(ipc, "B")); // a fan the calibration does not measure keeps its value

        gate.SetResult();
        await WaitUntilAsync(() => LastSnapshot(ipc) is { Calibration: { Running: false } } s
            && ControlOf(s, "A") != nameof(FanControlState.Calibrating));
        int writes = hw.Writes.Count;
        int seen = ipc.Broadcasts.Count;
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= seen + 3);

        Assert.False(FanIsManual(ipc, "A"));
        Assert.NotEqual(nameof(FanControlState.Manual), ControlOf(LastSnapshot(ipc)!, "A"));
        Assert.DoesNotContain(("A", (byte)95), hw.Writes.ToArray().Skip(writes)); // the old manual value is not written back
        await service.StopAsync(cts.Token);
    }

    private static ControlLoopService GatedService(FakeHardware hw, FakeIpcServer ipc, TaskCompletionSource gate)
    {
        Func<TimeSpan, CancellationToken, Task> hold = (_, ct) => gate.Task.WaitAsync(ct);
        return new ControlLoopService(hw, hw, new FakeConfigStore(), ipc, NullLogger<ControlLoopService>.Instance, FastTick,
            (s, f) => new CalibrationService(s, f, hold), hold, dryRunOverride: false);
    }

    /// <summary>
    /// A manual value for the fan a calibration measures is refused until the calibration ends - it would be written over
    /// the fresh curve once the fan is handed back. Another fan still takes one.
    /// </summary>
    [Fact]
    public async Task AManualValue_ForTheFanBeingCalibrated_IsRefused()
    {
        var hw = TwoFanRig();
        var ipc = new FakeIpcServer();
        var gate = new TaskCompletionSource();
        var service = GatedService(hw, ipc, gate);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        ipc.Emit(new IpcCommand(IpcCommand.StartCalibration, Target: "A"));
        await WaitUntilAsync(() => LastSnapshot(ipc) is { } s && ControlOf(s, "A") == nameof(FanControlState.Calibrating));

        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: "A", Value: 95));
        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: "B", Value: 95));
        await WaitUntilAsync(() => FanIsManual(ipc, "B"));
        Assert.False(FanIsManual(ipc, "A"));

        gate.SetResult();
        await WaitUntilAsync(() => LastSnapshot(ipc) is { Calibration: { Running: false } } s
            && ControlOf(s, "A") != nameof(FanControlState.Calibrating));
        int seen = ipc.Broadcasts.Count;
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= seen + 3);
        Assert.False(FanIsManual(ipc, "A"));
        Assert.DoesNotContain(("A", (byte)95), hw.Writes.ToArray());
        await service.StopAsync(cts.Token);
    }

    /// <summary>
    /// A calibration that does not start - another device action runs, or a calibration already does (Busy) - leaves the
    /// fan's manual value alone: nothing took the fan over.
    /// </summary>
    [Theory]
    [InlineData(IpcCommand.Identify)]
    [InlineData(IpcCommand.StartCalibration)]
    public async Task ARefusedCalibration_KeepsTheManualValue(string running)
    {
        var hw = TwoFanRig();
        hw.AddFanSensor("hwmon7/fan2", 0);
        var ipc = new FakeIpcServer();
        var gate = new TaskCompletionSource();
        var service = GatedService(hw, ipc, gate);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: "B", Value: 95));
        await WaitUntilAsync(() => FanIsManual(ipc, "B"));
        ipc.Emit(new IpcCommand(running, Target: "A"));
        await WaitUntilAsync(() => running == IpcCommand.Identify
            ? LastSnapshot(ipc)!.Identify is { Running: true }
            : LastSnapshot(ipc)!.Calibration is { Running: true });

        ipc.Emit(new IpcCommand(IpcCommand.StartCalibration, Target: "B"));
        int seen = ipc.Broadcasts.Count;
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= seen + 3);

        Assert.True(FanIsManual(ipc, "B"));
        gate.SetResult();
        await service.StopAsync(cts.Token);
    }

    /// <summary>
    /// A calibration that ends at once (no speed sensor) or is cancelled still ended the manual value: afterwards the fan
    /// is neither manual nor held at the old value - without a config entry it goes back to firmware auto.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACalibrationThatFailsOrIsCancelled_LeavesTheFanOnAuto_NotOnTheOldValue(bool cancel)
    {
        var hw = TwoFanRig();
        var ipc = new FakeIpcServer();
        var gate = new TaskCompletionSource();
        var service = GatedService(hw, ipc, gate);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        string fan = cancel ? "A" : "B"; // B has no speed sensor: its calibration fails right away
        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: fan, Value: 95));
        await WaitUntilAsync(() => FanIsManual(ipc, fan));
        int writes = hw.Writes.Count;

        ipc.Emit(new IpcCommand(IpcCommand.StartCalibration, Target: fan));
        if (cancel)
        {
            await WaitUntilAsync(() => LastSnapshot(ipc) is { } s && ControlOf(s, fan) == nameof(FanControlState.Calibrating));
            ipc.Emit(new IpcCommand(IpcCommand.CancelCalibration));
        }
        await WaitUntilAsync(() => LastSnapshot(ipc) is { Calibration: { Running: false, Phase: CalibrationPhase.Failed } } s
            && s.Fans.Any(f => f.Id == fan && f.ControlState == nameof(FanControlState.HardwareAuto) && !f.ManualOverride));
        int seen = ipc.Broadcasts.Count;
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= seen + 3);

        Assert.False(FanIsManual(ipc, fan));
        Assert.Equal(nameof(FanControlState.HardwareAuto), ControlOf(LastSnapshot(ipc)!, fan));
        Assert.Equal(FanMode.Auto, hw.ModeLog[fan]);
        Assert.DoesNotContain((fan, (byte)95), hw.Writes.ToArray().Skip(writes));
        gate.TrySetResult();
        await service.StopAsync(cts.Token);
    }
}
