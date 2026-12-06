// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Ipc;
using LinFan.Ipc.Messages;

namespace LinFan.EndToEnd.Tests;

/// <summary>
/// A second, bare IPC connection to the daemon that only reads its snapshots - the daemon's word while the GUI's own
/// connection is paused (tray) or gone (closed). It counts as a watching client: the daemon does not drop manual control
/// on its own while it is connected, so whatever ends a manual value in a test must be the GUI's own command.
/// </summary>
internal sealed class DaemonObserver : IAsyncDisposable
{
    private readonly IpcClient _client;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _reading;
    private IpcSnapshot? _last;
    private int _count;

    private DaemonObserver(IpcClient client)
    {
        _client = client;
        _reading = Task.Run(ReadAsync);
    }

    /// <summary>The daemon's last snapshot on this connection; <c>null</c> before the first.</summary>
    public IpcSnapshot? Last => Volatile.Read(ref _last);

    /// <summary>How many snapshots have arrived - to wait for ticks after a point.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>The fan as the daemon's last snapshot on this connection reports it.</summary>
    public IpcFan? Fan(string fanId) => Last?.Fans.SingleOrDefault(f => f.Id == fanId);

    /// <summary>Connects to <paramref name="endpoint"/>, retrying while the daemon's server is still coming up.</summary>
    public static async Task<DaemonObserver> ConnectAsync(string endpoint, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        while (true)
        {
            var client = new IpcClient(endpoint);
            try
            {
                await client.ConnectAsync(deadline.Token);
                return new DaemonObserver(client);
            }
            catch (Exception) when (!deadline.IsCancellationRequested)
            {
                await client.DisposeAsync();
                await Task.Delay(20, deadline.Token);
            }
        }
    }

    private async Task ReadAsync()
    {
        try
        {
            await foreach (IpcSnapshot? snapshot in _client.ReadSnapshotsAsync(_cts.Token))
            {
                if (snapshot is null)
                    continue;
                Volatile.Write(ref _last, snapshot);
                Interlocked.Increment(ref _count);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // the daemon went away, or the stream closed under the read - the last snapshot stays
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        await _client.DisposeAsync();
        await _reading;
        _cts.Dispose();
    }
}
