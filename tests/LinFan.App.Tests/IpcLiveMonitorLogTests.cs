// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using LinFan.App.Services;
using LinFan.Ipc;
using LinFan.Ipc.Messages;

namespace LinFan.App.Tests;

/// <summary>
/// <see cref="IpcLiveMonitor"/> asks the service for its log and puts every snapshot's records into the
/// <see cref="LogBook"/> - also those of snapshots the GUI's poll never reads.
/// </summary>
public sealed class IpcLiveMonitorLogTests
{
    private sealed class StreamingClient : IIpcClient
    {
        public Channel<IpcSnapshot?> Snapshots { get; } = Channel.CreateUnbounded<IpcSnapshot?>();

        public List<string> Sent { get; } = new();

        public string? ConnectedPath => null;

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public async IAsyncEnumerable<IpcSnapshot?> ReadSnapshotsAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (IpcSnapshot? snapshot in Snapshots.Reader.ReadAllAsync(ct))
                yield return snapshot;
        }

        public Task SendCommandAsync(IpcCommand command, CancellationToken ct = default)
        {
            lock (Sent)
                Sent.Add(command.Command);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static IpcSnapshot WithLog(params (long Seq, string Level)[] records) =>
        new(DaemonStatus.Active, false, 40, [], [],
            Log: records.Select(r => new IpcLogRecord(r.Seq, DateTimeOffset.UnixEpoch.AddSeconds(r.Seq), r.Level, "Loop", $"r{r.Seq}")).ToList());

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "condition not reached");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task AServiceWithoutTheLiveLog_LeavesNoRecordsOfAnEarlierOne()
    {
        var client = new StreamingClient();
        var book = new LogBook();
        book.AddService([new LogEntry(DateTimeOffset.UnixEpoch, LogSeverity.Info, true, "Loop", "from the last service")]);
        string dir = Path.Combine(Path.GetTempPath(), $"linfan-monlog-{Guid.NewGuid():N}");
        await using var monitor = new IpcLiveMonitor(() => client, TimeSpan.FromHours(1),
            new GuiErrorLog(Path.Combine(dir, "gui.log")), book);

        await client.Snapshots.Writer.WriteAsync(new IpcSnapshot(DaemonStatus.Active, false, 40, [], []));
        await WaitUntilAsync(() => monitor.Read().Connected);

        Assert.DoesNotContain(book.Entries(), e => e.FromService);
        Assert.False(monitor.Read().ServiceLogStreams);
    }

    [Fact]
    public async Task EverySnapshotsRecords_ReachTheBook_AndTheConnectionIsNoted()
    {
        var client = new StreamingClient();
        var book = new LogBook();
        string dir = Path.Combine(Path.GetTempPath(), $"linfan-monlog-{Guid.NewGuid():N}");
        await using var monitor = new IpcLiveMonitor(() => client, TimeSpan.FromHours(1),
            new GuiErrorLog(Path.Combine(dir, "gui.log")), book);

        await client.Snapshots.Writer.WriteAsync(WithLog((1, "Information"), (2, "Warning")));
        await client.Snapshots.Writer.WriteAsync(WithLog((3, "Critical")));
        await client.Snapshots.Writer.WriteAsync(WithLog());
        await WaitUntilAsync(() => book.Entries().Count(e => e.FromService) == 3);

        Assert.Contains("logStream", client.Sent);
        Assert.Equal([LogSeverity.Info, LogSeverity.Warning, LogSeverity.Error],
            book.Entries().Where(e => e.FromService).Select(e => e.Level));
        Assert.Contains(book.Entries(), e => !e.FromService && e.Message == "Mit dem Dienst verbunden.");
        Assert.True(monitor.Read().ServiceLogStreams);
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
}
