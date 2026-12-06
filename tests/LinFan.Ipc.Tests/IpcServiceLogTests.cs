// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LinFan.Ipc.Messages;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LinFan.Ipc.Tests;

/// <summary>
/// A connection asks for the daemon's log file (<see cref="IpcCommand.ServiceLog"/>): the server has it read off the
/// reader and the loop, once for every connection that asked meanwhile, and hands it to each asker alone in the next
/// snapshot queued for it - never to another connection, whatever payload they would otherwise share. A connection gets
/// one answer per interval, and a read that recent is sent again.
/// </summary>
public class IpcServiceLogTests
{
    private const string LogText = "2026-11-28 10:00:00.000 [INF] LinFan.Startup: up\n";

    private static IpcSnapshot Tick(int tick, long[]? log = null) =>
        new(DaemonStatus.Active, DryRun: false, tick, [], [],
            Log: log?.Select(seq => new IpcLogRecord(seq, DateTimeOffset.UnixEpoch, "Information", "Loop", $"r{seq}"))
                .ToList());

    /// <summary>A handler that counts its reads.</summary>
    private sealed class Reader
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public (string? Text, string? Problem) Read()
        {
            Interlocked.Increment(ref _reads);
            return (LogText, null);
        }
    }

    /// <summary>
    /// Ticks to <paramref name="clients"/> (all at the same count) until each of <paramref name="askers"/> has as many
    /// answers as wanted - the read ends on its own thread - then <paramref name="more"/> more.
    /// </summary>
    private static async Task TickUntilAnsweredAsync(Rig rig, int more, DuplexClientStream[] askers,
        DuplexClientStream[] clients, int answers = 1)
    {
        int ticks = clients[0].Received.Count, first = ticks;
        while (askers.Any(c => c.Received.Count(s => s.ServiceLog is not null) < answers))
        {
            Assert.True(ticks - first < 500, "no answer");
            await TickAsync(rig, ++ticks, clients);
        }
        for (int i = 0; i < more; i++)
            await TickAsync(rig, ++ticks, clients);
    }

    private static Task TickUntilAnsweredAsync(Rig rig, int more, params DuplexClientStream[] clients) =>
        TickUntilAnsweredAsync(rig, more, clients, clients);

    private static async Task TickAsync(Rig rig, int tick, DuplexClientStream[] clients)
    {
        await rig.Server.BroadcastAsync(Tick(tick, [1, 2, tick + 2]));
        foreach (DuplexClientStream client in clients)
            await client.WaitForAsync(tick);
    }

    private static IpcServiceLog Answer(DuplexClientStream client) =>
        Assert.Single(client.Received, s => s.ServiceLog is not null).ServiceLog!;

    [Fact]
    public async Task OnlyTheAsker_GetsTheAnswer_InOneSnapshot_UnderItsId()
    {
        await using var rig = await Rig.StartAsync(2);
        DuplexClientStream asker = rig.Clients[0], other = rig.Clients[1];
        var reader = new Reader();
        rig.Server.ServiceLogHandler = reader.Read;
        // Both at the same point of the live log: they would share one payload without the answer.
        asker.Send(new IpcCommand(IpcCommand.LogStream));
        other.Send(new IpcCommand(IpcCommand.LogStream));
        asker.Send(new IpcCommand(IpcCommand.ServiceLog, RequestId: "a1"));
        await rig.SyncAsync(asker);
        await rig.SyncAsync(other);

        await TickUntilAnsweredAsync(rig, 2, [asker], [asker, other]);

        Assert.Equal(new IpcServiceLog("a1", LogText), Answer(asker));
        Assert.All(other.Received, s => Assert.Null(s.ServiceLog));
        // The rest of each snapshot is what the other connection got.
        Assert.Equal(other.Received.Select(s => string.Join(",", s.Log!.Select(r => r.Seq))),
            asker.Received.Select(s => string.Join(",", s.Log!.Select(r => r.Seq))));
        Assert.Equal(1, reader.Reads);
        Assert.Single(rig.Log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("service log"));
        Assert.DoesNotContain(rig.Log.Entries, e => e.Message.Contains("a1")); // the id is the peer's text
        Assert.DoesNotContain(IpcCommand.ServiceLog, rig.Handled.Commands); // protocol, not for the daemon
    }

    [Fact]
    public async Task Askers_DuringARead_ShareIt_EachUnderItsOwnId()
    {
        await using var rig = await Rig.StartAsync(2);
        DuplexClientStream first = rig.Clients[0], second = rig.Clients[1];
        using var release = new ManualResetEventSlim();
        int reads = 0;
        rig.Server.ServiceLogHandler = () =>
        {
            Interlocked.Increment(ref reads);
            release.Wait(ServerRigWait.Timeout);
            return (LogText, null);
        };

        first.Send(new IpcCommand(IpcCommand.ServiceLog, RequestId: "one"));
        await ServerRigWait.UntilAsync(() => Volatile.Read(ref reads) == 1);
        second.Send(new IpcCommand(IpcCommand.ServiceLog, RequestId: "two"));
        await rig.SyncAsync(second);
        release.Set();
        await TickUntilAnsweredAsync(rig, 0, first, second);

        Assert.Equal("one", Answer(first).RequestId);
        Assert.Equal("two", Answer(second).RequestId);
        Assert.Equal(1, Volatile.Read(ref reads));
        // Audited once: when the read started, not per request.
        Assert.Single(rig.Log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("service log"));
    }

    [Fact]
    public async Task ARecentRead_IsSentAgain_AndAConnectionAskingAgainTooSoon_GetsNothing()
    {
        await using var rig = await Rig.StartAsync(2);
        DuplexClientStream first = rig.Clients[0], second = rig.Clients[1];
        var reader = new Reader();
        rig.Server.ServiceLogHandler = reader.Read;
        first.Send(new IpcCommand(IpcCommand.ServiceLog, RequestId: "one"));
        await rig.SyncAsync(first);
        await TickUntilAnsweredAsync(rig, 0, [first], [first, second]);

        // Right after the read: the other connection gets it again without a read; the first one asks too soon.
        second.Send(new IpcCommand(IpcCommand.ServiceLog, RequestId: "two"));
        first.Send(new IpcCommand(IpcCommand.ServiceLog, RequestId: "again"));
        await rig.SyncAsync(second);
        await rig.SyncAsync(first);
        await TickUntilAnsweredAsync(rig, 2, [second], [first, second]);

        Assert.Equal(new IpcServiceLog("two", LogText), Answer(second));
        Assert.Equal("one", Answer(first).RequestId); // still only the first answer
        Assert.Equal(1, reader.Reads);
        Assert.Single(rig.Log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("service log"));
    }

    [Fact]
    public async Task OnceTheIntervalIsOver_AConnectionIsAnsweredAgain_FromANewRead()
    {
        await using var rig = await Rig.StartAsync(1, serviceLogInterval: TimeSpan.FromMilliseconds(100));
        DuplexClientStream client = rig.Clients[0];
        var reader = new Reader();
        rig.Server.ServiceLogHandler = reader.Read;
        client.Send(new IpcCommand(IpcCommand.ServiceLog, RequestId: "one"));
        await rig.SyncAsync(client);
        await TickUntilAnsweredAsync(rig, 0, client);
        await Task.Delay(200);

        client.Send(new IpcCommand(IpcCommand.ServiceLog, RequestId: "two"));
        await rig.SyncAsync(client);
        await TickUntilAnsweredAsync(rig, 0, [client], [client], answers: 2);

        Assert.Equal(["one", "two"],
            client.Received.Where(s => s.ServiceLog is not null).Select(s => s.ServiceLog!.RequestId));
        Assert.Equal(2, reader.Reads);
    }

    [Fact]
    public async Task AReadThatThrows_IsAnsweredAsUnreadable_AndTheNextReadStillRuns()
    {
        await using var rig = await Rig.StartAsync(2);
        DuplexClientStream client = rig.Clients[0];
        rig.Server.ServiceLogHandler = () => throw new IOException("disk gone");

        client.Send(new IpcCommand(IpcCommand.ServiceLog, RequestId: "r"));
        await rig.SyncAsync(client);
        await TickUntilAnsweredAsync(rig, 0, [client], rig.Clients.ToArray());

        Assert.Equal(new IpcServiceLog("r", null, IpcServiceLog.Unreadable), Answer(client));
        Assert.Equal(2, rig.Server.ClientCount);
        Assert.Contains(rig.Log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("service log"));
    }

    public static TheoryData<string?> Malformed => new()
    {
        null, "", new string('x', IpcServer.MaxRequestIdChars + 1), "line\nbreak", "esc\u001b[31m", "bidi\u202e",
        "ümlaut",
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public async Task AMalformedId_IsNeitherReadNorAnswered(string? requestId)
    {
        await using var rig = await Rig.StartAsync(1);
        DuplexClientStream client = rig.Clients[0];
        var reader = new Reader();
        rig.Server.ServiceLogHandler = reader.Read;

        client.Send(new IpcCommand(IpcCommand.ServiceLog, RequestId: requestId));
        await rig.SyncAsync(client);
        for (int i = 1; i <= 3; i++)
            await TickAsync(rig, i, [client]);

        Assert.All(client.Received, s => Assert.Null(s.ServiceLog));
        Assert.Equal(0, reader.Reads);
    }

    [Fact]
    public async Task WithoutAReader_NothingIsAnswered()
    {
        await using var rig = await Rig.StartAsync(1);
        DuplexClientStream client = rig.Clients[0];

        client.Send(new IpcCommand(IpcCommand.ServiceLog, RequestId: "r"));
        await rig.SyncAsync(client);
        for (int i = 1; i <= 3; i++)
            await TickAsync(rig, i, [client]);

        Assert.All(client.Received, s => Assert.Null(s.ServiceLog));
    }

    [Fact]
    public async Task APausedAsker_GetsItWithTheResume()
    {
        await using var rig = await Rig.StartAsync(1);
        DuplexClientStream client = rig.Clients[0];
        var reader = new Reader();
        rig.Server.ServiceLogHandler = reader.Read;
        await rig.Server.BroadcastAsync(Tick(1));
        await client.WaitForAsync(1);
        client.Send(new IpcCommand(IpcCommand.PauseSnapshots));
        client.Send(new IpcCommand(IpcCommand.ServiceLog, RequestId: "p"));
        await rig.SyncAsync(client);
        await ServerRigWait.UntilAsync(() => reader.Reads == 1);
        await rig.Server.BroadcastAsync(Tick(2));
        Assert.Single(client.Received); // paused: the answer waits

        client.Send(new IpcCommand(IpcCommand.ResumeSnapshots));
        await client.WaitForAsync(2);
        await TickUntilAnsweredAsync(rig, 0, client);

        Assert.Equal(new IpcServiceLog("p", LogText), Answer(client));
    }

    [Fact]
    public void TheCommandTheAnswerAndTheCapability_RoundTrip()
    {
        var command = new IpcCommand(IpcCommand.ServiceLog, RequestId: "abc");
        byte[] commandLine = IpcJson.SerializeLine(command);
        Assert.Contains("\"command\":\"serviceLog\"", Encoding.UTF8.GetString(commandLine));
        Assert.Equal(command,
            JsonSerializer.Deserialize<IpcCommand>(commandLine.AsSpan(0, commandLine.Length - 1), IpcJson.Options));

        foreach (IpcSnapshot s in new IpcSnapshot[]
        {
            new(DaemonStatus.Active, false, 40, [], [], ServiceLog: new IpcServiceLog("abc", "line ü °C\n    at frame\n"),
                ServesServiceLog: true),
            new(DaemonStatus.Active, false, 40, [], [],
                ServiceLog: new IpcServiceLog("abc", null, IpcServiceLog.NoFileLog)),
            new(DaemonStatus.Active, false, 40, [], []),
        })
        {
            byte[] line = IpcJson.SerializeLine(s);
            IpcSnapshot read = JsonSerializer.Deserialize<IpcSnapshot>(line.AsSpan(0, line.Length - 1), IpcJson.Options)!;
            Assert.Equal(s.ServiceLog, read.ServiceLog);
            Assert.Equal(s.ServesServiceLog, read.ServesServiceLog);
        }
    }

    /// <summary>The snapshot as a GUI from before the service log knows it.</summary>
    private sealed record OlderSnapshot(DaemonStatus Status, bool DryRun, double HottestTempC,
        IReadOnlyList<IpcSensor> Sensors, IReadOnlyList<IpcFan> Fans);

    [Fact]
    public void AnOlderGui_ReadsASnapshotWithTheAnswer_AsBefore()
    {
        Assert.Equal(JsonUnmappedMemberHandling.Skip, IpcJson.Options.UnmappedMemberHandling);
        byte[] line = IpcJson.SerializeLine(new IpcSnapshot(DaemonStatus.Active, false, 42, [], [],
            ServiceLog: new IpcServiceLog("abc", "text\n"), ServesServiceLog: true));
        Assert.Contains("\"serviceLog\":{", Encoding.UTF8.GetString(line));

        OlderSnapshot? read = JsonSerializer.Deserialize<OlderSnapshot>(line.AsSpan(0, line.Length - 1), IpcJson.Options);

        Assert.Equal(42, read!.HottestTempC);
    }
}
