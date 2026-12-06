// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc;
using Microsoft.Extensions.Logging.Abstractions;

namespace LinFan.Daemon.Tests;

/// <summary>How the loop feeds the Windows service's hang watchdog (<see cref="LoopHangWatchdog"/>).</summary>
public partial class ControlLoopServiceTests
{
    /// <summary>
    /// One beat before the first pass (it arms), then one per pass, failed ticks included as long as their fail-safe
    /// restore went through: only a pass that hangs - in the tick, its restore or the snapshot - stops the beats. The
    /// broadcast hook runs on the loop after that pass's beat.
    /// </summary>
    [Fact]
    public async Task Heartbeat_BeatsOncePerPass_FailedTicksWithARestoreIncluded()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer();
        var heartbeat = new RecordingHeartbeat();
        var mismatches = new ConcurrentQueue<string>();
        int failedPasses = 0;
        bool failing = false;
        ipc.OnBroadcast = snapshot =>
        {
            int passes = ipc.Broadcasts.Count + 1;
            if (heartbeat.Beats != passes + 1)
                mismatches.Enqueue($"pass {passes}: {heartbeat.Beats} beats");
            if (snapshot.FailSafe == nameof(FailSafeState.Error))
                Interlocked.Increment(ref failedPasses);
            // On the loop: the next tick's over-temperature restore throws, the failed tick's own restore then works.
            if (Volatile.Read(ref failing))
                hw.FailNextRestores = 1;
        };
        using var service = new ControlLoopService(hw, hw, new FakeConfigStore { Stored = CurveConfig() }, ipc,
            NullLogger<ControlLoopService>.Instance, FastTick, dryRunOverride: false, heartbeat: heartbeat);

        await StartAndWaitReadyAsync(service, ipc, CancellationToken.None);
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= 3);
        Volatile.Write(ref failing, true);
        hw.Values["t"] = 120;
        await WaitUntilAsync(() => Volatile.Read(ref failedPasses) >= 3);
        await service.StopAsync(CancellationToken.None);

        Assert.Empty(mismatches);
        Assert.Equal(ipc.Broadcasts.Count + 1, heartbeat.Beats);
    }

    /// <summary>
    /// A failed tick whose fail-safe restore threw as well did not reach the safe state: no beat, so a loop that keeps
    /// failing like that is restarted. Once a tick runs again, so do the beats.
    /// </summary>
    [Fact]
    public async Task Heartbeat_AfterAFailedTickWhoseRestoreThrew_DoesNotBeat()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer();
        var heartbeat = new RecordingHeartbeat();
        var passes = new ConcurrentQueue<(int Beats, string? FailSafe)>();
        ipc.OnBroadcast = snapshot => passes.Enqueue((heartbeat.Beats, snapshot.FailSafe));
        using var service = new ControlLoopService(hw, hw, new FakeConfigStore { Stored = CurveConfig() }, ipc,
            NullLogger<ControlLoopService>.Instance, FastTick, dryRunOverride: false, heartbeat: heartbeat);

        await StartAndWaitReadyAsync(service, ipc, CancellationToken.None);
        await WaitUntilAsync(() => passes.Count >= 3);
        // Over the limit with a restore that throws: the over-temperature fail-safe throws, and so does the failed
        // tick's own restore.
        hw.ThrowOnRestore = true;
        hw.Values["t"] = 120;
        await WaitUntilAsync(() => passes.Count(p => p.FailSafe == nameof(FailSafeState.Error)) >= 3);
        // The restore keeps throwing until the ticks run again: a tick that read 120 just before must not find it
        // working in its catch (a failed tick with a restore that went through, which beats).
        hw.Values["t"] = 40;
        int seen = passes.Count;
        await WaitUntilAsync(() => passes.Skip(seen).Count(p => p.FailSafe == nameof(FailSafeState.None)) >= 3);
        hw.ThrowOnRestore = false;
        await service.StopAsync(CancellationToken.None);

        int previous = 1; // the arming beat
        var mismatches = new List<string>();
        foreach ((int beats, string? failSafe) in passes)
        {
            int expected = failSafe == nameof(FailSafeState.Error) ? 0 : 1;
            if (beats - previous != expected)
                mismatches.Add($"{failSafe}: {beats - previous} beats, expected {expected}");
            previous = beats;
        }
        Assert.Empty(mismatches);
    }

    /// <summary>A dry run has nothing to restore: the watchdog is never armed, so even a trip does nothing.</summary>
    [Fact]
    public async Task HangWatchdog_InADryRun_IsNeverArmed()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer();
        bool terminated = false;
        var watchdog = new LoopHangWatchdog(hw, null, () => terminated = true, wait: _ => true);
        using var service = new ControlLoopService(hw, hw, new FakeConfigStore { Stored = CurveConfig() }, ipc,
            NullLogger<ControlLoopService>.Instance, FastTick, dryRunOverride: true, heartbeat: watchdog);

        await StartAndWaitReadyAsync(service, ipc, CancellationToken.None);
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= 5);
        watchdog.Fire(); // what the watchdog's thread would do after a hang - if it were armed
        await service.StopAsync(CancellationToken.None);

        Assert.False(terminated);
        Assert.Equal(0, hw.RestoreCount);
        Assert.False(hw.Disposed);
    }

    /// <summary>The Windows service waiting for another daemon runs no loop: nothing to watch, and it must not arm.</summary>
    [Fact]
    public async Task Heartbeat_WhileWaitingForAnotherDaemon_NeverBeats()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer { StartFailure = new IpcEndpointInUseException("linfan", serving: true) };
        int probes = 0;
        var heartbeat = new RecordingHeartbeat();
        using var service = new ControlLoopService(hw, hw, new FakeConfigStore(), ipc,
            NullLogger<ControlLoopService>.Instance, FastTick, dryRunOverride: false,
            holderWait: new EndpointHolderWait((_, _) =>
                {
                    Interlocked.Increment(ref probes);
                    return new EndpointHolder(serving: true, process: null);
                },
                reprobeEvery: TimeSpan.FromMilliseconds(10), pollEvery: TimeSpan.FromMilliseconds(10)),
            lifetime: new FakeLifetime(), heartbeat: heartbeat);

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => Volatile.Read(ref probes) >= 5);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(0, heartbeat.Beats);
    }

    /// <summary>
    /// A stop disarms after its restore, just before the host stops the loop: the loop keeps passing through the bounded
    /// waits, so a slow Stop-Service ends as a stop, not as a crash and restart - while a loop that hung already still
    /// trips the watchdog (<see cref="HangWatchdog_WhenAStopMeetsAHungLoop_StillFires"/>).
    /// </summary>
    [Fact]
    public async Task Heartbeat_IsDisarmedOnAStop_AfterItsRestore_WhileTheLoopStillRuns()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer();
        ControlLoopService? running = null;
        bool loopRanAtDisarm = false;
        var heartbeat = new RecordingHeartbeat
        {
            OnDisarm = () =>
            {
                loopRanAtDisarm = running?.ExecuteTask is { IsCompleted: false };
                return hw.RestoreCount;
            },
        };
        using var service = new ControlLoopService(hw, hw, new FakeConfigStore { Stored = CurveConfig() }, ipc,
            NullLogger<ControlLoopService>.Instance, FastTick, dryRunOverride: false, heartbeat: heartbeat);
        running = service;

        await StartAndWaitReadyAsync(service, ipc, CancellationToken.None);
        await WaitUntilAsync(() => heartbeat.Beats >= 2);
        int restoresBeforeStop = hw.RestoreCount;
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(restoresBeforeStop + 1, heartbeat.RestoresAtFirstDisarm); // the stop's immediate restore, no more
        Assert.True(loopRanAtDisarm, "disarmed only after the loop had ended");
    }

    /// <summary>
    /// A run that ends on its own disarms only after its end-of-loop restore, so a restore that hangs there still trips
    /// the watchdog (<see cref="HangWatchdog_WhenTheEndOfLoopRestoreHangs_StillFires"/>).
    /// </summary>
    [Fact]
    public async Task Heartbeat_IsDisarmedWhenTheRunEnds_AfterItsRestore()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer { StartFailure = new IOException("no runtime directory") };
        var heartbeat = new RecordingHeartbeat { OnDisarm = () => hw.RestoreCount };
        using var service = new ControlLoopService(hw, hw, new FakeConfigStore(), ipc,
            NullLogger<ControlLoopService>.Instance, FastTick, dryRunOverride: false, heartbeat: heartbeat);

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => service.ExecuteTask?.IsCompleted == true);

        Assert.Equal(1, heartbeat.RestoresAtFirstDisarm); // the end-of-loop restore, before the disarm
        await service.StopAsync(CancellationToken.None);
    }

    /// <summary>
    /// The loop ends with an error (here: a beat that throws) and its end-of-loop restore hangs behind a backend lock: the
    /// watchdog is still armed, so it ends the process instead of leaving it lingering with the fans as they were.
    /// </summary>
    [Fact]
    public async Task HangWatchdog_WhenTheEndOfLoopRestoreHangs_StillFires()
    {
        FakeHardware hw = CurveRig();
        var fans = new SynchronizedFanController(hw);
        var ipc = new FakeIpcServer();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoring = new ManualResetEventSlim(); // not disposed: the watchdog thread may still wait on it
        using var hold = new ManualResetEventSlim();
        var stop = new ManualResetEventSlim();
        // The watchdog looks only once the end-of-loop restore is stuck: by then a disarm before it would have come.
        var watchdog = new LoopHangWatchdog(fans, null, () => ended.TrySetResult(),
            wait: timeout =>
            {
                WaitHandle.WaitAny([restoring.WaitHandle, stop.WaitHandle]);
                return stop.Wait(timeout);
            },
            threshold: TimeSpan.FromMilliseconds(300), wakeInterval: TimeSpan.FromMilliseconds(20),
            releaseBudget: TimeSpan.FromMilliseconds(200));
        var heartbeat = new RecordingHeartbeat { Inner = watchdog };
        using var service = new ControlLoopService(hw, fans, CurveStore(), ipc, NullLogger<ControlLoopService>.Instance,
            FastTick, dryRunOverride: false, heartbeat: heartbeat);
        try
        {
            await StartAndWaitReadyAsync(service, ipc, CancellationToken.None);
            await WaitUntilAsync(() => CurveWrites(hw, "A") == 1 && CurveWrites(hw, "B") == 1);

            hw.OnRestore = () =>
            {
                restoring.Set();
                hold.Wait();
            };
            heartbeat.FailNextBeat = true;
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(service.ExecuteTask!.IsCompleted, "the end-of-loop restore was not stuck");
        }
        finally
        {
            hw.OnRestore = null;
            hold.Set();
            stop.Set();
            await service.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// A stop that meets a loop hung in a sensor read: the stop's restore waits behind the same backend lock (the LHM
    /// backend's, modelled by a restore that waits for the read) without bound. The watchdog is still armed then, so it
    /// ends the process instead of leaving it lingering with the fans at the hung values.
    /// </summary>
    [Fact]
    public async Task HangWatchdog_WhenAStopMeetsAHungLoop_StillFires()
    {
        FakeHardware hw = CurveRig();
        var fans = new SynchronizedFanController(hw);
        var ipc = new FakeIpcServer();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var inRead = new ManualResetEventSlim();
        var restoring = new ManualResetEventSlim(); // not disposed: the watchdog thread may still wait on it
        using var hold = new ManualResetEventSlim();
        var stop = new ManualResetEventSlim();
        // The watchdog looks only once the stop's restore is stuck: by then a stop that disarmed first would have.
        var watchdog = new LoopHangWatchdog(fans, null, () => ended.TrySetResult(),
            wait: timeout =>
            {
                WaitHandle.WaitAny([restoring.WaitHandle, stop.WaitHandle]);
                return stop.Wait(timeout);
            },
            threshold: TimeSpan.FromMilliseconds(300), wakeInterval: TimeSpan.FromMilliseconds(20),
            releaseBudget: TimeSpan.FromMilliseconds(200));
        using var service = new ControlLoopService(hw, fans, CurveStore(), ipc, NullLogger<ControlLoopService>.Instance,
            FastTick, dryRunOverride: false, heartbeat: watchdog);
        Task? stopping = null;
        try
        {
            await StartAndWaitReadyAsync(service, ipc, CancellationToken.None);
            await WaitUntilAsync(() => CurveWrites(hw, "A") == 1 && CurveWrites(hw, "B") == 1);

            hw.OnRestore = () =>
            {
                restoring.Set();
                hold.Wait();
            };
            hw.OnRead = () =>
            {
                inRead.Set();
                hold.Wait();
            };
            Assert.True(inRead.Wait(TimeSpan.FromSeconds(10)), "the loop did not reach the read");
            stopping = Task.Run(() => service.StopAsync(CancellationToken.None));
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(stopping.IsCompleted, "the stop was not stuck in its restore");
        }
        finally
        {
            hw.OnRead = null;
            hw.OnRestore = null;
            hold.Set();
            stop.Set();
            await (stopping ?? service.StopAsync(CancellationToken.None));
        }
    }

    /// <summary>
    /// The case the watchdog is for: the loop hangs in a sensor read. The watchdog restores past it, and once the read
    /// comes back the loop - which in production would be gone with its process - writes nothing manual after that
    /// restore, though the temperature asks for a new curve value.
    /// </summary>
    [Fact]
    public async Task HangWatchdog_WhenASensorReadHangs_RestoresAndNoManualWriteFollows()
    {
        FakeHardware hw = CurveRig();
        var fans = new SynchronizedFanController(hw);
        var ipc = new FakeIpcServer();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inRead = new ManualResetEventSlim(); // not disposed: the watchdog thread may still wait on it
        using var hold = new ManualResetEventSlim();
        var stop = new ManualResetEventSlim();
        // The watchdog looks only once the loop is stuck in the read: a slow test machine must not trip it before.
        var watchdog = new LoopHangWatchdog(fans, null, () => ended.TrySetResult(),
            wait: timeout =>
            {
                WaitHandle.WaitAny([inRead.WaitHandle, stop.WaitHandle]);
                return stop.Wait(timeout);
            },
            threshold: TimeSpan.FromMilliseconds(300), wakeInterval: TimeSpan.FromMilliseconds(20));
        using var service = new ControlLoopService(hw, fans, CurveStore(), ipc, NullLogger<ControlLoopService>.Instance,
            FastTick, dryRunOverride: false, heartbeat: watchdog);
        try
        {
            await StartAndWaitReadyAsync(service, ipc, CancellationToken.None);
            await WaitUntilAsync(() => CurveWrites(hw, "A") == 1 && CurveWrites(hw, "B") == 1);
            int restoresBefore = hw.RestoreCount;

            hw.OnRead = () =>
            {
                inRead.Set();
                hold.Wait();
            };
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // The loop is still stuck in the read here, so the fake's lists are not written meanwhile.
            Assert.True(hw.RestoreCount > restoresBefore, "the watchdog did not restore");
            Assert.True(hw.Disposed, "the watchdog did not release the hardware");
            Assert.Equal(FanMode.Auto, hw.ModeLog["A"]);
            Assert.Equal(FanMode.Auto, hw.ModeLog["B"]);
            int writes = hw.Writes.Count;
            int manualModes = hw.ModeWrites.Count(w => w.Mode == FanMode.Manual);

            hw.Values["t"] = 75; // the next tick's curve value differs, so it would write if it could
            int broadcasts = ipc.Broadcasts.Count;
            hw.OnRead = null;
            hold.Set();
            await WaitUntilAsync(() => ipc.Broadcasts.Count >= broadcasts + 5);

            Assert.Equal(writes, hw.Writes.Count);
            Assert.Equal(manualModes, hw.ModeWrites.Count(w => w.Mode == FanMode.Manual));
            Assert.Equal(FanMode.Auto, hw.ModeLog["A"]);
            Assert.Equal(FanMode.Auto, hw.ModeLog["B"]);
        }
        finally
        {
            hold.Set();
            stop.Set();
            await service.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// The first pass is watched too: it can already write a silent stop and then hang. Here the loop hangs in a sensor
    /// read of its first tick, before that tick wrote anything (later reads - the snapshot's - come after a write and
    /// after the pass's beat) - the watchdog still restores and ends the process.
    /// </summary>
    [Fact]
    public async Task HangWatchdog_WhenTheFirstPassHangs_StillFires()
    {
        FakeHardware hw = CurveRig();
        var fans = new SynchronizedFanController(hw);
        var ipc = new FakeIpcServer();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inRead = new ManualResetEventSlim(); // not disposed: the watchdog thread may still wait on it
        using var hold = new ManualResetEventSlim();
        var stop = new ManualResetEventSlim();
        var watchdog = new LoopHangWatchdog(fans, null, () => ended.TrySetResult(),
            wait: timeout =>
            {
                WaitHandle.WaitAny([inRead.WaitHandle, stop.WaitHandle]);
                return stop.Wait(timeout);
            },
            threshold: TimeSpan.FromMilliseconds(300), wakeInterval: TimeSpan.FromMilliseconds(20));
        var heartbeat = new RecordingHeartbeat { Inner = watchdog };
        // Only after the arming beat (a read during the setup is not the first pass) and before the first write.
        hw.OnRead = () =>
        {
            if (heartbeat.Beats != 1 || hw.Writes.Count != 0)
                return;
            inRead.Set();
            hold.Wait();
        };
        using var service = new ControlLoopService(hw, fans, CurveStore(), ipc, NullLogger<ControlLoopService>.Instance,
            FastTick, dryRunOverride: false, heartbeat: heartbeat);
        try
        {
            await service.StartAsync(CancellationToken.None);
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Empty(ipc.Broadcasts); // no pass had ended
            Assert.Empty(hw.Writes);
            Assert.Equal(1, heartbeat.Beats);
            Assert.True(hw.Disposed, "the watchdog did not release the hardware");
            Assert.Equal(FanMode.Auto, hw.ModeLog["A"]);
            Assert.Equal(FanMode.Auto, hw.ModeLog["B"]);
        }
        finally
        {
            hw.OnRead = null;
            hold.Set();
            stop.Set();
            await service.StopAsync(CancellationToken.None);
        }
    }

    private sealed class RecordingHeartbeat : ILoopHeartbeat
    {
        private int _beats;
        private int _disarms;
        private int _failNextBeat;

        public int Beats => Volatile.Read(ref _beats);

        public int Disarms => Volatile.Read(ref _disarms);

        /// <summary>Read at the first disarm, e.g. how many restores ran before it.</summary>
        public Func<int>? OnDisarm { get; init; }

        public int? RestoresAtFirstDisarm { get; private set; }

        /// <summary>A real watchdog to pass every beat and disarm on to, after counting it.</summary>
        public ILoopHeartbeat? Inner { get; init; }

        /// <summary>Makes the next beat throw, after counting and passing it on - an error that ends the loop.</summary>
        public bool FailNextBeat
        {
            get => Volatile.Read(ref _failNextBeat) != 0;
            set => Volatile.Write(ref _failNextBeat, value ? 1 : 0);
        }

        public void Beat()
        {
            Interlocked.Increment(ref _beats);
            Inner?.Beat();
            if (Interlocked.Exchange(ref _failNextBeat, 0) != 0)
                throw new InvalidOperationException("beat failed (simulated)");
        }

        public void Disarm()
        {
            if (Interlocked.Increment(ref _disarms) == 1)
                RestoresAtFirstDisarm = OnDisarm?.Invoke();
            Inner?.Disarm();
        }
    }
}
