// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Daemon;
using LinFan.Ipc.Messages;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>
/// A GUI in the tray pauses its snapshots and no longer watches the fans: with only paused clients left, the daemon ends
/// manual control as if nobody were connected - and touches nothing else (device actions, a latched pump, a dry run).
/// </summary>
public partial class ControlLoopServiceTests
{
    private const string UnwatchedLog = "No client is watching the fans - manual control ended.";

    [Fact]
    public async Task ManualOverride_WithOnlyPausedClients_IsClearedByTheNextTick()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer();
        var service = NewService(hw, new FakeConfigStore(), ipc);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: "hwmon7/pwm1", Value: 200));
        await WaitUntilAsync(() => FanIsManual(ipc, "hwmon7/pwm1"));

        ipc.Watching = false; // the GUI is still connected, but paused in the tray

        await WaitUntilAsync(() => !FanIsManual(ipc, "hwmon7/pwm1"));
        Assert.Equal(1, ipc.ClientCount);
        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task ManualOverride_WhileAClientWatches_Stays()
    {
        // The service only asks HasWatchingClients; one paused and one watching client is IpcServer's part
        // (IpcSnapshotPauseTests). Here: as long as the server reports a watcher, the override stays.
        var hw = FanRig();
        var ipc = new FakeIpcServer();
        var service = NewService(hw, new FakeConfigStore(), ipc);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        ipc.EmitClients(2);
        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: "hwmon7/pwm1", Value: 200));
        await WaitUntilAsync(() => FanIsManual(ipc, "hwmon7/pwm1"));

        int seen = ipc.Broadcasts.Count;
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= seen + 3);

        Assert.True(FanIsManual(ipc, "hwmon7/pwm1"));
        await service.StopAsync(cts.Token);
    }

    [Theory]
    [InlineData(IpcCommand.StartCalibration)]
    [InlineData(IpcCommand.Identify)]
    [InlineData(IpcCommand.StartTachMapping)]
    public async Task NobodyWatching_DuringADeviceAction_LeavesItsOwnerAndStatus(string action)
    {
        var hw = TwoFanRig();
        var ipc = new FakeIpcServer();
        var gate = new TaskCompletionSource(); // holds the action's next step
        Func<TimeSpan, CancellationToken, Task> hold = (_, ct) => gate.Task.WaitAsync(ct);
        var service = new ControlLoopService(hw, hw, new FakeConfigStore(), ipc, NullLogger<ControlLoopService>.Instance,
            FastTick, (s, f) => new CalibrationService(s, f, hold), hold,
            tachMappingFactory: (s, f) => new TachometerMappingService(s, f, hold), dryRunOverride: false);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: "B", Value: 200));
        await WaitUntilAsync(() => FanIsManual(ipc, "B"));
        ipc.Emit(new IpcCommand(action, Target: "A"));
        string owner = action switch
        {
            IpcCommand.StartCalibration => nameof(FanControlState.Calibrating),
            IpcCommand.Identify => nameof(FanControlState.Identifying),
            _ => nameof(FanControlState.Coupling),
        };
        await WaitUntilAsync(() => ControlOf(ipc, "A") == owner && Running(LastSnapshot(ipc)!, action));

        ipc.Watching = false;
        await WaitUntilAsync(() => !FanIsManual(ipc, "B"));
        int seen = ipc.Broadcasts.Count;
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= seen + 3);

        Assert.Equal(owner, ControlOf(ipc, "A"));
        Assert.True(Running(LastSnapshot(ipc)!, action));
        gate.SetResult();
        await service.StopAsync(cts.Token);
        service.Dispose();

        static bool Running(IpcSnapshot s, string action) => action switch
        {
            IpcCommand.StartCalibration => s.Calibration is { Running: true },
            IpcCommand.Identify => s.Identify is { Running: true },
            _ => s.TachMapping is { Running: true },
        };
    }

    [Fact]
    public async Task NobodyWatching_KeepsALatchedPumpAtFullSpeed()
    {
        FakeHardware hw = PumpRig();
        var store = new FakeConfigStore { Stored = PumpConfig() };
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        ControlLoopService service = await StartWithLatchedPumpAsync(hw, store, ipc, cts.Token);
        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: "f", Value: 200));
        await WaitUntilAsync(() => FanIsManual(ipc, "f"));

        ipc.Watching = false;
        await WaitUntilAsync(() => !FanIsManual(ipc, "f"));
        int seen = ipc.Broadcasts.Count;
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= seen + 3);

        Assert.Contains("p", LastSnapshot(ipc)!.LatchedPumps!);
        Assert.Equal(nameof(FailSafeState.None), LastSnapshot(ipc)!.FailSafe);
        Assert.Equal(nameof(FanControlState.FailSafe), ControlOf(ipc, "p"));
        Assert.Equal(byte.MaxValue, hw.Pwm["p"]);
        await service.StopAsync(cts.Token);
        service.Dispose();
    }

    [Fact]
    public async Task NobodyWatching_HandsAManualFanWithoutConfigEntry_BackToFirmwareAuto()
    {
        const string fan = "hwmon7/pwm1";
        var hw = FanRig();
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        var service = WritingService(hw, new FakeConfigStore(), ipc);
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        await WaitUntilAsync(() => LastSnapshot(ipc) is not null);
        Assert.DoesNotContain(LastSnapshot(ipc)!.Config!.Fans, f => f.FanId == fan);
        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: fan, Value: 200));
        await WaitUntilAsync(() => LastSnapshot(ipc) is { } s && s.Fans.Any(f => f.Id == fan && f.ControlState == "Manual"));

        ipc.Watching = false;

        await WaitUntilAsync(() => LastSnapshot(ipc) is { } s
            && s.Fans.Any(f => f.Id == fan && f.ControlState == "HardwareAuto" && !f.ManualOverride));
        Assert.Equal(FanMode.Auto, hw.ModeLog[fan]); // not left at pwm 200
        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task NobodyWatching_InADryRun_WritesNothing()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer();
        var service = NewService(hw, new FakeConfigStore(), ipc, dryRun: true);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: "hwmon7/pwm1", Value: 200));
        await WaitUntilAsync(() => FanIsManual(ipc, "hwmon7/pwm1"));

        ipc.Watching = false;
        await WaitUntilAsync(() => !FanIsManual(ipc, "hwmon7/pwm1"));
        await service.StopAsync(cts.Token);

        Assert.Empty(hw.Writes.ToArray());
        Assert.Empty(hw.ModeWrites.ToArray());
        Assert.Equal(0, hw.RestoreCount);
    }

    [Fact]
    public async Task TheEndOfManualControlWithoutAWatcher_IsLoggedOncePerStretch()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer();
        var log = new CapturingLogger<ControlLoopService>();
        var service = NewService(hw, new FakeConfigStore(), ipc, log: log);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        int Logged() => log.Snapshot().Count(e => e.Level == LogLevel.Information && e.Message == UnwatchedLog);

        ipc.Watching = false;
        int seen = ipc.Broadcasts.Count;
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= seen + 3);
        Assert.Equal(0, Logged()); // nothing was manual: nothing ended

        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: "hwmon7/pwm1", Value: 200)); // raced the pause
        await WaitUntilAsync(() => Logged() == 1);
        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: "hwmon7/pwm1", Value: 150));
        seen = ipc.Broadcasts.Count;
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= seen + 3);
        Assert.Equal(1, Logged()); // the same stretch

        ipc.Watching = true;
        seen = ipc.Broadcasts.Count;
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= seen + 2); // a tick that saw the watcher
        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: "hwmon7/pwm1", Value: 200));
        await WaitUntilAsync(() => FanIsManual(ipc, "hwmon7/pwm1"));
        ipc.Watching = false;
        await WaitUntilAsync(() => Logged() == 2);

        await service.StopAsync(cts.Token);
    }
}
