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
/// The daemon after the system slept (<see cref="IResumeDetection"/>): it starts over like at its own start - rescan,
/// restore, tick - and ends what was running.
/// </summary>
public partial class ControlLoopServiceTests
{
    private static async Task ResumeAsync(FakeHardware hw, FakeIpcServer ipc)
    {
        int restores = hw.RestoreCount;
        hw.SystemResumed();
        await WaitUntilAsync(() => hw.RestoreCount > restores);
        await TwoMoreTicksAsync(ipc);
    }

    [Fact]
    public async Task Resume_RescansFirst_ThenRestores_ThenTheCurvesWrite()
    {
        var hw = CurveRig();
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        // The default rescan interval (5 s) does not elapse here: only the resume rescans.
        ControlLoopService service = await StartOnCurveAsync(WritingService(hw, CurveStore(), ipc), hw, ipc, cts.Token);
        var order = new List<string>();
        int writes = 0;
        hw.OnResumeReported = () => writes = hw.Writes.Count;
        hw.AppearAtRescan.Enqueue(_ => order.Add("rescan"));
        hw.OnRestore = () => order.Add(hw.Writes.Count == writes ? "restore" : "restore after a write");

        await ResumeAsync(hw, ipc);
        await AssertEachCurveFanRewrittenOnceAsync(hw, ipc, before: 1);

        Assert.Equal(["rescan", "restore"], order);
        hw.OnRestore = null;
        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task Resume_DropsManualValues()
    {
        var hw = CurveRig();
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        ControlLoopService service = await StartOnCurveAsync(WritingService(hw, CurveStore(), ipc), hw, ipc, cts.Token);
        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: "A", Value: 60));
        await WaitUntilAsync(() => FanIsManual(ipc, "A"));

        await ResumeAsync(hw, ipc);

        Assert.False(FanIsManual(ipc, "A"));
        Assert.Equal(CurvePwm, hw.Pwm["A"]);
        await service.StopAsync(cts.Token);
    }

    /// <summary>The pump that stood before the sleep is still not trusted after it: the user has to acknowledge.</summary>
    [Fact]
    public async Task Resume_KeepsAPumpLatched()
    {
        FakeHardware hw = PumpRig();
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        ControlLoopService service =
            await StartWithLatchedPumpAsync(hw, new FakeConfigStore { Stored = PumpConfig() }, ipc, cts.Token);

        await ResumeAsync(hw, ipc);

        Assert.Contains("p", LastSnapshot(ipc)!.LatchedPumps!);
        Assert.Equal(byte.MaxValue, hw.Pwm["p"]);
        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task Resume_AFanWithoutAnEntry_TheRestoreMissed_IsHandedBackUntilItWorks()
    {
        var hw = CurveRig();
        hw.AddFan("usb/pwm1");
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        ControlLoopService service = await StartOnCurveAsync(WritingService(hw, CurveStore(), ipc), hw, ipc, cts.Token);
        int before = hw.ModeWrites.Count(w => w.Fan == "usb/pwm1");

        hw.FailAutoMode = true;
        await ResumeAsync(hw, ipc);
        await WaitUntilAsync(() => hw.Writes.ToArray().Contains(("usb/pwm1", (byte)255))); // full speed meanwhile
        hw.FailAutoMode = false;
        await WaitUntilAsync(() => hw.ModeWrites.ToArray().Count(w => w.Fan == "usb/pwm1") > before);
        await TwoMoreTicksAsync(ipc);

        Assert.Equal((("usb/pwm1", FanMode.Auto), before + 1),
            (hw.ModeWrites.Last(w => w.Fan == "usb/pwm1"), hw.ModeWrites.Count(w => w.Fan == "usb/pwm1")));
        await service.StopAsync(cts.Token);
    }

    /// <summary>Without an auto mode: full speed where the backend knows nothing (Linux), untouched where it does (Windows).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resume_ANeverWrittenFanWithoutAutoMode_IsWrittenOnlyWhereItsStateIsUnknown(bool stateUnknown)
    {
        var hw = CurveRig();
        hw.AddFan("usb/pwm1"); // no config entry
        hw.AddFan("usb/pwm2"); // an entry without a curve
        hw.NoAutoMode.UnionWith(["usb/pwm1", "usb/pwm2"]);
        hw.StateUnknownAfterResume = stateUnknown;
        FakeConfigStore store = CurveStore();
        store.Stored = store.Stored! with { Fans = [.. store.Stored.Fans, new FanConfig { FanId = "usb/pwm2" }] };
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        ControlLoopService service = await StartOnCurveAsync(WritingService(hw, store, ipc), hw, ipc, cts.Token);
        int Writes(string fan) => hw.Writes.ToArray().Count(w => w.Fan == fan);
        Assert.Equal((0, 0), (Writes("usb/pwm1"), Writes("usb/pwm2")));

        await ResumeAsync(hw, ipc);
        await TwoMoreTicksAsync(ipc);

        int expected = stateUnknown ? 1 : 0;
        Assert.Equal((expected, expected), (Writes("usb/pwm1"), Writes("usb/pwm2")));
        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task Resume_EndsAnIdentification_AndTheCurveTakesOver()
    {
        var hw = CurveRig();
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        ControlLoopService service = await StartOnCurveAsync(
            WritingService(hw, CurveStore(), ipc, identifyDelay: (_, ct) => Task.Delay(Timeout.Infinite, ct)), hw, ipc, cts.Token);
        ipc.Emit(new IpcCommand(IpcCommand.Identify, Target: "B"));
        await WaitUntilAsync(() => hw.Writes.ToArray().Contains(("B", (byte)255)));

        hw.SystemResumed();

        await WaitUntilAsync(() => LastSnapshot(ipc)?.Identify is null && CurveWrites(hw, "A") > 1 && CurveWrites(hw, "B") > 1);
        await TwoMoreTicksAsync(ipc);
        Assert.Equal((CurvePwm, CurvePwm), (hw.Pwm["A"], hw.Pwm["B"]));
        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task Resume_EndsACalibration_AndStoresNothing()
    {
        var hw = CurveRig();
        FakeConfigStore store = CurveStore();
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        ControlLoopService service = await StartOnCurveAsync(
            WritingService(hw, store, ipc, calibrationDelay: (_, ct) => Task.Delay(Timeout.Infinite, ct)), hw, ipc, cts.Token);
        ipc.Emit(new IpcCommand(IpcCommand.StartCalibration, Target: "A"));
        await WaitUntilAsync(() => LastSnapshot(ipc)?.Calibration is { Running: true });

        hw.SystemResumed();

        await WaitUntilAsync(() => ipc.Broadcasts.Any(b => b.Calibration is { Running: false, FailReasonName: "Canceled" }));
        await WaitUntilAsync(() => hw.Pwm["A"] == CurvePwm);
        Assert.DoesNotContain(store.Saves, s => s.Fans.Any(f => f.Calibration is not null));
        await service.StopAsync(cts.Token);
    }

    /// <summary>
    /// The measurement ends between the wake-up and the pass that notices it, so its result already waits to be saved when
    /// the run would be canceled: it compared speeds from before and after the sleep.
    /// </summary>
    [Fact]
    public async Task Resume_DropsACouplingThatWaitsToBeSaved_ButNotTheUsersOwn()
    {
        var hw = CurveRig();
        hw.AddFanSensor("hwmon7/fan2", 700);
        FakeConfigStore store = CurveStore();
        var ipc = new FakeIpcServer();
        var log = new CapturingLogger<ControlLoopService>();
        using var cts = new CancellationTokenSource();
        ControlLoopService service =
            await StartOnCurveAsync(WritingService(hw, store, ipc, log: log), hw, ipc, cts.Token);

        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        hw.OnResumeReported = () =>
        {
            held.Set(); // the loop thread waits here, at the start of the pass that notices the resume
            release.Wait(TimeSpan.FromSeconds(10));
        };
        hw.SystemResumed();
        Assert.True(held.Wait(TimeSpan.FromSeconds(10)));
        ipc.Emit(new IpcCommand(IpcCommand.StartTachMapping, Target: "A"));
        await WaitUntilAsync(() => log.Snapshot().Any(e => e.Message.StartsWith("Tach coupling: A → ", StringComparison.Ordinal)
                                                          && e.Message.Contains("RPM", StringComparison.Ordinal)));
        ipc.Emit(new IpcCommand(IpcCommand.SetFanTachometer, Target: "B", RpmSource: "hwmon7/fan2"));
        release.Set();

        await WaitUntilAsync(() => store.Saves.Any(s => s.Fans.Any(f => f.FanId == "B" && f.RpmSource == "hwmon7/fan2")));
        await TwoMoreTicksAsync(ipc);
        Assert.DoesNotContain(store.Saves, s => s.Fans.Any(f => f.FanId == "A" && f.RpmSource is not null));
        Assert.Contains(log.Snapshot(), e => e.Message.Contains("speed sensor of A", StringComparison.Ordinal));
        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task Resume_InADryRun_TouchesNoFan()
    {
        var hw = CurveRig();
        hw.AddFan("usb/pwm1");
        hw.NoAutoMode.Add("usb/pwm1");
        var ipc = new FakeIpcServer();
        var log = new CapturingLogger<ControlLoopService>();
        ControlLoopService service = NewService(hw, CurveStore(), ipc, log: log, dryRun: true);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);

        hw.SystemResumed();
        await WaitUntilAsync(() => log.Snapshot().Any(e => e.Message.StartsWith("Resumed from sleep", StringComparison.Ordinal)));
        await TwoMoreTicksAsync(ipc);

        Assert.Equal((0, 0, 0), (hw.RestoreCount, hw.Writes.Count, hw.ModeWrites.Count));
        await service.StopAsync(cts.Token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resume_WhoseCheckOrRestoreThrows_CostsNoTick(bool checkThrows)
    {
        var hw = CurveRig();
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        ControlLoopService service = await StartOnCurveAsync(WritingService(hw, CurveStore(), ipc), hw, ipc, cts.Token);

        if (checkThrows)
        {
            hw.FailResumeCheck = true;
        }
        else
        {
            hw.FailNextRestores = 1;
            hw.SystemResumed();
            await WaitUntilAsync(() => CurveWrites(hw, "A") > 1); // the curve writes it all the same
        }
        await TwoMoreTicksAsync(ipc);

        Assert.DoesNotContain(ipc.Broadcasts, s => s.FailSafe == "Error");
        await service.StopAsync(cts.Token);
    }

    /// <summary>The channels may sit behind other paths now: the rescan is not left to its interval (5 s) when it fails.</summary>
    [Fact]
    public async Task Resume_WhoseRescanFails_RescansAgainInTheNextPasses()
    {
        var hw = CurveRig();
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        ControlLoopService service = await StartOnCurveAsync(WritingService(hw, CurveStore(), ipc), hw, ipc, cts.Token);
        int rescans = 0;
        hw.AppearAtRescan.Enqueue(_ => Interlocked.Increment(ref rescans));
        hw.FailRescan = true;
        await ResumeAsync(hw, ipc);
        Assert.Equal(0, rescans);

        hw.FailRescan = false;
        await WaitUntilAsync(() => Volatile.Read(ref rescans) == 1);

        hw.AppearAtRescan.Enqueue(_ => Interlocked.Increment(ref rescans));
        await TwoMoreTicksAsync(ipc);
        Assert.Equal(1, rescans); // done: the interval counts again
        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task Resume_AFanWaitingForItsHandBack_IsLeftToAManualValue()
    {
        var hw = CurveRig();
        hw.AddFan("usb/pwm1");
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        ControlLoopService service = await StartOnCurveAsync(WritingService(hw, CurveStore(), ipc), hw, ipc, cts.Token);
        hw.FailAutoMode = true;
        await ResumeAsync(hw, ipc);
        await WaitUntilAsync(() => hw.Writes.ToArray().Contains(("usb/pwm1", (byte)255)));

        ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: "usb/pwm1", Value: 90));
        await WaitUntilAsync(() => hw.Writes.ToArray().Contains(("usb/pwm1", (byte)90)));
        int fullSpeed = hw.Writes.ToArray().Count(w => w == ("usb/pwm1", (byte)255));
        await TwoMoreTicksAsync(ipc);

        Assert.Equal(fullSpeed, hw.Writes.ToArray().Count(w => w == ("usb/pwm1", (byte)255)));
        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task Resume_DropsACalibrationThatWaitsToBeSaved()
    {
        var hw = CurveRig();
        FakeConfigStore store = CurveStore();
        var ipc = new FakeIpcServer();
        var log = new CapturingLogger<ControlLoopService>();
        using var cts = new CancellationTokenSource();
        ControlLoopService service = await StartOnCurveAsync(
            WritingService(hw, store, ipc, calibrationDelay: NoDelay, log: log), hw, ipc, cts.Token);

        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        hw.OnResumeReported = () =>
        {
            held.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };
        hw.SystemResumed();
        Assert.True(held.Wait(TimeSpan.FromSeconds(10)));
        ipc.Emit(new IpcCommand(IpcCommand.StartCalibration, Target: "A"));
        await WaitUntilAsync(() => log.Snapshot().Any(e => e.Message.StartsWith("Calibration done: A", StringComparison.Ordinal)));
        release.Set();

        await WaitUntilAsync(() => log.Snapshot().Any(e => e.Message.Contains("calibration of A", StringComparison.Ordinal)));
        await TwoMoreTicksAsync(ipc);
        Assert.DoesNotContain(store.Saves, s => s.Fans.Any(f => f.Calibration is not null));
        await service.StopAsync(cts.Token);
    }
}
