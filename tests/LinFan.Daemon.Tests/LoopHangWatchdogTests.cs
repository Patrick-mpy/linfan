// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using Microsoft.Extensions.Logging;

namespace LinFan.Daemon.Tests;

/// <summary>
/// The Windows service's hang watchdog. Most tests drive <see cref="LoopHangWatchdog.Check"/> and
/// <see cref="LoopHangWatchdog.Fire"/> directly; the watchdog's own thread is stopped at once there (its wait reports
/// "disarmed"), so nothing else touches the state.
/// </summary>
public class LoopHangWatchdogTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static LoopHangWatchdog Driven(RecordingFans fans, TimeSpan? releaseBudget = null, ILogger? log = null) =>
        new(fans, log, () => fans.Events.Enqueue("terminate"), wait: _ => true, releaseBudget: releaseBudget);

    /// <summary>Checks <paramref name="count"/> times, each <paramref name="gap"/> after the last; whether any fired.</summary>
    private static bool CheckMany(LoopHangWatchdog watchdog, int count, TimeSpan gap)
    {
        bool fired = false;
        for (int i = 0; i < count; i++)
            fired |= watchdog.Check(gap);
        return fired;
    }

    [Fact]
    public void Threshold_IsAtLeastSixOfTheLongestPollIntervals()
    {
        Assert.True(LoopHangWatchdog.DefaultThreshold >= TimeSpan.FromMilliseconds(6 * ConfigSanitizer.MaxPollIntervalMs));
        Assert.True(LoopHangWatchdog.MaxGap < LoopHangWatchdog.DefaultThreshold);
    }

    [Fact]
    public void NeverFires_BeforeTheFirstBeat()
    {
        var fans = new RecordingFans();
        var watchdog = Driven(fans);

        Assert.False(CheckMany(watchdog, 600, Second));
        watchdog.Fire();

        Assert.Empty(fans.Events);
    }

    [Fact]
    public void Fires_After30SecondsOfSmallGapsWithoutABeat()
    {
        var watchdog = Driven(new RecordingFans());
        watchdog.Beat();
        Assert.False(watchdog.Check(Second)); // sees the beat

        Assert.False(CheckMany(watchdog, 29, Second));
        Assert.True(watchdog.Check(Second));
    }

    [Fact]
    public void ABeat_StartsTheCountOver()
    {
        var watchdog = Driven(new RecordingFans());
        watchdog.Beat();
        Assert.False(CheckMany(watchdog, 25, Second));

        watchdog.Beat();
        Assert.False(watchdog.Check(Second));
        Assert.False(CheckMany(watchdog, 29, Second));
        Assert.True(watchdog.Check(Second));
    }

    /// <summary>Sleep, hibernation, a paused VM: the watchdog itself did not run, so that time is no hang.</summary>
    [Fact]
    public void DoesNotFire_WhenOneLargeGapCoversTheTime()
    {
        var watchdog = Driven(new RecordingFans());
        watchdog.Beat();
        Assert.False(watchdog.Check(Second));

        Assert.False(watchdog.Check(TimeSpan.FromHours(8)));
        Assert.False(CheckMany(watchdog, 20, Second));
        Assert.False(watchdog.Check(LoopHangWatchdog.MaxGap + TimeSpan.FromMilliseconds(1))); // starts over again
        Assert.False(CheckMany(watchdog, 29, Second));
        Assert.True(watchdog.Check(Second));
    }

    [Fact]
    public void ManyMediumGaps_StillAddUp()
    {
        var watchdog = Driven(new RecordingFans());
        watchdog.Beat();
        Assert.False(watchdog.Check(Second));

        Assert.False(CheckMany(watchdog, 5, LoopHangWatchdog.MaxGap));
        Assert.True(watchdog.Check(LoopHangWatchdog.MaxGap));
    }

    [Fact]
    public void Disarm_BeforeFiring_NeverFires()
    {
        var fans = new RecordingFans();
        var watchdog = Driven(fans);
        watchdog.Beat();
        Assert.False(CheckMany(watchdog, 29, Second));

        watchdog.Disarm();

        Assert.False(CheckMany(watchdog, 600, Second));
        watchdog.Fire();
        Assert.Empty(fans.Events);
    }

    /// <summary>A stop before the first tick: a beat that comes after it must not arm the watchdog mid-shutdown.</summary>
    [Fact]
    public void Disarm_BeforeTheFirstBeat_KeepsItFromArming()
    {
        var fans = new RecordingFans();
        var watchdog = Driven(fans);
        watchdog.Disarm();
        watchdog.Beat();

        Assert.False(CheckMany(watchdog, 600, Second));
        watchdog.Fire();
        Assert.Empty(fans.Events);
    }

    [Fact]
    public void Disarm_AfterItTripped_ChangesNothing()
    {
        var fans = new RecordingFans();
        var watchdog = Driven(fans);
        watchdog.Beat();
        watchdog.Fire();
        watchdog.Disarm();
        watchdog.Fire();

        Assert.Equal(1, fans.Events.Count(e => e == "terminate"));
    }

    /// <summary>A disarm and a trip at the same moment: one of them wins completely, never half of each.</summary>
    [Fact]
    public async Task DisarmRacingTheTrip_EitherWinsCompletely()
    {
        for (int i = 0; i < 200; i++)
        {
            var fans = new RecordingFans();
            var watchdog = Driven(fans);
            watchdog.Beat();
            using var start = new Barrier(2);
            var fire = Task.Run(() => { start.SignalAndWait(); watchdog.Fire(); });
            var disarm = Task.Run(() => { start.SignalAndWait(); watchdog.Disarm(); });
            await Task.WhenAll(fire, disarm);

            string[] events = fans.Events.ToArray();
            Assert.True(events.Length == 0 || events.SequenceEqual(RecordingFans.FullRelease),
                $"run {i}: {string.Join(", ", events)}");
            watchdog.Fire();
            Assert.Equal(events, fans.Events.ToArray()); // decided once
        }
    }

    [Fact]
    public void Fire_LatchesThenRestoresThenReleasesThenEnds()
    {
        var fans = new RecordingFans();
        var watchdog = Driven(fans);
        watchdog.Beat();

        watchdog.Fire();

        Assert.Equal(RecordingFans.FullRelease, fans.Events.ToArray());
    }

    [Fact]
    public void Fire_WhenTheRestoreHangs_EndsTheProcessWithinTheBudget()
    {
        using var hold = new ManualResetEventSlim();
        var fans = new RecordingFans { OnRestore = () => hold.Wait() };
        var watchdog = Driven(fans, releaseBudget: TimeSpan.FromMilliseconds(200));
        watchdog.Beat();
        try
        {
            var sw = Stopwatch.StartNew();
            watchdog.Fire();
            sw.Stop();

            Assert.Equal(new[] { "block", "restore", "terminate" }, fans.Events.ToArray());
            Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(3));
        }
        finally
        {
            hold.Set();
        }
    }

    [Fact]
    public void Fire_WhenReleasingTheHardwareHangs_EndsTheProcessWithinTheBudget()
    {
        using var hold = new ManualResetEventSlim();
        var fans = new RecordingFans { OnDispose = () => hold.Wait() };
        var watchdog = Driven(fans, releaseBudget: TimeSpan.FromMilliseconds(200));
        watchdog.Beat();
        try
        {
            var sw = Stopwatch.StartNew();
            watchdog.Fire();
            sw.Stop();

            Assert.Equal(RecordingFans.FullRelease, fans.Events.ToArray());
            Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(3));
        }
        finally
        {
            hold.Set();
        }
    }

    /// <summary>
    /// A restore that throws still reaches the release: the backend restores again there and keeps its crash marker
    /// unless that went cleanly.
    /// </summary>
    [Fact]
    public void Fire_WhenTheRestoreThrows_StillReleasesAndEnds()
    {
        var fans = new RecordingFans { OnRestore = () => throw new IOException("restore failed (simulated)") };
        var watchdog = Driven(fans);
        watchdog.Beat();

        watchdog.Fire();

        Assert.Equal(RecordingFans.FullRelease, fans.Events.ToArray());
    }

    [Fact]
    public void Fire_WhenEveryStepThrows_StillEnds()
    {
        var fans = new RecordingFans
        {
            OnBlock = () => throw new InvalidOperationException("latch failed (simulated)"),
            OnRestore = () => throw new IOException("restore failed (simulated)"),
            OnDispose = () => throw new IOException("dispose failed (simulated)"),
        };
        var watchdog = Driven(fans);
        watchdog.Beat();

        watchdog.Fire();

        Assert.Equal("terminate", fans.Events.Last());
    }

    [Fact]
    public void Fire_LogsOneCriticalLine_WhenTheRestoreWorks()
    {
        var log = new RecordingLogger();
        var watchdog = Driven(new RecordingFans(), log: log);
        watchdog.Beat();

        watchdog.Fire();

        Assert.True(SpinWait.SpinUntil(() => !log.Lines.IsEmpty, TimeSpan.FromSeconds(5)));
        var line = Assert.Single(log.Lines);
        Assert.Equal(LogLevel.Critical, line.Level);
        Assert.Contains("restoring the fans, then ending the process", line.Message);
    }

    [Fact]
    public void Fire_WhenTheRestoreHangs_SaysSoBeforeItEnds()
    {
        using var hold = new ManualResetEventSlim();
        var log = new RecordingLogger();
        var fans = new RecordingFans { OnRestore = () => hold.Wait() };
        var watchdog = Driven(fans, releaseBudget: TimeSpan.FromMilliseconds(100), log: log);
        watchdog.Beat();
        try
        {
            watchdog.Fire();

            Assert.True(SpinWait.SpinUntil(() => log.Lines.Count >= 2, TimeSpan.FromSeconds(5)));
            Assert.All(log.Lines, l => Assert.Equal(LogLevel.Critical, l.Level));
            Assert.Contains(log.Lines, l => l.Message.Contains("did not finish within", StringComparison.Ordinal));
        }
        finally
        {
            hold.Set();
        }
    }

    [Fact]
    public void Fire_WhenTheRestoreThrows_LogsTheFailure()
    {
        var failure = new IOException("restore failed (simulated)");
        var log = new RecordingLogger();
        var watchdog = Driven(new RecordingFans { OnRestore = () => throw failure }, log: log);
        watchdog.Beat();

        watchdog.Fire();

        Assert.True(SpinWait.SpinUntil(() => log.Lines.Count >= 2, TimeSpan.FromSeconds(5)));
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Error && ReferenceEquals(l.Exception, failure));
    }

    /// <summary>
    /// A log sink that blocks (a full disk, a stuck event log) costs at most <see cref="LoopHangWatchdog.LogBudget"/>:
    /// it holds up neither the restore nor the end, with the restore working or hanging.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fire_WithALoggerThatBlocks_EndsWithinTheBudget(bool restoreHangs)
    {
        using var hold = new ManualResetEventSlim();
        var log = new RecordingLogger { Block = hold };
        var fans = new RecordingFans { OnRestore = restoreHangs ? () => hold.Wait() : null };
        TimeSpan budget = TimeSpan.FromSeconds(2);
        var watchdog = Driven(fans, releaseBudget: budget, log: log);
        watchdog.Beat();
        try
        {
            var sw = Stopwatch.StartNew();
            watchdog.Fire();
            sw.Stop();

            Assert.Equal("terminate", fans.Events.Last());
            if (restoreHangs)
                Assert.InRange(sw.Elapsed, budget, budget + LoopHangWatchdog.LogBudget + TimeSpan.FromSeconds(1));
            else
                Assert.InRange(sw.Elapsed, TimeSpan.Zero, budget / 2); // the blocked line did not eat the budget
        }
        finally
        {
            hold.Set();
        }
    }

    /// <summary>The watchdog's own thread measures its gaps on its clock: here every wait takes a second.</summary>
    [Fact]
    public async Task ItsThread_FiresAfterTheThreshold_OnItsOwnClock()
    {
        var clock = new ManualClock();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fans = new RecordingFans();
        var watchdog = new LoopHangWatchdog(fans, null, () => ended.TrySetResult(), clock,
            wait: _ => { clock.Advance(Second); return false; });

        watchdog.Beat();
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new[] { "block", "restore", "dispose" }, fans.Events.ToArray());
        Assert.InRange(clock.Elapsed, LoopHangWatchdog.DefaultThreshold, LoopHangWatchdog.DefaultThreshold + 2 * Second);
    }

    /// <summary>Every wait took longer than a pause may: the machine slept each time, and nothing fires.</summary>
    [Fact]
    public async Task ItsThread_NeverFires_WhenEachOfItsGapsIsAPause()
    {
        var clock = new ManualClock();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int waits = 0;
        var fans = new RecordingFans();
        var watchdog = new LoopHangWatchdog(fans, null, () => fans.Events.Enqueue("terminate"), clock, wait: _ =>
        {
            if (++waits > 1000)
            {
                done.TrySetResult();
                return true;
            }
            clock.Advance(LoopHangWatchdog.MaxGap + Second);
            return false;
        });

        watchdog.Beat();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(fans.Events);
    }

    /// <summary>A fan controller that records the watchdog's steps in order; each step can be made to hang or throw.</summary>
    private sealed class RecordingFans : IFanController, IManualWriteLatch
    {
        public static readonly string[] FullRelease = ["block", "restore", "dispose", "terminate"];

        public ConcurrentQueue<string> Events { get; } = new();

        public Action? OnBlock { get; init; }
        public Action? OnRestore { get; init; }
        public Action? OnDispose { get; init; }

        public void BlockManualWrites()
        {
            Events.Enqueue("block");
            OnBlock?.Invoke();
        }

        public void RestoreDefaults()
        {
            Events.Enqueue("restore");
            OnRestore?.Invoke();
        }

        public void Dispose()
        {
            Events.Enqueue("dispose");
            OnDispose?.Invoke();
        }

        public IReadOnlyList<FanDescriptor> DiscoverFans() => [];
        public bool CanControl(FanId id) => false;
        public FanMode GetMode(FanId id) => FanMode.Auto;
        public void SetMode(FanId id, FanMode mode) => Events.Enqueue("setMode");
        public byte GetPwm(FanId id) => 0;
        public void SetPwm(FanId id, byte value) => Events.Enqueue("setPwm");
    }

    /// <summary>Records each line before it blocks on <see cref="Block"/>, if set.</summary>
    private sealed class RecordingLogger : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Lines { get; } = new();

        public ManualResetEventSlim? Block { get; init; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Lines.Enqueue((logLevel, formatter(state, exception), exception));
            Block?.Wait();
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }
}
