// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Ipc.Messages;

namespace LinFan.Ipc;

/// <summary>
/// Abstraktion des IPC-Servers, damit <c>ControlLoopService</c> ohne Abhängigkeit auf die
/// konkrete Socket-Implementierung testbar ist.
/// </summary>
public interface IIpcServer : IAsyncDisposable
{
    /// <summary>Called for every command received (a config reload, for example).</summary>
    Action<IpcCommand>? CommandHandler { get; set; }

    /// <summary>Called on every change of the connections, with the current number of clients.</summary>
    Action<int>? ClientsChanged { get; set; }

    /// <summary>
    /// Reads the daemon's log file for <see cref="IpcCommand.ServiceLog"/> requests: its text without the IPC layer's
    /// records, or - without a text - why there is none (<see cref="IpcServiceLog.NoFileLog"/> and the others). Called
    /// on a thread of its own, never on a connection's reader or the control loop, one call at a time; the server
    /// builds each asking connection's answer from it. <c>null</c>: requests stay unanswered - a daemon sets it before
    /// it starts the server and reports it (<see cref="IpcSnapshot.ServesServiceLog"/>).
    /// </summary>
    Func<(string? Text, string? Problem)>? ServiceLogHandler { get; set; }

    /// <summary>
    /// Clients connected right now, paused ones included. Unlike <see cref="ClientsChanged"/>, whose calls from different
    /// connections can arrive out of order, this is the current count.
    /// </summary>
    int ClientCount { get; }

    /// <summary>
    /// Whether a connected client receives snapshots - one that is not paused (<see cref="IpcCommand.PauseSnapshots"/>).
    /// Without one, nobody watches the fans. <c>false</c> without clients; never throws, it is read in the control tick.
    /// </summary>
    bool HasWatchingClients { get; }

    /// <summary>
    /// Whether a connected client asked for the daemon's log (<see cref="IpcCommand.LogStream"/>) - without one, the
    /// snapshot need not carry it (<see cref="IpcSnapshot.Log"/>). A paused client counts: it gets the records it missed
    /// when it resumes.
    /// </summary>
    bool HasLogStreamClients { get; }

    /// <summary>Endpunkt, an dem gelauscht wird - Socket-Pfad bzw. Pipe-Name (für Logging).</summary>
    string Path { get; }

    /// <summary>Startet den Server und beginnt, Verbindungen zu akzeptieren.</summary>
    Task StartAsync(CancellationToken ct);

    /// <summary>
    /// Sends a snapshot to every connected client that is not paused. Runs on the control loop, so it must not wait on
    /// any client - a client that stops reading must never delay the over-temperature watchdog. One caller at a time:
    /// the snapshot it was given last is what a resuming client gets (on its reader thread, under that client's own
    /// lock). A client gets a given instance at most once - pass a new snapshot per tick.
    /// </summary>
    Task BroadcastAsync(IpcSnapshot snapshot);
}
