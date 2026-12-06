// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Daemon;
using LinFan.Ipc.Messages;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>
/// The live log in the snapshot (<see cref="IpcSnapshot.Log"/>) and its debug detail
/// (<see cref="IpcCommand.SetVerboseLog"/>): one record per tick with what it did to each fan.
/// </summary>
public partial class ControlLoopServiceTests
{
    private static (ControlLoopService Service, LogStreamProvider Stream, ILoggerFactory Factory) LoggingService(
        FakeHardware hw, FakeConfigStore store, FakeIpcServer ipc)
    {
        var stream = new LogStreamProvider();
        ILoggerFactory factory = LoggerFactory.Create(b => b
            .SetMinimumLevel(LogLevel.Information)
            .AddProvider(stream)
            .AddFilter<LogStreamProvider>(null, LogLevel.Debug));
        var service = new ControlLoopService(hw, hw, store, ipc, factory.CreateLogger<ControlLoopService>(), FastTick,
            dryRunOverride: false, logStream: stream);
        return (service, stream, factory);
    }

    [Fact]
    public async Task TheSnapshot_CarriesTheLog_AndVerboseAddsWhatEachTickDid()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer();
        var (service, _, factory) = LoggingService(hw, new FakeConfigStore(), ipc);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);

        await WaitUntilAsync(() => LastSnapshot(ipc)?.Log is { Count: > 0 });
        Assert.Null(LastSnapshot(ipc)!.VerboseLogUntil);
        Assert.DoesNotContain(LastSnapshot(ipc)!.Log!, r => r.Message.StartsWith("Tick:", StringComparison.Ordinal));

        ipc.Emit(new IpcCommand(IpcCommand.SetVerboseLog, Value: 1));
        await WaitUntilAsync(() => LastSnapshot(ipc)?.Log?.Any(r => r.Message.StartsWith("Tick:", StringComparison.Ordinal)) == true);
        IpcSnapshot verbose = LastSnapshot(ipc)!;
        Assert.NotNull(verbose.VerboseLogUntil);
        Assert.Contains(verbose.Log!, r => r.Level == "Debug" && r.Message.Contains("°C", StringComparison.Ordinal));

        ipc.Emit(new IpcCommand(IpcCommand.SetVerboseLog, Value: 0));
        await WaitUntilAsync(() => LastSnapshot(ipc) is { VerboseLogUntil: null } s
            && s.Log!.Any(r => r.Message == "Verbose log off."));

        await service.StopAsync(cts.Token);
        factory.Dispose();
    }

    [Fact]
    public async Task OhneClientDerDasProtokollWill_TrägtDerSnapshotKeineEinträge()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer { HasLogStreamClients = false };
        var (service, stream, factory) = LoggingService(hw, new FakeConfigStore(), ipc);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);

        await WaitUntilAsync(() => ipc.Broadcasts.Count >= 3 && stream.Records().Count > 0);
        Assert.All(ipc.Broadcasts, s => Assert.Null(s.Log));

        ipc.HasLogStreamClients = true;
        await WaitUntilAsync(() => LastSnapshot(ipc)?.Log is { Count: > 0 });

        await service.StopAsync(cts.Token);
        factory.Dispose();
    }

    [Fact]
    public async Task TheServiceWiresItsLogFileReader_BeforeTheServerStarts_AndSaysSo()
    {
        var hw = FanRig();
        var ipc = new FakeIpcServer();
        bool wiredAtStart = false;
        ipc.OnStart = () => wiredAtStart = ipc.ServiceLogHandler is not null;
        var (service, _, factory) = LoggingService(hw, new FakeConfigStore(), ipc);
        using var cts = new CancellationTokenSource();
        await StartAndWaitReadyAsync(service, ipc, cts.Token);

        await WaitUntilAsync(() => LastSnapshot(ipc) is not null);
        Assert.True(wiredAtStart);
        Assert.True(LastSnapshot(ipc)!.ServesServiceLog);

        await service.StopAsync(cts.Token);
        factory.Dispose();
    }
}
