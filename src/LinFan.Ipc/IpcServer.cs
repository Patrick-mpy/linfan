// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using LinFan.Ipc.Messages;
using LinFan.Ipc.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LinFan.Ipc;

/// <summary>
/// IPC server (runs in the privileged daemon). Listens at the endpoint through an <see cref="IIpcServerTransport"/>,
/// pushes <see cref="IpcSnapshot"/>s (NDJSON, one line per tick) to every connected client that is not paused and hands
/// incoming <see cref="IpcCommand"/>s to <see cref="CommandHandler"/>. The protocol layer is transport-neutral - the
/// transport decides between Unix socket and named pipe.
/// </summary>
public sealed class IpcServer : IIpcServer
{
    /// <summary>
    /// Obergrenze für eine einzelne eingehende NDJSON-Kommandozeile. Ein legitimes Kommando ist winzig;
    /// selbst eine komplette Config (SaveConfig/ReplaceConfig, Dutzende Lüfter/Kurven) bleibt weit darunter.
    /// Die Grenze verhindert, dass ein bösartiger oder defekter Client den privilegierten Prozess über eine
    /// endlose Zeile ohne Zeilenende zu unbegrenztem Speicherwachstum treibt (DoS).
    /// </summary>
    private const int MaxCommandBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Wartezeit, bevor eine fehlgeschlagene Verbindungsannahme wiederholt wird. Ohne sie würde ein
    /// <b>dauerhafter</b> Accept-Fehler (z. B. fehlendes Recht, eine weitere Pipe-Instanz anzulegen) die
    /// Schleife frei drehen lassen - im privilegierten Daemon eine Dauerlast, die nichts erreicht.
    /// </summary>
    private static readonly TimeSpan AcceptRetryDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Snapshots queued per client before it counts as stalled. Broadcasting runs on the daemon's control
    /// loop, so it must never wait on a client: a client that stops reading (stopped GUI, hostile peer)
    /// would otherwise freeze the loop and with it the over-temperature watchdog.
    /// </summary>
    private const int OutboxCapacity = 4;

    /// <summary>Upper bound for writing one snapshot to a client before it is dropped as stalled.</summary>
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Connections served at once. A GUI per logged-in user and a <c>monitor-ipc</c> or two stay far below it; without
    /// a bound, every connection may hold up to <see cref="MaxCommandBytes"/> of line buffer in the root daemon.
    /// </summary>
    private const int MaxClients = 16;

    /// <summary>
    /// A command line that has begun must end within this time. A peer that sends part of a line and then nothing
    /// would otherwise keep its buffer for as long as it stays connected; a whole config needs milliseconds locally.
    /// </summary>
    private static readonly TimeSpan PartialLineTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Line buffer a connection keeps between commands; a larger one, left by a whole config, is released.</summary>
    private const int RetainedLineBufferBytes = 64 * 1024;

    /// <summary>
    /// Longest request id a <see cref="IpcCommand.ServiceLog"/> answer carries back - the daemon's bound for every
    /// <see cref="IpcCommand.RequestId"/> (<c>ConfigLimits.MaxTextLength</c>; this project references no Core, a test
    /// keeps the two equal).
    /// </summary>
    internal const int MaxRequestIdChars = 256;

    /// <summary>
    /// A connection gets at most one <see cref="IpcCommand.ServiceLog"/> answer per this time, and a read this recent
    /// is sent again instead of reading anew: a group member asking over and over must not make the root daemon read
    /// and serialize megabytes each tick.
    /// </summary>
    private static readonly TimeSpan ServiceLogInterval = TimeSpan.FromSeconds(IpcCommand.ServiceLogIntervalSeconds);

    /// <summary>
    /// Commands logged with the connection that sent them: every member of the group has the same authority, so the
    /// log is the only way to tell who changed the config or started a device action. Frequent ones (manual PWM while a
    /// slider moves) stay out of it.
    /// </summary>
    private static readonly HashSet<string> AuditedCommands = new(StringComparer.Ordinal)
    {
        IpcCommand.SaveConfig, IpcCommand.ReplaceConfig, IpcCommand.ResetConfig, IpcCommand.Reload,
        IpcCommand.SetActiveProfile, IpcCommand.SetCurveEnabled, IpcCommand.SetFanTachometer,
        IpcCommand.AcceptHardware, IpcCommand.ForgetHardware,
        IpcCommand.StartCalibration, IpcCommand.Identify, IpcCommand.StartTachMapping, IpcCommand.AcknowledgePumpStop,
        IpcCommand.SetFailSafeTemp, IpcCommand.SetVerboseLog, IpcCommand.SetPlausibilityTrace,
    };

    private readonly string _path;
    private readonly IIpcServerTransport _transport;
    private readonly ILogger _log;
    private readonly int _maxCommandBytes;
    private readonly TimeSpan _acceptRetryDelay;
    private readonly TimeSpan _writeTimeout;
    private readonly int _maxClients;
    private readonly TimeSpan _partialLineTimeout;
    private readonly List<Client> _clients = new();
    // Lock order: a client's Gate, then _lock - whoever holds _lock never takes a gate.
    private readonly object _lock = new();
    private int _lastConnectionId;

    // The snapshot BroadcastAsync was given last, log included: what a resuming client gets at once.
    private IpcSnapshot? _last;

    // Guards each client's ServiceLogRequest and ServiceLogAcceptedAt, whether a read of the service log runs - one at
    // a time for all connections - and the last read's result. Lock order: this, then _lock; nothing else is taken
    // under it.
    private readonly object _serviceLogLock = new();
    private readonly TimeSpan _serviceLogInterval;
    private bool _serviceLogReading;
    private (long At, string? Text, string? Problem)? _lastServiceLog;

    /// <inheritdoc/>
    public Action<IpcCommand>? CommandHandler { get; set; }

    /// <inheritdoc/>
    public Action<int>? ClientsChanged { get; set; }

    /// <inheritdoc/>
    public Func<(string? Text, string? Problem)>? ServiceLogHandler { get; set; }

    /// <param name="path">Expliziter Endpunkt (v. a. Tests); ohne Angabe der OS-Default.</param>
    /// <param name="transport">Transport-Implementierung; ohne Angabe der OS-passende Default.</param>
    /// <param name="log">Logger für die Audit-/Fehler-Spur; ohne Angabe stiller <see cref="NullLogger"/>.</param>
    public IpcServer(string? path = null, IIpcServerTransport? transport = null, ILogger? log = null)
        : this(path, transport, log, MaxCommandBytes)
    {
    }

    /// <summary>
    /// Test-Seam: erlaubt eine kleinere Zeilen-Obergrenze, um den DoS-Guard ohne 8-MiB-Payload zu prüfen,
    /// und eine kürzere <see cref="AcceptRetryDelay"/>, damit der Backoff ohne echte Wartezeit prüfbar ist.
    /// </summary>
    internal IpcServer(string? path, IIpcServerTransport? transport, ILogger? log, int maxCommandBytes,
                       TimeSpan? acceptRetryDelay = null, TimeSpan? writeTimeout = null, int maxClients = MaxClients,
                       TimeSpan? partialLineTimeout = null, TimeSpan? serviceLogInterval = null)
    {
        _serviceLogInterval = serviceLogInterval ?? ServiceLogInterval;
        _path = path ?? IpcEndpoint.SocketPath;
        _log = log ?? NullLogger.Instance;
        _transport = transport ?? IpcTransportFactory.CreateServer(_log); // Logger für Zugriffskontrolle/Audit
        _maxCommandBytes = maxCommandBytes;
        _acceptRetryDelay = acceptRetryDelay ?? AcceptRetryDelay;
        _writeTimeout = writeTimeout ?? WriteTimeout;
        _maxClients = maxClients;
        _partialLineTimeout = partialLineTimeout ?? PartialLineTimeout;
    }

    public string Path => _path;

    public int ClientCount
    {
        get
        {
            lock (_lock) return _clients.Count;
        }
    }

    public bool HasWatchingClients
    {
        get
        {
            lock (_lock) return _clients.Exists(c => !c.Paused);
        }
    }

    public bool HasLogStreamClients
    {
        get
        {
            lock (_lock) return _clients.Exists(c => c.LogStream);
        }
    }

    /// <summary>Test seam: the gate of connection <paramref name="connectionId"/>, to hold it from outside.</summary>
    internal object ClientGate(int connectionId)
    {
        lock (_lock) return _clients.Single(c => c.Id == connectionId).Gate;
    }

    public Task StartAsync(CancellationToken ct)
    {
        _transport.Listen(_path, ct);
        _ = AcceptLoopAsync(ct);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Queues the snapshot for every connected client that is not paused and returns without waiting for any of them;
    /// each client's own writer drains its queue. A client whose queue is full is dropped as stalled. A paused client is
    /// skipped and keeps what it was sent so far; its resume queues the snapshot given here last (<see cref="Enqueue"/>).
    /// </summary>
    public Task BroadcastAsync(IpcSnapshot snapshot)
    {
        Volatile.Write(ref _last, snapshot); // first: a resume from now on queues this tick
        List<Client> targets;
        lock (_lock)
            targets = _clients.ToList();

        var payloads = new Dictionary<(bool Config, long LogAfter), byte[]>();
        foreach (Client client in targets)
        {
            // Never waits: a gate its reader holds right now (pause, resume) skips the client for this tick - a pause
            // wants none, a resume queues this tick once it lets go (SetPaused).
            if (client.Paused || !Monitor.TryEnter(client.Gate))
                continue;
            bool queued;
            try
            {
                queued = client.Paused || Enqueue(client, snapshot, payloads);
            }
            finally
            {
                Monitor.Exit(client.Gate);
            }
            if (!queued)
                DropStalled(client);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Queues <paramref name="snapshot"/> for <paramref name="client"/> unless it is queued already, cut to what the
    /// client asked for. Clients at the same point share one serialized payload from <paramref name="payloads"/>.
    /// <para>
    /// A client that asked for it (<see cref="IpcCommand.ConfigOnChange"/>) gets the config only when its
    /// <see cref="IpcSnapshot.ConfigRevision"/> differs from the one last queued for it; every other snapshot goes
    /// without. The whole config is serialized only for a client that needs it.
    /// </para>
    /// <para>
    /// <see cref="IpcSnapshot.Log"/> holds the records the daemon keeps: a client that asked for them
    /// (<see cref="IpcCommand.LogStream"/>) gets those past the last one queued for it, every other client none.
    /// </para>
    /// <para>
    /// A client with an answer to its <see cref="IpcCommand.ServiceLog"/> request waiting gets it with this snapshot,
    /// in a payload of its own - never from or into the shared ones, which would hand the log to other connections.
    /// </para>
    /// <para>
    /// The caller holds <c>client.Gate</c>, so this only compares, serializes and writes to the outbox. It returns
    /// <c>false</c> when the outbox took nothing; the caller handles that once it has let go of the gate.
    /// </para>
    /// </summary>
    private static bool Enqueue(Client client, IpcSnapshot snapshot, Dictionary<(bool Config, long LogAfter), byte[]> payloads)
    {
        if (ReferenceEquals(client.LastQueued, snapshot))
            return true; // this tick is on its way already
        bool alreadyHasIt = client.ConfigOnChange && snapshot.Config is not null
            && snapshot.ConfigRevision is { } revision && client.QueuedConfigRevision == revision;
        IReadOnlyList<IpcLogRecord>? log = snapshot.Log;
        bool streams = client.LogStream && log is not null;
        long logAfter = streams ? client.QueuedLogSeq : -1;
        IReadOnlyList<IpcLogRecord>? newRecords = streams ? RecordsAfter(log!, logAfter) : null;
        IpcServiceLog? serviceLog = Volatile.Read(ref client.PendingServiceLog);
        byte[]? payload;
        if (serviceLog is not null)
        {
            payload = IpcJson.SerializeLine(snapshot with
            {
                Config = alreadyHasIt ? null : snapshot.Config,
                Log = newRecords,
                ServiceLog = serviceLog,
            });
        }
        else if (!payloads.TryGetValue((!alreadyHasIt, logAfter), out payload))
        {
            payload = IpcJson.SerializeLine(snapshot with
            {
                Config = alreadyHasIt ? null : snapshot.Config,
                Log = newRecords,
            });
            payloads[(!alreadyHasIt, logAfter)] = payload;
        }

        if (!client.Outbox.Writer.TryWrite(payload))
            return false;
        if (serviceLog is not null)
            Interlocked.CompareExchange(ref client.PendingServiceLog, null, serviceLog); // a newer answer stays
        client.LastQueued = snapshot;
        client.QueuedConfigRevision = snapshot.ConfigRevision;
        if (newRecords is { Count: > 0 })
            client.QueuedLogSeq = newRecords[^1].Seq;
        return true;
    }

    /// <summary>A client whose outbox took nothing: gone already, or stalled and dropped. Never under its gate.</summary>
    private void DropStalled(Client client)
    {
        if (client.IsClosed)
            return; // disconnected in the meantime, not stalled

        _log.LogWarning("IPC: connection #{Id} stopped reading ({Capacity} snapshots pending) - dropped.",
            client.Id, OutboxCapacity);
        Remove(client);
    }

    /// <summary>
    /// <see cref="IpcCommand.PauseSnapshots"/> and <see cref="IpcCommand.ResumeSnapshots"/>, on the connection's reader. A
    /// resume of a paused client queues the last tick at once - with the config if it changed meanwhile and the log
    /// records the client has not had. A failure here costs the resume, never the reader.
    /// </summary>
    private void SetPaused(Client client, bool paused)
    {
        // Only this reader writes Paused. A command that changes nothing must not take the gate: a broadcast that finds
        // it held skips this client's tick, and nothing would queue it again.
        if (client.Paused == paused)
            return;
        try
        {
            bool queued = true;
            if (paused)
            {
                lock (client.Gate)
                    client.Paused = true;
            }
            else
            {
                // A broadcast that met the gate held skipped this client - having set _last first, so the tick it
                // skipped shows here once the gate is free again - otherwise the client would see nothing until the
                // next tick.
                IpcSnapshot? last;
                do
                {
                    lock (client.Gate)
                    {
                        // Before queuing: should that fail, the client streams again from the next tick instead of
                        // staying paused while its GUI believes it resumed.
                        client.Paused = false;
                        last = Volatile.Read(ref _last);
                        if (last is not null)
                            queued = Enqueue(client, last, new Dictionary<(bool Config, long LogAfter), byte[]>());
                    }
                }
                while (queued && !ReferenceEquals(Volatile.Read(ref _last), last));
            }
            if (!queued)
                DropStalled(client);
            _log.LogDebug("IPC: connection #{Id} {State} its snapshots.", client.Id, paused ? "paused" : "resumed");
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "IPC: {State} the snapshots of connection #{Id} failed.",
                paused ? "Pausing" : "Resuming", client.Id);
        }
    }

    /// <summary>
    /// <see cref="IpcCommand.ServiceLog"/>, on the connection's reader. A connection that had an answer within
    /// <see cref="ServiceLogInterval"/> gets none; otherwise a read that recent answers at once, a running one is
    /// joined, or a new one starts. The request id goes back to this peer alone and never into a log.
    /// </summary>
    private void RequestServiceLog(Client client, string? requestId)
    {
        if (ServiceLogHandler is null || !IsWellFormedRequestId(requestId))
        {
            _log.LogDebug("IPC: serviceLog from connection #{Id} left unanswered (no reader, or a malformed id).",
                client.Id);
            return;
        }
        bool start = false, tooSoon;
        IpcServiceLog? recent = null;
        lock (_serviceLogLock)
        {
            tooSoon = client.ServiceLogAcceptedAt is { } accepted
                && Stopwatch.GetElapsedTime(accepted) < _serviceLogInterval;
            if (!tooSoon)
            {
                client.ServiceLogAcceptedAt = Stopwatch.GetTimestamp();
                if (!_serviceLogReading && _lastServiceLog is { } last
                    && Stopwatch.GetElapsedTime(last.At) < _serviceLogInterval)
                {
                    recent = new IpcServiceLog(requestId!, last.Text, last.Problem);
                }
                else
                {
                    client.ServiceLogRequest = requestId;
                    start = !_serviceLogReading;
                    _serviceLogReading = true;
                }
            }
        }
        if (tooSoon)
        {
            _log.LogDebug("IPC: serviceLog from connection #{Id} dropped - asked again too soon.", client.Id);
            return;
        }
        if (recent is not null)
        {
            Volatile.Write(ref client.PendingServiceLog, recent);
            return;
        }
        if (!start)
            return; // the running read answers it
        // Audited: what it answers is the daemon's log, which otherwise only an administrator reads.
        _log.LogInformation("IPC: reading the service log for connection #{Id} ({Peer}).", client.Id, client.Peer);
        // A thread of its own: a disk that hangs must not hold a pool thread the control loop's timer may need.
        _ = Task.Factory.StartNew(ReadServiceLog, CancellationToken.None, TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    /// <summary>Printable ASCII within the daemon's bound: stricter than the rule for other request ids.</summary>
    private static bool IsWellFormedRequestId(string? requestId) =>
        requestId is { Length: > 0 and <= MaxRequestIdChars } && requestId.All(c => c is >= ' ' and <= '~');

    /// <summary>
    /// Reads the service log once and leaves the answer, under each one's own id, with every connection that asked by
    /// now; each gets it with the next snapshot queued for it (<see cref="Enqueue"/>).
    /// </summary>
    private void ReadServiceLog()
    {
        (string? Text, string? Problem) read = (null, IpcServiceLog.Unreadable);
        try
        {
            read = ServiceLogHandler?.Invoke() ?? read;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "IPC: reading the service log failed.");
        }
        finally
        {
            // The clients are listed under the same lock their requests are noted under: a request either finds this
            // read still running and is answered here, or starts the next one.
            lock (_serviceLogLock)
            {
                _serviceLogReading = false;
                _lastServiceLog = (Stopwatch.GetTimestamp(), read.Text, read.Problem);
                List<Client> clients;
                lock (_lock)
                    clients = _clients.ToList();
                foreach (Client client in clients)
                {
                    if (client.ServiceLogRequest is not { } id)
                        continue;
                    client.ServiceLogRequest = null;
                    Volatile.Write(ref client.PendingServiceLog, new IpcServiceLog(id, read.Text, read.Problem));
                }
            }
        }
    }

    /// <summary>The records of <paramref name="log"/> (oldest first) numbered past <paramref name="after"/>.</summary>
    private static IReadOnlyList<IpcLogRecord> RecordsAfter(IReadOnlyList<IpcLogRecord> log, long after)
    {
        int first = log.Count;
        while (first > 0 && log[first - 1].Seq > after)
            first--;
        if (first == 0)
            return log;
        var records = new IpcLogRecord[log.Count - first];
        for (int i = first; i < log.Count; i++)
            records[i - first] = log[i];
        return records;
    }

    private async Task WriteSnapshotsAsync(Client client)
    {
        try
        {
            await foreach (byte[] payload in client.Outbox.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                // WaitAsync instead of a cancellation token: not every transport stream honours cancellation
                // of a pending write. On timeout, Remove disposes the stream, which aborts the pending write.
                await SendAsync(client.Stream, payload).WaitAsync(_writeTimeout).ConfigureAwait(false);
            }
        }
        catch (TimeoutException)
        {
            _log.LogWarning("IPC: writing a snapshot to a client took over {Ms} ms - connection closed.",
                _writeTimeout.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "IPC: broadcast to a client failed - client removed.");
        }
        finally
        {
            Remove(client);
        }
    }

    private static async Task SendAsync(Stream stream, byte[] payload)
    {
        await stream.WriteAsync(payload).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        // Je Fehler-Serie nur einmal warnen (und einmal je Erholung zurücksetzen): ein Dauerfehler würde
        // sonst im Sekundentakt dasselbe ins Log schreiben.
        bool failureLogged = false;
        bool capLogged = false;

        while (!ct.IsCancellationRequested)
        {
            Stream client;
            try
            {
                client = await _transport.AcceptAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                // Warnung statt Debug: schlägt die Annahme dauerhaft fehl, nimmt der Daemon keine GUI mehr
                // an - das darf nicht nur im Debug-Log stehen.
                if (!failureLogged)
                {
                    failureLogged = true;
                    _log.LogWarning(ex, "IPC: accepting connections failed ({Reason}) - retrying every {Ms} ms.",
                        ex.Message, _acceptRetryDelay.TotalMilliseconds);
                }

                try { await Task.Delay(_acceptRetryDelay, ct); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            failureLogged = false;
            var connection = new Client(client, Interlocked.Increment(ref _lastConnectionId), DescribePeer(client));
            int count;
            bool full;
            lock (_lock)
            {
                full = _clients.Count >= _maxClients;
                if (!full)
                    _clients.Add(connection);
                count = _clients.Count;
            }
            if (full)
            {
                // Once per run of rejections: a peer reconnecting in a loop must not flood the log either.
                if (!capLogged)
                {
                    capLogged = true;
                    _log.LogWarning("IPC: already {Max} connections - further ones are refused.", _maxClients);
                }
                connection.Close();
                continue;
            }
            capLogged = false;
            _log.LogInformation("IPC: connection #{Id} accepted ({Peer}).", connection.Id, connection.Peer);
            ClientsChanged?.Invoke(count);
            _ = WriteSnapshotsAsync(connection);
            _ = ReadCommandsAsync(connection, ct);
        }
    }

    /// <summary>
    /// Liest NDJSON-Kommandozeilen roh aus dem Stream und begrenzt dabei die Länge einer einzelnen Zeile
    /// auf <see cref="MaxCommandBytes"/> (DoS-Schutz im privilegierten Prozess, <see cref="NdjsonLineBuffer"/>).
    /// </summary>
    private async Task ReadCommandsAsync(Client client, CancellationToken ct)
    {
        Stream stream = client.Stream;
        try
        {
            var buffer = new byte[4096];
            var lines = new NdjsonLineBuffer(_maxCommandBytes, RetainedLineBufferBytes);
            // A dropped client (stalled writer) has already been reported as gone; commands still buffered from it
            // must not act after that, e.g. re-set a manual override that the disconnect just cleared.
            LineHandler dispatch = line =>
            {
                if (client.IsClosed)
                    return false;
                DispatchLine(client, line);
                return true;
            };
            Func<bool> tooLong = () =>
            {
                _log.LogWarning(
                    "IPC: command exceeds {Max} bytes without a line end - connection closed (possible DoS).",
                    _maxCommandBytes);
                return false; // the finally removes the client
            };
            while (true)
            {
                int read;
                try
                {
                    ValueTask<int> pending = stream.ReadAsync(buffer, ct);
                    if (!lines.InLine)
                    {
                        read = await pending;
                    }
                    else
                    {
                        // On timeout the finally below closes the stream, which ends the pending read - observe its
                        // failure then, so it does not surface as an unobserved task exception.
                        Task<int> readTask = pending.AsTask();
                        _ = readTask.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                        TimeSpan left = _partialLineTimeout - Stopwatch.GetElapsedTime(lines.LineStarted);
                        read = await readTask.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, ct);
                    }
                }
                catch (TimeoutException)
                {
                    _log.LogWarning("IPC: command line not finished after {Seconds} s - connection closed.",
                        _partialLineTimeout.TotalSeconds);
                    break;
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    _log.LogDebug(ex, "IPC: read error on the client connection - closing the connection.");
                    break;
                }

                if (read == 0)
                    break; // Verbindung sauber geschlossen

                if (!lines.Feed(buffer.AsSpan(0, read), dispatch, tooLong))
                    return;
            }
        }
        finally
        {
            Remove(client);
        }
    }

    /// <summary>Deserializes a buffered NDJSON line (UTF-8) and hands the command to the handler.</summary>
    private void DispatchLine(Client client, ReadOnlySpan<byte> line)
    {
        IpcCommand? command;
        try
        {
            command = JsonSerializer.Deserialize<IpcCommand>(line, IpcJson.Options);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "IPC: invalid command line dropped ({Bytes} bytes).", line.Length);
            return;
        }

        if (command is null)
            return;

        // How this connection wants its snapshots - a matter of the protocol, not a command for the daemon.
        if (command.Command == IpcCommand.ConfigOnChange)
        {
            client.ConfigOnChange = true;
            return;
        }
        if (command.Command == IpcCommand.LogStream)
        {
            client.LogStream = true;
            return;
        }
        if (command.Command is IpcCommand.PauseSnapshots or IpcCommand.ResumeSnapshots)
        {
            SetPaused(client, command.Command == IpcCommand.PauseSnapshots);
            return;
        }
        if (command.Command == IpcCommand.ServiceLog)
        {
            RequestServiceLog(client, command.RequestId);
            return;
        }

        // A paused connection does not watch the fans (HasWatchingClients), so it takes none over by hand. Pause and
        // commands share this reader: the check cannot race the pause. Before the audit, which would name it as the one.
        if (client.Paused && command.Command == IpcCommand.SetManualPwm)
        {
            _log.LogDebug("IPC: setManualPwm from paused connection #{Id} dropped.", client.Id);
            return;
        }

        // Only names from the set reach the log: the command text itself comes from the peer. Manual PWM arrives many
        // times a second while a slider moves - its first one names who took a fan over by hand.
        bool firstManual = command.Command == IpcCommand.SetManualPwm && !client.ManualLogged;
        if (AuditedCommands.Contains(command.Command) || firstManual)
        {
            client.ManualLogged |= firstManual;
            _log.LogInformation("IPC: {Command} from connection #{Id} ({Peer}).", command.Command, client.Id, client.Peer);
        }

        try
        {
            CommandHandler?.Invoke(command);
        }
        catch (Exception ex)
        {
            // The handler (daemon) must never take the client's reader down - one bad command would otherwise end the
            // whole reader, and with it this GUI's connection.
            _log.LogWarning(ex, "IPC: handling the command {Command} failed.", command.Command);
        }
    }

    private void Remove(Client client)
    {
        bool removed;
        int count;
        lock (_lock)
        {
            removed = _clients.Remove(client);
            count = _clients.Count;
        }
        client.Close();
        if (removed)
        {
            _log.LogInformation("IPC: connection #{Id} ended.", client.Id);
            ClientsChanged?.Invoke(count); // only on a real removal (Remove is sometimes called twice)
        }
    }

    private string DescribePeer(Stream connection)
    {
        try
        {
            return _transport.DescribePeer(connection) ?? "peer unknown";
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "IPC: peer of a connection not determinable.");
            return "peer unknown";
        }
    }

    public ValueTask DisposeAsync()
    {
        List<Client> clients;
        lock (_lock)
        {
            clients = _clients.ToList();
            _clients.Clear();
        }
        foreach (Client c in clients)
            c.Close();

        try { _transport.Dispose(); } catch { /* egal */ } // Listener schließen + Socket-File aufräumen
        return ValueTask.CompletedTask;
    }

    private sealed class Client
    {
        public Client(Stream stream, int id, string peer)
        {
            Stream = stream;
            Id = id;
            Peer = peer;
        }

        public Stream Stream { get; }

        /// <summary>Numbers the connections of this daemon run, so the log can tie a command to its connect line.</summary>
        public int Id { get; }

        public string Peer { get; }

        /// <summary>Set from the connection's reader; read by the broadcaster.</summary>
        public volatile bool ConfigOnChange;

        /// <summary>
        /// Guards what is queued for this client between the broadcaster and the client's reader (resume): the fields
        /// <see cref="QueuedConfigRevision"/>, <see cref="QueuedLogSeq"/> and <see cref="LastQueued"/> are read and
        /// written only under it, and <see cref="Paused"/> is set under it. Held only to compare, serialize and write to
        /// the outbox, never across an await; removing, closing and logging wait until it is released. Lock order: this
        /// gate, then <c>_lock</c> - whoever holds <c>_lock</c> never takes a gate.
        /// </summary>
        public object Gate { get; } = new();

        /// <summary>
        /// The connection asked for no snapshots (<see cref="IpcCommand.PauseSnapshots"/>). Set by its reader under
        /// <see cref="Gate"/>; read without it by the broadcaster (checked again under the gate) and by
        /// <see cref="HasWatchingClients"/>. A new connection starts unpaused.
        /// </summary>
        public volatile bool Paused;

        /// <summary>The snapshot last queued for this client (under <see cref="Gate"/>): a tick goes out at most once.</summary>
        public IpcSnapshot? LastQueued;

        /// <summary>The config revision last queued with a snapshot for this client (under <see cref="Gate"/>).</summary>
        public long? QueuedConfigRevision;

        /// <summary>Set from the connection's reader (<see cref="IpcCommand.LogStream"/>); read by the broadcaster.</summary>
        public volatile bool LogStream;

        /// <summary>The last log record queued for this client (0: none yet; under <see cref="Gate"/>).</summary>
        public long QueuedLogSeq;

        /// <summary>Whether this connection's first manual PWM command is logged; only its reader touches it.</summary>
        public bool ManualLogged;

        /// <summary>
        /// The id of a <see cref="IpcCommand.ServiceLog"/> request no read has answered yet (under the server's
        /// <c>_serviceLogLock</c>).
        /// </summary>
        public string? ServiceLogRequest;

        /// <summary>When this connection's last <see cref="IpcCommand.ServiceLog"/> request was taken (under
        /// <c>_serviceLogLock</c>).</summary>
        public long? ServiceLogAcceptedAt;

        /// <summary>The answer the next snapshot queued for this client carries; set by the read, cleared once
        /// queued.</summary>
        public IpcServiceLog? PendingServiceLog;

        public Channel<byte[]> Outbox { get; } = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(OutboxCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

        private volatile bool _closed;

        public bool IsClosed => _closed;

        public void Close()
        {
            _closed = true;
            Outbox.Writer.TryComplete();
            try { Stream.Dispose(); } catch { /* egal */ }
        }
    }
}
