// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using LinFan.App.Services;
using LinFan.Ipc;
using LinFan.Ipc.Messages;

namespace LinFan.App.Tests;

/// <summary>
/// <see cref="IpcLiveMonitor.RequestServiceLogAsync"/>: only a service that says it answers is asked; the answer comes
/// in one snapshot of the connection, which the read loop takes; no answer in time, a lost connection and an older
/// service each end the wait with their own outcome.
/// </summary>
public sealed class IpcLiveMonitorServiceLogTests
{
    private sealed class StreamingClient : IIpcClient
    {
        private readonly Channel<IpcSnapshot?> _snapshots = Channel.CreateUnbounded<IpcSnapshot?>();
        private readonly List<IpcCommand> _sent = new();

        public string? ConnectedPath => null;

        public void Push(IpcSnapshot? snapshot) => _snapshots.Writer.TryWrite(snapshot);

        public void HangUp() => _snapshots.Writer.TryComplete(new IOException("gone"));

        public List<string> ServiceLogRequests
        {
            get
            {
                lock (_sent)
                    return _sent.Where(c => c.Command == IpcCommand.ServiceLog).Select(c => c.RequestId!).ToList();
            }
        }

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public async IAsyncEnumerable<IpcSnapshot?> ReadSnapshotsAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (IpcSnapshot? snapshot in _snapshots.Reader.ReadAllAsync(ct))
                yield return snapshot;
        }

        public Task SendCommandAsync(IpcCommand command, CancellationToken ct = default)
        {
            lock (_sent)
                _sent.Add(command);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static IpcSnapshot Tick(IpcServiceLog? serviceLog = null, bool? serves = true) =>
        new(DaemonStatus.Active, false, 40, [], [], ServiceLog: serviceLog, ServesServiceLog: serves);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "condition not reached");
            await Task.Delay(10);
        }
    }

    private static async Task<(IpcLiveMonitor Monitor, StreamingClient Client)> ConnectedAsync(bool? serves = true,
        TimeSpan? timeout = null)
    {
        var client = new StreamingClient();
        string dir = Path.Combine(Path.GetTempPath(), $"linfan-monlog-{Guid.NewGuid():N}");
        var monitor = new IpcLiveMonitor(() => client, TimeSpan.FromHours(1), new GuiErrorLog(Path.Combine(dir, "gui.log")),
            new LogBook(), serviceLogTimeout: timeout ?? TimeSpan.FromSeconds(30));
        client.Push(Tick(serves: serves));
        await WaitUntilAsync(() => monitor.Read().Connected);
        return (monitor, client);
    }

    /// <summary>Starts a request and waits until it went out; returns it and its id.</summary>
    private static async Task<(Task<ServiceLogReading> Request, string Id)> RequestAsync(IpcLiveMonitor monitor,
        StreamingClient client)
    {
        int before = client.ServiceLogRequests.Count;
        Task<ServiceLogReading> request = monitor.RequestServiceLogAsync();
        await WaitUntilAsync(() => client.ServiceLogRequests.Count > before);
        return (request, client.ServiceLogRequests[^1]);
    }

    [Fact]
    public async Task TheAnswer_UnderTheRequestsId_IsTheText_EachLineMadeSafe()
    {
        var (monitor, client) = await ConnectedAsync();
        await using IpcLiveMonitor _ = monitor;

        var (request, id) = await RequestAsync(monitor, client);
        client.Push(Tick(new IpcServiceLog("someone-else", "not ours\n")));
        client.Push(Tick(new IpcServiceLog(id, "first\r\nsecond \u001b[31mred\u202e\nthird\n")));

        ServiceLogReading reading = await request.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ServiceLogOutcome.Received, reading.Outcome);
        Assert.Equal(["first", "second \\u001B[31mred\\u202E", "third"], reading.Text.Split(Environment.NewLine));
    }

    [Theory]
    [InlineData(IpcServiceLog.NoFileLog, ServiceLogOutcome.NoFileLog)]
    [InlineData(IpcServiceLog.Missing, ServiceLogOutcome.Missing)]
    [InlineData(IpcServiceLog.Unreadable, ServiceLogOutcome.Unreadable)]
    [InlineData("SomethingNewer", ServiceLogOutcome.Unknown)]
    public async Task AnAnswerWithoutText_NamesWhy(string problem, ServiceLogOutcome expected)
    {
        var (monitor, client) = await ConnectedAsync();
        await using IpcLiveMonitor _ = monitor;

        var (request, id) = await RequestAsync(monitor, client);
        client.Push(Tick(new IpcServiceLog(id, null, problem)));

        Assert.Equal(new ServiceLogReading(expected), await request.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task AServiceThatDoesNotSayItAnswers_IsNotAsked(bool? serves)
    {
        var (monitor, client) = await ConnectedAsync(serves);
        await using IpcLiveMonitor _ = monitor;

        Assert.Equal(ServiceLogReading.NotSupported, await monitor.RequestServiceLogAsync());
        Assert.Empty(client.ServiceLogRequests); // an older one would log it as an unknown command
    }

    [Fact]
    public async Task AServiceThatDoesNotAnswerInTime_EndsAsNoAnswer_AndTheNextRequestAsksAgain()
    {
        var (monitor, client) = await ConnectedAsync(timeout: TimeSpan.FromMilliseconds(200));
        await using IpcLiveMonitor _ = monitor;

        Assert.Equal(ServiceLogReading.NoAnswer, await monitor.RequestServiceLogAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(monitor.Read().Connected); // no answer is no lost connection

        Assert.Equal(ServiceLogReading.NoAnswer, await monitor.RequestServiceLogAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, client.ServiceLogRequests.Distinct().Count());
    }

    [Fact]
    public async Task ASecondCaller_SharesTheWait_AndAnAnswerIsUsedAgainForAWhile()
    {
        var (monitor, client) = await ConnectedAsync();
        await using IpcLiveMonitor _ = monitor;

        var (first, id) = await RequestAsync(monitor, client);
        Task<ServiceLogReading> second = monitor.RequestServiceLogAsync();
        client.Push(Tick(new IpcServiceLog(id, "the log\n")));

        ServiceLogReading reading = await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("the log", reading.Text);
        Assert.Same(reading, await second.WaitAsync(TimeSpan.FromSeconds(10)));
        // Right after it, the service would drop a request of this connection: the answer serves again.
        Assert.Same(reading, await monitor.RequestServiceLogAsync());
        Assert.Single(client.ServiceLogRequests);
    }

    [Fact]
    public async Task ALostConnection_EndsTheWait_AsNotConnected()
    {
        var (monitor, client) = await ConnectedAsync();
        await using IpcLiveMonitor _ = monitor;

        var (request, _) = await RequestAsync(monitor, client);
        client.HangUp();

        Assert.Equal(ServiceLogReading.NotConnected, await request.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task WithoutAConnection_ItSaysSoAtOnce()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"linfan-monlog-{Guid.NewGuid():N}");
        await using var monitor = new IpcLiveMonitor(() => new RecordingIpcClient(reachable: false), TimeSpan.FromHours(1),
            new GuiErrorLog(Path.Combine(dir, "gui.log")), new LogBook());
        await WaitUntilAsync(() => monitor.Read().Problem == ConnectionProblem.Unreachable);

        Assert.Equal(ServiceLogReading.NotConnected, await monitor.RequestServiceLogAsync());
    }
}
