// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Daemon;
using LinFan.Ipc.Messages;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>
/// The over-temperature limit from the GUI (<see cref="IpcCommand.SetFailSafeTemp"/>): taken over, saved and reported in
/// the snapshot - and the watchdog acts on it in the next ticks. A value outside the range the GUI offers is refused.
/// </summary>
public partial class ControlLoopServiceTests
{
    [Fact]
    public async Task SetFailSafeTemp_IsSaved_AndReportedInTheSnapshot()
    {
        var hw = FanRig();
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var service = NewService(hw, store, ipc);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        await WaitUntilAsync(() => LastSnapshot(ipc)?.FailSafeTempC == AppConfig.DefaultFailSafeTempC);

        ipc.Emit(new IpcCommand(IpcCommand.SetFailSafeTemp, Value: 80));

        await WaitUntilAsync(() => LastSnapshot(ipc)?.FailSafeTempC == 80);
        Assert.Equal(80, store.Stored.FailSafeTempC);
        Assert.Equal("(in-memory)", LastSnapshot(ipc)!.ConfigPath);

        await service.StopAsync(cts.Token);
    }

    [Theory]
    [InlineData(IpcCommand.MinFailSafeTempC)]
    [InlineData(IpcCommand.MaxFailSafeTempC)]
    public async Task SetFailSafeTemp_AtTheEdgesOfTheRange_IsTaken(int limit)
    {
        var hw = FanRig();
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var service = NewService(hw, store, ipc);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);

        ipc.Emit(new IpcCommand(IpcCommand.SetFailSafeTemp, Value: limit));

        await WaitUntilAsync(() => store.Stored.FailSafeTempC == limit);
        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task SetFailSafeTemp_KeepsAPumpHeldAfterAStandstill()
    {
        FakeHardware hw = PumpRig();
        var store = new FakeConfigStore { Stored = PumpConfig() };
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        ControlLoopService service = await StartWithLatchedPumpAsync(hw, store, ipc, cts.Token);

        ipc.Emit(new IpcCommand(IpcCommand.SetFailSafeTemp, Value: 85));
        await WaitUntilAsync(() => LastSnapshot(ipc)?.FailSafeTempC == 85);
        await TwoMoreTicksAsync(ipc);

        Assert.Equal(new[] { "p" }, LastSnapshot(ipc)!.LatchedPumps);
        await service.StopAsync(cts.Token);
        service.Dispose();
    }

    /// <summary>Like the limit, the trace switch is a daemon setting: no acknowledgement of a pump that stood.</summary>
    [Fact]
    public async Task SetPlausibilityTrace_KeepsAPumpHeldAfterAStandstill()
    {
        FakeHardware hw = PumpRig();
        var store = new FakeConfigStore { Stored = PumpConfig() };
        var ipc = new FakeIpcServer();
        using var cts = new CancellationTokenSource();
        // A path nothing is written to: a held pump is not compared, so the trace has no readings.
        string tracePath = Path.Combine(Path.GetTempPath(), "linfan-trace-" + Guid.NewGuid().ToString("N"), "plausibility.log");
        ControlLoopService service = await StartWithLatchedPumpAsync(hw, store, ipc, cts.Token, tracePath);

        ipc.Emit(new IpcCommand(IpcCommand.SetPlausibilityTrace, Value: 1));
        await WaitUntilAsync(() => LastSnapshot(ipc)?.PlausibilityTrace == true);
        await TwoMoreTicksAsync(ipc);

        Assert.Equal(new[] { "p" }, LastSnapshot(ipc)!.LatchedPumps);
        await service.StopAsync(cts.Token);
        service.Dispose();
    }

    [Theory]
    [InlineData(IpcCommand.MinFailSafeTempC - 1)]
    [InlineData(IpcCommand.MaxFailSafeTempC + 1)]
    public async Task SetFailSafeTemp_OutsideTheOfferedRange_IsRefused(int limit)
    {
        var hw = FanRig();
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var service = NewService(hw, store, ipc);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        store.ClearSaves();

        ipc.Emit(new IpcCommand(IpcCommand.SetFailSafeTemp, Value: limit));
        await TwoMoreTicksAsync(ipc);

        Assert.Equal(AppConfig.DefaultFailSafeTempC, LastSnapshot(ipc)!.FailSafeTempC);
        Assert.Empty(store.Saves);

        // The commands do arrive: a valid one after it is taken.
        ipc.Emit(new IpcCommand(IpcCommand.SetFailSafeTemp, Value: 80));
        await WaitUntilAsync(() => LastSnapshot(ipc)?.FailSafeTempC == 80);

        await service.StopAsync(cts.Token);
    }

    [Fact]
    public async Task SetFailSafeTemp_BelowTheHottestSensor_TriggersTheFailSafe()
    {
        var hw = FanRig();
        hw.Values["t"] = 70;
        var store = new FakeConfigStore();
        var ipc = new FakeIpcServer();
        var service = NewService(hw, store, ipc);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);
        await WaitUntilAsync(() => LastSnapshot(ipc)?.FailSafe == "None");

        ipc.Emit(new IpcCommand(IpcCommand.SetFailSafeTemp, Value: 65));

        await WaitUntilAsync(() => LastSnapshot(ipc)?.FailSafe == "OverTemperature");

        await service.StopAsync(cts.Token);
    }
}
