// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Daemon;

/// <summary>
/// Gemeinsames Lauf-Gate der Suspend→treiben→Resume-Koordinatoren (Kalibrierung/Identifikation/Sensor-Kopplung):
/// genau <b>ein</b> Lauf gleichzeitig, an das Host-(Shutdown-)Token gekoppelt, mit Abbruch-und-Warten
/// für den Shutdown. Kapselt die Sperr-/CTS-/Task-Mechanik an einer Stelle, statt sie (fehleranfällig)
/// in jedem Koordinator zu duplizieren.
/// <para>
/// It also keeps the cooldown after a run (identification and coupling throttle the other fans; back-to-back runs must
/// not hold them near PWM 0): the end of a run is recorded in <see cref="End"/> and the time left is read in
/// <see cref="TryBegin"/>, both under the same lock, so a start sees the end of the run before it consistently.
/// </para>
/// </summary>
internal sealed class RunGate
{
    private readonly CancellationToken _hostToken;
    private readonly TimeSpan _cooldown;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _task;
    private DateTimeOffset? _lastRunEndedAt;

    /// <param name="hostToken">Shutdown token; it cancels a running run.</param>
    /// <param name="cooldown">Time after a run's end before the next one is free; zero = none.</param>
    /// <param name="now">Clock (injectable for tests); <c>null</c> ⇒ <see cref="DateTimeOffset.UtcNow"/>.</param>
    public RunGate(CancellationToken hostToken, TimeSpan cooldown = default, Func<DateTimeOffset>? now = null)
    {
        _hostToken = hostToken;
        _cooldown = cooldown;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Läuft gerade ein Lauf? Liest den echten Lauf-Zustand (<c>_cts</c>), nicht einen Snapshot-Status -
    /// maßgeblich für die Exklusivität zwischen Kalibrierung und Identifikation.
    /// </summary>
    public bool IsRunning
    {
        get { lock (_gate) return _cts is not null; }
    }

    /// <summary>
    /// Tries to begin a run. On success <paramref name="token"/> is the run's token, linked to the host token; on a
    /// refusal (a run is going on, or cooldown is left and <paramref name="refuseDuringCooldown"/>) it is <c>default</c>.
    /// </summary>
    /// <param name="cooldownLeft">
    /// The cooldown left since the last run ended, read under the lock (<see cref="TimeSpan.Zero"/> once over) - on a
    /// refusal too.
    /// </param>
    /// <param name="refuseDuringCooldown">Refuse while cooldown is left instead of beginning and reporting it.</param>
    public bool TryBegin(out CancellationToken token, out TimeSpan cooldownLeft, bool refuseDuringCooldown = false)
    {
        lock (_gate)
        {
            cooldownLeft = _cts is null ? RemainingCooldown() : TimeSpan.Zero;
            if (_cts is not null || (refuseDuringCooldown && cooldownLeft > TimeSpan.Zero))
            {
                token = default;
                return false;
            }
            _cts = CancellationTokenSource.CreateLinkedTokenSource(_hostToken); // Shutdown bricht den Lauf ab
            token = _cts.Token;
            return true;
        }
    }

    /// <summary>Begins a run unless one runs already, whatever cooldown is left (see the other overload).</summary>
    public bool TryBegin(out CancellationToken token) => TryBegin(out token, out _);

    /// <summary>
    /// Cooldown left since the last run ended; <see cref="TimeSpan.Zero"/> once it has elapsed. Capped at the
    /// cooldown itself: the wall clock is not monotonic, and a backwards step (NTP, suspend/resume) would
    /// otherwise make the coupling wait "cooldown + skew". Identification still refuses until the clock has caught up
    /// (the safe direction); a gate without a cooldown (calibration) always reports zero.
    /// </summary>
    private TimeSpan RemainingCooldown()
    {
        if (_lastRunEndedAt is not { } last)
            return TimeSpan.Zero;
        TimeSpan elapsed = _now() - last;
        return elapsed < _cooldown ? Min(_cooldown - elapsed, _cooldown) : TimeSpan.Zero;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>Hinterlegt die laufende Task (direkt nach <see cref="TryBegin(out CancellationToken, out TimeSpan, bool)"/>), damit <see cref="StopAsync"/> auf sie warten kann.</summary>
    public void Attach(Task task)
    {
        lock (_gate) _task = task;
    }

    /// <summary>
    /// Bricht einen laufenden Lauf ab (ohne zu warten). Läuft keiner, wird <paramref name="whenIdle"/>
    /// noch unter der Sperre ausgeführt (z. B. um einen Abschluss-Status zu quittieren). Liefert, ob ein
    /// Lauf abgebrochen wurde.
    /// </summary>
    public bool Cancel(Action? whenIdle = null)
    {
        lock (_gate)
        {
            if (_cts is null)
            {
                whenIdle?.Invoke();
                return false;
            }
            _cts.Cancel();
            return true;
        }
    }

    /// <summary>
    /// Hands a run's result over unless the run was canceled: <paramref name="publish"/> runs under the lock
    /// <see cref="Cancel"/> takes, so once a cancel returned, no result of that run follows. <c>false</c>: canceled, nothing
    /// was published.
    /// </summary>
    public bool TryPublish(Action publish)
    {
        lock (_gate)
        {
            if (_cts is null || _cts.IsCancellationRequested)
                return false;
            publish();
            return true;
        }
    }

    /// <summary>Bricht ab und wartet auf das Ende (Daemon-Shutdown). Fehler werden geschluckt - der <c>RunAsync</c>-finally des Aufrufers sichert den Hardware-Zustand ab.</summary>
    public async Task StopAsync()
    {
        Task? task;
        lock (_gate)
        {
            _cts?.Cancel();
            task = _task;
        }
        if (task is not null)
        {
            try { await task.ConfigureAwait(false); }
            catch { /* Abbruch-/Fehlerpfade sind im RunAsync-finally des Aufrufers abgesichert */ }
        }
    }

    /// <summary>Ends the run: disposes its token source, frees the gate and starts the cooldown. For the <c>finally</c> path.</summary>
    public void End()
    {
        lock (_gate)
        {
            _cts?.Dispose();
            _cts = null;
            _task = null;
            _lastRunEndedAt = _now();
        }
    }
}
