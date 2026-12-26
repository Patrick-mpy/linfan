// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Ipc.Messages;
using Xunit;

namespace LinFan.App.Tests;

public sealed class CalibrationSequenceTests
{
    private sealed class FakeFan(string id, bool managed = true) : ICalibrationFan
    {
        public string FanId { get; } = id;
        public string DisplayName => FanId;
        public bool IsManaged { get; set; } = managed;
        public bool IsPump => false;
        public string LiveRpmText => "";
        public OnboardingCalibrationState CalibrationState { get; set; }
    }

    private sealed class Harness
    {
        public readonly List<string> Calls = [];
        public CalibrationSequence Sequence { get; }

        public Harness(Func<string, Task>? start = null, bool coupling = false, TimeSpan? timeout = null)
        {
            Sequence = new CalibrationSequence(
                start ?? (id => { Calls.Add("start:" + id); return Task.CompletedTask; }),
                () => { Calls.Add("cancel"); return Task.CompletedTask; },
                coupling ? id => { Calls.Add("couple:" + id); return Task.CompletedTask; }
            : null,
                coupling ? () => { Calls.Add("ack"); return Task.CompletedTask; }
            : null,
                timeout);
        }
    }

    // The sequence wakes on its snapshots asynchronously: wait for what it does next.
    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 250 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition(), "the sequence did not get there");
    }

    private static MonitorSnapshot Snapshot(CalibrationStatus? calibration = null, TachMappingStatus? tach = null,
                                            params FanReading[] fans) =>
        new("test", [], fans, AppConfig.Empty, Connected: true, Calibration: calibration, TachMapping: tach);

    private static CalibrationStatus Done(string id) =>
        new(id, CalibrationPhase.Done, 0, 0, Running: false, Done: true, StartPwm: 96, FailReason: null);

    private static CalibrationStatus Failed(string id) =>
        new(id, CalibrationPhase.Failed, 0, 0, Running: false, Done: false, StartPwm: null,
            FailReason: CalibrationFailReason.OverTemperature, OverTempC: 95, OverLimitC: 90);

    [Fact]
    public async Task Run_CalibratesFansOneAfterTheOther_InOrder()
    {
        var h = new Harness();
        var fans = new[] { new FakeFan("a"), new FakeFan("b"), new FakeFan("c") };

        Task<CalibrationRunEnd> run = h.Sequence.RunAsync(fans);
        Assert.Equal(["start:a"], h.Calls);
        Assert.Equal(1, h.Sequence.FanIndex);
        Assert.Equal(3, h.Sequence.FanCount);

        h.Sequence.Apply(Snapshot(Done("a")));
        await Until(() => h.Calls.Contains("start:b"));
        Assert.Equal(["start:a", "start:b"], h.Calls);
        h.Sequence.Apply(Snapshot(Done("b")));
        await Until(() => h.Calls.Contains("start:c"));
        h.Sequence.Apply(Snapshot(Done("c")));

        Assert.Equal(CalibrationRunEnd.Finished, await run);
        Assert.Equal(["start:a", "start:b", "start:c"], h.Calls);
        Assert.All(fans, f => Assert.Equal(OnboardingCalibrationState.Done, f.CalibrationState));
        Assert.Equal(100, h.Sequence.OverallProgress);
        Assert.False(h.Sequence.IsRunning);
        Assert.Null(h.Sequence.CurrentFan);
    }

    [Fact]
    public async Task Run_OneFanFails_NextFanIsStillCalibrated()
    {
        var h = new Harness();
        var fans = new[] { new FakeFan("a"), new FakeFan("b") };

        Task<CalibrationRunEnd> run = h.Sequence.RunAsync(fans);
        h.Sequence.Apply(Snapshot(Failed("a")));
        await Until(() => h.Calls.Contains("start:b"));
        h.Sequence.Apply(Snapshot(Done("b")));

        Assert.Equal(CalibrationRunEnd.Finished, await run);
        Assert.Equal(OnboardingCalibrationState.Failed, fans[0].CalibrationState);
        Assert.Equal(OnboardingCalibrationState.Done, fans[1].CalibrationState);
    }

    [Fact]
    public async Task Run_FanNotManaged_IsSkippedWithoutStart()
    {
        var h = new Harness();
        var fans = new[] { new FakeFan("a", managed: false), new FakeFan("b") };

        Task<CalibrationRunEnd> run = h.Sequence.RunAsync(fans);
        h.Sequence.Apply(Snapshot(Done("b")));

        Assert.Equal(CalibrationRunEnd.Finished, await run);
        Assert.Equal(["start:b"], h.Calls);
        Assert.Equal(OnboardingCalibrationState.Pending, fans[0].CalibrationState);
    }

    [Fact]
    public async Task Stop_CancelsTheDaemon_AndLeavesNoFanMeasured()
    {
        var h = new Harness(coupling: true);
        var fans = new[] { new FakeFan("a"), new FakeFan("b") };

        Task<CalibrationRunEnd> run = h.Sequence.RunAsync(fans);
        h.Sequence.Apply(Snapshot(tach: new TachMappingStatus("a", TachMappingPhase.Matched, Running: false)));
        await Until(() => h.Calls.Contains("start:a"));
        Assert.Equal(OnboardingCalibrationState.Running, fans[0].CalibrationState);

        await h.Sequence.StopAsync();

        Assert.Equal(CalibrationRunEnd.Stopped, await run);
        Assert.Contains("cancel", h.Calls);
        Assert.Contains("ack", h.Calls[(h.Calls.IndexOf("cancel"))..]);
        Assert.DoesNotContain("start:b", h.Calls);
        Assert.All(fans, f => Assert.Equal(OnboardingCalibrationState.Pending, f.CalibrationState));
        Assert.False(h.Sequence.IsRunning);
        Assert.False(h.Sequence.IsStopping);
    }

    [Fact]
    public async Task Stop_WhileCancelsAreOut_BlocksANewRun()
    {
        var cancelGate = new TaskCompletionSource();
        var seq = new CalibrationSequence(_ => Task.CompletedTask, () => cancelGate.Task);
        Task<CalibrationRunEnd> run = seq.RunAsync([new FakeFan("a")]);

        Task stop = seq.StopAsync();
        Assert.True(seq.IsStopping);
        Assert.False(seq.CanStart);
        Assert.Equal(CalibrationRunEnd.Stopped, await seq.RunAsync([new FakeFan("b")]));

        cancelGate.SetResult();
        await stop;
        await run;
        Assert.True(seq.CanStart);
    }

    [Fact]
    public async Task Run_WhileRunning_IsRefused()
    {
        var h = new Harness();
        Task<CalibrationRunEnd> run = h.Sequence.RunAsync([new FakeFan("a")]);

        Assert.False(h.Sequence.CanStart);
        await h.Sequence.RunAsync([new FakeFan("b")]);
        Assert.Equal(["start:a"], h.Calls);

        h.Sequence.Apply(Snapshot(Done("a")));
        await run;
    }

    [Fact]
    public async Task Run_NoFans_DoesNothing()
    {
        var h = new Harness();

        Assert.Equal(CalibrationRunEnd.Stopped, await h.Sequence.RunAsync([]));
        Assert.Empty(h.Calls);
        Assert.False(h.Sequence.IsRunning);
    }

    [Fact]
    public async Task Run_SendFails_EndsInterrupted_CancelsAndResetsStates()
    {
        var h = new Harness(start: _ => throw new InvalidOperationException("socket gone"), coupling: true);
        var fan = new FakeFan("a");

        Task<CalibrationRunEnd> run = h.Sequence.RunAsync([fan]);
        h.Sequence.Apply(Snapshot(tach: new TachMappingStatus("a", TachMappingPhase.Matched, Running: false)));
        CalibrationRunEnd end = await run;

        Assert.Equal(CalibrationRunEnd.Interrupted, end);
        Assert.Equal("socket gone", h.Sequence.InterruptedMessage);
        Assert.Contains("cancel", h.Calls);
        Assert.Contains("ack", h.Calls); // the coupling is released as well
        Assert.Equal(OnboardingCalibrationState.Pending, fan.CalibrationState);
        Assert.False(h.Sequence.IsRunning);
    }

    [Fact]
    public async Task Drop_FanBeingMeasured_CancelsItAndGoesOn()
    {
        var h = new Harness();
        var fans = new[] { new FakeFan("a"), new FakeFan("b") };

        Task<CalibrationRunEnd> run = h.Sequence.RunAsync(fans);
        fans[0].IsManaged = false;
        h.Sequence.Drop("a");
        // The daemon reports no device action (no snapshot yet), so the sequence does not wait and starts the next fan.
        for (int i = 0; i < 100 && !h.Calls.Contains("start:b"); i++)
            await Task.Delay(20);

        Assert.Equal(["start:a", "cancel", "start:b"], h.Calls);
        Assert.Equal(OnboardingCalibrationState.Pending, fans[0].CalibrationState);

        h.Sequence.Apply(Snapshot(Done("b")));
        Assert.Equal(CalibrationRunEnd.Finished, await run);
    }

    [Fact]
    public async Task Coupling_NoResponseWithoutSpeed_SkipsTheFanWithoutCalibrating()
    {
        var h = new Harness(coupling: true);
        var fans = new[] { new FakeFan("a"), new FakeFan("b") };

        Task<CalibrationRunEnd> run = h.Sequence.RunAsync(fans);
        h.Sequence.Apply(Snapshot(tach: new TachMappingStatus("a", TachMappingPhase.NoResponse, Running: false)));
        await Until(() => h.Calls.Contains("couple:b"));
        h.Sequence.Apply(Snapshot(tach: new TachMappingStatus("b", TachMappingPhase.Matched, Running: false)));
        await Until(() => h.Calls.Contains("start:b"));
        h.Sequence.Apply(Snapshot(Done("b")));

        Assert.Equal(CalibrationRunEnd.Finished, await run);
        Assert.Equal(OnboardingCalibrationState.NoTacho, fans[0].CalibrationState);
        Assert.DoesNotContain("start:a", h.Calls);
        Assert.Contains("start:b", h.Calls);
    }

    [Fact]
    public async Task Run_CalibrationTimesOut_CancelsMarksFailedAndGoesOn()
    {
        var h = new Harness(timeout: TimeSpan.FromMilliseconds(50));
        var fans = new[] { new FakeFan("a"), new FakeFan("b") };

        Task<CalibrationRunEnd> run = h.Sequence.RunAsync(fans);
        await Until(() => h.Calls.Contains("start:b")); // a never reported: timeout, cancel, next fan
        h.Sequence.Apply(Snapshot(Done("b")));

        Assert.Equal(CalibrationRunEnd.Finished, await run);
        Assert.Equal(["start:a", "cancel", "start:b"], h.Calls);
        Assert.Equal(OnboardingCalibrationState.Failed, fans[0].CalibrationState);
    }

    [Fact]
    public async Task Run_TheLastRunsDoneStillInTheSnapshot_DoesNotEndTheNewRun()
    {
        var h = new Harness();
        var fan = new FakeFan("a");
        h.Sequence.Apply(Snapshot(Done("a"))); // the previous calibration of this fan

        Task<CalibrationRunEnd> run = h.Sequence.RunAsync([fan]);
        h.Sequence.Apply(Snapshot(Done("a"))); // the first tick after the start still says so
        await Task.Delay(100);
        Assert.False(run.IsCompleted);

        h.Sequence.Apply(Snapshot(new CalibrationStatus("a", CalibrationPhase.Measuring, 80, 600, Running: true, Done: false, StartPwm: null, FailReason: null)));
        h.Sequence.Apply(Snapshot(Done("a")));

        Assert.Equal(CalibrationRunEnd.Finished, await run);
        Assert.Equal(OnboardingCalibrationState.Done, fan.CalibrationState);
    }

    [Fact]
    public async Task Stop_CalledTwice_SecondWaitsForTheFirstsCancels()
    {
        var gate = new TaskCompletionSource();
        var seq = new CalibrationSequence(_ => Task.CompletedTask, () => gate.Task);
        Task<CalibrationRunEnd> run = seq.RunAsync([new FakeFan("a")]);

        Task first = seq.StopAsync();
        Task second = seq.StopAsync();
        await Task.Delay(50);
        Assert.False(second.IsCompleted);
        Assert.False(seq.CanStart);

        gate.SetResult();
        await Task.WhenAll(first, second, run);
        Assert.True(seq.CanStart);
    }

    [Fact]
    public async Task Coupling_FailedOrAmbiguous_SkipsTheFan_WithItsState()
    {
        var h = new Harness(coupling: true);
        var fans = new[] { new FakeFan("a"), new FakeFan("b") };

        Task<CalibrationRunEnd> run = h.Sequence.RunAsync(fans);
        h.Sequence.Apply(Snapshot(tach: new TachMappingStatus("a", TachMappingPhase.Ambiguous, Running: false)));
        await Until(() => h.Calls.Contains("couple:b"));
        h.Sequence.Apply(Snapshot(tach: new TachMappingStatus("b", TachMappingPhase.Failed, Running: false,
            FailReason: TachMappingFailReason.NoTemperatureReading)));

        Assert.Equal(CalibrationRunEnd.Finished, await run);
        Assert.Equal(OnboardingCalibrationState.Ambiguous, fans[0].CalibrationState);
        Assert.Equal(OnboardingCalibrationState.Failed, fans[1].CalibrationState);
        Assert.DoesNotContain(h.Calls, c => c.StartsWith("start:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Coupling_NoResponseButTheFanTurns_CalibratesWithTheExistingSensor()
    {
        var h = new Harness(coupling: true);
        var fan = new FakeFan("a");

        Task<CalibrationRunEnd> run = h.Sequence.RunAsync([fan]);
        h.Sequence.Apply(Snapshot(tach: new TachMappingStatus("a", TachMappingPhase.NoResponse, Running: false), fans: new FanReading("a", "a", 900, 100, CanControl: true)));
        await Until(() => h.Calls.Contains("start:a"));
        h.Sequence.Apply(Snapshot(Done("a")));

        Assert.Equal(CalibrationRunEnd.Finished, await run);
        Assert.Equal(OnboardingCalibrationState.Done, fan.CalibrationState);
    }

    [Fact]
    public async Task Run_AnIdenticalFailureRightAfterAStaleOne_IsNotWaitedOutAsTheLastRuns()
    {
        var h = new Harness();
        var fan = new FakeFan("a");
        h.Sequence.Apply(Snapshot(Failed("a"))); // the previous run of this fan failed

        Task<CalibrationRunEnd> run = h.Sequence.RunAsync([fan]);
        h.Sequence.Apply(Snapshot()); // the daemon cleared its status for the new run ...
        h.Sequence.Apply(Snapshot(Failed("a"))); // ... and this refusal looks just like the old one

        Assert.Equal(CalibrationRunEnd.Finished, await run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(OnboardingCalibrationState.Failed, fan.CalibrationState);
    }

    [Fact]
    public async Task Run_AFreshRefusalEqualToTheLastOne_IsAcceptedAfterTheGracePeriod()
    {
        var seq = new CalibrationSequence(_ => Task.CompletedTask, () => Task.CompletedTask, staleStatusGrace: TimeSpan.FromMilliseconds(100));
        var fan = new FakeFan("a");
        seq.Apply(Snapshot(Failed("a")));

        Task<CalibrationRunEnd> run = seq.RunAsync([fan]);
        for (int i = 0; i < 50 && !run.IsCompleted; i++)
        {
            seq.Apply(Snapshot(Failed("a"))); // the snapshots never differ: the refusal replaced the status within a tick
            await Task.Delay(20);
        }

        Assert.Equal(CalibrationRunEnd.Finished, await run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(OnboardingCalibrationState.Failed, fan.CalibrationState);
    }

    [Fact]
    public async Task FailureReasons_NameWhyAFanFailed_AndStartFreshWithTheNextRun()
    {
        var h = new Harness(timeout: TimeSpan.FromMilliseconds(50));
        var fans = new[] { new FakeFan("a"), new FakeFan("b") };

        Task<CalibrationRunEnd> run = h.Sequence.RunAsync(fans);
        await Until(() => h.Calls.Contains("start:b")); // a timed out
        h.Sequence.Apply(Snapshot(Failed("b")));
        await run;

        Assert.Equal(2, h.Sequence.FailureReasons.Count);
        Assert.False(string.IsNullOrWhiteSpace(h.Sequence.FailureReasons["a"]));
        Assert.False(string.IsNullOrWhiteSpace(h.Sequence.FailureReasons["b"]));

        Task<CalibrationRunEnd> next = h.Sequence.RunAsync([new FakeFan("c")]);
        Assert.Empty(h.Sequence.FailureReasons);
        await h.Sequence.StopAsync();
        await next;
    }

    [Fact]
    public async Task OverallProgress_OfAPump_RunsForward_AsItsRampWalksDown()
    {
        var h = new Harness();
        // The service's marking decides, whatever the host's row shows (a settings draft may have dropped it unsaved).
        Task<CalibrationRunEnd> run = h.Sequence.RunAsync([new FakeFan("p")]);

        h.Sequence.Apply(Snapshot(new CalibrationStatus("p", CalibrationPhase.Measuring, 255, 3000, Running: true, Done: false, StartPwm: null, FailReason: null, Pump: true)));
        double first = h.Sequence.OverallProgress;
        h.Sequence.Apply(Snapshot(new CalibrationStatus("p", CalibrationPhase.Measuring, 128, 2000, Running: true, Done: false, StartPwm: null, FailReason: null, Pump: true)));

        Assert.Equal(0, first);
        Assert.True(h.Sequence.OverallProgress > first, $"{h.Sequence.OverallProgress} after {first}");
        await h.Sequence.StopAsync();
        await run;
    }

    [Fact]
    public async Task Progress_ShowsThePowerInPercent_NotTheRawValue()
    {
        var h = new Harness();
        Task<CalibrationRunEnd> run = h.Sequence.RunAsync([new FakeFan("a")]);

        h.Sequence.Apply(Snapshot(new CalibrationStatus("a", CalibrationPhase.Measuring, 128, 800, Running: true, Done: false, StartPwm: null, FailReason: null)));

        Assert.Contains("50 %", h.Sequence.Progress, StringComparison.Ordinal); // 128 of 255
        Assert.DoesNotContain("PWM", h.Sequence.Progress, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(h.Sequence.Progress, "%")); // once, not twice
        Assert.EndsWith("800 RPM", h.Sequence.Progress, StringComparison.Ordinal);
        await h.Sequence.StopAsync();
        await run;
    }
}
