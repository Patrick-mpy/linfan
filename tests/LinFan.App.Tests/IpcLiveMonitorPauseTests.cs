// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using LinFan.App.Services;
using LinFan.Ipc;
using LinFan.Ipc.Messages;

namespace LinFan.App.Tests;

/// <summary>
/// The tray pause on the wire (<see cref="IpcLiveMonitor.SetPausedAsync"/>): the service is told only what the window
/// wants now, only once a connection streams, again after every reconnect, never a resume for a connection that was not
/// paused, and nothing after dispose. A resume completes once <see cref="IpcLiveMonitor.Read"/> is current again.
/// </summary>
public sealed class IpcLiveMonitorPauseTests : IAsyncDisposable
{
    private readonly List<IpcLiveMonitor> _monitors = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"linfan-monpause-{Guid.NewGuid():N}");

    public async ValueTask DisposeAsync()
    {
        foreach (IpcLiveMonitor monitor in _monitors)
            await monitor.DisposeAsync();
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    /// <summary>One connection: its snapshots come from <see cref="Snapshots"/>, completing it ends the connection.</summary>
    private sealed class ScriptedClient(Task? connected = null) : IIpcClient
    {
        private readonly List<string> _sent = new();

        public Channel<IpcSnapshot?> Snapshots { get; } = Channel.CreateUnbounded<IpcSnapshot?>();

        private int _sendsStarted;

        /// <summary>A send waits for it - the window can change its mind while a command is on its way.</summary>
        public Task SendGate { get; set; } = Task.CompletedTask;

        public int SendsStarted => Volatile.Read(ref _sendsStarted);

        public string? ConnectedPath => null;

        public List<string> Sent
        {
            get
            {
                lock (_sent) return _sent.ToList();
            }
        }

        /// <summary>The pause commands sent, in order.</summary>
        public List<string> PauseCommands =>
            Sent.Where(c => c is IpcCommand.PauseSnapshots or IpcCommand.ResumeSnapshots).ToList();

        public Task ConnectAsync(CancellationToken ct = default) => (connected ?? Task.CompletedTask).WaitAsync(ct);

        public async IAsyncEnumerable<IpcSnapshot?> ReadSnapshotsAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (IpcSnapshot? snapshot in Snapshots.Reader.ReadAllAsync(ct))
                yield return snapshot;
        }

        public async Task SendCommandAsync(IpcCommand command, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _sendsStarted);
            await SendGate.WaitAsync(ct);
            lock (_sent)
                _sent.Add(command.Command);
        }

        public void Send(string version, params long[] log) =>
            Snapshots.Writer.TryWrite(new IpcSnapshot(DaemonStatus.Active, false, 40, [], [], DaemonVersion: version,
                Log: log.Select(seq => new IpcLogRecord(seq, DateTimeOffset.UnixEpoch.AddSeconds(seq), "Information", "Loop", $"r{seq}")).ToList()));

        public void End() => Snapshots.Writer.TryComplete();

        public bool Ended => Snapshots.Reader.Completion.IsCompleted;

        /// <summary>Like a real client: disposing it ends its connection.</summary>
        public ValueTask DisposeAsync()
        {
            End();
            return ValueTask.CompletedTask;
        }
    }

    private IpcLiveMonitor Monitor(IIpcClient[] clients, LogBook? book = null, TimeSpan? retryDelay = null,
        TimeSpan? resumeTimeout = null)
    {
        var queue = new ConcurrentQueue<IIpcClient>(clients);
        IIpcClient last = clients[^1];
        var monitor = new IpcLiveMonitor(() => queue.TryDequeue(out IIpcClient? next) ? next : last,
            retryDelay ?? TimeSpan.FromHours(1), new GuiErrorLog(Path.Combine(_dir, "gui.log")), book ?? new LogBook(),
            resumeTimeout);
        _monitors.Add(monitor);
        return monitor;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "condition not reached");
            await Task.Delay(5);
        }
    }

    /// <summary>Long enough for a command that would go out to have gone out.</summary>
    private static Task Settle() => Task.Delay(150);

    [Fact]
    public async Task ThePause_WaitsForTheConnectionsFirstSnapshot()
    {
        var client = new ScriptedClient();
        IpcLiveMonitor monitor = Monitor([client]);
        await WaitUntilAsync(() => client.Sent.Contains(IpcCommand.LogStream));

        await monitor.SetPausedAsync(true);
        await Settle();
        Assert.Empty(client.PauseCommands);

        client.Send("1");
        await WaitUntilAsync(() => client.PauseCommands.Count == 1);
        await Settle();
        Assert.Equal([IpcCommand.PauseSnapshots], client.PauseCommands);
    }

    [Fact]
    public async Task APauseWantedBeforeTheConnection_FollowsItsFirstSnapshot()
    {
        // A start in the tray: the window is hidden before the service is reached.
        var connect = new TaskCompletionSource();
        var client = new ScriptedClient(connect.Task);
        IpcLiveMonitor monitor = Monitor([client]);
        await monitor.SetPausedAsync(true);

        connect.SetResult();
        await WaitUntilAsync(() => client.Sent.Contains(IpcCommand.LogStream));
        await Settle();
        Assert.Empty(client.PauseCommands);
        client.Send("1");

        await WaitUntilAsync(() => client.PauseCommands.Count == 1);
        Assert.Equal(IpcCommand.PauseSnapshots, client.PauseCommands[0]);
    }

    [Fact]
    public async Task AReconnectWhileHidden_PausesTheNewConnection_AndResumesOnlyThat()
    {
        var first = new ScriptedClient();
        var second = new ScriptedClient();
        IpcLiveMonitor monitor = Monitor([first, second], retryDelay: TimeSpan.FromMilliseconds(10));
        first.Send("1");
        await WaitUntilAsync(() => monitor.Read().Connected);
        await monitor.SetPausedAsync(true);
        await WaitUntilAsync(() => first.PauseCommands.Count == 1);

        first.End();
        await WaitUntilAsync(() => second.Sent.Contains(IpcCommand.LogStream));
        second.Send("2");
        await WaitUntilAsync(() => second.PauseCommands.Count == 1);
        Task resumed = monitor.SetPausedAsync(false);
        await WaitUntilAsync(() => second.PauseCommands.Count == 2);
        second.Send("3");
        await resumed.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal([IpcCommand.PauseSnapshots], first.PauseCommands);
        Assert.Equal([IpcCommand.PauseSnapshots, IpcCommand.ResumeSnapshots], second.PauseCommands);
    }

    [Fact]
    public async Task NoResume_GoesToAConnectionThatWasNotPaused()
    {
        var first = new ScriptedClient();
        var second = new ScriptedClient();
        IpcLiveMonitor monitor = Monitor([first, second], retryDelay: TimeSpan.FromMilliseconds(10));
        first.Send("1");
        await WaitUntilAsync(() => monitor.Read().Connected);
        Assert.True(monitor.SetPausedAsync(false).IsCompleted); // the first show: never paused
        await monitor.SetPausedAsync(true);
        await WaitUntilAsync(() => first.PauseCommands.Count == 1);

        first.End(); // gone while hidden; the new connection is shown before its first snapshot
        await WaitUntilAsync(() => second.Sent.Contains(IpcCommand.LogStream));
        await monitor.SetPausedAsync(false).WaitAsync(TimeSpan.FromSeconds(10));
        second.Send("2");
        await WaitUntilAsync(() => monitor.Read().DaemonVersion == "2");
        await Settle();

        Assert.Equal([IpcCommand.PauseSnapshots], first.PauseCommands);
        Assert.Empty(second.PauseCommands);
    }

    [Fact]
    public async Task AQuickHideAndShow_EndsWithResumeOnTheWire()
    {
        var client = new ScriptedClient();
        IpcLiveMonitor monitor = Monitor([client]);
        client.Send("1");
        await WaitUntilAsync(() => monitor.Read().Connected);
        var gate = new TaskCompletionSource();
        client.SendGate = gate.Task;
        int started = client.SendsStarted;

        _ = monitor.SetPausedAsync(true);
        await WaitUntilAsync(() => client.SendsStarted > started); // the pause is on its way when the window comes back
        Task resumed = monitor.SetPausedAsync(false);
        _ = monitor.SetPausedAsync(true);
        resumed = monitor.SetPausedAsync(false);
        Assert.False(resumed.IsCompleted); // the pause may land: what Read holds may predate it
        gate.SetResult();
        await WaitUntilAsync(() => client.PauseCommands.Count == 2);
        client.Send("2");
        await resumed.WaitAsync(TimeSpan.FromSeconds(10));

        for (int i = 0; i < 20; i++)
        {
            _ = monitor.SetPausedAsync(true);
            resumed = monitor.SetPausedAsync(false);
        }
        await Settle();
        client.Send("3");
        await resumed.WaitAsync(TimeSpan.FromSeconds(10));
        await Settle();

        List<string> commands = client.PauseCommands;
        for (int i = 0; i < commands.Count; i++)
            Assert.Equal(i % 2 == 0 ? IpcCommand.PauseSnapshots : IpcCommand.ResumeSnapshots, commands[i]);
        Assert.Equal(IpcCommand.ResumeSnapshots, commands[^1]);
        Assert.Equal([IpcCommand.PauseSnapshots, IpcCommand.ResumeSnapshots], commands.Take(2));
    }

    [Fact]
    public async Task TheResume_CompletesWithTheNextSnapshot()
    {
        var client = new ScriptedClient();
        IpcLiveMonitor monitor = Monitor([client]);
        client.Send("1");
        await WaitUntilAsync(() => monitor.Read().Connected);
        await monitor.SetPausedAsync(true);
        await WaitUntilAsync(() => client.PauseCommands.Count == 1);

        Task resumed = monitor.SetPausedAsync(false);
        await WaitUntilAsync(() => client.PauseCommands.Count == 2);
        await Settle();
        Assert.False(resumed.IsCompleted); // what Read holds may predate the pause
        Assert.Equal("1", monitor.Read().DaemonVersion);

        client.Send("2");
        await resumed.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("2", monitor.Read().DaemonVersion);
    }

    [Fact]
    public async Task AResumeNoSnapshotAnswers_DropsTheConnection_AndTheNextOneStartsUnpaused()
    {
        // The service's loop hangs on a connection that looks open, or the resume never reached it.
        var first = new ScriptedClient();
        var second = new ScriptedClient();
        IpcLiveMonitor monitor = Monitor([first, second], retryDelay: TimeSpan.FromMilliseconds(10),
            resumeTimeout: TimeSpan.FromMilliseconds(200));
        first.Send("1");
        await WaitUntilAsync(() => monitor.Read().Connected);
        await monitor.SetPausedAsync(true);
        await WaitUntilAsync(() => first.PauseCommands.Count == 1);

        Task resumed = monitor.SetPausedAsync(false);
        await resumed.WaitAsync(TimeSpan.FromSeconds(10)); // the dropped connection reports itself lost

        second.Send("2");
        await WaitUntilAsync(() => monitor.Read().DaemonVersion == "2");
        await Settle();
        Assert.Empty(second.PauseCommands); // a new connection starts unpaused, and the window is shown
    }

    [Fact]
    public async Task AResumeLeftForTheTrayAgain_KeepsThePausedConnection()
    {
        var client = new ScriptedClient();
        IpcLiveMonitor monitor = Monitor([client], resumeTimeout: TimeSpan.FromMilliseconds(200));
        client.Send("1");
        await WaitUntilAsync(() => monitor.Read().Connected);
        await monitor.SetPausedAsync(true);
        await WaitUntilAsync(() => client.PauseCommands.Count == 1);

        _ = monitor.SetPausedAsync(false); // shown - and before any snapshot back in the tray
        await WaitUntilAsync(() => client.PauseCommands.Count == 2);
        await monitor.SetPausedAsync(true);
        await WaitUntilAsync(() => client.PauseCommands.Count == 3);
        await Task.Delay(600); // well past the resume's timeout

        Assert.False(client.Ended); // paused as wanted - nothing is missing
        Assert.True(monitor.Read().Connected);
    }

    [Fact]
    public async Task TheResume_CompletesAtOnce_WithoutAConnection()
    {
        var client = new RecordingIpcClient(reachable: false);
        IpcLiveMonitor monitor = Monitor([client]);
        await WaitUntilAsync(() => monitor.Read().Problem == ConnectionProblem.Unreachable);

        await monitor.SetPausedAsync(true);
        Assert.True(monitor.SetPausedAsync(false).IsCompleted);
    }

    [Fact]
    public async Task AfterDispose_NothingIsSent_AndAWaitingResumeEnds()
    {
        var client = new ScriptedClient();
        IpcLiveMonitor monitor = Monitor([client]);
        client.Send("1");
        await WaitUntilAsync(() => monitor.Read().Connected);
        await monitor.SetPausedAsync(true);
        await WaitUntilAsync(() => client.PauseCommands.Count == 1);
        Task resumed = monitor.SetPausedAsync(false);
        await WaitUntilAsync(() => client.PauseCommands.Count == 2);

        await monitor.DisposeAsync();
        await resumed.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(monitor.SetPausedAsync(true).IsCompleted);
        Assert.True(monitor.SetPausedAsync(false).IsCompleted);
        await Settle();

        Assert.Equal([IpcCommand.PauseSnapshots, IpcCommand.ResumeSnapshots], client.PauseCommands);
    }

    [Fact]
    public async Task AServiceThatKeepsStreaming_StillFillsTheBookAndRead()
    {
        // A service that predates the pause logs it as unknown and goes on sending.
        var client = new ScriptedClient();
        var book = new LogBook();
        IpcLiveMonitor monitor = Monitor([client], book);
        client.Send("1", 1, 2);
        await WaitUntilAsync(() => monitor.Read().Connected);
        await monitor.SetPausedAsync(true);
        await WaitUntilAsync(() => client.PauseCommands.Count == 1);

        client.Send("2", 3);
        client.Send("3", 4);
        await WaitUntilAsync(() => monitor.Read().DaemonVersion == "3");
        Task resumed = monitor.SetPausedAsync(false);
        client.Send("4");
        await resumed.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["r1", "r2", "r3", "r4"], ServiceRecords(book));
        Assert.Equal("4", monitor.Read().DaemonVersion);
    }

    [Fact]
    public async Task TheResumeSnapshotsBacklog_IsAdded_NotInPlaceOfTheRecordsBefore()
    {
        var client = new ScriptedClient();
        var book = new LogBook();
        IpcLiveMonitor monitor = Monitor([client], book);
        client.Send("1", 1, 2);
        await WaitUntilAsync(() => monitor.Read().Connected);
        await monitor.SetPausedAsync(true);
        await WaitUntilAsync(() => client.PauseCommands.Count == 1);

        Task resumed = monitor.SetPausedAsync(false);
        await WaitUntilAsync(() => client.PauseCommands.Count == 2);
        client.Send("2", 3, 4, 5); // what the service logged during the pause
        await resumed.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["r1", "r2", "r3", "r4", "r5"], ServiceRecords(book));
    }

    private static List<string> ServiceRecords(LogBook book) =>
        book.Entries().Where(e => e.FromService).Select(e => e.Message).ToList();
}
