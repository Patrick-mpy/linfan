// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Daemon;
using LinFan.Ipc.Messages;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LinFan.Daemon.Tests;

public class CalibrationCoordinatorTests
{
    private static Task NoDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    /// <summary>Standard-Rig: ein steuerbarer Lüfter mit Tacho, der ab pwm=96 anläuft.</summary>
    private static FakeHardware FanRig(double temp = 40, Func<byte, int>? rpm = null, bool canControl = true)
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", temp);
        hw.AddFanSensor("hwmon7/fan1", 0);
        hw.AddFan("hwmon7/pwm1", canControl, tachId: "hwmon7/fan1");
        hw.TachId = "hwmon7/fan1";
        hw.RpmForPwm = rpm ?? (pwm => pwm < 96 ? 0 : 300 + pwm * 4);
        return hw;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException("Bedingung nicht innerhalb des Timeouts erfüllt.");
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    private static CalibrationCoordinator NewCoordinator(
        FakeHardware hw, CancellationToken hostToken,
        Action<string, FanControlState>? onSuspend = null, Action<string>? onResume = null,
        Action<string, FanCalibration>? onResult = null) =>
        new(
            hw, hw, NullLogger.Instance,
            onSuspend ?? ((_, _) => { }),
            onResume ?? (_ => { }),
            onResult ?? ((_, _) => { }),
            hostToken,
            (s, f) => new CalibrationService(s, f, NoDelay)); // Null-Delay → schnelle Tests

    [Fact]
    public void Start_SetsStatusRunning()
    {
        var hw = FanRig();
        using var cts = new CancellationTokenSource();
        var coordinator = NewCoordinator(hw, cts.Token);

        coordinator.Start(new FanId("hwmon7/pwm1"));

        // Status ist synchron in Start gesetzt (vor dem ersten await im RunAsync).
        Assert.NotNull(coordinator.Status);
        Assert.Equal("hwmon7/pwm1", coordinator.Status!.FanId);
        Assert.True(coordinator.Status.Running || coordinator.Status.Done); // evtl. schon fertig
    }

    [Fact]
    public void ReportBusy_WhenIdle_SetsABusyFailure()
    {
        using var cts = new CancellationTokenSource();
        var coordinator = NewCoordinator(FanRig(), cts.Token);

        coordinator.ReportBusy(new FanId("hwmon7/pwm1"));

        // By name only: a GUI up to 0.5.0 does not know Busy and could not read the snapshot.
        Assert.Equal(nameof(CalibrationFailReason.Busy), coordinator.Status!.FailReasonName);
        Assert.Equal(CalibrationFailReason.Unknown, coordinator.Status.FailReason);
        Assert.False(coordinator.Status.Running);
    }

    /// <summary>
    /// A start while the previous run has reported its end but still hands its fan back is answered as Busy - and the
    /// fan being handed back is still the run's.
    /// </summary>
    [Fact]
    public async Task AStart_WhileTheLastRunWindsDown_IsReportedAsBusy()
    {
        using var cts = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var resuming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // A pause whose cancellation continues on the thread pool: inline, the run's end would run inside Cancel, which
        // holds the run gate while the resume below blocks.
        static Task Pause(TimeSpan _, CancellationToken ct)
        {
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => paused.TrySetCanceled(ct));
            return paused.Task;
        }
        var coordinator = new CalibrationCoordinator(
            FanRig(), FanRig(), NullLogger.Instance, (_, _) => { }, _ => { resuming.TrySetResult(); release.Wait(TimeSpan.FromSeconds(10)); },
            (_, _) => { }, cts.Token, (s, f) => new CalibrationService(s, f, Pause));
        await Task.Run(() => coordinator.Start(new FanId("hwmon7/pwm1"))); // no test context for the run to come back to
        try
        {
            coordinator.Cancel();
            await resuming.Task.WaitAsync(TimeSpan.FromSeconds(10));

            coordinator.Start(new FanId("B"));

            Assert.Equal(("B", false, (string?)nameof(CalibrationFailReason.Busy)),
                (coordinator.Status!.FanId, coordinator.Status.Running, coordinator.Status.FailReasonName));
            Assert.Equal("hwmon7/pwm1", coordinator.RunningFanId);
        }
        finally
        {
            release.Set();
        }
        await coordinator.StopAsync();
    }

    /// <summary>The fan a run measures comes from the run itself: a Busy report may name another fan in the status.</summary>
    [Fact]
    public async Task RunningFanId_NamesTheRunsFan_UntilItEnds()
    {
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            FanRig(), FanRig(), NullLogger.Instance, (_, _) => { }, _ => { }, (_, _) => { }, cts.Token,
            (s, f) => new CalibrationService(s, f, (d, ct) => Task.Delay(Timeout.Infinite, ct)));
        Assert.Null(coordinator.RunningFanId);

        coordinator.Start(new FanId("hwmon7/pwm1"));
        Assert.Equal("hwmon7/pwm1", coordinator.RunningFanId);

        coordinator.Cancel();
        await coordinator.StopAsync();
        Assert.Null(coordinator.RunningFanId);
    }

    [Fact]
    public async Task AFailReasonAnOlderGuiKnows_GoesInBothFields()
    {
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            FanRig(), FanRig(), NullLogger.Instance, (_, _) => { }, _ => { }, (_, _) => { }, cts.Token,
            (s, f) => new CalibrationService(s, f, (d, ct) => Task.Delay(Timeout.Infinite, ct)));
        coordinator.Start(new FanId("hwmon7/pwm1"));
        coordinator.Cancel();
        await coordinator.StopAsync();

        Assert.Equal(CalibrationFailReason.Canceled, coordinator.Status!.FailReason);
        Assert.Equal(nameof(CalibrationFailReason.Canceled), coordinator.Status.FailReasonName);
    }

    [Fact]
    public async Task ReportBusy_WhileRunning_KeepsTheRunsStatus()
    {
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            FanRig(), FanRig(), NullLogger.Instance, (_, _) => { }, _ => { }, (_, _) => { }, cts.Token,
            (s, f) => new CalibrationService(s, f, (d, ct) => Task.Delay(Timeout.Infinite, ct)));
        coordinator.Start(new FanId("hwmon7/pwm1"));

        coordinator.ReportBusy(new FanId("hwmon7/pwm1"));

        Assert.Null(coordinator.Status!.FailReason);
        Assert.True(coordinator.Status.Running);
        coordinator.Cancel();
        await coordinator.StopAsync();
    }

    [Fact]
    public async Task Calibration_Completes_DeliversResult_AndStatusDone()
    {
        var hw = FanRig();
        FanCalibration? delivered = null;
        using var cts = new CancellationTokenSource();
        var coordinator = NewCoordinator(hw, cts.Token, onResult: (_, c) => delivered = c);

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync(); // wartet auf das Ende der Rampe

        Assert.NotNull(delivered);
        Assert.NotNull(coordinator.Status);
        Assert.True(coordinator.Status!.Done || !coordinator.Status.Running);
    }

    [Fact]
    public async Task Cancel_AbortsRunning_LeavesNonRunningStatus()
    {
        // Langsame Rampe (echtes, aber kurzes Delay), damit der Cancel mitten hineinfällt.
        var hw = FanRig();
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            hw, hw, NullLogger.Instance, (_, _) => { }, _ => { }, (_, _) => { }, cts.Token,
            (s, f) => new CalibrationService(s, f, (d, ct) => Task.Delay(50, ct)));

        coordinator.Start(new FanId("hwmon7/pwm1"));
        coordinator.Cancel();
        await coordinator.StopAsync();

        // Nach Abbruch ist der Status nicht mehr "Running" (Abgebrochen / fertig).
        Assert.True(coordinator.Status is null || !coordinator.Status.Running);
    }

    [Fact]
    public async Task Cancel_AfterCompletion_AcknowledgesStatus_ToNull()
    {
        var hw = FanRig();
        using var cts = new CancellationTokenSource();
        var coordinator = NewCoordinator(hw, cts.Token);

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync();           // Rampe ist fertig, _cts == null
        await WaitUntilAsync(() => coordinator.Status is not null);

        coordinator.Cancel();                    // quittiert den Abschluss-Status

        Assert.Null(coordinator.Status);
    }

    [Fact]
    public async Task StopAsync_WaitsForCalibrationToFinish()
    {
        var hw = FanRig();
        bool resultDelivered = false;
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            hw, hw, NullLogger.Instance, (_, _) => { }, _ => { }, (_, _) => resultDelivered = true, cts.Token,
            (s, f) => new CalibrationService(s, f, (d, ct) => Task.Delay(20, ct)));

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync(); // muss blockieren, bis die laufende Task wirklich endet

        // Egal ob abgeschlossen oder abgebrochen - nach StopAsync läuft nichts mehr und der
        // Lüfter ist wieder freigegeben (kein Status mit Running == true).
        Assert.True(coordinator.Status is null || !coordinator.Status.Running);
        Assert.True(resultDelivered || coordinator.Status is { Running: false });
    }

    [Fact]
    public async Task SuspendAndResume_AreCalledSymmetrically()
    {
        var hw = FanRig();
        int suspend = 0, resume = 0;
        using var cts = new CancellationTokenSource();
        var coordinator = NewCoordinator(
            hw, cts.Token,
            onSuspend: (_, _) => Interlocked.Increment(ref suspend),
            onResume: _ => Interlocked.Increment(ref resume));

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync();
        await WaitUntilAsync(() => Volatile.Read(ref resume) == 1);

        Assert.Equal(1, suspend);
        Assert.Equal(1, resume); // finally im RunAsync gibt den Lüfter immer wieder frei
    }

    [Fact]
    public async Task Suspend_MarksOnlyTheTarget_AsCalibrating()
    {
        var hw = FanRig();
        var owners = new System.Collections.Concurrent.ConcurrentDictionary<string, FanControlState>();
        using var cts = new CancellationTokenSource();
        var coordinator = NewCoordinator(hw, cts.Token, onSuspend: (id, owner) => owners[id] = owner);

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync();

        KeyValuePair<string, FanControlState> only = Assert.Single(owners);
        Assert.Equal(("hwmon7/pwm1", FanControlState.Calibrating), (only.Key, only.Value));
    }

    [Fact]
    public async Task Calibration_AbortsWhenTempExceedsConfiguredLimit()
    {
        // 60 °C liegt unter der Vorgabe (90), aber über dem konfigurierten Limit (50) → Watchdog bricht ab.
        var hw = FanRig(temp: 60);
        FanCalibration? delivered = null;
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            hw, hw, NullLogger.Instance, (_, _) => { }, _ => { }, (_, c) => delivered = c, cts.Token,
            (s, f) => new CalibrationService(s, f, NoDelay),
            failSafeTempC: () => 50);

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync();

        Assert.Null(delivered);                       // kein Ergebnis - Rampe wurde gestoppt
        Assert.NotNull(coordinator.Status);
        Assert.False(coordinator.Status!.Running);
        Assert.Equal(CalibrationFailReason.OverTemperature, coordinator.Status.FailReason); // Über-Temperatur als Grund
    }

    [Fact]
    public async Task Calibration_WithoutConfiguredLimit_UsesDefault_AndCompletesBelow90()
    {
        // Ohne durchgereichtes Limit gilt die Vorgabe (90 °C) → 60 °C läuft sauber durch.
        var hw = FanRig(temp: 60);
        FanCalibration? delivered = null;
        using var cts = new CancellationTokenSource();
        var coordinator = NewCoordinator(hw, cts.Token, onResult: (_, c) => delivered = c);

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync();

        Assert.NotNull(delivered);
    }

    [Fact]
    public async Task Calibration_TacholessFan_LogsInfo_WithoutWarningOrStacktrace()
    {
        // Steuerbarer Lüfter OHNE Tacho → CalibrationService wirft NotSupportedException.
        // „Kein Tacho" ist ein Normalzustand: saubere Info, kein warn + Stacktrace.
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 40);
        hw.AddFan("hwmon7/pwm1", canControl: true, tachId: null);
        var log = new CapturingLogger();
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            hw, hw, log, (_, _) => { }, _ => { }, (_, _) => { }, cts.Token,
            (s, f) => new CalibrationService(s, f, NoDelay));

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync();

        Assert.NotNull(coordinator.Status);
        Assert.False(coordinator.Status!.Running);
        Assert.Equal(CalibrationFailReason.NoTacho, coordinator.Status.FailReason);  // kein Tacho als Grund gemeldet
        Assert.DoesNotContain(log.Entries, e => e.Level == LogLevel.Warning);  // kein warn
        Assert.DoesNotContain(log.Entries, e => e.Exception is not null);      // kein Exception-Trace
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Information);     // saubere Info
    }

    [Fact]
    public async Task SuspendAndResume_Symmetric_EvenOnCancel()
    {
        var hw = FanRig();
        int suspend = 0, resume = 0;
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            hw, hw, NullLogger.Instance,
            (_, _) => Interlocked.Increment(ref suspend),
            _ => Interlocked.Increment(ref resume),
            (_, _) => { }, cts.Token,
            (s, f) => new CalibrationService(s, f, (d, ct) => Task.Delay(50, ct)));

        coordinator.Start(new FanId("hwmon7/pwm1"));
        coordinator.Cancel();
        await coordinator.StopAsync();

        Assert.Equal(1, suspend);
        Assert.Equal(1, resume); // auch bei Abbruch genau einmal freigegeben
    }

    /// <summary>Erfasst Level + Exception je Log-Eintrag, um die Log-Qualität zu prüfen (kein warn/Stacktrace).</summary>
    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, Exception? Exception)> Entries { get; } = new();
        public List<string> Messages { get; } = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                                Func<TState, Exception?, string> formatter) =>
            WithGate(() =>
            {
                Entries.Add((logLevel, exception));
                Messages.Add(formatter(state, exception));
            });

        private readonly object _gate = new();

        private void WithGate(Action add)
        {
            lock (_gate) add();
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    [Fact]
    public async Task Calibration_LogsEveryStep_InTheOrderItWasMeasured()
    {
        // Starts at 96: run-out, ramp to 96, the start search below it (72, 80, 88), then the rest of the ramp.
        var hw = FanRig();
        var log = new CapturingLogger();
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            hw, hw, log, (_, _) => { }, _ => { }, (_, _) => { }, cts.Token,
            (s, f) => new CalibrationService(s, f, NoDelay));

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await WaitUntilAsync(() => coordinator.Status is { Done: true });

        List<string> steps;
        lock (log)
            steps = log.Messages.Where(m => m.StartsWith("Calibration hwmon7/pwm1: ", StringComparison.Ordinal))
                .Select(m => m["Calibration hwmon7/pwm1: ".Length..]).ToList();
        Assert.Equal("Run-out at pwm=0: stands.", steps[0]);
        Assert.Equal("Step pwm=0 → 0 RPM.", steps[1]);
        int start = steps.IndexOf($"Step pwm=96 → {300 + 96 * 4} RPM.");
        Assert.Equal(
            ["Start search begins, the fan is stopped at pwm=0.", "Run-out at pwm=0: stands.", "Start search pwm=72 → 0 RPM.",
             "Start search pwm=80 → 0 RPM.", "Start search pwm=88 → 0 RPM.", "Step pwm=128 → 812 RPM."],
            steps.Skip(start + 1).Take(6));
    }

    [Fact]
    public async Task Calibration_StatusProgress_NeverGoesBack_DuringTheStartSearch()
    {
        // The GUI reads CurrentPwm as the run's progress: the search below 96 (72, 80, 88) must not pull it back. It
        // names the search instead, from the run-out that starts it until the ramp goes on.
        var hw = FanRig();
        var seen = new List<int>();
        var searching = new List<(int Pwm, byte Written)>();
        CalibrationCoordinator? coordinator = null;
        Task Record(TimeSpan _, CancellationToken __)
        {
            if (coordinator?.Status is { Running: true, Phase: CalibrationPhase.Measuring } s)
            {
                seen.Add(s.CurrentPwm);
                if (s.SearchingStart == true)
                    searching.Add((s.CurrentPwm, hw.Writes[^1].Pwm));
            }
            return Task.CompletedTask;
        }
        using var cts = new CancellationTokenSource();
        coordinator = new CalibrationCoordinator(
            hw, hw, NullLogger.Instance, (_, _) => { }, _ => { }, (_, _) => { }, cts.Token,
            (s, f) => new CalibrationService(s, f, Record));

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await WaitUntilAsync(() => coordinator.Status is { Done: true });

        Assert.Contains(96, seen);
        Assert.Equal(seen.OrderBy(p => p), seen);
        Assert.All(searching, s => Assert.Equal(96, s.Pwm));
        // The halt, the probes, 96 back, and 128 until its step is read - like every step, shown once measured.
        Assert.Equal([0, 72, 80, 88, 96, 128], searching.Select(s => (int)s.Written).Distinct().Order());
        Assert.DoesNotContain(seen, p => p > 96 && searching.Any(s => s.Pwm == p));   // a measured step ends the search
    }

    /// <summary>The finished status pairs the start point with the speed measured there, not with the maximum.</summary>
    [Fact]
    public async Task Calibration_Done_ReportsTheSpeedAtTheStartPoint()
    {
        var hw = FanRig(rpm: pwm => pwm < 96 ? 0 : 300 + pwm * 4);
        using var cts = new CancellationTokenSource();
        var coordinator = NewCoordinator(hw, cts.Token);

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await WaitUntilAsync(() => coordinator.Status is { Done: true });

        IpcCalibration done = coordinator.Status!;
        Assert.Equal(done.StartPwm, done.CurrentPwm);
        Assert.Equal(300 + done.CurrentPwm * 4, done.CurrentRpm);
    }

    [Fact]
    public async Task Calibration_ADropBelowTheStoredStart_ButFromTheMeasuredOne_IsIrregular()
    {
        // The search sees 72 start the fan at 1500 RPM, the ramp's 96 only at 684: the stored start is 80 (the margin),
        // but the drop starts at the measured start and is named in the GUI.
        var hw = FanRig(rpm: pwm => pwm < 72 ? 0 : pwm < 96 ? 1500 : 300 + pwm * 4);
        using var cts = new CancellationTokenSource();
        var coordinator = NewCoordinator(hw, cts.Token);

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await WaitUntilAsync(() => coordinator.Status is { Done: true });

        Assert.Equal((byte)80, coordinator.Status!.StartPwm);
        Assert.True(coordinator.Status.Irregular);
    }

    [Theory]
    [InlineData(0, true, "Run-out at pwm=0: stands")]
    [InlineData(1500, true, "Run-out at pwm=0: turns steadily at 1500 RPM")]
    [InlineData(700, false, "Run-out at pwm=0: neither still nor steady when the run-out time ended, last 700 RPM")]
    public void StepText_NamesHowARunOutEnded(int rpm, bool settled, string expected) =>
        Assert.Equal(expected, CalibrationStepText.RunOut(new CalibrationProgress(0, rpm, settled, CalibrationStage.RunOut)));

    [Fact]
    public async Task Calibration_ARunOutThatNeverEnds_IsAWarning()
    {
        // Turns at 0 but never two reads 2 s apart alike (a period of three 250 ms slices): the run-out runs out of
        // time, which the log names as a problem.
        int reads = 0;
        var hw = FanRig(rpm: pwm => pwm == 0 ? 1000 : 300 + pwm * 4);
        hw.Values["hwmon7/fan1"] = 1000;
        Task Wobble(TimeSpan _, CancellationToken __)
        {
            if (hw.Pwm.GetValueOrDefault("hwmon7/pwm1") == 0)
                hw.Values["hwmon7/fan1"] = 1000 + ++reads % 3 * 150;
            return Task.CompletedTask;
        }
        var log = new CapturingLogger();
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            hw, hw, log, (_, _) => { }, _ => { }, (_, _) => { }, cts.Token, (s, f) => new CalibrationService(s, f, Wobble));

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await WaitUntilAsync(() => coordinator.Status is { Running: false });

        lock (log)
            Assert.Contains(log.Messages.Zip(log.Entries), e => e.Second.Level == LogLevel.Warning
                && e.First.Contains("neither still nor steady", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Calibration_WithAStepSlowerThanTheOneBefore_StillCompletes_AndWarns()
    {
        // 96 turns at 1500, 128 only at 1000: a series that does not rise. It is stored as measured, with a warning.
        var hw = FanRig(rpm: pwm => pwm < 96 ? 0 : pwm == 96 ? 1500 : 1000 + pwm);
        var log = new CapturingLogger();
        FanCalibration? delivered = null;
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            hw, hw, log, (_, _) => { }, _ => { }, (_, c) => delivered = c, cts.Token,
            (s, f) => new CalibrationService(s, f, NoDelay));

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await WaitUntilAsync(() => coordinator.Status is { Done: true });

        Assert.NotNull(delivered);
        Assert.True(coordinator.Status!.Irregular);                      // the GUI shows it too
        lock (log)
            Assert.Contains(log.Messages, m => m.Contains("check the measurement", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Calibration_OfAFanNeverSeenStanding_StoresNoStartPoint_AndWarns()
    {
        // Fast at 0 and 3, 600 from 5 on: a probe slows it, nothing stops it - no start from standstill to measure.
        var hw = FanRig(rpm: pwm => pwm <= 3 ? 1500 : pwm < 64 ? 600 : 400 + pwm * 4);
        var log = new CapturingLogger();
        FanCalibration? delivered = null;
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            hw, hw, log, (_, _) => { }, _ => { }, (_, c) => delivered = c, cts.Token,
            (s, f) => new CalibrationService(s, f, NoDelay));

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await WaitUntilAsync(() => coordinator.Status is { Done: true });

        Assert.Equal(FanCalibration.NoSafeStart, delivered!.StartPwm);
        Assert.False(ConfigMapper.SetsMinPwm(delivered));                // the fan's minimum PWM stays as it was
        lock (log)
            Assert.Contains(log.Messages.Zip(log.Entries), e => e.Second.Level == LogLevel.Warning
                && e.First.Contains("cannot be checked from standstill", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Calibration_ADropBelowTheStartItCorrected_IsNotIrregular()
    {
        // Fast at every low step, slowest at 64 (the series seen live): the start moves to 64 - nothing left to check.
        var hw = FanRig(rpm: pwm => pwm <= 13 ? 1517 : pwm < 64 ? 1382 : pwm == 64 ? 734 : 500 + pwm * 3);
        FanCalibration? delivered = null;
        using var cts = new CancellationTokenSource();
        var coordinator = NewCoordinator(hw, cts.Token, onResult: (_, c) => delivered = c);

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync();

        Assert.Equal((byte)64, delivered!.StartPwm);
        Assert.Equal(false, coordinator.Status!.Irregular);
    }

    [Fact]
    public async Task Calibration_ARegularSeries_IsNotIrregular()
    {
        var hw = FanRig();
        using var cts = new CancellationTokenSource();
        var coordinator = NewCoordinator(hw, cts.Token);

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync();

        Assert.Equal(false, coordinator.Status!.Irregular);
    }

    [Fact]
    public async Task Calibration_WhoseSpeedDoesNotFollowThePwm_IsDiscarded_AsNoSpeedResponse()
    {
        // Another fan's sensor: steady around 500 whatever this channel is given (the 494-510 RPM seen live).
        var hw = FanRig(rpm: pwm => 494 + pwm % 17);
        FanCalibration? delivered = null;
        using var cts = new CancellationTokenSource();
        var coordinator = NewCoordinator(hw, cts.Token, onResult: (_, c) => delivered = c);

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync();

        Assert.Null(delivered);
        Assert.Equal(nameof(CalibrationFailReason.NoSpeedResponse), coordinator.Status!.FailReasonName);
        Assert.Equal(CalibrationFailReason.Unknown, coordinator.Status.FailReason);   // an older GUI can read it
        Assert.True(hw.RestoreCount >= 1);
    }

    [Fact]
    public async Task Calibration_OfAFanThatNeverTurned_IsDiscarded_AsNeverTurned()
    {
        // An unplugged fan: delivered, its empty series would replace the stored calibration (diag5).
        var hw = FanRig(rpm: _ => 0);
        FanCalibration? delivered = null;
        using var cts = new CancellationTokenSource();
        var coordinator = NewCoordinator(hw, cts.Token, onResult: (_, c) => delivered = c);

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync();

        Assert.Null(delivered);
        Assert.Equal(nameof(CalibrationFailReason.NeverTurned), coordinator.Status!.FailReasonName);
        Assert.Equal(CalibrationFailReason.Unknown, coordinator.Status.FailReason);   // an older GUI can read it
        Assert.True(hw.RestoreCount >= 1);
    }

    [Fact]
    public async Task Calibration_OfAPairingAnotherFanIsCoupledTo_EndsAsNoTacho_WithoutAWrite()
    {
        // The backend pairs pwm1 with fan1, but another fan is coupled to fan1: no ramp on that sensor.
        var hw = FanRig();
        int suspends = 0, resumes = 0;
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            hw, hw, NullLogger.Instance, (_, _) => suspends++, _ => resumes++, (_, _) => { }, cts.Token,
            (s, f) => new CalibrationService(s, f, NoDelay),
            couplings: () => [new FanConfig { FanId = "hwmon7/pwm2", RpmSource = "hwmon7/fan1" }]);

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync();

        Assert.Equal(CalibrationFailReason.NoTacho, coordinator.Status!.FailReason);
        Assert.Empty(hw.Writes);
        Assert.Equal((1, 1), (suspends, resumes));                  // handed back to the loop exactly once
    }

    [Fact]
    public async Task Calibration_MeasuresWithTheCoupledSensor()
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 40);
        hw.AddFanSensor("hwmon7/fan1", 0);
        hw.AddFanSensor("hwmon7/fan9", 0);
        hw.AddFan("hwmon7/pwm1", canControl: true, tachId: "hwmon7/fan1");
        hw.TachId = "hwmon7/fan9";                                  // only fan9 follows the PWM
        hw.RpmForPwm = pwm => pwm < 96 ? 0 : 300 + pwm * 4;
        FanCalibration? delivered = null;
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            hw, hw, NullLogger.Instance, (_, _) => { }, _ => { }, (_, cal) => delivered = cal, cts.Token,
            (s, f) => new CalibrationService(s, f, NoDelay),
            couplings: () => [new FanConfig { FanId = "hwmon7/pwm1", RpmSource = "hwmon7/fan9" }]);

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync();

        Assert.Equal((byte)96, delivered!.StartPwm);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMarkingChangeDuringTheRun_DiscardsTheResult(bool pumpAtStart)
    {
        var hw = FanRig();
        bool pump = pumpAtStart;
        FanCalibration? delivered = null;
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            hw, hw, NullLogger.Instance, (_, _) => { }, _ => { }, (_, c) => delivered = c, cts.Token,
            // The first settle wait flips the marking: the run measures as one kind and ends as the other.
            (s, f) => new CalibrationService(s, f, (_, _) =>
            {
                pump = !pumpAtStart;
                return Task.CompletedTask;
            }),
            couplings: () => new[] { new FanConfig { FanId = "hwmon7/pwm1", IsPump = pump, RpmSource = "hwmon7/fan1" } });

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync();

        Assert.Null(delivered);
        Assert.Equal(CalibrationFailReason.Canceled, coordinator.Status?.FailReason);
    }

    [Fact]
    public async Task AnotherFansMarkingChange_KeepsTheResult()
    {
        var hw = FanRig();
        bool otherIsPump = false;
        FanCalibration? delivered = null;
        using var cts = new CancellationTokenSource();
        var coordinator = new CalibrationCoordinator(
            hw, hw, NullLogger.Instance, (_, _) => { }, _ => { }, (_, c) => delivered = c, cts.Token,
            (s, f) => new CalibrationService(s, f, (_, _) =>
            {
                otherIsPump = true;
                return Task.CompletedTask;
            }),
            couplings: () => new[] { new FanConfig { FanId = "other", IsPump = otherIsPump } });

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await coordinator.StopAsync();

        Assert.NotNull(delivered);
    }

    /// <summary>The service hands its fan back after the last measurement: canceled then, the finished series counts no more.</summary>
    [Fact]
    public async Task CanceledAfterItsLastMeasurement_HandsOverNoResult()
    {
        var hw = FanRig();
        using var cts = new CancellationTokenSource();
        int results = 0;
        CalibrationCoordinator? coordinator = null;
        hw.OnRestore = () => coordinator!.Cancel();
        coordinator = NewCoordinator(hw, cts.Token, onResult: (_, _) => results++);

        coordinator.Start(new FanId("hwmon7/pwm1"));
        await WaitUntilAsync(() => !coordinator.IsRunning, timeoutMs: 10000);

        Assert.True(hw.RestoreCount >= 1);
        Assert.Equal(0, results);
        Assert.Equal(nameof(CalibrationFailReason.Canceled), coordinator.Status!.FailReasonName);
    }
}
