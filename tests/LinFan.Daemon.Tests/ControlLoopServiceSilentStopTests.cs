// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Daemon;
using LinFan.Ipc.Messages;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>
/// A config change the daemon swaps in carries the silent stop over (<see cref="ControlLoop.ConfigChanged"/>): it touches
/// no fan, so a running fan gets no kick and a kick or a failed restart is not forgotten.
/// </summary>
public partial class ControlLoopServiceTests
{
    private static FakeConfigStore SilentStopStore() => new()
    {
        Exists = true,
        Stored = AppConfig.Empty with
        {
            OnboardingCompleted = true,
            Curves = new[]
            {
                new CurveConfig
                {
                    Id = "c", Name = "c", SourceSensorIds = new[] { "t" }, SmoothingSeconds = 0,
                    Points = new[] { new CurvePoint(30, 0), new CurvePoint(80, 100) },
                },
            },
            Fans = new[]
            {
                new FanConfig
                {
                    FanId = "hwmon7/pwm1", AssignedCurveId = "c", MinPwm = 96, StopAtZero = true,
                    // FanRig: stands below 96, then 300 + 4 × PWM - the kick is 128, the first sample clearly faster.
                    Calibration = new FanCalibration
                    {
                        StartPwm = 96, MinRpm = 684, MaxRpm = 1320, Tachometer = "hwmon7/fan1", StopPwm = 0, Revision = 1,
                        Samples = [new(0, 0), new(32, 0), new(64, 0), new(96, 684), new(128, 812), new(255, 1320)],
                    },
                },
            },
        },
    };

    [Fact]
    public async Task ASettingChange_GivesARunningSilentStopFanNoKick()
    {
        var hw = FanRig();
        hw.Values["t"] = 70;                                        // 80 %: no kick needed from the start
        var store = SilentStopStore();
        var ipc = new FakeIpcServer();
        var service = NewService(hw, store, ipc);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        await WaitUntilAsync(() => hw.Writes.Any(w => w.Pwm == 204));

        hw.Values["t"] = 45;                                        // 30 % → 77, floor 96 - below the kick
        await WaitUntilAsync(() => hw.Writes.Count > 0 && hw.Writes[^1].Pwm == 96);
        int before = hw.Writes.Count;

        ipc.Emit(new IpcCommand(IpcCommand.SetFailSafeTemp, Value: 85));
        await WaitUntilAsync(() => LastSnapshot(ipc)?.FailSafeTempC == 85);
        await TwoMoreTicksAsync(ipc);

        Assert.DoesNotContain(hw.Writes.Skip(before), w => w.Pwm == 128);
        Assert.Null(LastSnapshot(ipc)!.Fans.Single(f => f.Id == "hwmon7/pwm1").SilentStop);
        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task ASettingChange_GivesAStoppedFanNoKick_ItStaysStopped()
    {
        var hw = FanRig();
        hw.Values["t"] = 20;                                        // 0 %: the fan stops
        var ipc = new FakeIpcServer();
        var service = NewService(hw, SilentStopStore(), ipc);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        await WaitUntilAsync(() => SilentStopFan(ipc) is { ControlState: nameof(FanControlState.Stopped), Pwm: 0 });
        int writes = hw.Writes.Count, modeWrites = hw.ModeWrites.Count, restores = hw.RestoreCount;
        int from = ipc.Broadcasts.Count;

        ipc.Emit(new IpcCommand(IpcCommand.SetFailSafeTemp, Value: 85));
        await WaitUntilAsync(() => LastSnapshot(ipc)?.FailSafeTempC == 85);
        await PassChecksAsync(ipc, 10);
        List<IpcFan> after = ipc.Broadcasts.Skip(from).Select(s => s.Fans.Single(f => f.Id == "hwmon7/pwm1")).ToList();
        List<(string Fan, byte Pwm)> written = hw.Writes.Skip(writes).ToList();
        List<(string Fan, FanMode Mode)> modes = hw.ModeWrites.Skip(modeWrites).ToList();
        Assert.Equal(restores, hw.RestoreCount);                    // nothing handed back either
        await service.StopAsync(cts.Token);

        Assert.All(after, f => Assert.Equal(
            (nameof(FanControlState.Stopped), 0, (string?)null), (f.ControlState, f.Pwm, f.SilentStop)));
        Assert.All(written, w => Assert.Equal(0, w.Pwm));           // its stop value at most, never the kick
        Assert.DoesNotContain(modes, m => m.Mode == FanMode.Auto);
    }

    private static IpcFan? SilentStopFan(FakeIpcServer ipc) =>
        LastSnapshot(ipc)?.Fans.FirstOrDefault(f => f.Id == "hwmon7/pwm1");

    /// <summary>
    /// A stopped fan that does not start again (unplugged): the snapshot reports the failed restart at full speed, and its
    /// silent stop stays off - at 0 % while it still stands, and on its curve once it turns again - until it is
    /// recalibrated.
    /// </summary>
    [Fact]
    public async Task AFailedRestart_IsReportedAtFullSpeed_AndTheStopStaysOff_UntilTheFanIsRecalibrated()
    {
        const string fan = "hwmon7/pwm1";
        const string tach = "hwmon7/fan1";
        var hw = FanRig();
        bool turns = false;
        hw.RpmForPwm = pwm => Volatile.Read(ref turns) && pwm >= 96 ? 300 + pwm * 4 : 0;
        hw.Values["t"] = 20;                                        // 0 %: the fan stops
        var store = SilentStopStore();
        var ipc = new FakeIpcServer();
        var log = new CapturingLogger<ControlLoopService>();
        using var service = new ControlLoopService(hw, hw, store, ipc, log, FastTick, dryRunOverride: false,
            loopTime: new SteppingClock(TimeSpan.FromSeconds(1)));
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        await WaitUntilAsync(() => SilentStopFan(ipc) is { ControlState: nameof(FanControlState.Stopped), Pwm: 0 });

        hw.Values["t"] = 45;                                        // the curve asks for speed: a kick that does not start it
        await WaitUntilAsync(() => SilentStopFan(ipc)?.SilentStop == nameof(SilentStopPhase.RestartFailed));
        IpcFan failed = SilentStopFan(ipc)!;
        Assert.Equal((nameof(FanControlState.Curve), 255, 0.0), (failed.ControlState, failed.Pwm, failed.Rpm));
        Assert.Equal((fan, (byte)255), hw.Writes[^1]);
        Assert.Contains((fan, (byte)128), hw.Writes);               // the kick came first
        int fullSpeedFrom = hw.Writes.Count - 1;

        // Back at 0 %, past the run a restart gets before it may stop again: it may still stand, so it stays at full speed.
        hw.Values["t"] = 20;
        int from = ipc.Broadcasts.Count;
        await PassChecksAsync(ipc, 2 * (int)SilentStop.MinRunTime.TotalSeconds);
        List<IpcFan> standing = ipc.Broadcasts.Skip(from).Select(s => s.Fans.Single(f => f.Id == fan)).ToList();
        Assert.All(standing, f => Assert.Equal(
            (nameof(FanControlState.Curve), 255, nameof(SilentStopPhase.RestartFailed)), (f.ControlState, f.Pwm, f.SilentStop)));
        Assert.All(hw.Writes.Skip(fullSpeedFrom), w => Assert.Equal(255, w.Pwm));

        // Plugged in again: it turns, and runs on its curve at its floor - not stopped, though the curve says 0 %.
        Volatile.Write(ref turns, true);
        hw.Values[tach] = 300 + 255 * 4;
        await WaitUntilAsync(() => SilentStopFan(ipc) is { ControlState: nameof(FanControlState.Curve), Pwm: 96 });
        from = ipc.Broadcasts.Count;
        ipc.Emit(new IpcCommand(IpcCommand.SetFailSafeTemp, Value: 85)); // a save in between changes nothing
        await PassChecksAsync(ipc, 2 * (int)SilentStop.MinRunTime.TotalSeconds);
        Assert.All(ipc.Broadcasts.Skip(from).Select(s => s.Fans.Single(f => f.Id == fan)), f => Assert.Equal(
            (nameof(FanControlState.Curve), 96, nameof(SilentStopPhase.RestartFailed)), (f.ControlState, f.Pwm, f.SilentStop)));
        Assert.Equal(85, LastSnapshot(ipc)!.FailSafeTempC);
        Assert.DoesNotContain(hw.Writes.Skip(fullSpeedFrom), w => w.Pwm == 0);

        // Recalibrated: new stop evidence, so it may stop again.
        store.Stored = store.Stored! with
        {
            Fans = store.Stored.Fans.Select(f => f with { Calibration = f.Calibration! with { StopPwm = 3 } }).ToArray(),
        };
        ipc.Emit(new IpcCommand(IpcCommand.Reload));
        await WaitUntilAsync(() => SilentStopFan(ipc) is { ControlState: nameof(FanControlState.Stopped), Pwm: 3, SilentStop: null });
        Assert.Equal(1, FailedRestartWarnings(log));
        await service.StopAsync(cts.Token);
    }

    private static int FailedRestartWarnings(CapturingLogger<ControlLoopService> log) =>
        log.Snapshot().Count(e => e.Level == LogLevel.Warning && e.Message.Contains("did not start again"));

    /// <summary>
    /// The full speed a fan that may still stand after a failed restart gets at its next curve write is a start like any
    /// other until its own check fails: the speed it starts from is read from before the write. Here the loop no longer
    /// remembers the failed restart (the switch went off while the fan was manual), and the fan turns this time - so no
    /// second warning, and the GUI is never told it did not start.
    /// </summary>
    [Fact]
    public async Task AFullSpeedRestart_ThatTurns_LogsNoSecondFailedRestart()
    {
        const string fan = "hwmon7/pwm1";
        var hw = FanRig();
        bool turns = false;
        hw.RpmForPwm = pwm => Volatile.Read(ref turns) && pwm >= 96 ? 300 + pwm * 4 : 0;
        hw.Values["t"] = 20;                                        // 0 %: the fan stops
        var store = SilentStopStore();
        var ipc = new FakeIpcServer();
        var log = new CapturingLogger<ControlLoopService>();
        using var service = new ControlLoopService(hw, hw, store, ipc, log, FastTick, dryRunOverride: false,
            loopTime: new SteppingClock(TimeSpan.FromSeconds(1)));
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        await WaitUntilAsync(() => SilentStopFan(ipc)?.ControlState == nameof(FanControlState.Stopped));

        hw.Values["t"] = 45;                                        // the kick does not start it
        await WaitUntilAsync(() => SilentStopFan(ipc)?.SilentStop == nameof(SilentStopPhase.RestartFailed));
        await WaitUntilAsync(() => FailedRestartWarnings(log) == 1);

        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: fan, Value: 255));
        await WaitUntilAsync(() => SilentStopFan(ipc) is { ManualOverride: true });
        store.Stored = store.Stored with { Fans = store.Stored.Fans.Select(f => f with { StopAtZero = false }).ToArray() };
        ipc.Emit(new IpcCommand(IpcCommand.Reload));
        await WaitUntilAsync(() => log.Snapshot().Any(e => e.Message.Contains("silent stop is allowed again")));

        Volatile.Write(ref turns, true);
        int from = ipc.Broadcasts.Count;
        ipc.Emit(new IpcCommand(IpcCommand.SetFanAuto, Target: fan));
        await WaitUntilAsync(() => SilentStopFan(ipc) is { ControlState: nameof(FanControlState.Curve), SilentStop: null }
            && hw.Writes[^1].Pwm < 255);

        List<string?> phases = ipc.Broadcasts.Skip(from).Select(s => s.Fans.Single(f => f.Id == fan).SilentStop).ToList();
        Assert.Contains(nameof(SilentStopPhase.Starting), phases);
        Assert.DoesNotContain(nameof(SilentStopPhase.RestartFailed), phases);
        Assert.Equal(1, FailedRestartWarnings(log));
        await service.StopAsync(cts.Token);
    }
}
