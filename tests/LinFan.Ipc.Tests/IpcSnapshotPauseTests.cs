// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using LinFan.Ipc.Messages;
using LinFan.Ipc.Transport;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LinFan.Ipc.Tests;

/// <summary>
/// A connection can pause its snapshots (<see cref="IpcCommand.PauseSnapshots"/>) while its GUI sits in the tray. The pause
/// holds only that connection - every other one, a new one and the start probe keep getting every tick - and a resume
/// brings the last tick at once with everything the connection missed: a changed config and the log records.
/// </summary>
public class IpcSnapshotPauseTests
{
    private static readonly TimeSpan Timeout = ServerRigWait.Timeout;

    private static readonly IpcConfig ConfigA = new([], [new IpcFanAssignment("fan", "Front", 0)], [], [], null);
    private static readonly IpcConfig ConfigB = new([], [new IpcFanAssignment("fan", "Rear", 0)], [], [], null);

    /// <summary>A new snapshot per call, like the daemon's tick; <paramref name="tick"/> rides as the temperature.</summary>
    private static IpcSnapshot Tick(int tick, IpcConfig? config = null, long? revision = null, long[]? log = null) =>
        new(DaemonStatus.Active, DryRun: false, tick, [], [], config, ConfigRevision: revision,
            Log: log?.Select(Record).ToList());

    private static IpcLogRecord Record(long seq) =>
        new(seq, DateTimeOffset.UnixEpoch.AddSeconds(seq), "Information", "ControlLoopService", $"record {seq}");

    private static long[] Seqs(int last) => Enumerable.Range(1, last).Select(i => (long)i).ToArray();

    private static double[] Ticks(DuplexClientStream client) => client.Received.Select(s => s.HottestTempC).ToArray();

    [Fact]
    public async Task APausedClient_GetsNothing_TheOthersAndANewConnectionGetEveryTick()
    {
        await using var rig = await Rig.StartAsync(2);
        DuplexClientStream paused = rig.Clients[0], watching = rig.Clients[1];
        paused.Send(new IpcCommand(IpcCommand.PauseSnapshots));
        await rig.SyncAsync(paused);

        for (int i = 1; i <= 5; i++)
        {
            await rig.Server.BroadcastAsync(Tick(i));
            await watching.WaitForAsync(i); // one tick at a time, like the daemon: back to back they would fill its outbox
        }

        var probe = new DuplexClientStream(); // sends nothing, like the start probe of a second daemon
        await rig.ConnectAsync(probe);
        await rig.Server.BroadcastAsync(Tick(6));
        await probe.WaitForAsync(1);
        await watching.WaitForAsync(6);

        Assert.Equal([1.0, 2, 3, 4, 5, 6], Ticks(watching));
        Assert.Equal([6.0], Ticks(probe));
        Assert.Empty(paused.Received);
        Assert.Equal(3, rig.Server.ClientCount);
    }

    [Fact]
    public async Task Listen_WhereTheOnlyClientIsPaused_StillFindsADaemonThatServes()
    {
        if (!OperatingSystem.IsLinux())
            return; // Unix socket transport; the lock is Linux only

        string path = Path.Combine(Path.GetTempPath(), $"linfan-ipc-{Guid.NewGuid():N}.sock");
        using var cts = new CancellationTokenSource(Timeout);
        await using var first = new IpcServer(path, new UnixSocketServerTransport(null, TimeSpan.FromMilliseconds(500)), null);
        var handled = new Handled();
        first.CommandHandler = handled.Record;
        await first.StartAsync(cts.Token);
        await using var gui = new IpcClient(path);
        await gui.ConnectAsync(cts.Token);
        await gui.SendCommandAsync(new IpcCommand(IpcCommand.PauseSnapshots), cts.Token);
        await gui.SendCommandAsync(new IpcCommand(IpcCommand.Reload), cts.Token);
        await WaitUntilAsync(() => handled.Count(IpcCommand.Reload) == 1);
        Assert.False(first.HasWatchingClients);
        using var stop = new CancellationTokenSource();
        Task ticking = Task.Run(async () =>
        {
            for (int i = 0; !stop.IsCancellationRequested; i++)
            {
                await first.BroadcastAsync(Tick(i));
                try { await Task.Delay(50, stop.Token); } catch (OperationCanceledException) { break; }
            }
        });

        try
        {
            await using var second = new IpcServer(path, new UnixSocketServerTransport(null, TimeSpan.FromMilliseconds(500)), null);
            var ex = await Assert.ThrowsAsync<IpcEndpointInUseException>(() => second.StartAsync(cts.Token));
            Assert.True(ex.Serving);
        }
        finally
        {
            stop.Cancel();
            await ticking;
        }
    }

    [Fact]
    public async Task Resume_SendsTheLastTickAtOnce_AndOnlyOnce_ButNothingWithoutAPause()
    {
        await using var rig = await Rig.StartAsync(2);
        DuplexClientStream paused = rig.Clients[0], neverPaused = rig.Clients[1];
        paused.Send(new IpcCommand(IpcCommand.PauseSnapshots));
        await rig.SyncAsync(paused);
        await rig.Server.BroadcastAsync(Tick(1));
        IpcSnapshot last = Tick(2);
        await rig.Server.BroadcastAsync(last);
        await neverPaused.WaitForAsync(2);
        Assert.Empty(paused.Received);

        paused.Send(new IpcCommand(IpcCommand.ResumeSnapshots));
        neverPaused.Send(new IpcCommand(IpcCommand.ResumeSnapshots));
        await paused.WaitForAsync(1);
        await rig.SyncAsync(neverPaused);
        await rig.Server.BroadcastAsync(last); // the same tick again: no client gets it twice
        await rig.Server.BroadcastAsync(Tick(3));
        await paused.WaitForAsync(2);
        await neverPaused.WaitForAsync(3);

        Assert.Equal([2.0, 3], Ticks(paused));
        Assert.Equal([1.0, 2, 3], Ticks(neverPaused));

        // A connection that has not had the last tick yet and was never paused: its resume brings nothing either.
        var fresh = new DuplexClientStream();
        await rig.ConnectAsync(fresh);
        fresh.Send(new IpcCommand(IpcCommand.ResumeSnapshots));
        await rig.SyncAsync(fresh);
        Assert.Empty(fresh.Received);
    }

    [Fact]
    public async Task OverARealNamedPipe_PauseAndResumeGoOut_WhileTheClientWaitsForASnapshot()
    {
        // While paused, the client's read stays pending for good: its commands must still get through.
        string name = $"linfan-test-{Guid.NewGuid():N}";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var server = new IpcServer(name, new NamedPipeServerTransport());
        var handled = new Handled();
        server.CommandHandler = handled.Record;
        await server.StartAsync(cts.Token);
        await using var client = new IpcClient(name, new NamedPipeClientTransport());
        await client.ConnectAsync(cts.Token);
        await WaitUntilAsync(() => server.ClientCount == 1);
        await using IAsyncEnumerator<IpcSnapshot?> snapshots =
            client.ReadSnapshotsAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        Task<bool> next = snapshots.MoveNextAsync().AsTask();

        await client.SendCommandAsync(new IpcCommand(IpcCommand.PauseSnapshots), cts.Token);
        await client.SendCommandAsync(new IpcCommand(IpcCommand.Reload), cts.Token);
        await WaitUntilAsync(() => handled.Count(IpcCommand.Reload) == 1);
        await server.BroadcastAsync(Tick(1));
        await server.BroadcastAsync(Tick(2));
        await Task.Delay(200);
        Assert.False(next.IsCompleted);

        await client.SendCommandAsync(new IpcCommand(IpcCommand.ResumeSnapshots), cts.Token);
        await client.SendCommandAsync(new IpcCommand(IpcCommand.Reload), cts.Token);
        await WaitUntilAsync(() => handled.Count(IpcCommand.Reload) == 2);

        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, snapshots.Current!.HottestTempC); // the last tick, without a broadcast after the resume
    }

    [Fact]
    public async Task Resume_BeforeTheFirstBroadcast_SendsNothing_AndKeepsTheConnection()
    {
        await using var rig = await Rig.StartAsync(1);
        DuplexClientStream client = rig.Clients[0];

        client.Send(new IpcCommand(IpcCommand.PauseSnapshots));
        client.Send(new IpcCommand(IpcCommand.ResumeSnapshots));
        await rig.SyncAsync(client);
        await rig.Server.BroadcastAsync(Tick(1));
        await client.WaitForAsync(1);

        Assert.Equal([1.0], Ticks(client));
        Assert.Equal(1, rig.Server.ClientCount);
        Assert.True(rig.Server.HasWatchingClients);
    }

    [Fact]
    public async Task Resume_BringsAConfigChangedMeanwhile_OnlyThen_AndEveryMissedLogRecordOnce()
    {
        await using var rig = await Rig.StartAsync(1);
        DuplexClientStream client = rig.Clients[0];
        client.Send(new IpcCommand(IpcCommand.ConfigOnChange));
        client.Send(new IpcCommand(IpcCommand.LogStream));
        await rig.SyncAsync(client);
        await rig.Server.BroadcastAsync(Tick(1, ConfigA, 1, Seqs(2)));
        await client.WaitForAsync(1);

        client.Send(new IpcCommand(IpcCommand.PauseSnapshots));
        await rig.SyncAsync(client);
        await rig.Server.BroadcastAsync(Tick(2, ConfigA, 1, Seqs(3)));
        await rig.Server.BroadcastAsync(Tick(3, ConfigB, 2, Seqs(4)));
        client.Send(new IpcCommand(IpcCommand.ResumeSnapshots));
        await client.WaitForAsync(2);
        await rig.Server.BroadcastAsync(Tick(4, ConfigB, 2, Seqs(4)));
        await client.WaitForAsync(3);

        client.Send(new IpcCommand(IpcCommand.PauseSnapshots));
        await rig.SyncAsync(client);
        await rig.Server.BroadcastAsync(Tick(5, ConfigB, 2, Seqs(5)));
        client.Send(new IpcCommand(IpcCommand.ResumeSnapshots));
        await client.WaitForAsync(4);

        List<IpcSnapshot> received = client.Received;
        Assert.Equal([1.0, 3, 4, 5], received.Select(s => s.HottestTempC));
        Assert.Equal("Rear", Assert.Single(received[1].Config!.Fans).Name); // changed during the pause
        Assert.Null(received[2].Config);
        Assert.Null(received[3].Config);                                  // unchanged during the pause
        Assert.Equal([1L, 2, 3, 4, 5], received.SelectMany(s => s.Log!).Select(r => r.Seq));
        Assert.Empty(received[2].Log!);
    }

    [Fact]
    public async Task PauseAndResume_RacingTheBroadcasts_DeliverEveryTickInOrder_AndEveryRecordOnce()
    {
        await using var rig = await Rig.StartAsync(1);
        DuplexClientStream client = rig.Clients[0];
        client.Send(new IpcCommand(IpcCommand.ConfigOnChange));
        client.Send(new IpcCommand(IpcCommand.LogStream));
        await rig.SyncAsync(client);

        // The connection's reader handles each pause and resume while the next broadcasts run.
        var random = new Random(1234);
        const int ticks = 300;
        for (int i = 1; i <= ticks; i++)
        {
            switch (random.Next(4))
            {
                case 1:
                    client.Send(new IpcCommand(IpcCommand.PauseSnapshots));
                    break;
                case 2:
                    client.Send(new IpcCommand(IpcCommand.ResumeSnapshots));
                    break;
                case 3:
                    client.Send(new IpcCommand(IpcCommand.PauseSnapshots));
                    client.Send(new IpcCommand(IpcCommand.ResumeSnapshots));
                    break;
            }
            int before = client.Received.Count;
            await rig.Server.BroadcastAsync(Tick(i, i / 20 % 2 == 0 ? ConfigA : ConfigB, i / 20, Seqs(i)));
            // Paced on the client's drain, so the outbox never fills: wait for the write - none comes while paused.
            await WaitUntilAsync(() => client.Received.Count > before || !rig.Server.HasWatchingClients);
        }
        client.Send(new IpcCommand(IpcCommand.ResumeSnapshots));
        await rig.SyncAsync(client);
        await rig.Server.BroadcastAsync(Tick(ticks + 1, ConfigA, 1000, Seqs(ticks + 1)));
        await WaitUntilAsync(() => client.Received.LastOrDefault()?.HottestTempC == ticks + 1);

        List<IpcSnapshot> received = client.Received;
        double[] order = received.Select(s => s.HottestTempC).ToArray();
        Assert.True(order.Length < ticks, "no tick was held back by a pause");
        Assert.Equal(order.Order(), order);
        Assert.Equal(order.Length, order.Distinct().Count());
        long[] seqs = received.SelectMany(s => s.Log!).Select(r => r.Seq).ToArray();
        Assert.Equal(Seqs(ticks + 1), seqs); // each record once, none missing
        long? revision = null;
        foreach (IpcSnapshot s in received)
        {
            // Without a config, a snapshot belongs to the revision the client got last - as IpcClient fills it in.
            if (s.Config is null)
                Assert.Equal(revision, s.ConfigRevision);
            revision = s.ConfigRevision;
        }
        Assert.Equal(1, rig.Server.ClientCount);
        Assert.DoesNotContain(rig.Log.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task AGateHeldFromOutside_SkipsThatClient_WithoutWaiting_AndIsFreeAfterwards()
    {
        await using var rig = await Rig.StartAsync(2);
        DuplexClientStream held = rig.Clients[0], other = rig.Clients[1];
        object gate = rig.Server.ClientGate(1);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() => // Monitor is re-entrant: held on this thread, the test thread cannot take it
        {
            lock (gate)
            {
                entered.Set();
                release.Wait();
            }
        })
        { IsBackground = true };
        holder.Start();
        Assert.True(entered.Wait(Timeout));

        Task broadcast = Task.Run(() => rig.Server.BroadcastAsync(Tick(1)));
        bool returned = await Task.WhenAny(broadcast, Task.Delay(TimeSpan.FromSeconds(5))) == broadcast;
        try
        {
            Assert.True(returned, "the broadcast waited on the held gate");
            await other.WaitForAsync(1);
        }
        finally
        {
            release.Set();
        }
        Assert.True(holder.Join(Timeout));

        Assert.True(Monitor.TryEnter(gate));
        Monitor.Exit(gate);
        await rig.Server.BroadcastAsync(Tick(2));
        await held.WaitForAsync(1);
        await other.WaitForAsync(2);
        Assert.Equal([2.0], Ticks(held)); // skipped for the tick its gate was held, served again from the next
        Assert.Equal([1.0, 2], Ticks(other));
    }

    [Fact]
    public async Task AResumeThatThrows_KeepsTheReader_AndTheConnectionStreamsAgain()
    {
        await using var rig = await Rig.StartAsync(1);
        DuplexClientStream client = rig.Clients[0];
        client.Send(new IpcCommand(IpcCommand.LogStream));
        client.Send(new IpcCommand(IpcCommand.PauseSnapshots));
        await rig.SyncAsync(client);
        var broken = new IpcSnapshot(DaemonStatus.Active, false, 1, [], [], Log: [Record(1), null!]);
        await rig.Server.BroadcastAsync(broken); // skipped while paused, kept for the resume

        client.Send(new IpcCommand(IpcCommand.ResumeSnapshots));
        await rig.SyncAsync(client);
        await rig.Server.BroadcastAsync(Tick(2, log: Seqs(2)));
        await client.WaitForAsync(1);

        Assert.Equal([2.0], Ticks(client));
        Assert.Equal(1, rig.Server.ClientCount);
        Assert.Contains(rig.Log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Resuming"));
    }

    [Fact]
    public async Task APausedClientWithAFullOutbox_IsNotDropped_AHungWatchingOneIs()
    {
        var paused = new DuplexClientStream(blockWrites: true);
        var hung = new DuplexClientStream(blockWrites: true);
        await using var rig = await Rig.StartAsync(paused, hung);
        for (int i = 1; i <= 4; i++) // fills the outbox, or leaves one in a write that never ends
            await rig.Server.BroadcastAsync(Tick(i));

        paused.Send(new IpcCommand(IpcCommand.PauseSnapshots));
        await rig.SyncAsync(paused);
        for (int i = 5; i <= 10; i++)
            await rig.Server.BroadcastAsync(Tick(i));
        await WaitUntilAsync(() => hung.Disposed);

        Assert.False(paused.Disposed);
        Assert.Equal(1, rig.Server.ClientCount);
        Assert.False(rig.Server.HasWatchingClients);
    }

    [Fact]
    public async Task APausedClientWhosePeerCloses_IsRemoved()
    {
        await using var rig = await Rig.StartAsync(1);
        DuplexClientStream client = rig.Clients[0];
        client.Send(new IpcCommand(IpcCommand.PauseSnapshots));
        await rig.SyncAsync(client);

        client.HangUp();

        // Remove takes the client off the list before it closes the stream.
        await WaitUntilAsync(() => rig.Server.ClientCount == 0 && client.Disposed);
    }

    [Fact]
    public async Task PauseAndResume_AreProtocol_NeitherHandledNorAudited_AndTheCountsFollowThem()
    {
        await using var rig = await Rig.StartAsync(0);
        Assert.False(rig.Server.HasWatchingClients); // nobody there: nobody watches
        Assert.Equal(0, rig.Server.ClientCount);
        Assert.False(rig.Server.HasLogStreamClients);

        var gui = new DuplexClientStream();
        await rig.ConnectAsync(gui);
        gui.Send(new IpcCommand(IpcCommand.LogStream));
        gui.Send(new IpcCommand(IpcCommand.PauseSnapshots));
        await rig.SyncAsync(gui);
        Assert.Equal(1, rig.Server.ClientCount);
        Assert.False(rig.Server.HasWatchingClients);
        Assert.True(rig.Server.HasLogStreamClients); // its resume brings the records it missed

        var monitor = new DuplexClientStream();
        await rig.ConnectAsync(monitor);
        Assert.Equal(2, rig.Server.ClientCount);
        Assert.True(rig.Server.HasWatchingClients);

        gui.Send(new IpcCommand(IpcCommand.ResumeSnapshots));
        await rig.SyncAsync(gui);
        Assert.Equal([IpcCommand.Reload, IpcCommand.Reload], rig.Handled.Commands);
        Assert.DoesNotContain(rig.Log.Entries, e => e.Level >= LogLevel.Information
            && (e.Message.Contains(IpcCommand.PauseSnapshots) || e.Message.Contains(IpcCommand.ResumeSnapshots)));
    }

    [Theory]
    [InlineData(IpcCommand.PauseSnapshots)]
    [InlineData(IpcCommand.ResumeSnapshots)]
    public void TheCommandNames_RoundTrip(string name)
    {
        byte[] line = IpcJson.SerializeLine(new IpcCommand(name));

        IpcCommand? read = JsonSerializer.Deserialize<IpcCommand>(line.AsSpan(0, line.Length - 1), IpcJson.Options);

        Assert.Equal(new IpcCommand(name), read);
        Assert.Contains($"\"command\":\"{name}\"", System.Text.Encoding.UTF8.GetString(line));
    }

    [Fact]
    public async Task APausedConnection_TakesNoFanOverByHand_ButMayHandOneBack()
    {
        await using var rig = await Rig.StartAsync(1);
        DuplexClientStream client = rig.Clients[0];

        client.Send(new IpcCommand(IpcCommand.PauseSnapshots));
        client.Send(new IpcCommand(IpcCommand.SetManualPwm, Target: "fan", Value: 0));
        client.Send(new IpcCommand(IpcCommand.SetFanAuto, Target: "fan"));
        client.Send(new IpcCommand(IpcCommand.ResumeSnapshots));
        client.Send(new IpcCommand(IpcCommand.SetManualPwm, Target: "fan", Value: 100));
        await rig.SyncAsync(client);

        Assert.Equal([IpcCommand.SetFanAuto, IpcCommand.SetManualPwm, IpcCommand.Reload], rig.Handled.Commands);
        // The dropped one is not named as the connection that took a fan over: the next one is.
        Assert.Single(rig.Log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("setManualPwm"));
    }

    private static Task WaitUntilAsync(Func<bool> condition) => ServerRigWait.UntilAsync(condition);
}
