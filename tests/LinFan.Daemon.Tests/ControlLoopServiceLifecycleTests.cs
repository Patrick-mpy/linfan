// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Daemon;
using LinFan.Ipc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>
/// The host runs all of ExecuteAsync in the background: a stop can overlap the setup, and a failure ends the run without
/// an exception out of the host - the exit code comes from <see cref="ControlLoopService.Failed"/>.
/// </summary>
public partial class ControlLoopServiceTests
{
    private static AppConfig CurveConfig() => AppConfig.Empty with
    {
        Curves = new[]
        {
            new CurveConfig
            {
                Id = "c", Name = "c", SourceSensorIds = new[] { "t" }, HysteresisC = 0, SmoothingSeconds = 0,
                Points = new[] { new CurvePoint(30, 20), new CurvePoint(80, 100) },
            },
        },
        Fans = new[] { new FanConfig { FanId = "hwmon7/pwm1", Name = "f", AssignedCurveId = "c" } },
    };

    [Fact]
    public async Task Stop_OfARunningLoop_IsNoFailure()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer();
        var service = NewService(hw, new FakeConfigStore { Stored = CurveConfig() }, ipc);

        await StartAndWaitReadyAsync(service, ipc, CancellationToken.None);
        await service.StopAsync(CancellationToken.None);

        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
        Assert.False(service.Failed);
    }

    [Fact]
    public async Task Stop_BeforeTheRunStarts_TouchesNoFan()
    {
        var hw = FanRig();
        var service = NewService(hw, new FakeConfigStore { Stored = CurveConfig() }, new FakeIpcServer());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await service.StartAsync(cts.Token);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(0, hw.RestoreCount); // not settled as this instance's fans: StopAsync restores nothing
        Assert.Empty(hw.ModeLog);
        Assert.Empty(hw.Writes);
        Assert.False(service.Failed);
    }

    /// <summary>
    /// A stop while the endpoint is still being claimed (a pipe listen retrying, a probe waiting) has not settled whose
    /// the fans are - they may be another daemon's: no restore, and no failure.
    /// </summary>
    [Fact]
    public async Task Stop_WhileClaimingTheEndpoint_TouchesNoFan_AndIsNoFailure()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer { StartWaitsForCancellation = true };
        var service = NewService(hw, new FakeConfigStore { Stored = CurveConfig() }, ipc);

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => ipc.StartCalls == 1);
        await service.StopAsync(CancellationToken.None);

        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
        Assert.False(service.Failed);
        Assert.Equal(0, hw.RestoreCount);
        Assert.Empty(hw.ModeLog);
    }

    /// <summary>
    /// A setup that outlives StopAsync's bound (here: a config load that hangs) still runs its first tick afterwards. The
    /// controller's latch, engaged first in StopAsync, keeps that tick from writing: the fans end on hardware auto.
    /// </summary>
    [Fact]
    public async Task Stop_WhileTheSetupHangs_LetsNoManualWriteThroughAfterIt()
    {
        var hw = FanRig();
        var fans = new SynchronizedFanController(hw);
        using var hold = new ManualResetEventSlim();
        var store = new FakeConfigStore { Stored = CurveConfig() };
        store.OnLoad = _ => hold.Wait(TimeSpan.FromSeconds(10)); // no pump guard, so this is the setup's only load
        var ipc = new FakeIpcServer();
        using var service = new ControlLoopService(hw, fans, store, ipc, NullLogger<ControlLoopService>.Instance,
            FastTick, dryRunOverride: false, executeStopTimeout: TimeSpan.FromMilliseconds(100));

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => store.LoadCount == 1);
        await service.StopAsync(CancellationToken.None); // gives up on the hanging setup after 100 ms
        Assert.False(service.ExecuteTask!.IsCompleted);
        hold.Set();
        await WaitUntilAsync(() => service.ExecuteTask.IsCompleted);

        Assert.Empty(hw.Writes);
        Assert.DoesNotContain(hw.ModeWrites, w => w.Mode == FanMode.Manual);
        Assert.Equal(FanMode.Auto, hw.ModeLog["hwmon7/pwm1"]);
        Assert.False(service.Failed);
    }

    /// <summary>
    /// A start that fails at the endpoint (or a stop during the setup) restores right away - and must already know the
    /// pumps then, or the restore hands a pump that a predecessor held at full speed to firmware auto.
    /// </summary>
    [Fact]
    public async Task Start_WhenTheEndpointFails_KnowsThePumpsBeforeItRestores()
    {
        var hw = FanRig();
        var recorder = new OrderRecorder(hw);
        PumpGuardFanController guard = PumpGuardFanController.Wrap(recorder);
        var store = new FakeConfigStore
        {
            Stored = AppConfig.Empty with { Fans = new[] { new FanConfig { FanId = "p", IsPump = true } } },
        };
        var ipc = new FakeIpcServer { StartFailure = new IOException("no runtime directory") };
        using var service = new ControlLoopService(hw, guard, store, ipc, NullLogger<ControlLoopService>.Instance,
            FastTick, dryRunOverride: false, pumpGuard: guard);

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => service.ExecuteTask?.IsCompleted == true);
        await service.StopAsync(CancellationToken.None);

        List<string> events = recorder.Events.ToList();
        int held = events.IndexOf("held:p");
        int firstRestore = events.IndexOf("restore");
        Assert.True(firstRestore >= 0, "the failed start restored nothing");
        Assert.True(held >= 0 && held < firstRestore, $"restore came before the pump set: {string.Join(", ", events)}");
        Assert.True(service.Failed);
    }

    /// <summary>
    /// The pump set is read before the endpoint is settled, so the hand-back for a daemon that holds it but sends nothing
    /// keeps that daemon's pump at full speed too - the restore's pump rule, as the units' ExecStopPost= restore applies it.
    /// </summary>
    [Fact]
    public async Task Start_WhereAnotherDaemonHoldsTheEndpointButSendsNothing_KeepsItsPumpAtFullSpeed()
    {
        FakeHardware hw = PumpRig();
        PumpGuardFanController guard = PumpGuardFanController.Wrap(hw);
        var store = new FakeConfigStore { Stored = PumpConfig() };
        var ipc = new FakeIpcServer { StartFailure = new IpcEndpointInUseException("/run/linfan/linfan.sock", serving: false) };
        using var service = new ControlLoopService(hw, guard, store, ipc, NullLogger<ControlLoopService>.Instance,
            FastTick, dryRunOverride: false, pumpGuard: guard);

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => service.ExecuteTask?.IsCompleted == true);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(1, hw.RestoreCount);
        Assert.Equal(byte.MaxValue, hw.Pwm["p"]);
        Assert.Equal(FanMode.Auto, hw.ModeLog["f"]);
        Assert.Equal(new[] { ("p", byte.MaxValue) }, hw.Writes);
    }

    /// <summary>A stop that comes while the waiting service hands the fans back ends it with 0 - no restart to take over.</summary>
    [Fact]
    public async Task WindowsService_StoppedJustAsTheHolderEnds_DoesNotStartOver()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer { StartFailure = new IpcEndpointInUseException("linfan", serving: true) };
        using var cts = new CancellationTokenSource();
        int misses = 0;
        var lifetime = new FakeLifetime();
        var service = NewWaitingService(hw, ipc, lifetime: lifetime, probe: () =>
        {
            // A holder without a process counts as gone after three probes without an answer; the stop comes with the last.
            if (Interlocked.Increment(ref misses) >= 4)
                cts.Cancel();
            return null;
        });

        await service.StartAsync(cts.Token);
        await WaitUntilAsync(() => service.ExecuteTask?.IsCompleted == true);
        await service.StopAsync(CancellationToken.None);

        Assert.False(service.RestartToTakeOver);
        Assert.Equal(0, lifetime.Stops);
        Assert.False(service.Failed);
    }
}
