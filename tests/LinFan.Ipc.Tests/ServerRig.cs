// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using LinFan.Ipc.Messages;
using LinFan.Ipc.Transport;

namespace LinFan.Ipc.Tests;

/// <summary>Waits for a condition the server reaches on its own threads.</summary>
internal static class ServerRigWait
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public static async Task UntilAsync(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > Timeout)
                throw new TimeoutException("condition not reached");
            await Task.Delay(5);
        }
    }
}

/// <summary>A server on a transport the test feeds connections to, with its log and the commands it handed
/// on.</summary>
internal sealed class Rig : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(60));
    private readonly ManualServerTransport _transport = new();

    private Rig(TimeSpan? serviceLogInterval) =>
        // A long write timeout: a stalled client must be dropped for its full outbox here, not for a slow write.
        Server = new IpcServer("test-rig", _transport, Log, maxCommandBytes: 64 * 1024,
            writeTimeout: TimeSpan.FromSeconds(60), serviceLogInterval: serviceLogInterval)
        { CommandHandler = Handled.Record };

    public IpcServer Server { get; }
    public CapturingLogger Log { get; } = new();
    public Handled Handled { get; } = new();
    public List<DuplexClientStream> Clients { get; } = new();

    /// <param name="serviceLogInterval">The server's <c>ServiceLogInterval</c>; <c>null</c>: its default.</param>
    public static Task<Rig> StartAsync(int clients, TimeSpan? serviceLogInterval = null) =>
        StartAsync(serviceLogInterval, Enumerable.Range(0, clients).Select(_ => new DuplexClientStream()).ToArray());

    public static Task<Rig> StartAsync(params DuplexClientStream[] clients) => StartAsync(null, clients);

    private static async Task<Rig> StartAsync(TimeSpan? serviceLogInterval, DuplexClientStream[] clients)
    {
        var rig = new Rig(serviceLogInterval);
        await rig.Server.StartAsync(rig._cts.Token);
        foreach (DuplexClientStream client in clients)
            await rig.ConnectAsync(client);
        return rig;
    }

    /// <summary>Connects <paramref name="client"/> and waits until the server serves it.</summary>
    public async Task ConnectAsync(DuplexClientStream client)
    {
        int count = Server.ClientCount;
        Clients.Add(client);
        _transport.Connect(client);
        await ServerRigWait.UntilAsync(() => Server.ClientCount > count);
    }

    /// <summary>Returns once the server has handled everything <paramref name="client"/> sent so far.</summary>
    public async Task SyncAsync(DuplexClientStream client)
    {
        int before = Handled.Count(IpcCommand.Reload);
        client.Send(new IpcCommand(IpcCommand.Reload));
        await ServerRigWait.UntilAsync(() => Handled.Count(IpcCommand.Reload) > before);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await Server.DisposeAsync();
        _cts.Dispose();
    }
}

/// <summary>The commands the server handed on to the daemon, in order.</summary>
internal sealed class Handled
{
    private readonly List<string> _commands = new();

    public List<string> Commands
    {
        get
        {
            lock (_commands) return _commands.ToList();
        }
    }

    public void Record(IpcCommand command)
    {
        lock (_commands)
            _commands.Add(command.Command);
    }

    public int Count(string command)
    {
        lock (_commands) return _commands.Count(c => c == command);
    }
}

/// <summary>Hands out the connections the test makes, one per accept.</summary>
internal sealed class ManualServerTransport : IIpcServerTransport
{
    private readonly Channel<Stream> _pending = Channel.CreateUnbounded<Stream>();

    public void Connect(Stream stream) => _pending.Writer.TryWrite(stream);

    public void Listen(string endpoint) { }

    public async Task<Stream> AcceptAsync(CancellationToken ct) => await _pending.Reader.ReadAsync(ct);

    public void Dispose() { }
}

/// <summary>
/// A client connection both ways: <see cref="Send"/> feeds the server command lines, and every snapshot the server
/// writes is kept (<see cref="Received"/>). With <c>blockWrites</c> it takes no data, like a peer that stopped
/// reading; a pending write ends only when the stream is disposed.
/// </summary>
internal sealed class DuplexClientStream(bool blockWrites = false) : Stream
{
    private readonly Channel<byte[]> _commands = Channel.CreateUnbounded<byte[]>();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<IpcSnapshot> _received = new();
    private byte[]? _line;
    private int _offset;

    public bool Disposed => _closed.Task.IsCompleted;

    public List<IpcSnapshot> Received
    {
        get
        {
            lock (_received) return _received.ToList();
        }
    }

    public void Send(IpcCommand command) => _commands.Writer.TryWrite(IpcJson.SerializeLine(command));

    /// <summary>The peer closes its end: the server reads the end of the stream.</summary>
    public void HangUp() => _commands.Writer.TryComplete();

    public Task WaitForAsync(int count) => ServerRigWait.UntilAsync(() => Received.Count >= count);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_line is null || _offset == _line.Length)
        {
            if (!await _commands.Reader.WaitToReadAsync(ct) || !_commands.Reader.TryRead(out _line))
                return 0;
            _offset = 0;
        }
        int n = Math.Min(buffer.Length, _line.Length - _offset);
        _line.AsMemory(_offset, n).CopyTo(buffer);
        _offset += n;
        return n;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        if (blockWrites)
        {
            await _closed.Task;
            throw new ObjectDisposedException(nameof(DuplexClientStream));
        }
        // The server writes one whole line per snapshot.
        IpcSnapshot snapshot = JsonSerializer.Deserialize<IpcSnapshot>(buffer.Span[..^1], IpcJson.Options)!;
        lock (_received)
            _received.Add(snapshot);
    }

    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

    protected override void Dispose(bool disposing)
    {
        _closed.TrySetResult();
        _commands.Writer.TryComplete();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
