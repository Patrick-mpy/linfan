// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Net.Sockets;
using LinFan.App.Localization;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc;
using LinFan.Ipc.Messages;
using static LinFan.Shared.CurveContractMapping;

namespace LinFan.App.Services;

/// <summary>
/// <see cref="ILiveMonitor"/> over the IPC client: connects to the daemon's endpoint (and reconnects), keeps the latest
/// snapshot and sends the commands. The GUI reads no hardware itself - everything comes through the daemon, no root.
/// </summary>
public sealed class IpcLiveMonitor : ILiveMonitor, ICommandSink, IReconnectable, IPausableMonitor, IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();
    private readonly Func<IIpcClient> _createClient;
    private readonly TimeSpan _retryDelay;
    private readonly GuiErrorLog _log;
    private readonly LogBook _book;

    // Cuts the retry delay short. Released only while _waiting, and drained when the wait ends, so a request that
    // arrives during an attempt cannot leave a wake-up behind that skips the delay after the next failure.
    private readonly SemaphoreSlim _wake = new(0, 1);
    private MonitorSnapshot _latest = MonitorSnapshot.Unavailable(
        Localizer.Instance["MainCtrl.ConnectingToService"], ConnectionProblem.Connecting);
    private IIpcClient? _client;
    private TaskCompletionSource<bool>? _attemptSettled; // a reconnect request waits for the next outcome in _latest
    private bool _waiting; // the loop sits in the retry delay
    private bool _stopped;

    // The tray pause (SetPausedAsync), all under _lock. The service is told what _pauseWanted says only once the current
    // connection streams (_streaming: its first snapshot arrived), one command at a time by a sync loop bound to that
    // connection (_syncingFor); _pauseSent: this connection was told to pause and not to resume since. _stale: _latest
    // may predate a pause - a resume waits for the next snapshot (_resumed).
    private bool _pauseWanted;
    private bool _streaming;
    private bool _pauseSent;
    private bool _stale;
    private bool _disposed;
    private IIpcClient? _syncingFor;
    private TaskCompletionSource? _resumed;

    /// <summary>How long a resume waits for a snapshot before the connection counts as lost: two of the daemon's longest ticks.</summary>
    private static readonly TimeSpan ResumeTimeout = TimeSpan.FromSeconds(10);
    private readonly TimeSpan _resumeTimeout;

    /// <summary>
    /// Upper bound on waiting for the service log: the answer comes with the daemon's next tick once it has read the
    /// file, so this is three of its longest ticks.
    /// </summary>
    private static readonly TimeSpan ServiceLogTimeout = TimeSpan.FromSeconds(15);
    private readonly TimeSpan _serviceLogTimeout;

    /// <summary>How long an answer is used again: the service answers a connection no sooner than this.</summary>
    private static readonly TimeSpan ServiceLogReuse = TimeSpan.FromSeconds(IpcCommand.ServiceLogIntervalSeconds);

    // All under _lock. The service log request waiting for its answer; whether the current connection's service answers
    // one (IpcSnapshot.ServesServiceLog of its last snapshot); and the last answer, used again on the same connection.
    private ServiceLogWait? _serviceLogWait;
    private bool _servesServiceLog;
    private (IIpcClient Client, ServiceLogReading Reading, long At)? _lastServiceLog;

    public IpcLiveMonitor() : this(() => new IpcClient(), TimeSpan.FromSeconds(2)) { }

    /// <summary>
    /// Test seam: the client per connection attempt, the delay between failed attempts, the error log, how long a resume
    /// and a service log request wait at most.
    /// </summary>
    internal IpcLiveMonitor(Func<IIpcClient> createClient, TimeSpan retryDelay, GuiErrorLog? log = null,
        LogBook? book = null, TimeSpan? resumeTimeout = null, TimeSpan? serviceLogTimeout = null)
    {
        _createClient = createClient;
        _retryDelay = retryDelay;
        _log = log ?? GuiErrorLog.Default;
        _book = book ?? LogBook.Default;
        _resumeTimeout = resumeTimeout ?? ResumeTimeout;
        _serviceLogTimeout = serviceLogTimeout ?? ServiceLogTimeout;
        _ = RunAsync(_cts.Token);
    }

    public MonitorSnapshot Read()
    {
        lock (_lock)
            return _latest;
    }

    public Task<bool> RequestReconnectAsync()
    {
        lock (_lock)
        {
            if (_stopped)
                return Task.FromResult(false); // no attempt follows
            if (_latest.Connected)
                return Task.FromResult(true);
            _attemptSettled ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            // During an attempt the request only waits for its outcome; that attempt is the reconnect.
            if (_waiting && _wake.CurrentCount == 0)
                _wake.Release();
            return _attemptSettled.Task;
        }
    }

    public Task SetPausedAsync(bool paused)
    {
        lock (_lock)
        {
            if (_disposed)
                return Task.CompletedTask; // nothing is sent any more
            _pauseWanted = paused;
            StartSyncLocked();
            if (paused || !_stale)
                return Task.CompletedTask;
            if (_resumed is null)
            {
                _resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_client is { } client)
                    _ = DropIfUnansweredAsync(client, _resumed.Task);
            }
            return _resumed.Task;
        }
    }

    /// <summary>
    /// A resume no snapshot answers - the service's loop hangs on a connection that looks open, or the resume never
    /// reached it: waiting on, the window would show the state from before the pause as live. The connection is dropped
    /// instead; it reports itself lost, and the next one starts unpaused.
    /// </summary>
    private async Task DropIfUnansweredAsync(IIpcClient client, Task resumed)
    {
        if (await Task.WhenAny(resumed, Task.Delay(_resumeTimeout)).ConfigureAwait(false) == resumed)
            return;
        lock (_lock)
        {
            // Back in the tray meanwhile: the connection is paused as wanted, nothing is missing.
            if (_disposed || _pauseWanted || !ReferenceEquals(_client, client) || !ReferenceEquals(_resumed?.Task, resumed))
                return;
        }
        await client.DisposeAsync().ConfigureAwait(false); // the read loop ends and reconnects
    }

    /// <summary>Starts the sync loop for the current connection once it streams, unless one runs for it already.</summary>
    private void StartSyncLocked()
    {
        if (_disposed || !_streaming || _pauseWanted == _pauseSent || _client is not { } client
            || ReferenceEquals(_syncingFor, client))
            return;
        _syncingFor = client;
        _ = Task.Run(() => SyncPauseAsync(client)); // never on the reader or the UI thread
    }

    /// <summary>
    /// Tells the service on <paramref name="client"/> what <see cref="_pauseWanted"/> says now, one command at a time,
    /// until both agree. A resume goes only to a connection that was told to pause. Ends with the connection or a failed
    /// send - a new connection starts unpaused, and its first snapshot starts a loop of its own.
    /// </summary>
    private async Task SyncPauseAsync(IIpcClient client)
    {
        while (true)
        {
            bool pause;
            lock (_lock)
            {
                if (_disposed || !ReferenceEquals(_client, client) || _pauseWanted == _pauseSent)
                {
                    if (ReferenceEquals(_syncingFor, client))
                        _syncingFor = null;
                    return;
                }
                pause = _pauseWanted;
                if (pause)
                    _stale = true; // from here on _latest may be the last snapshot before the pause
            }

            bool sent;
            try
            {
                await client.SendCommandAsync(new IpcCommand(pause ? IpcCommand.PauseSnapshots : IpcCommand.ResumeSnapshots));
                sent = true;
            }
            catch
            {
                sent = false; // the connection is going
            }

            lock (_lock)
            {
                if (sent && ReferenceEquals(_client, client))
                {
                    _pauseSent = pause;
                    continue;
                }
                if (ReferenceEquals(_syncingFor, client))
                    _syncingFor = null;
                return;
            }
        }
    }

    /// <summary>The first snapshot of <paramref name="client"/>'s connection: from now on a pause reaches the service.</summary>
    private void OnStreaming(IIpcClient client)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_client, client))
                return;
            _streaming = true;
            StartSyncLocked();
        }
    }

    /// <summary>
    /// The processor the daemon names; a throttle point outside what a CPU reports is taken as unknown - a low one would
    /// suggest a limit that trips in normal work.
    /// </summary>
    private static CpuThermal? ToCpu(string? name, int? throttleTempC) =>
        name is { } n && UntrustedText.Strip(n) is { Length: > 0 } clean
            ? new CpuThermal(clean, throttleTempC is >= CpuThermal.MinPlausibleThrottleC and <= CpuThermal.MaxPlausibleThrottleC ? throttleTempC : null)
            : null;

    /// <summary>
    /// Sendet die bearbeitete Konfiguration an den Daemon (der sie autoritativ übernimmt &amp;
    /// persistiert). Gibt zurück, ob die Übertragung gelang (sonst war der Daemon gerade weg).
    /// </summary>
    public Task<bool> SendConfigAsync(AppConfig config, IReadOnlyDictionary<string, byte> baseMinPwm) =>
        TrySendAsync(new IpcCommand(IpcCommand.SaveConfig, ToIpcConfig(config, baseMinPwm: baseMinPwm)));

    /// <summary>Setzt einen Lüfter manuell auf einen festen PWM-Wert (0-255).</summary>
    public Task SendManualPwmAsync(string fanId, byte pwm) =>
        TrySendAsync(new IpcCommand(IpcCommand.SetManualPwm, Target: fanId, Value: pwm));

    /// <summary>Gibt einen Lüfter zurück an die Kurven-/Auto-Regelung.</summary>
    public Task SendFanAutoAsync(string fanId) =>
        TrySendAsync(new IpcCommand(IpcCommand.SetFanAuto, Target: fanId));

    /// <summary>Startet die Kalibrierung eines Lüfters.</summary>
    public Task SendStartCalibrationAsync(string fanId) =>
        TrySendAsync(new IpcCommand(IpcCommand.StartCalibration, Target: fanId));

    /// <summary>Bricht eine laufende Kalibrierung ab (oder quittiert einen Abschluss-Status).</summary>
    public Task SendCancelCalibrationAsync() =>
        TrySendAsync(new IpcCommand(IpcCommand.CancelCalibration));

    /// <summary>Dreht einen Lüfter kurz auf 100 % (andere gedrosselt), um ihn physisch zu identifizieren.</summary>
    public Task SendIdentifyAsync(string fanId) =>
        TrySendAsync(new IpcCommand(IpcCommand.Identify, Target: fanId));

    /// <summary>Startet die automatische Tacho-Kopplung eines Lüfters (antreiben, reagierenden Drehzahl-Sensor zuordnen).</summary>
    public Task SendStartTachMappingAsync(string fanId) =>
        TrySendAsync(new IpcCommand(IpcCommand.StartTachMapping, Target: fanId));

    /// <summary>Bricht eine laufende automatische Tacho-Kopplung ab (oder quittiert einen Abschluss-Status).</summary>
    public Task SendCancelTachMappingAsync() =>
        TrySendAsync(new IpcCommand(IpcCommand.CancelTachMapping));

    /// <summary>Ordnet einem Lüfter fest einen Drehzahl-Sensor zu (leer/<c>null</c> ⇒ Zuordnung löschen, zurück auf Backend-Heuristik).</summary>
    public Task SendSetFanTachometerAsync(string fanId, string? sensorId) =>
        TrySendAsync(new IpcCommand(IpcCommand.SetFanTachometer, Target: fanId, RpmSource: sensorId));

    /// <summary>Aktiviert ein Profil (Daemon übernimmt dessen Zuordnungen live).</summary>
    public Task SendActiveProfileAsync(string profileId) =>
        TrySendAsync(new IpcCommand(IpcCommand.SetActiveProfile, Target: profileId));

    /// <summary>Schaltet eine Kurve live an/aus (Daemon persistiert; aus ⇒ Lüfter auf Hardware-Auto).</summary>
    public Task SendSetCurveEnabledAsync(string curveId, bool enabled) =>
        TrySendAsync(new IpcCommand(IpcCommand.SetCurveEnabled, Target: curveId, Value: enabled ? 1 : 0));

    /// <summary>
    /// Replaces the daemon config wholesale (import/restore). Unlike <see cref="SendConfigAsync"/> the
    /// daemon-owned fields ride along (<c>withDaemonOwned: true</c>) - calibration and tachometer assignment
    /// - so a backup can actually restore them.
    /// </summary>
    public Task<bool> SendReplaceConfigAsync(AppConfig config, string requestId) =>
        TrySendAsync(new IpcCommand(IpcCommand.ReplaceConfig, ToIpcConfig(config, withDaemonOwned: true), RequestId: requestId));

    /// <summary>Setzt die Daemon-Config auf Werkszustand zurück. Liefert, ob die Übertragung gelang.</summary>
    public Task<bool> SendResetConfigAsync(string requestId) =>
        TrySendAsync(new IpcCommand(IpcCommand.ResetConfig, RequestId: requestId));

    public Task<bool> SendAcceptHardwareAsync(string key, bool resetSensorNames) =>
        TrySendAsync(new IpcCommand(IpcCommand.AcceptHardware, Target: key, Value: resetSensorNames ? 1 : 0));

    public Task<bool> SendForgetHardwareAsync(string key) =>
        TrySendAsync(new IpcCommand(IpcCommand.ForgetHardware, Target: key));

    public Task SendAcknowledgePumpStopAsync(string fanId) =>
        TrySendAsync(new IpcCommand(IpcCommand.AcknowledgePumpStop, Target: fanId));

    public Task<bool> SendFailSafeTempAsync(int celsius) =>
        TrySendAsync(new IpcCommand(IpcCommand.SetFailSafeTemp, Value: celsius));

    public Task<bool> SendVerboseLogAsync(bool on) =>
        TrySendAsync(new IpcCommand(IpcCommand.SetVerboseLog, Value: on ? 1 : 0));

    public Task<bool> SendPlausibilityTraceAsync(bool on) =>
        TrySendAsync(new IpcCommand(IpcCommand.SetPlausibilityTrace, Value: on ? 1 : 0));

    /// <summary>
    /// Asks the service on the current connection for its log file - only one that says it answers
    /// (<see cref="IpcSnapshot.ServesServiceLog"/>); an older one would log the request as unknown. A second call while
    /// one waits on the same connection shares its answer, and an answer of the last few seconds is used again. The
    /// answer comes in one snapshot, which the GUI's poll may skip - the read loop takes it
    /// (<see cref="OnServiceLogSnapshot"/>).
    /// </summary>
    public async Task<ServiceLogReading> RequestServiceLogAsync()
    {
        ServiceLogWait wait;
        bool send;
        lock (_lock)
        {
            if (_disposed || _client is not { } client)
                return ServiceLogReading.NotConnected;
            if (!_servesServiceLog)
                return ServiceLogReading.NotSupported;
            if (_lastServiceLog is { } last && ReferenceEquals(last.Client, client)
                && Stopwatch.GetElapsedTime(last.At) < ServiceLogReuse)
                return last.Reading;
            send = _serviceLogWait is null || !ReferenceEquals(_serviceLogWait.Client, client);
            if (send)
            {
                _serviceLogWait?.Done.TrySetResult(null); // of a connection that is gone
                _serviceLogWait = new ServiceLogWait(Guid.NewGuid().ToString("N"), client);
                _serviceLogWait.Reading = ReadingOfAsync(_serviceLogWait);
            }
            wait = _serviceLogWait!;
        }

        if (send)
        {
            try
            {
                await wait.Client.SendCommandAsync(new IpcCommand(IpcCommand.ServiceLog, RequestId: wait.RequestId))
                    .ConfigureAwait(false);
            }
            catch
            {
                FinishServiceLog(wait, null); // the connection is going
            }
        }
        try
        {
            return await wait.Reading!.WaitAsync(_serviceLogTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            lock (_lock)
            {
                if (ReferenceEquals(_serviceLogWait, wait))
                    _serviceLogWait = null; // the next request asks again
            }
            return ServiceLogReading.NoAnswer;
        }
    }

    /// <summary>
    /// The reading of <paramref name="wait"/>'s answer, made off the connection's reader and off the caller's thread:
    /// up to a few megabytes split, escaped and joined. A reading is kept for <see cref="ServiceLogReuse"/>.
    /// </summary>
    private async Task<ServiceLogReading> ReadingOfAsync(ServiceLogWait wait)
    {
        // Completed by the reader or a disconnect, always later than this await: it resumes on the thread pool.
        IpcServiceLog? answer = await wait.Done.Task.ConfigureAwait(false);
        if (answer is null)
            return ServiceLogReading.NotConnected;
        ServiceLogReading reading = ToServiceLog(answer);
        lock (_lock)
            _lastServiceLog = (wait.Client, reading, Stopwatch.GetTimestamp());
        return reading;
    }

    /// <summary>
    /// A snapshot of <paramref name="client"/>'s connection, on its reader: whether its service answers a request, and
    /// the answer to the one waiting - handed on as it came.
    /// </summary>
    private void OnServiceLogSnapshot(IIpcClient client, IpcSnapshot? snapshot)
    {
        if (snapshot is null)
            return;
        ServiceLogWait? wait;
        lock (_lock)
        {
            if (ReferenceEquals(_client, client))
                _servesServiceLog = snapshot.ServesServiceLog == true;
            wait = _serviceLogWait;
        }
        if (wait is not null && ReferenceEquals(wait.Client, client)
            && snapshot.ServiceLog is { } answer && answer.RequestId == wait.RequestId)
            FinishServiceLog(wait, answer);
    }

    /// <summary>Ends <paramref name="wait"/> with <paramref name="answer"/>; <c>null</c>: its connection is
    /// gone.</summary>
    private void FinishServiceLog(ServiceLogWait wait, IpcServiceLog? answer)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_serviceLogWait, wait))
                _serviceLogWait = null;
        }
        wait.Done.TrySetResult(answer);
    }

    /// <summary>
    /// The service's answer. Its text is the daemon's file: shown in a ZIP, but daemon text all the same - every line
    /// goes through <see cref="UntrustedText.Escape"/> (the line breaks themselves would be escaped on the whole text).
    /// </summary>
    private static ServiceLogReading ToServiceLog(IpcServiceLog answer)
    {
        if (answer.Text is { } text)
        {
            IEnumerable<string> lines = text.Split('\n').Select(line => UntrustedText.Escape(line.TrimEnd('\r')));
            return new ServiceLogReading(ServiceLogOutcome.Received, string.Join(Environment.NewLine, lines).TrimEnd());
        }
        return new ServiceLogReading(answer.Problem switch
        {
            IpcServiceLog.NoFileLog => ServiceLogOutcome.NoFileLog,
            IpcServiceLog.Missing => ServiceLogOutcome.Missing,
            IpcServiceLog.Unreadable => ServiceLogOutcome.Unreadable,
            _ => ServiceLogOutcome.Unknown,
        });
    }

    /// <summary>A service log request: its id, the connection it went out on, and its answer once there.</summary>
    private sealed class ServiceLogWait(string requestId, IIpcClient client)
    {
        public string RequestId { get; } = requestId;

        public IIpcClient Client { get; } = client;

        /// <summary>The answer as it came; <c>null</c>: the connection is gone.</summary>
        public TaskCompletionSource<IpcServiceLog?> Done { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>What every caller waiting on this request gets (<see cref="ReadingOfAsync"/>), set once under
        /// _lock.</summary>
        public Task<ServiceLogReading>? Reading { get; set; }
    }

    /// <summary>Sends <paramref name="command"/>; returns whether it went out (no connection, or it dropped: <c>false</c>).</summary>
    private async Task<bool> TrySendAsync(IpcCommand command)
    {
        IIpcClient? client;
        lock (_lock)
            client = _client;
        if (client is null)
            return false;

        try
        {
            await client.SendCommandAsync(command);
            // Manual PWM goes out many times a second while a slider moves - it would push everything else out.
            if (_book.WindowVerbose && command.Command != IpcCommand.SetManualPwm)
                _book.AddWindow(LogSeverity.Debug, "IPC", Localizer.Instance.Format("Log.CommandSent", command.Command));
            return true;
        }
        catch
        {
            return false; // Verbindung evtl. gerade weg
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        bool unreadable = false; // within a series of unreadable snapshots - logged once, reconnects included
        int connection = 0;
        ConnectionProblem? lastLogged = null; // the live log notes each change of the connection, not each attempt
        try
        {
            while (!ct.IsCancellationRequested)
            {
                IIpcClient client = _createClient();
                Exception? failure = null;
                try
                {
                    await client.ConnectAsync(ct);
                    connection++;
                    // The service's log, for the live view; a service that predates it ignores this.
                    await client.SendCommandAsync(new IpcCommand(IpcCommand.LogStream), ct);
                    lock (_lock)
                        _client = client;
                    if (lastLogged != ConnectionProblem.None)
                        _book.AddWindow(LogSeverity.Info, "IPC", Localizer.Instance["Log.Connected"]);
                    lastLogged = ConnectionProblem.None;

                    bool firstLog = true;
                    bool streaming = false;
                    await foreach (IpcSnapshot? snapshot in client.ReadSnapshotsAsync(ct))
                    {
                        // Every snapshot's records, before the GUI's poll may skip it: each one carries only new ones. The
                        // first replaces the last connection's records - with none from a service without the live log.
                        if (snapshot is not null)
                        {
                            IReadOnlyList<IpcLogRecord> log = snapshot.Log ?? Array.Empty<IpcLogRecord>();
                            IEnumerable<LogEntry> entries = log.Where(r => r is not null).Select(ToLogEntry);
                            if (firstLog)
                                _book.ReplaceService(entries);
                            else if (log.Count > 0)
                                _book.AddService(entries);
                            firstLog = false;
                        }
                        OnServiceLogSnapshot(client, snapshot);
                        SetLatest(ConvertOrUnreadable(snapshot, ref unreadable) with { Connection = connection });
                        // Paused only once the connection streams: its first snapshot carries the whole log, and a pause
                        // wanted before (a start in the tray, a reconnect while hidden) goes out now.
                        if (!streaming)
                        {
                            streaming = true;
                            OnStreaming(client);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    failure = ex; // Verbindung verloren oder Daemon nicht da - unten Wiederverbinden
                }
                finally
                {
                    ServiceLogWait? serviceLog;
                    lock (_lock)
                    {
                        _client = null;
                        _streaming = false; // a new connection starts unpaused
                        _pauseSent = false;
                        _servesServiceLog = false; // the next connection's service says for itself
                        serviceLog = _serviceLogWait;
                    }
                    if (serviceLog is not null && ReferenceEquals(serviceLog.Client, client))
                        FinishServiceLog(serviceLog, null); // its answer cannot come any more
                    await client.DisposeAsync();
                }

                // "Access denied" (the endpoint exists, the permission is missing) apart from the generic "unreachable" -
                // otherwise the user guesses wrong with the service running (Linux: the linfan group).
                ConnectionProblem problem = IsAccessDenied(failure) ? ConnectionProblem.AccessDenied : ConnectionProblem.Unreachable;
                if (lastLogged != problem)
                {
                    _book.AddWindow(problem == ConnectionProblem.AccessDenied ? LogSeverity.Error : LogSeverity.Warning, "IPC",
                        Localizer.Instance[problem == ConnectionProblem.AccessDenied ? "Log.AccessDenied" : "Log.Unreachable"]);
                    lastLogged = problem;
                }
                SetLatest(problem == ConnectionProblem.AccessDenied
                    ? MonitorSnapshot.Unavailable(Localizer.Instance["IpcLiveMonitor.AccessDenied"], ConnectionProblem.AccessDenied)
                    : MonitorSnapshot.Unavailable(
                        Localizer.Instance.Format("IpcLiveMonitor.Unreachable", string.Join(", ", IpcEndpoint.ClientCandidates())),
                        ConnectionProblem.Unreachable),
                    waiting: true);
                try { await _wake.WaitAsync(_retryDelay, ct); }
                catch (OperationCanceledException) { break; }
                lock (_lock)
                {
                    _waiting = false;
                    _wake.Wait(0); // released as the delay ran out: the attempt starting now serves that request
                }
            }
        }
        finally
        {
            TaskCompletionSource<bool>? settled;
            lock (_lock)
            {
                _stopped = true;
                settled = _attemptSettled;
                _attemptSettled = null;
            }
            settled?.TrySetResult(false); // no attempt follows - nobody may wait for one
        }
    }

    /// <summary>
    /// A snapshot the GUI cannot read is no lost connection: the daemon is there and keeps the fans on its curves. Thrown
    /// into the reconnect path, it would end in "unreachable" forever; instead the connection stays, the GUI reports
    /// <see cref="ConnectionProblem.UnreadableData"/> - without the last values, which are no longer current - and the
    /// next readable snapshot ends it. The first snapshot of a series goes to the GUI log. The service's version rides
    /// along when it sent one: the banner names it. A <c>null</c> snapshot is one the client could not even parse (see
    /// <see cref="IIpcClient.ReadSnapshotsAsync"/>) - no version then.
    /// </summary>
    private MonitorSnapshot ConvertOrUnreadable(IpcSnapshot? snapshot, ref bool unreadable)
    {
        Exception? failure = null;
        if (snapshot is not null)
        {
            try
            {
                MonitorSnapshot read = Convert(snapshot);
                unreadable = false;
                return read;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }

        if (!unreadable)
        {
            string problem = snapshot is null
                ? "A snapshot from the service cannot be read (not valid for this GUI, too large, or its configuration never arrived)"
                : "A snapshot from the service cannot be read";
            _log.Error("Snapshot",
                $"{problem} (GUI {AppVersion.InformationalRaw}, service {snapshot?.DaemonVersion ?? "unknown"}) - the "
                + "connection stays, waiting for a readable one", failure);
        }
        unreadable = true;
        MonitorSnapshot unavailable = MonitorSnapshot.Unavailable(
            Localizer.Instance["IpcLiveMonitor.UnreadableData"], ConnectionProblem.UnreadableData);
        return unavailable with
        {
            DaemonVersion = snapshot?.DaemonVersion is { } version ? UntrustedText.Strip(version) : null,
        };
    }

    /// <summary>
    /// War der Verbindungsfehler ein Berechtigungsproblem (Socket da, aber kein Zugriff)? Auf Linux
    /// <see cref="SocketError.AccessDenied"/> (EACCES, fehlende <c>linfan</c>-Gruppe), plattformübergreifend
    /// auch <see cref="UnauthorizedAccessException"/> (z. B. Named-Pipe-ACL auf Windows). Die Inner-Kette wird
    /// mitgeprüft, falls der Transport die Ausnahme verpackt.
    /// </summary>
    private static bool IsAccessDenied(Exception? ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is SocketException { SocketErrorCode: SocketError.AccessDenied } or UnauthorizedAccessException)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Publishes an attempt's outcome - a snapshot from the daemon or the failure - and releases a waiting reconnect and a
    /// waiting resume. <paramref name="waiting"/> enters the retry delay in the same step, so a request made once the
    /// failure shows always wakes the loop.
    /// </summary>
    private void SetLatest(MonitorSnapshot snapshot, bool waiting = false)
    {
        TaskCompletionSource<bool>? settled;
        TaskCompletionSource? resumed;
        lock (_lock)
        {
            _latest = snapshot;
            _waiting = waiting;
            settled = _attemptSettled;
            _attemptSettled = null;
            // Current: a snapshot after the resume, or a state without data (connection lost, unreadable). One that arrives
            // while the pause is wanted may be one the service sent before it took the pause.
            if (!_pauseWanted || !snapshot.Connected)
                _stale = false;
            resumed = _resumed;
            _resumed = null;
        }
        settled?.TrySetResult(snapshot.Connected);
        resumed?.TrySetResult();
    }

    /// <summary>A record of the service's log; a level this GUI does not know reads as information.</summary>
    internal static LogEntry ToLogEntry(IpcLogRecord r) => new(
        r.Time,
        r.Level switch
        {
            "Trace" or "Debug" => LogSeverity.Debug,
            "Warning" => LogSeverity.Warning,
            "Error" or "Critical" => LogSeverity.Error,
            _ => LogSeverity.Info,
        },
        FromService: true, r.Source ?? "", r.Message ?? "");

    /// <summary>IPC snapshot → GUI snapshot. <c>internal</c> so the name resolution can be tested.</summary>
    internal static MonitorSnapshot Convert(IpcSnapshot s)
    {
        var sensors = s.Sensors
            .Select(x => new SensorReading(x.Id, x.Name, ParseKind(x.Kind), x.Unit, x.Value, x.Label))
            .ToList();
        var fans = s.Fans
            .Select(x => new FanReading(
                x.Id, x.Name, x.Rpm, (byte)Math.Clamp(x.Pwm, 0, 255), x.CanControl,
                x.ManualOverride, ParseName<FanControlState>(x.ControlState), x.ControlCurveId,
                x.CanControl ? null : ParseName<FanReadOnlyReason>(x.ReadOnlyReason), x.Tachometer,
                ParseName<CalibrationMismatch>(x.CalibrationMismatch), x.PairedTachometer,
                ParseName<SilentStopPhase>(x.SilentStop), Gone: x.Gone == true,
                OutputMode: ParseName<FanOutputMode>(x.OutputMode)))
            .ToList();
        CalibrationStatus? cal = s.Calibration is { } c
            ? new CalibrationStatus(c.FanId, c.Phase, c.CurrentPwm, c.CurrentRpm, c.Running, c.Done, c.StartPwm,
                                    ParseName<CalibrationFailReason>(c.FailReasonName) ?? c.FailReason,
                                    c.OverTempC, c.OverLimitC,
                                    // From the live list, not from the config: the daemon has already resolved
                                    // the display name there (own name, else hardware label). The config
                                    // carries no name for a fan that was never saved - the message would
                                    // otherwise fall back to the raw hardware id.
                                    FanName: s.Fans.FirstOrDefault(f => f.Id == c.FanId)?.Name,
                                    Irregular: c.Irregular == true,
                                    SearchingStart: c.SearchingStart == true,
                                    Pump: s.Config?.Fans?.Any(f => f.FanId == c.FanId && f.IsPump == true) == true)
            : null;
        IdentifyStatus? ident = s.Identify is { } id
            ? new IdentifyStatus(id.FanId, id.Running, id.FailReason, id.OverTempC, id.OverLimitC)
            : null;
        TachMappingStatus? tach = s.TachMapping is { } tm
            ? new TachMappingStatus(tm.FanId, tm.Phase, tm.Running, tm.MatchedTachId, tm.RiseRpm, tm.FailReason,
                                    tm.OverTempC, tm.OverLimitC)
            : null;
        return new MonitorSnapshot(IpcStatusText.Status(s.Status), sensors, fans, ToAppConfig(s.Config), Connected: true,
                                   Calibration: cal, Identify: ident, TachMapping: tach, DryRun: s.DryRun,
                                   FailSafe: ParseName<FailSafeState>(s.FailSafe),
                                   ConfigProblem: ParseName<ConfigLoadProblem>(s.ConfigProblem),
                                   ConfigSetAsidePath: s.ConfigSetAsidePath is { } path ? UntrustedText.Strip(path) : null,
                                   DaemonVersion: s.DaemonVersion is { } version ? UntrustedText.Strip(version) : null,
                                   HardwareChanges: ToHardwareChanges(s.HardwareChanges),
                                   UnwatchedPumps: s.UnwatchedPumps?.OfType<string>().ToList() is { Count: > 0 } pumps ? pumps : null,
                                   LatchedPumps: s.LatchedPumps?.OfType<string>().ToList() is { Count: > 0 } latched ? latched : null,
                                   ConfigResults: ToConfigResults(s.ConfigResults),
                                   FailSafeTempC: s.FailSafeTempC is { } limit && double.IsFinite(limit) ? limit : null,
                                   ServiceConfigPath: s.ConfigPath is { } config ? UntrustedText.Strip(config) : null,
                                   ServiceLogPath: s.LogPath is { } log ? UntrustedText.Strip(log) : null,
                                   ServiceLogStreams: s.Log is not null,
                                   VerboseLogUntil: s.VerboseLogUntil,
                                   SuggestedCaseType: ParseName<CaseType>(s.SuggestedCaseType),
                                   PlausibilityTrace: s.PlausibilityTrace,
                                   Cpu: ToCpu(s.CpuName, s.CpuThrottleTempC),
                                   FailSafeMaxC: s.MaxFailSafeTempC,
                                   SensorDriver: ToSensorDriver(s.SensorDriver),
                                   CalibrationRevision: s.CalibrationRevision,
                                   CurveInputs: ToCurveInputs(s.CurveInputs));
    }

    /// <summary>
    /// The curves' inputs by curve id; <c>null</c> stays <c>null</c> (a daemon that does not report them). An entry without
    /// an id belongs to no curve and is left out, a value that is no temperature reads as unreadable.
    /// </summary>
    private static Dictionary<string, CurveInput>? ToCurveInputs(IReadOnlyList<IpcCurveInput>? inputs)
    {
        if (inputs is null)
            return null;
        var read = new Dictionary<string, CurveInput>(StringComparer.Ordinal);
        foreach (IpcCurveInput input in inputs.Where(i => !string.IsNullOrEmpty(i?.CurveId)))
        {
            read.TryAdd(input.CurveId, new CurveInput(double.IsFinite(input.Input) ? input.Input : double.NaN,
                input.MissingSources?.OfType<string>().ToList() ?? []));
        }
        return read;
    }

    /// <summary>
    /// The driver hint. The driver name is shown and loses unsafe characters; the command is run as root, so it stays as
    /// sent - the controller decides whether it is one it offers (<see cref="Controllers.SensorDriverController"/>).
    /// </summary>
    private static SensorDriverReading? ToSensorDriver(IpcSensorDriver? driver) =>
        driver is null
            ? null
            : new SensorDriverReading(ParseName<SensorDriverProblem>(driver.Problem),
                driver.Driver is { } name ? UntrustedText.Strip(name) : null,
                driver.LoadCommand?.ToList());

    /// <summary>
    /// The daemon's answers to imports and resets. Unlike the other lists, empty stays empty: <c>null</c> says the daemon
    /// does not answer at all. An answer without a request id belongs to nobody and is left out; an outcome this GUI does
    /// not know reads as <c>null</c>.
    /// </summary>
    private static IReadOnlyList<ConfigResultReading>? ToConfigResults(IReadOnlyList<IpcConfigResult>? results) =>
        results?
            .Where(r => !string.IsNullOrEmpty(r?.RequestId))
            .Select(r => new ConfigResultReading(r.RequestId, ParseName<ConfigChangeOutcome>(r.Outcome), Math.Max(0, r.Corrections)))
            .ToList();

    /// <summary>
    /// The daemon's hardware changes; <c>null</c> when there are none. Names and fingerprints are shown, so they lose
    /// unsafe characters; the key and the ids are command targets and lookups and stay as sent. A change without a key
    /// cannot be resolved and is left out; missing lists read as empty.
    /// </summary>
    private static IReadOnlyList<HardwareChangeReading>? ToHardwareChanges(IReadOnlyList<IpcHardwareChange>? changes)
    {
        List<HardwareChangeReading>? read = changes?
            .Where(c => !string.IsNullOrEmpty(c?.Key))
            .Select(c => new HardwareChangeReading(
                c.Key, ParseName<HardwareChangeKind>(c.Kind), Shown(c.OldName), Shown(c.OldFingerprint), Shown(c.NewName),
                Shown(c.NewFingerprint), Ids(c.FanIds), Ids(c.SensorIds)))
            .ToList();
        return read is { Count: > 0 } ? read : null;

        static string? Shown(string? text) => text is null ? null : UntrustedText.Strip(text);
        static IReadOnlyList<string> Ids(IReadOnlyList<string>? ids) => ids?.OfType<string>().ToList() ?? [];
    }

    /// <summary>
    /// A state the daemon sends by member name; <c>null</c> when it is missing (older daemon) or unknown (newer
    /// daemon). Names only, exact case - the daemon writes <c>ToString()</c>, so anything else is not a state.
    /// </summary>
    private static T? ParseName<T>(string? name) where T : struct, Enum =>
        name is not null && Enum.IsDefined(typeof(T), name) ? Enum.Parse<T>(name) : null;

    private static SensorKind ParseKind(string kind) =>
        kind == nameof(SensorKind.FanRpm) ? SensorKind.FanRpm : SensorKind.Temperature;

    // --- Config-Mapping IPC ⇄ Core-Models (nur Datenformen, keine Core-Services) ----------------

    private static AppConfig ToAppConfig(IpcConfig? c)
    {
        if (c is null)
            return AppConfig.Empty;

        return new AppConfig
        {
            Curves = c.Curves.Select(ToCoreCurve).ToList(),
            Fans = c.Fans.Select(ToCoreFan).ToList(),
            Sensors = c.Sensors.Select(s => new SensorConfig
            {
                SensorId = s.Id,
                Name = s.Name,
                Group = string.IsNullOrWhiteSpace(s.Group) ? null : s.Group,
                Hidden = s.Hidden,
            }).ToList(),
            SensorGroups = c.SensorGroups ?? Array.Empty<string>(), // null: a daemon that predates the field
            CaseType = CurveSourceResolver.ParseEnum(c.CaseType, CaseType.Tower),
            Profiles = (c.Profiles ?? Array.Empty<IpcProfile>()).Select(p => new Profile
            {
                Id = p.Id,
                Name = p.Name,
                // Defensiv: ein älterer Daemon kennt das Curves-Feld noch nicht (null).
                Curves = (p.Curves ?? Array.Empty<IpcCurve>()).Select(ToCoreCurve).ToList(),
                Assignments = (p.Assignments ?? Array.Empty<IpcProfileAssignment>())
                    .Select(a => new ProfileAssignment(a.FanId, a.CurveId)).ToList(),
            }).ToList(),
            ActiveProfileId = c.ActiveProfileId,
            OnboardingCompleted = c.OnboardingCompleted,
        };
    }

    // withDaemonOwned: normally false - the daemon owns the calibration and the tachometer assignment, and a
    // merge (SaveConfig) must not overwrite them. A full replace (ReplaceConfig/import) carries them along,
    // otherwise restoring a backup would silently drop what the backup holds.
    // baseMinPwm: a save's base per fan (see ICommandSink.SendConfigAsync); it travels as each fan's BaseMinPwm.
    // internal so a test can cover the mapping - this is the seam where a missing field goes unnoticed.
    internal static IpcConfig ToIpcConfig(
        AppConfig config, bool withDaemonOwned = false, IReadOnlyDictionary<string, byte>? baseMinPwm = null) => new(
            config.Curves.Select(ToIpcCurve).ToList(),
            config.Fans.Select(f => ToIpcFan(f, withDaemonOwned,
                baseMinPwm is not null && baseMinPwm.TryGetValue(f.FanId, out byte b) ? b : null)).ToList(),
            config.Sensors.Select(s => new IpcSensorName(s.SensorId, s.Name, s.Group, s.Hidden)).ToList(),
            config.Profiles.Select(p => new IpcProfile(
                p.Id, p.Name,
                p.Assignments.Select(a => new IpcProfileAssignment(a.FanId, a.CurveId)).ToList(),
                p.Curves.Select(ToIpcCurve).ToList())).ToList(),
            config.ActiveProfileId,
            config.OnboardingCompleted,
            config.SensorGroups,
            config.CaseType.ToString());

    private static FanConfig ToCoreFan(IpcFanAssignment x) => new()
    {
        FanId = x.FanId,
        Name = x.Name,
        MinPwm = (byte)Math.Clamp(x.MinPwm, 0, 255),
        MaxPwm = (byte)Math.Clamp(x.MaxPwm, 0, 255),
        AssignedCurveId = x.AssignedCurveId,
        Location = Enum.TryParse(x.Location, out FanLocation loc) ? loc : FanLocation.Unspecified,
        Hidden = x.Hidden,
        IsPump = x.IsPump ?? false, // null: a daemon that predates the field
        StopAtZero = x.StopAtZero ?? false, // likewise
        // Zugeordneter Drehzahl-Sensor read-only übernehmen (fürs Dropdown „aktuelle Zuordnung"). Wie die
        // Kalibrierung daemon-verwaltet: die GUI schickt das Feld nie über SaveConfig zurück (ToIpcFan lässt es weg),
        // Änderungen laufen über das eigene SetFanTachometer-Command.
        RpmSource = string.IsNullOrWhiteSpace(x.RpmSource) ? null : x.RpmSource,
        // The calibration, read-only (the "calibrated" badge after a restart). The daemon owns it: a save never sends it
        // back (ToIpcFan), only a replace does - the measuring sensor and the series ride along so that a backup export
        // and its import keep them.
        Calibration = x.Calibration is { } cal ? ToCoreCalibration(cal) : null,
    };

    private static IpcFanAssignment ToIpcFan(FanConfig f, bool withDaemonOwned, byte? baseMinPwm) => new(
        f.FanId, f.Name, f.MinPwm, f.MaxPwm, f.AssignedCurveId, f.Location.ToString(), f.Hidden,
        withDaemonOwned && f.Calibration is { } cal ? ToIpcCalibration(cal) : null,
        withDaemonOwned ? f.RpmSource : null,
        baseMinPwm,
        f.IsPump, // always explicit (never null), so that un-marking a pump reaches the daemon
        f.StopAtZero); // likewise for switching the silent stop off

    public async ValueTask DisposeAsync()
    {
        TaskCompletionSource? resumed;
        ServiceLogWait? serviceLog;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            resumed = _resumed;
            _resumed = null;
            serviceLog = _serviceLogWait;
            _serviceLogWait = null;
        }
        resumed?.TrySetResult();
        serviceLog?.Done.TrySetResult(null);
        _cts.Cancel();
        IIpcClient? client;
        lock (_lock)
            client = _client;
        if (client is not null)
            await client.DisposeAsync();
        _cts.Dispose();
    }
}
