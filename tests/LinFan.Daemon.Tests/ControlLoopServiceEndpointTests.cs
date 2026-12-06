// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using LinFan.Daemon;
using LinFan.Ipc;
using LinFan.Ipc.Messages;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>
/// A second daemon whose endpoint is already served leaves the fans to the first one (security audit run-2, h1), and the
/// snapshot's config is mapped and numbered once per change rather than every tick.
/// </summary>
public partial class ControlLoopServiceTests
{
    [Fact]
    public async Task Start_WhereAnotherDaemonServes_LeavesEveryFanAlone()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer { StartFailure = new IpcEndpointInUseException("/run/linfan/linfan.sock", serving: true) };
        var log = new CapturingLogger<ControlLoopService>();
        var service = NewService(hw, new FakeConfigStore(), ipc, log: log);
        using var cts = new CancellationTokenSource();

        await service.StartAsync(cts.Token);
        await WaitUntilAsync(() => service.ExecuteTask?.IsCompleted == true);
        await service.StopAsync(CancellationToken.None); // what the host does next - restores nothing either

        Assert.True(service.ExecuteTask!.IsFaulted);
        Assert.Equal(0, hw.RestoreCount); // the fans belong to the daemon that answered - not even the start restore
        Assert.Empty(hw.Writes);
        Assert.Empty(ipc.Broadcasts);
        Assert.Null(ipc.CommandHandler);
        Assert.Contains(log.Snapshot(), e => e.Level == LogLevel.Critical && e.Message.Contains("/run/linfan/linfan.sock"));
        Assert.True(service.AnotherDaemonHoldsTheEndpoint); // exit code 3: the unit neither restores nor restarts
        Assert.Equal(DaemonHost.AnotherDaemonExitCode, DaemonHost.ExitCodeOf(
            service.RestartToTakeOver, service.AnotherDaemonHoldsTheEndpoint, service.Failed));
    }

    [Fact]
    public async Task Start_WhereAnotherDaemonHoldsTheEndpointButSendsNothing_HandsTheFansToTheHardware_Once()
    {
        // A stopped or stuck daemon may have left a fan on a low manual value with no watchdog behind it.
        var hw = FanRig();
        var ipc = new FakeIpcServer { StartFailure = new IpcEndpointInUseException("/run/linfan/linfan.sock", serving: false) };
        var service = NewService(hw, new FakeConfigStore(), ipc);
        using var cts = new CancellationTokenSource();

        await service.StartAsync(cts.Token);
        await WaitUntilAsync(() => service.ExecuteTask?.IsCompleted == true);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(1, hw.RestoreCount); // hardware auto, then nothing more - not even on stop
        Assert.Empty(hw.Writes);
        Assert.True(service.AnotherDaemonHoldsTheEndpoint);
    }

    [Fact]
    public async Task Start_WhereAnotherDaemonHoldsTheEndpointButSendsNothing_InADryRun_TouchesNothing()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer { StartFailure = new IpcEndpointInUseException("/run/linfan/linfan.sock", serving: false) };
        var service = NewService(hw, new FakeConfigStore(), ipc, dryRun: true);
        using var cts = new CancellationTokenSource();

        await service.StartAsync(cts.Token);
        await WaitUntilAsync(() => service.ExecuteTask?.IsCompleted == true);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(0, hw.RestoreCount);
    }

    private static ControlLoopService NewWaitingService(
        FakeHardware hw, FakeIpcServer ipc, Func<EndpointHolder?> probe, FakeLifetime lifetime, bool dryRun = false) =>
        new(hw, hw, new FakeConfigStore(), ipc, NullLogger<ControlLoopService>.Instance, FastTick,
            dryRunOverride: dryRun,
            holderWait: new EndpointHolderWait((_, _) => probe(),
                reprobeEvery: TimeSpan.FromMilliseconds(10), pollEvery: TimeSpan.FromMilliseconds(10)),
            lifetime: lifetime);

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        private int _stops;

        public int Stops => Volatile.Read(ref _stops);

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => Interlocked.Increment(ref _stops);
    }

    [Fact]
    public void WindowsService_WithoutTheHostLifetime_FailsAtConstruction()
    {
        // Otherwise it would only notice after the wait - and leave nobody to take the fans over.
        var hw = FanRig();
        Assert.Throws<ArgumentNullException>(() => new ControlLoopService(
            hw, hw, new FakeConfigStore(), new FakeIpcServer(), NullLogger<ControlLoopService>.Instance,
            holderWait: new EndpointHolderWait((_, _) => null)));
    }

    [Fact]
    public async Task WindowsService_WhereAnotherDaemonServes_WaitsWithoutTouchingAFan_ThenStartsOver()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer
        {
            StartFailure = new IpcEndpointInUseException("linfan", serving: true, holderProcessId: 4711),
        };
        int probes = 0;
        var gone = new StrongBox<bool>();
        var lifetime = new FakeLifetime();
        var service = NewWaitingService(hw, ipc, lifetime: lifetime, probe: () =>
        {
            Interlocked.Increment(ref probes);
            return Volatile.Read(ref gone.Value) ? null : new EndpointHolder(serving: true, process: null);
        });

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => Volatile.Read(ref probes) >= 3);
        Assert.False(service.ExecuteTask!.IsCompleted);
        Assert.Equal(0, hw.RestoreCount);

        Volatile.Write(ref gone.Value, true);
        await WaitUntilAsync(() => service.ExecuteTask.IsCompleted);
        await service.StopAsync(CancellationToken.None);

        Assert.True(service.ExecuteTask.IsCompletedSuccessfully); // the host is stopped, not failed
        Assert.True(service.RestartToTakeOver); // exit code 4: the failure actions start a fresh process
        Assert.Equal(1, lifetime.Stops); // the host stops itself
        Assert.False(service.AnotherDaemonHoldsTheEndpoint); // not exit 3
        Assert.Equal(1, hw.RestoreCount); // only once the holder is gone: hardware auto until the fresh process
        Assert.Empty(hw.Writes);
        Assert.Null(ipc.CommandHandler);
    }

    [Fact]
    public async Task WindowsService_StoppedWhileWaiting_EndsCleanly_WithoutTouchingAFan()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer { StartFailure = new IpcEndpointInUseException("linfan", serving: true) };
        int probes = 0;
        var lifetime = new FakeLifetime();
        var service = NewWaitingService(hw, ipc, lifetime: lifetime, probe: () =>
        {
            Interlocked.Increment(ref probes);
            return new EndpointHolder(serving: true, process: null);
        });

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => Volatile.Read(ref probes) >= 2);
        await service.StopAsync(CancellationToken.None);

        Assert.True(service.ExecuteTask!.IsCompleted);
        Assert.False(service.RestartToTakeOver); // exit 0: a stop asked for, no restart
        Assert.Equal(0, lifetime.Stops);
        Assert.False(service.AnotherDaemonHoldsTheEndpoint);
        Assert.Equal(0, hw.RestoreCount);
        Assert.Empty(hw.Writes);
    }

    [Fact]
    public async Task WindowsService_WhereTheHolderSendsNothing_HandsTheFansToTheHardware_OncePerEpisode()
    {
        // Silent, silent, serving again, silent again, gone: one restore per silent episode, one at the hand-over.
        var hw = FanRig();
        var ipc = new FakeIpcServer { StartFailure = new IpcEndpointInUseException("linfan", serving: false) };
        var answers = new Queue<bool?>(new bool?[] { false, false, true, false, false, null });
        var lifetime = new FakeLifetime();
        var service = NewWaitingService(hw, ipc, lifetime: lifetime, probe: () =>
        {
            lock (answers)
                return answers.TryDequeue(out bool? serving) && serving is { } s ? new EndpointHolder(s, null) : null;
        });

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => service.ExecuteTask!.IsCompleted);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(3, hw.RestoreCount);
        Assert.Empty(hw.Writes);
        Assert.True(service.RestartToTakeOver);
    }

    [Fact]
    public async Task WindowsService_WhenTheProbeKeepsFailing_WhileTheHolderRuns_KeepsWaiting()
    {
        // No restart loop through exit 4, and no takeover beside a live daemon: the holder's process is the reference.
        // Unanswered rounds make it count as silent - one hardware-auto hand-over, the safe direction.
        var hw = FanRig();
        var ipc = new FakeIpcServer
        {
            StartFailure = new IpcEndpointInUseException("linfan", serving: true, holderProcessId: Environment.ProcessId),
        };
        var lifetime = new FakeLifetime();
        int probes = 0;
        var service = NewWaitingService(hw, ipc, lifetime: lifetime, probe: () =>
        {
            Interlocked.Increment(ref probes);
            throw new InvalidOperationException("probe broke");
        });

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => Volatile.Read(ref probes) >= 8);
        await service.StopAsync(CancellationToken.None);

        Assert.False(service.RestartToTakeOver);
        Assert.Equal(0, lifetime.Stops);
        Assert.Equal(1, hw.RestoreCount);
        Assert.Empty(hw.Writes);
    }

    [Fact]
    public async Task WindowsService_WhenTheProbeKeepsFailing_WithNoProcessToWaitOn_StartsOver()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer { StartFailure = new IpcEndpointInUseException("linfan", serving: true) };
        var lifetime = new FakeLifetime();
        var service = NewWaitingService(hw, ipc, lifetime: lifetime,
            probe: () => throw new InvalidOperationException("probe broke"));

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => service.ExecuteTask!.IsCompleted);
        await service.StopAsync(CancellationToken.None);

        Assert.True(service.RestartToTakeOver);
        Assert.Equal(1, lifetime.Stops);
        Assert.Equal(1, hw.RestoreCount); // the hand-over before the fresh start
        Assert.True(hw.Disposed); // released before the stop is reported (crash marker, restart race)
    }

    [Fact]
    public async Task WindowsService_InADryRun_TouchesNothing()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer { StartFailure = new IpcEndpointInUseException("linfan", serving: false) };
        var lifetime = new FakeLifetime();
        var service = NewWaitingService(hw, ipc, lifetime: lifetime, probe: () => null, dryRun: true);

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => service.ExecuteTask?.IsCompleted == true);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(0, hw.RestoreCount);
        Assert.True(service.RestartToTakeOver);
    }

    [Fact]
    public async Task Start_WhenTheIpcFailsOtherwise_StillRestores()
    {
        // Any other setup failure keeps the old guarantee: whatever a predecessor left behind goes back to auto.
        var hw = FanRig();
        var ipc = new FakeIpcServer { StartFailure = new IOException("no runtime directory") };
        var service = NewService(hw, new FakeConfigStore(), ipc);
        using var cts = new CancellationTokenSource();

        await service.StartAsync(cts.Token);
        await WaitUntilAsync(() => service.ExecuteTask?.IsCompleted == true);
        await service.StopAsync(CancellationToken.None);

        Assert.True(hw.RestoreCount >= 1);
        Assert.True(service.Failed); // exit code 1: the service manager starts it again
    }

    [Fact]
    public async Task TheSnapshotConfig_IsMappedOncePerChange_AndItsRevisionFollowsIt()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer();
        var service = NewService(hw, new FakeConfigStore(), ipc);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= 3);

        List<IpcSnapshot> before = ipc.Broadcasts;
        long first = before[0].ConfigRevision!.Value;
        Assert.All(before, s => Assert.Equal(first, s.ConfigRevision));
        Assert.All(before, s => Assert.Same(before[0].Config, s.Config)); // not mapped again per tick

        ipc.Emit(new IpcCommand(IpcCommand.SaveConfig,
            Config: IpcWith(new IpcFanAssignment("hwmon7/pwm1", "Front", 30, 220))));
        await WaitUntilAsync(() => LastSnapshot(ipc)?.ConfigRevision == first + 1);
        int seen = ipc.Broadcasts.Count;
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= seen + 2);
        await service.StopAsync(cts.Token);

        List<IpcSnapshot> after = ipc.Broadcasts.SkipWhile(s => s.ConfigRevision == first).ToList();
        Assert.All(after, s => Assert.Equal(first + 1, s.ConfigRevision));
        Assert.Equal("Front", Assert.Single(after[0].Config!.Fans).Name);
        Assert.All(after, s => Assert.Same(after[0].Config, s.Config));
    }
}
