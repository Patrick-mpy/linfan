// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Ipc.Messages;
using Xunit;

namespace LinFan.Ipc.Tests;

/// <summary>
/// The daemon's log reaches a connection that asked for it (<see cref="IpcCommand.LogStream"/>), each record once; every
/// other connection gets none.
/// </summary>
public class IpcLogStreamTests
{
    private static IpcLogRecord Record(long seq) =>
        new(seq, DateTimeOffset.UnixEpoch.AddSeconds(seq), "Information", "ControlLoopService", $"record {seq}");

    private static IpcSnapshot Snapshot(params long[] seqs) =>
        new(DaemonStatus.Active, DryRun: false, 40, [], [], Log: seqs.Select(Record).ToList());

    private static string TempSocket() => Path.Combine(Path.GetTempPath(), $"linfan-ipc-{Guid.NewGuid():N}.sock");

    [Fact]
    public async Task AClientThatAskedForIt_GetsEachRecordOnce_AndAnEmptyListWhenNothingIsNew()
    {
        if (OperatingSystem.IsWindows())
            return;

        string path = TempSocket();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new IpcServer(path);
        await server.StartAsync(cts.Token);
        await using var streaming = new IpcClient(path);
        await streaming.ConnectAsync(cts.Token);
        await streaming.SendCommandAsync(new IpcCommand(IpcCommand.LogStream), cts.Token);
        await using var other = new IpcClient(path);
        await other.ConnectAsync(cts.Token);
        while (server.ClientCount < 2)
            await Task.Delay(10, cts.Token);

        await using IAsyncEnumerator<IpcSnapshot?> stream = streaming.ReadSnapshotsAsync(cts.Token).GetAsyncEnumerator();
        await using IAsyncEnumerator<IpcSnapshot?> plain = other.ReadSnapshotsAsync(cts.Token).GetAsyncEnumerator();

        // Until the server has read the request, the streaming client gets no records either.
        IpcSnapshot first;
        do
        {
            await server.BroadcastAsync(Snapshot(1, 2, 3));
            Assert.True(await plain.MoveNextAsync());
            Assert.Null(plain.Current!.Log);
            Assert.True(await stream.MoveNextAsync());
            first = stream.Current!;
        }
        while (first.Log is null);
        Assert.Equal([1L, 2, 3], first.Log.Select(r => r.Seq));
        Assert.Equal("record 3", first.Log[^1].Message);

        await server.BroadcastAsync(Snapshot(2, 3, 4, 5)); // the daemon dropped record 1, then logged two more
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal([4L, 5], stream.Current!.Log!.Select(r => r.Seq));

        await server.BroadcastAsync(Snapshot(2, 3, 4, 5));
        Assert.True(await stream.MoveNextAsync());
        Assert.Empty(stream.Current!.Log!);

        Assert.True(await plain.MoveNextAsync());
        Assert.True(await plain.MoveNextAsync());
        Assert.Null(plain.Current!.Log);
    }

    [Fact]
    public async Task ADaemonWithoutTheLog_SendsNone_EvenToAClientThatAskedForIt()
    {
        if (OperatingSystem.IsWindows())
            return;

        string path = TempSocket();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new IpcServer(path);
        await server.StartAsync(cts.Token);
        await using var client = new IpcClient(path);
        await client.ConnectAsync(cts.Token);
        await client.SendCommandAsync(new IpcCommand(IpcCommand.LogStream), cts.Token);
        while (server.ClientCount == 0)
            await Task.Delay(10, cts.Token);
        await using IAsyncEnumerator<IpcSnapshot?> stream = client.ReadSnapshotsAsync(cts.Token).GetAsyncEnumerator();

        for (int i = 0; i < 3; i++)
        {
            await server.BroadcastAsync(new IpcSnapshot(DaemonStatus.Active, DryRun: false, 40, [], []));
            Assert.True(await stream.MoveNextAsync());
            Assert.Null(stream.Current!.Log); // null tells the GUI the service predates the live log
        }
    }

    [Fact]
    public async Task HasLogStreamClients_OnlyOnceAConnectionAskedForTheLog()
    {
        if (OperatingSystem.IsWindows())
            return;

        string path = TempSocket();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new IpcServer(path);
        await server.StartAsync(cts.Token);
        await using var client = new IpcClient(path);
        await client.ConnectAsync(cts.Token);
        while (server.ClientCount == 0)
            await Task.Delay(10, cts.Token);
        Assert.False(server.HasLogStreamClients);

        await client.SendCommandAsync(new IpcCommand(IpcCommand.LogStream), cts.Token);
        while (!server.HasLogStreamClients)
            await Task.Delay(10, cts.Token);
    }
}
