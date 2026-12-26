// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;

namespace LinFan.Core.Services;

/// <summary>
/// Der Regel-Kern: ein <see cref="Tick"/> liest pro geregeltem Lüfter den Quell-Sensor, glättet ihn
/// (<see cref="TemperatureSmoother"/>), wertet die zugeordnete Kurve aus (mit Hysterese), klemmt auf die
/// PWM-Grenzen des Lüfters und setzt den Wert.
/// <para>
/// Vor allem anderen prüft jeder Tick den Temperatur-Watchdog: bei Übertemperatur sofort
/// <see cref="IFanController.RestoreDefaults"/> (Hardware-Auto / Fail-Safe). Im <c>dryRun</c>-Modus
/// wird nur gerechnet, nicht geschrieben (z. B. ohne Root). A dry run restores nothing either: the fail-safe is only
/// reported.
/// </para>
/// <para>
/// The smoothing sits on the curve input only. The watchdog below deliberately reads raw values, so a
/// genuine over-temperature still trips in the very tick it appears, however long the window is.
/// </para>
/// <para>
/// Each tick also records who controls each fan (<see cref="FanAction.State"/>) and the fail-safe state
/// (<see cref="ControlTick.FailSafe"/>), so the GUI shows what the daemon does. That is reporting only: it never
/// changes what is written or when.
/// </para>
/// </summary>
public sealed class ControlLoop
{
    /// <summary>So viele Ticks ohne lesbare Temperatur (bei aktiver Regelung) lösen den Fail-Safe aus.</summary>
    private const int MaxBlindTicks = 3;

    /// <summary>
    /// A temperature sensor that last read within this margin of the fail-safe limit and then turns unreadable may be
    /// hiding an over-temperature: the watchdog skips unreadable sensors and would go on watching only cooler ones.
    /// Sensors that drop out while cool are common and harmless (a Wi-Fi chip in power save, a dGPU in runtime
    /// suspend) and do not count - otherwise they would trip the fail-safe on ordinary laptops.
    /// </summary>
    internal const double LostSensorMarginC = 15.0;

    private readonly ISensorBackend _sensors;
    private readonly IFanController _fans;
    private readonly bool _dryRun;
    private readonly TemperatureSmoother _smoother;
    private readonly PumpMonitor _pumps;
    private readonly TimeProvider _time;

    // What the curve last wrote to each fan (loop thread only): the temperature the hysteresis compares against, the
    // setpoint and when it was written. An entry older than LatchRefreshInterval is written again (RefreshSetpoint).
    private readonly Dictionary<string, AppliedSetpoint> _lastAppliedTemp = new();
    private readonly record struct AppliedSetpoint(double Temp, byte Pwm, long At);

    // The silent stop per fan (loop thread only, see SilentStop): whether the curve stopped it, a kick in progress, and
    // since when it runs after a restart. Valid only while the fan has a setpoint in _lastAppliedTemp - without one its
    // state is unknown and the entry is dropped (ApplyFanCurve).
    private readonly Dictionary<string, SilentState> _silent = new(StringComparer.Ordinal);

    // Fans a kick did not start, with what their silent stop depended on then (StopKey): it stays off until that changes
    // - a recalibration, the switch, the speed sensor - whatever else the config does. Loop thread only.
    private readonly Dictionary<string, StopKey> _restartFailed = new(StringComparer.Ordinal);

    // Fans the silent stop stopped or kicked and has not seen turn since, with whether a restart already failed (then
    // the next kick is full speed). Kept through every reset - a config change, a restore, the fail-safe, a hand-back -
    // so the first write that does not stop such a fan kicks it, whatever the config says by then. Loop thread only.
    private readonly Dictionary<string, bool> _mayStand = new(StringComparer.Ordinal);

    // What each fan's silent stop depended on at its last curve step, and the state carried over a config change
    // (ConfigChanged) for the first curve step after it. Loop thread only.
    private readonly Dictionary<string, StopKey> _keys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Carried> _carried = new(StringComparer.Ordinal);

    // Each fan's speed sensor this tick, looked up on first use (CurrentTachometer); loop thread only.
    private Dictionary<string, string?>? _tachometers;

    /// <summary>What a fan's silent stop depends on; a change of any part makes its remembered state void.</summary>
    private readonly record struct StopKey(
        bool StopAtZero, bool Pump, byte? StopPwm, byte? Start, byte Kick, string? CalibrationTachometer, string? Tachometer);

    private readonly record struct Carried(StopKey Key, SilentState? State);

    /// <summary>A curve's input while all of its sources read, and the sources and mix it came from.</summary>
    private readonly record struct FullInput(IReadOnlyList<string> Sources, SensorAggregation Aggregation, double Input)
    {
        // As a set: Max and Avg do not depend on the order, so reordering the same sources keeps the floor.
        public bool SameSources(FullInput other) =>
            Aggregation == other.Aggregation && Sources.ToHashSet(StringComparer.Ordinal).SetEquals(other.Sources);
    }

    private sealed class SilentState
    {
        public bool Stopped;
        public Kick? Kick;
        public long? RunningSince;
    }

    /// <param name="Tachometer">The sensor that checks the start; <c>null</c>: the kick only runs its time.</param>
    /// <param name="Rescue">The full speed after a failed restart, held until the fan turns.</param>
    /// <param name="Failed">This kick's own check saw the fan not start. A rescue begins without it: the failed restart
    /// behind it may be from before a reset, and the first speed it sees is from before its write.</param>
    private sealed class Kick
    {
        public long Since;
        public byte Pwm;
        public string? Tachometer;
        public bool Rescue;
        public bool Failed;
        public int StillTicks;
        public long StillSince;
    }

    /// <summary>
    /// How long a setpoint the hysteresis holds goes unwritten. The firmware may take a channel back unnoticed (an EC
    /// after resume, a BIOS SmartFan reset) - without a write nothing would put it back while the temperature stays
    /// in the band.
    /// </summary>
    internal static readonly TimeSpan LatchRefreshInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A held fan read back more than this above its setpoint is left as it is by the refresh: something else cools
    /// harder (an EC's thermal measure), and the latch must not fight it. Wide enough for drivers that quantize.
    /// </summary>
    internal const int RefreshNeverLowerTolerance = 8;

    /// <summary>
    /// Curve writes to one fan that may fail in a row before the loop hands it back and pauses it: a channel the driver
    /// keeps refusing would otherwise flip between manual and auto every tick (the backend hands it back after each
    /// failed write).
    /// </summary>
    internal const int WriteFailureLimit = 3;

    /// <summary>How long a fan stays handed back after <see cref="WriteFailureLimit"/> failed writes before one more try.</summary>
    internal static readonly TimeSpan WriteRetryInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long every pump runs at full speed after the system slept, before its curve takes over: it may have lost its power
    /// and has to start again, and its controller may take a moment to accept a value.
    /// </summary>
    internal static readonly TimeSpan PumpResumeHold = TimeSpan.FromSeconds(10);

    // Failed curve writes in a row per fan, and since when a fan rests after a confirmed hand-back (loop thread only).
    private readonly Dictionary<string, WriteFailures> _writeFailures = new(StringComparer.Ordinal);
    private int _blindTicks;

    // The last readable value of each temperature sensor, kept while it is unreadable (loop thread only). Compared with
    // the limit in force, so a limit raised later also releases a sensor that is no longer near it.
    private readonly Dictionary<string, double> _lastReadable = new(StringComparer.Ordinal);

    // Per curve id: its input the last time every source read, with the sources and mix it was taken from (loop thread
    // only). See InputOf.
    private readonly Dictionary<string, FullInput> _lastFullInput = new(StringComparer.Ordinal);

    // Per fan id: the input at which a partial loss handed the fan to the firmware (loop thread only). It stays there until
    // the input rises a hysteresis band above that, so a curve hovering at its 0 % edge does not switch modes every tick.
    private readonly Dictionary<string, double> _lossHandedBackAt = new(StringComparer.Ordinal);

    // Fans the loop has written a PWM to since it last handed them back (loop thread only). Only these are handed
    // back by full speed where a channel has no auto mode; any other fan is not rewritten tick after tick.
    private readonly HashSet<string> _driven = new(StringComparer.Ordinal);

    // Fans on a channel without an auto mode that the loop handed back by writing full speed, with nothing writing them
    // since that it knows of (loop thread only): reported as full speed, not as hardware auto. Any other write of the
    // loop (WritePwm), an auto that succeeds or fails otherwise, a restore, an owner's release or hardware that came back
    // ends it - what they leave is not that full speed, or not confirmed.
    private readonly HashSet<string> _handedBackAtFullSpeed = new(StringComparer.Ordinal);

    // Fans whose state a sleep of the system left unknown, until a write or a hand-back went through (loop thread only): like
    // _driven they get full speed where auto fails, but they are not the loop's doing, so they do not arm the blind watchdog.
    private readonly HashSet<string> _unconfirmed = new(StringComparer.Ordinal);

    // Since when every pump runs at full speed after a sleep, null once PumpResumeHold is over (loop thread only).
    private long? _pumpsHeldSince;

    // Cause of the last fail-safe trip, kept until a tick reads a temperature below the limit again. Reporting
    // only (ControlTick.FailSafe): without a readable temperature nothing takes the fans out of the safe state.
    private FailSafeState _heldFailSafe;

    // Laufzeit-Steuerhoheit pro Lüfter (von außen per IPC-Thread gesetzt, im Tick vom Loop-Thread
    // gelesen → über _gate synchronisiert). Manuell = fester PWM übersteuert die Kurve; suspendiert =
    // ein anderer Besitzer (Kalibrierung) steuert, der Loop fasst den Lüfter nicht an. A suspension keeps the
    // owner's state, so the tick can report who drives the fan.
    private readonly object _gate = new();
    private readonly Dictionary<string, byte> _manualOverride = new();
    private readonly Dictionary<string, FanControlState> _suspended = new();
    private HashSet<string> _previouslyManual = new();
    // Set by Resume, consumed by the next Tick - see there.
    private bool _released;
    // Set by HandBackToAuto, consumed by the next Tick.
    private readonly HashSet<string> _handBack = new(StringComparer.Ordinal);
    // Set by ReleasePumpLatch, consumed by the next Tick (the monitor itself is loop thread only).
    private readonly HashSet<string> _latchReleases = new(StringComparer.Ordinal);

    public ControlLoop(ISensorBackend sensors, IFanController fans, bool dryRun = false, TimeProvider? time = null)
    {
        _sensors = sensors;
        _fans = fans;
        _dryRun = dryRun;
        _time = time ?? TimeProvider.System;
        _smoother = new TemperatureSmoother(_time);
        _pumps = new PumpMonitor(_time);
    }

    /// <summary>
    /// Discards the hysteresis cache <i>and</i> the smoothing buffers, so the next tick judges every fan afresh - for when
    /// the loop no longer knows what the fans do (every fan was restored to hardware auto). The silent stop forgets its
    /// state too, so an eligible fan is kicked before a low value; a failed restart and a fan that may still stand from a
    /// stop are kept. After a plain config change use <see cref="ConfigChanged"/>.
    /// <para>Loop thread only: the caches it clears are not synchronized.</para>
    /// </summary>
    public void ResetFilters()
    {
        _lastAppliedTemp.Clear();
        _silent.Clear();
        _carried.Clear();
        _writeFailures.Clear(); // a changed config may have fixed what made the writes fail
        _lossHandedBackAt.Clear(); // the fans start over from the curve's value
        _smoother.Reset();
        _pumps.Reset(); // the first readings after a change say nothing about a pump
    }

    /// <summary>
    /// A new config is in force (a save, a profile switch, a calibration result, a daemon setting): like
    /// <see cref="ResetFilters"/>, but the fans keep running as they did - nothing touched them. So the silent stop of each
    /// fan the curve drives carries over to its first curve step after the change: a stop, a kick, its check, the full
    /// speed after a failed restart and the run after a restart go on where nothing they depend on changed (the switch,
    /// the pump marking, the calibration's stop, start, kick and speed sensor, the speed sensor in use), and such a fan
    /// gets no kick of its own. Where something changed, a fan that may stand is kicked at its next write that does not
    /// stop it, eligible or not. The band around the last applied temperature still starts over, and a curve whose source
    /// is unreadable hands the fan back as before; a running fan stays a running one, so it still stops only the
    /// hysteresis below the new curve's 0 % edge. Loop thread only.
    /// </summary>
    public void ConfigChanged()
    {
        _carried.Clear();
        foreach (string fanId in _lastAppliedTemp.Keys)
        {
            if (_keys.TryGetValue(fanId, out StopKey key))
                _carried[fanId] = new Carried(key, _silent.GetValueOrDefault(fanId));
        }
        _lastAppliedTemp.Clear();
        _silent.Clear();
        _writeFailures.Clear(); // a changed config may have fixed what made the writes fail
        _lossHandedBackAt.Clear(); // a start point or another curve may have come with it
        _smoother.Reset();
        _pumps.Reset(); // the first readings after a change say nothing about a pump
    }

    /// <summary>
    /// A channel with a config entry appeared at a rescan: its curve writes it in the next tick even inside the hysteresis
    /// band. With <paramref name="stateUnknown"/> (hardware that came back powered up) a controllable one is also handed
    /// back as if the loop had driven it, wherever no curve drives it (none, switched off, missing, unreadable source,
    /// left alone), so a channel without an auto mode gets full speed rather than keeping its power-on value. Unlike
    /// <see cref="ResetFilters"/> it leaves the smoothing and the pump watch alone: hardware that comes and goes must
    /// not keep restarting the standstill count. Loop thread only.
    /// </summary>
    public void ChannelAppeared(string fanId, bool stateUnknown)
    {
        _lastAppliedTemp.Remove(fanId);
        _carried.Remove(fanId); // what a config change carried over is not what the hardware has now
        _writeFailures.Remove(fanId); // hardware that came back may take writes again
        _handedBackAtFullSpeed.Remove(fanId);
        // Not for a read-only channel: nothing would ever hand it back, and it would keep the blind watchdog armed.
        if (stateUnknown && CanControlSafe(fanId))
            _driven.Add(fanId);
    }

    /// <summary>
    /// The system slept and every fan was just restored to its safe state: pumps stay at full speed for
    /// <see cref="PumpResumeHold"/>, and a fan of <paramref name="stateUnknown"/> no curve drives gets full speed until it
    /// was handed back once - the restore may not have reached it. Not <see cref="ChannelAppeared"/>, which would count each
    /// of them as driven by the loop and so arm the blind watchdog for fans it never touched. With
    /// <see cref="ResetFilters"/>, not instead of it. Loop thread only.
    /// </summary>
    public void ResumedFromSleep(IEnumerable<string> stateUnknown)
    {
        ArgumentNullException.ThrowIfNull(stateUnknown);
        _handedBackAtFullSpeed.Clear();
        if (_dryRun)
            return;
        _unconfirmed.UnionWith(stateUnknown);
        _pumpsHeldSince = _time.GetTimestamp();
    }

    /// <summary>Setzt (oder löscht mit <c>null</c>) einen festen manuellen PWM-Wert für einen Lüfter.</summary>
    public void SetManualOverride(string fanId, byte? pwm)
    {
        lock (_gate)
        {
            if (pwm is { } value) _manualOverride[fanId] = value;
            else _manualOverride.Remove(fanId);
        }
    }

    /// <summary>Whether <paramref name="fanId"/> has a manual override.</summary>
    public bool HasManualOverride(string fanId)
    {
        lock (_gate)
            return _manualOverride.ContainsKey(fanId);
    }

    /// <summary>Drops the manual override of <paramref name="fanId"/>, if it has one.</summary>
    /// <returns>Whether there was one to drop - checked and dropped in one step.</returns>
    public bool ClearManualOverride(string fanId)
    {
        lock (_gate)
            return _manualOverride.Remove(fanId);
    }

    /// <summary>Drops every manual override (no client watching, a fail-safe).</summary>
    /// <returns>Whether there was one to drop.</returns>
    public bool ClearAllManualOverrides()
    {
        lock (_gate)
        {
            if (_manualOverride.Count == 0)
                return false;
            _manualOverride.Clear();
            return true;
        }
    }

    /// <summary>Entzieht dem Loop einen Lüfter (ein anderer Besitzer, z. B. Kalibrierung, steuert ihn).</summary>
    /// <param name="fanId">The fan to take off the loop.</param>
    /// <param name="owner">What the owner does with it, reported as the fan's state: one of
    /// <see cref="FanControlState.Calibrating"/>, <see cref="FanControlState.Identifying"/>,
    /// <see cref="FanControlState.IdentifyThrottled"/>, <see cref="FanControlState.Coupling"/>,
    /// <see cref="FanControlState.CouplingThrottled"/>.</param>
    public void Suspend(string fanId, FanControlState owner)
    {
        lock (_gate)
            _suspended[fanId] = owner;
    }

    /// <summary>Gibt einen suspendierten Lüfter wieder an den Loop zurück.</summary>
    public void Resume(string fanId)
    {
        lock (_gate)
            _released |= _suspended.Remove(fanId);
    }

    /// <summary>
    /// Hands these fans back to hardware auto once, in the next tick, whether or not the loop drove them - for fans whose
    /// config entry was removed, which the loop no longer visits. A fan that has a config entry again in that tick, or
    /// that the tick already acts on (manual, suspended, released from manual, orphaned), is left to that path; a
    /// failure is not retried here.
    /// </summary>
    public void HandBackToAuto(IEnumerable<string> fanIds)
    {
        ArgumentNullException.ThrowIfNull(fanIds);
        lock (_gate)
            _handBack.UnionWith(fanIds);
    }

    /// <summary>
    /// Ends the full-speed hold of a pump that stood (<see cref="PumpMonitor.Latched"/>) in the next tick: the user
    /// acknowledged the standstill or changed the config. From any thread.
    /// </summary>
    public void ReleasePumpLatch(string fanId)
    {
        lock (_gate)
            _latchReleases.Add(fanId);
    }

    /// <summary>Aktuell manuell gesteuerte Lüfter (Kopie) - für die Snapshot-Anzeige.</summary>
    public IReadOnlySet<string> ManualFanIds()
    {
        lock (_gate)
            return _manualOverride.Keys.ToHashSet();
    }

    public ControlTick Tick(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        // 0) Steuerhoheit pro Lüfter thread-sicher kopieren - VOR dem Watchdog, da auch ein rein
        //    manuell gesteuerter Lüfter (ohne Kurve) überwacht werden muss.
        Dictionary<string, byte> manual;
        Dictionary<string, FanControlState> suspended;
        bool released;
        string[] handBack;
        string[] latchReleases;
        lock (_gate)
        {
            manual = new Dictionary<string, byte>(_manualOverride);
            suspended = new Dictionary<string, FanControlState>(_suspended);
            released = _released;
            _released = false;
            handBack = _handBack.ToArray();
            _handBack.Clear();
            latchReleases = _latchReleases.ToArray();
            _latchReleases.Clear();
        }
        foreach (string fanId in latchReleases)
            _pumps.ReleaseLatch(fanId);

        _tachometers = null; // looked up again this tick, if any fan asks for the silent stop

        // An owner hands fans back on firmware auto - calibration even restores the fans it never took. The
        // hysteresis would keep a curve from writing again until the temperature drifts, so forget all of it.
        if (released)
        {
            _lastAppliedTemp.Clear();
            _silent.Clear();
            _carried.Clear();
            _writeFailures.Clear(); // the owner wrote the fans meanwhile: a rest would leave them where it left them
            _handedBackAtFullSpeed.Clear();
            _pumps.Reset();
        }

        // 1) Watchdog hat Vorrang vor jeder Kurven-/Manual-Logik.
        var readings = new TickReadings(_sensors);
        // Before every return below: a stopped pump must be seen in the tick that also trips the temperature watchdog,
        // and while another owner (calibration, identification) drives the fans. A monitor that fails is a pump nobody
        // watches - handled as a stopped one, the safe direction.
        try
        {
            _pumps.Update(config, readings);
        }
        catch (Exception ex)
        {
            _pumps.Fail($"Pump monitoring failed: {ex.Message}");
        }
        double hottest = SensorAggregator.Hottest(readings);
        // Before the over-temperature return: a sensor's reading in the tick that trips must be remembered too.
        string? lost = LostNearLimitSensor(readings, config.FailSafeTempC);

        // 1a) Over-temperature → safe state at once.
        if (!double.IsNaN(hottest) && hottest >= config.FailSafeTempC)
            return FailSafe(hottest, FailSafeState.OverTemperature,
                $"Over-temperature {hottest:0.0} °C ≥ {config.FailSafeTempC:0.0} °C", readings.Values);

        // 1b) Wir steuern aktiv (Kurve ODER manueller Override), können aber KEINE Temperatur lesen
        //     (z. B. alle Sensoren EIO/NaN). „Temperatur unbekannt" ist nicht „alles in Ordnung":
        //     nach einigen Ticks blind in den sicheren Zustand, statt einen festen PWM ohne
        //     Überwachung zu halten. Manuell gesteuerte Lüfter zählen ausdrücklich mit.
        //     A fan that has just left manual control, or any fan the loop drove and has not handed back yet, counts
        //     too: until it is back on the firmware (or at full speed), it may still sit at a PWM the loop wrote.
        //     So does a fan another owner drives (calibration, identification, coupling): their own watchdogs only see
        //     "no temperature at all", not a hot sensor that went missing.
        //     A sensor lost near the limit counts as blind as well. Once the fail-safe has tripped - for whatever
        //     cause - it holds for as long as the loop stays blind: the curves may still see other sensors and would
        //     drive the fans (and a new manual value would be written) in the ticks between two trips.
        bool controlling = !_dryRun
            && (config.Fans.Any(f => f.AssignedCurveId is not null && !FanControlScope.IsLeftAlone(f)) || manual.Count > 0 || suspended.Count > 0
                || _previouslyManual.Count > 0 || _driven.Count > 0);
        if (double.IsNaN(hottest) || lost is not null)
        {
            bool holding = _heldFailSafe != FailSafeState.None;
            if (controlling && (++_blindTicks >= MaxBlindTicks || holding))
                return FailSafe(hottest, FailSafeState.Blind, lost is null
                    ? $"no readable temperature for {_blindTicks} ticks"
                    : $"sensor {lost} no longer readable, last near the limit", readings.Values);
        }
        else
        {
            _blindTicks = 0;
            _heldFailSafe = FailSafeState.None;
        }

        // 1c) A pump stands: every fan at full speed, held every tick - before any curve, manual value or fall-back to
        //     auto could write over it. Not a state of _heldFailSafe: a readable temperature must not release it.
        if (_pumps.Stopped)
            return PumpHold(hottest, readings.Values);

        // Still blind since a trip: the fans the loop skips below sit in the safe state, not on a held curve value.
        // Not reported while the loop controls nothing (no curve, no manual fan, dry run) - the watchdog then has
        // nothing to guard.
        FailSafeState failSafe = controlling ? _heldFailSafe : FailSafeState.None;

        var actions = new List<FanAction>();

        // 2) Fans another owner drives (calibration, identification, coupling): the loop keeps its hands off.
        //    Recorded for every suspended fan, also one without a config entry (identify throttles them all).
        foreach (var (fanId, owner) in suspended)
            actions.Add(FanAction.Skipped(fanId, owner, owner.ToString()));

        // 2a) A pump that stood and turns again stays at full speed - ahead of a manual value or its curve, which may be
        //     what stalled it. A calibration the user started on it keeps it (its own stall check guards the pump).
        foreach (string fanId in _pumps.Latched)
        {
            if (!suspended.ContainsKey(fanId))
                HoldLatchedPump(fanId, actions);
        }

        // 2b) Manuelle Overrides (GUI) übersteuern die Kurve - fester PWM (Watchdog hat oben geschützt).
        foreach (var (fanId, requested) in manual)
        {
            if (suspended.ContainsKey(fanId) || _pumps.Latched.Contains(fanId))
                continue;
            _lastAppliedTemp.Remove(fanId);
            // A pump is written - and reported - at its floor, never at what was asked for below it.
            byte pwm = !_pumps.PumpIds.Contains(fanId) ? requested
                : HoldsPumpsAfterResume() ? byte.MaxValue
                : PumpProtection.Floor(requested);

            if (_dryRun)
            {
                actions.Add(FanAction.Manual(fanId, pwm));
                continue;
            }
            try
            {
                WritePwm(new FanId(fanId), pwm);
                _driven.Add(fanId);
                // The channel holds this value now, not the hand-back: once released, a rest would leave it there.
                _writeFailures.Remove(fanId);
                actions.Add(FanAction.Manual(fanId, pwm));
            }
            catch (Exception ex)
            {
                actions.Add(FanAction.Failed(fanId, ex.Message));
            }
        }

        // Lüfter, die seit dem letzten Tick die manuelle Steuerung verlassen haben → Hysterese verwerfen,
        // damit die Kurve sie sofort wieder übernimmt. A fan without a config entry has no curve to take over and
        // step 3 never visits it: put it back on firmware auto here, or it would keep its last manual PWM. If that
        // fails it stays tracked and is retried next tick.
        var tracked = new HashSet<string>(manual.Keys);
        foreach (string fanId in _previouslyManual)
        {
            if (manual.ContainsKey(fanId))
                continue;
            _lastAppliedTemp.Remove(fanId);
            if (!suspended.ContainsKey(fanId) && !HasConfigEntry(config, fanId)
                && !FallBackToAuto(fanId, "manual ended, no config → auto", actions))
                tracked.Add(fanId);
        }

        // A fan the loop drove that has lost its config entry (e.g. after a reload from file) would keep its last
        // PWM: step 3 never visits it again. Hand it back once; until that succeeds it stays in _driven and is
        // retried. Fans released from manual control above are skipped here, so none is handled twice.
        List<string>? orphans = null;
        foreach (string fanId in _driven)
        {
            if (!manual.ContainsKey(fanId) && !suspended.ContainsKey(fanId) && !_previouslyManual.Contains(fanId)
                && !HasConfigEntry(config, fanId))
                (orphans ??= new List<string>()).Add(fanId);
        }
        if (orphans is not null)
        {
            foreach (string fanId in orphans)
                FallBackToAuto(fanId, "no longer in the config → auto", actions);
        }
        _previouslyManual = tracked;

        // Fans whose entry was removed on purpose: the orphan check above only reaches fans the loop drove since their
        // last hand-back. These get one hand-back either way, unless the tick already acted on them.
        foreach (string fanId in handBack)
        {
            if (!HasConfigEntry(config, fanId) && !actions.Any(a => a.FanId == fanId))
                FallBackToAuto(fanId, "removed from the config → auto", actions);
        }

        // 3) Pro geregeltem Lüfter die Kurve anwenden (außer manuell/suspendiert). Jeder Lüfter ist gegen
        //    die anderen isoliert: ein unerwarteter Fehler bei einem Kanal degradiert zu FanAction.Failed
        //    für DIESEN Lüfter, statt den ganzen Tick (und damit die Regelung aller übrigen) abzureißen.
        //    curveInputs caches the smoothed input per curve for this tick - see InputOf.
        var curveInputs = new Dictionary<string, CurveInput>(StringComparer.Ordinal);
        ForgetFailedRestartsWithoutTheSwitch(config);
        foreach (var fan in config.Fans)
        {
            try
            {
                ApplyFanCurve(fan, config, manual, suspended, actions, curveInputs, readings, failSafe);
            }
            catch (Exception ex)
            {
                // A fan the curve left where it may stand (stopped, below its start point) would stay there, unwatched by
                // its curve, for as long as this keeps failing: hand it to the firmware instead.
                bool handedBack = false;
                try
                {
                    handedBack = MayStand(fan) && FallBackToAuto(fan.FanId, $"{ex.Message} → auto", actions);
                }
                catch
                {
                    // reported as failed below
                }
                if (!handedBack)
                    actions.Add(FanAction.Failed(fan.FanId, ex.Message));
            }
        }

        _carried.Clear(); // a fan this tick did not drive by its curve has nothing left to carry
        var tick = new ControlTick(FailSafeTriggered: false, hottest, actions, FailSafe: failSafe,
            UnwatchedPumps: _pumps.Unwatched, LatchedPumps: LatchedPumps());
        return tick with
        {
            Readings = readings.Values,
            CurveInputs = curveInputs,
            SilentStop = SilentStopReport(actions) ?? tick.SilentStop,
        };
    }

    /// <summary>
    /// Wendet die zugeordnete Kurve auf einen einzelnen Lüfter an (Auto-Fallback / Hysterese / Clamp / Write).
    /// Aus <see cref="Tick"/> ausgelagert, damit jeder Lüfter dort in einem eigenen try/catch isoliert läuft.
    /// </summary>
    private void ApplyFanCurve(
        FanConfig fan, AppConfig config, IReadOnlyDictionary<string, byte> manual,
        IReadOnlyDictionary<string, FanControlState> suspended, List<FanAction> actions,
        Dictionary<string, CurveInput> curveInputs, ISensorBackend readings, FailSafeState failSafe)
    {
        if (suspended.ContainsKey(fan.FanId))
            return; // already recorded with its owner in Tick
        if (_pumps.Latched.Contains(fan.FanId))
            return; // held at full speed in Tick
        if (manual.ContainsKey(fan.FanId))
            return; // bereits manuell gesetzt

        // Ohne Kurven-Zuordnung den Lüfter NICHT einfrieren (reines Überspringen hielte einen zuvor
        // gesetzten Manuell-/Kurven-PWM), sondern aktiv auf Hardware-Auto stellen - die Firmware regelt.
        if (fan.AssignedCurveId is null)
        {
            FallBackToAuto(fan.FanId, "no curve → auto", actions);
            return;
        }

        // A fan the user does not let LinFan control goes to the firmware the same way, whatever curve the profile
        // still assigns it.
        if (FanControlScope.IsLeftAlone(fan))
        {
            FallBackToAuto(fan.FanId, "not controlled by LinFan → auto", actions);
            return;
        }

        var curve = config.Curves.FirstOrDefault(c => c.Id == fan.AssignedCurveId);
        if (curve is null)
        {
            // A dangling id (e.g. after a profile switch removed the curve) must behave like "no
            // curve": skipping would freeze the fan at its last written PWM. This keeps the
            // invariant in ONE place instead of in every config writer.
            FallBackToAuto(fan.FanId, $"curve {fan.AssignedCurveId} missing → auto", actions);
            return;
        }

        // Deaktivierte Kurve: ebenfalls auf Hardware-Auto stellen statt den letzten PWM zu halten.
        if (!curve.Enabled)
        {
            FallBackToAuto(fan.FanId, "curve disabled → auto", actions, curve.Id);
            return;
        }

        if (IsResting(fan.FanId, curve.Id, actions))
            return;

        string id = fan.FanId;
        bool pump = _pumps.PumpIds.Contains(id);
        CurveInput input = InputOf(curve, curveInputs, readings);
        double temp = input.Value;

        if (pump && HoldsPumpsAfterResume())
        {
            // A pump: full speed. Without the curve's id - with it the state says the curve is off or reads no source.
            FallBackToAuto(id, "resumed from sleep", actions);
            return;
        }

        bool mayStand = _mayStand.TryGetValue(id, out bool restartFailedBefore);
        // The sensor its kick is checked with: looked up for a fan that asks for the silent stop or may still stand from it.
        string? tach = fan.StopAtZero || mayStand ? CurrentTachometer(id, config) : null;
        StopKey key = KeyOf(fan, pump, fan.StopAtZero ? tach : null);

        // Without a setpoint the curve has not driven the fan since its state was last lost (an owner's release, the
        // fail-safe, a manual value, a hand-back, hardware that came back, a restore): the fan may stand - firmware
        // zero-RPM included - and nothing the silent stop remembered still holds. A config change alone loses nothing
        // where nothing the silent stop depends on changed (ConfigChanged).
        bool unknown = !_lastAppliedTemp.ContainsKey(id);
        if (_carried.Remove(id, out Carried carried) && carried.Key == key)
        {
            if (carried.State is { } state)
                _silent[id] = state;
            unknown = false;
        }
        else if (unknown)
            _silent.Remove(id);
        _keys[id] = key;
        if (_restartFailed.TryGetValue(id, out StopKey failedWith) && failedWith != key)
            _restartFailed.Remove(id); // recalibrated, switched, another sensor: it gets its chance again
        _silent.TryGetValue(id, out SilentState? silent);
        bool eligible = fan.StopAtZero && !_restartFailed.ContainsKey(id) && SilentStop.IsEligible(fan, tach, pump);
        // A source of the curve reads no value while others still do: as for a curve whose every source is gone, the fan
        // neither stops nor runs below its calibrated start - it may stand while nobody knows how hot that source is.
        string? lost = input.IsPartialLoss ? string.Join(", ", input.MissingSources) : null;

        bool stopped = silent?.Stopped == true;

        // What the curve asks for now: a stop at the calibrated stop PWM, or its value within the fan's limits.
        (bool Stop, byte Pwm) Target()
        {
            var shape = new Curve(curve.Name, curve.Points, curve.InterpolationMode);
            // After a restart the fan runs a while before it may stop again; that only delays a stop.
            bool justStarted = silent?.RunningSince is { } since && _time.GetElapsedTime(since) < SilentStop.MinRunTime;
            // A running fan stops only once it is cooler than the zone's edge by the hysteresis, a stopped one starts right
            // above the edge: with one threshold for both, a temperature resting on it would stop and kick the fan forever.
            double stopTemp = unknown || stopped ? temp : temp + curve.HysteresisC;
            if (eligible && lost is null && !justStarted
                && SilentStop.InStopZone(curve.Points, stopTemp, CurveEngine.Evaluate(shape, stopTemp)))
                return (true, fan.Calibration!.StopPwm!.Value);
            byte pwm = ClampToFan(CurveEngine.PercentToPwm(CurveEngine.Evaluate(shape, temp)), fan);
            return (false, lost is not null && SilentStop.CalibratedStart(fan.Calibration) is { } start && pwm < start
                ? start
                : pwm);
        }

        // A kick in progress is held and checked before anything else - also while the source is unreadable - and the
        // hysteresis never keeps it: once the fan turns, the curve takes over at once.
        bool force = false;
        if (silent?.Kick is { } kick)
        {
            (bool Stop, byte Pwm)? wanted = double.IsNaN(temp) ? null : Target();
            if (HoldKick(fan, curve.Id, temp, silent, kick, key, tach, wanted is { Stop: false } w ? w.Pwm : null, pump,
                    readings, actions))
            {
                // A kick carried over a config change has no setpoint yet: the curve's value is it, as for a new kick -
                // its floor where the curve would stop the fan, which the kick has just started.
                if (wanted is { } target && !_lastAppliedTemp.ContainsKey(id))
                    _lastAppliedTemp[id] = new AppliedSetpoint(temp, target.Stop ? ClampToFan(0, fan) : target.Pwm,
                        _time.GetTimestamp());
                return;
            }
            silent.Kick = null;
            _mayStand.Remove(id);
            mayStand = false;
            if (!kick.Rescue)
                silent.RunningSince = _time.GetTimestamp();
            force = true;
        }

        if (double.IsNaN(temp))
        {
            string srcs = curve.SourceSensorIds.Count == 0 ? "-" : string.Join(", ", curve.SourceSensorIds);
            if (failSafe != FailSafeState.None)
                actions.Add(FanAction.Skipped(fan.FanId, FanControlState.FailSafe, $"sensor {srcs} n/a"));
            else if (_lastAppliedTemp.TryGetValue(id, out AppliedSetpoint below)
                     && SilentStop.CalibratedStart(fan.Calibration) is { } start && below.Pwm < start)
                // Never held blind below where the fan starts - a stop included: it may stand while nobody knows how hot
                // its source is. It runs at its start point instead (its minimum where that is higher), held like any setpoint
                // from then on - also by the band once the source is back.
                HoldAtStart(fan, curve.Id, below with { Pwm = Math.Max(start, fan.MinPwm) }, silent, eligible || mayStand ? tach : null,
                    kick: eligible || mayStand || stopped, restartFailedBefore, $"sensor {srcs} n/a",
                    actions);
            else if (_lastAppliedTemp.TryGetValue(fan.FanId, out AppliedSetpoint holding) && holding.Pwm > 0)
            {
                // The setpoint stays in force while the source is unreadable, so it is latched like a held one.
                if (RefreshSetpoint(fan.FanId, holding, curve.Id, actions, everyTick: pump || force))
                    actions.Add(FanAction.Skipped(fan.FanId, FanControlState.CurveHolding, $"sensor {srcs} n/a", curve.Id));
            }
            else
                // The curve has not driven the fan since it was last reset (manual release, profile switch, config
                // change, coordinator release): holding would keep whatever the fan has - a manual 0 included - for as
                // long as the source stays unreadable, unnoticed while other sensors keep the watchdog seeing. A held 0
                // (a curve at 0 % on a fan with no minimum) is no better: the fan may stand while nobody knows how hot
                // its source is.
                FallBackToAuto(fan.FanId, $"sensor {srcs} n/a → auto", actions, curve.Id);
            return;
        }

        (bool stop, byte pwm) = Target();
        if (lost is null)
            _lossHandedBackAt.Remove(id);
        else if (pwm == 0 || (_lossHandedBackAt.TryGetValue(id, out double handedBackAt)
                              && temp < handedBackAt + curve.HysteresisC))
        {
            // No start point to hold it at: a 0 would leave it standing - the firmware decides instead, as for a curve
            // whose every source is gone.
            _lossHandedBackAt.TryAdd(id, temp);
            FallBackToAuto(id, $"sensor {lost} n/a → auto", actions, curve.Id);
            return;
        }
        else
            _lossHandedBackAt.Remove(id);

        // Hysteresis: small changes are ignored, so the fan does not hunt. Not for a pump: firmware auto may stand
        // it still, so its setpoint is written every tick - a takeover lasts one tick, not a latch interval. Nor for
        // entering or leaving a stop: Target has its own hysteresis for that, and a stop the curve no longer asks for (above
        // 0 %, out of its 0 % zone, no longer eligible) ends at once.
        if (!force && !pump
            && _lastAppliedTemp.TryGetValue(fan.FanId, out AppliedSetpoint last)
            && Math.Abs(temp - last.Temp) < curve.HysteresisC
            && stopped == stop
            // While a source is lost the band never keeps a value below what the loss allows (see Target).
            && !(lost is not null && last.Pwm < pwm && (last.Pwm == 0
                 || (SilentStop.CalibratedStart(fan.Calibration) is { } lossStart && last.Pwm < lossStart))))
        {
            if (RefreshSetpoint(fan.FanId, last, curve.Id, actions))
                actions.Add(stopped
                    ? FanAction.Stopped(id, FanActionKind.Held, curve.Id, temp, LastPwm(fan))
                    : FanAction.Held(fan.FanId, curve.Id, temp, LastPwm(fan)));
            return;
        }

        if (_dryRun)
        {
            _lastAppliedTemp[fan.FanId] = new AppliedSetpoint(temp, pwm, _time.GetTimestamp());
            SetStopped(id, stop);
            actions.Add(stop
                ? FanAction.Stopped(id, FanActionKind.DryRun, curve.Id, temp, pwm)
                : FanAction.DryRun(fan.FanId, curve.Id, temp, pwm));
            return;
        }

        // Leaving a stop is always a kick - at least the kick PWM, more if the curve asks for it - so the start is checked
        // and the fan runs a while before it may stop again; so is the first write to a fan that may still stand from one,
        // whatever made the loop forget it, checked with the sensor it has now, eligible or not. One whose restart failed
        // before goes straight back to full speed until it turns. After a state the loop does not know, an eligible fan
        // is kicked where the curve's value may not start it.
        byte kickPwm = SilentStop.KickPwm(fan.Calibration);
        if (!stop && (stopped || mayStand || (unknown && eligible && pwm < kickPwm)))
        {
            StartKick(fan, curve.Id, new AppliedSetpoint(temp, pwm, _time.GetTimestamp()), silent,
                eligible || mayStand ? tach : null, Math.Max(kickPwm, pwm), restartFailedBefore, FanControlState.Curve, null,
                actions);
            return;
        }

        try
        {
            WritePwm(new FanId(fan.FanId), pwm);
            _driven.Add(fan.FanId);
            _writeFailures.Remove(fan.FanId);
            _lastAppliedTemp[fan.FanId] = new AppliedSetpoint(temp, pwm, _time.GetTimestamp());
            SetStopped(id, stop);
            actions.Add(stop
                ? FanAction.Stopped(id, FanActionKind.Applied, curve.Id, temp, pwm)
                : FanAction.Applied(fan.FanId, curve.Id, temp, pwm));
        }
        catch (Exception ex)
        {
            WriteFailed(fan.FanId, ex.Message, curve.Id, actions);
        }
    }

    /// <summary>Records whether the curve's last write stopped the fan (kept only for fans the silent stop concerns).</summary>
    private void SetStopped(string fanId, bool stop)
    {
        if (stop)
        {
            if (!_silent.TryGetValue(fanId, out SilentState? state))
                _silent[fanId] = state = new SilentState();
            state.Stopped = true;
            state.RunningSince = null;
            if (!_dryRun)
                _mayStand.TryAdd(fanId, false);
        }
        else if (_silent.TryGetValue(fanId, out SilentState? state))
            state.Stopped = false;
    }

    /// <summary>
    /// A fan held blind below its calibrated start point (<paramref name="atStart"/> carries that point) is written its
    /// start point - with a kick first where the silent stop concerns it (<paramref name="kick"/>) - and held there like any
    /// setpoint from then on. A dry run only reports.
    /// </summary>
    private void HoldAtStart(
        FanConfig fan, string curveId, AppliedSetpoint atStart, SilentState? silent, string? tach, bool kick, bool rescue,
        string note, List<FanAction> actions)
    {
        string id = fan.FanId;
        if (!_dryRun && ReadPwm(id) > atStart.Pwm + RefreshNeverLowerTolerance)
        {
            // Something else runs the fan clearly faster (an EC cooling harder): no write lowers it. The start point is
            // the setpoint from now on, refreshed by the usual rule.
            _lastAppliedTemp[id] = atStart with { At = _time.GetTimestamp() };
            if (silent is not null)
                silent.Stopped = false;
            actions.Add(FanAction.Skipped(id, FanControlState.CurveHolding, $"{note} → start point, runs faster", curveId));
            return;
        }
        if (!_dryRun && kick)
        {
            StartKick(fan, curveId, atStart, silent, tach, Math.Max(SilentStop.KickPwm(fan.Calibration), atStart.Pwm),
                rescue, FanControlState.CurveHolding, note, actions);
            return;
        }
        if (!RefreshSetpoint(id, atStart, curveId, actions, everyTick: true))
            return;
        if (silent is not null)
            silent.Stopped = false;
        actions.Add(FanAction.Skipped(id, FanControlState.CurveHolding, $"{note} → start point", curveId));
    }

    /// <summary>
    /// Writes a kick (<paramref name="kick"/>, see <see cref="SilentStop.KickPwm"/>) and starts holding it
    /// (<see cref="HoldKick"/>). The setpoint recorded is the curve's (<paramref name="setpoint"/>), never the kick: a
    /// refresh must not write it again. <paramref name="tach"/> checks the start afterwards; without one the kick only
    /// runs its time. <paramref name="rescue"/>: a restart failed before - full speed, held until the fan turns.
    /// </summary>
    private void StartKick(
        FanConfig fan, string curveId, AppliedSetpoint setpoint, SilentState? silent, string? tach, byte kick, bool rescue,
        FanControlState state, string? note, List<FanAction> actions)
    {
        string id = fan.FanId;
        if (rescue)
            kick = byte.MaxValue;
        try
        {
            // Manual first, as a refresh does: after a stop or a hand-back the channel may not be manual any more. A
            // backend that cannot set the mode on its own still takes the value write, which switches where it must.
            _handedBackAtFullSpeed.Remove(id);
            try
            {
                _fans.SetMode(new FanId(id), FanMode.Manual);
            }
            catch (Exception ex) when (ex is NotSupportedException or IOException)
            {
                // the value write decides
            }
            WritePwm(new FanId(id), kick);
            _driven.Add(id);
            _writeFailures.Remove(id);
            long now = _time.GetTimestamp();
            _lastAppliedTemp[id] = setpoint with { At = now };
            if (silent is null)
                _silent[id] = silent = new SilentState();
            silent.Stopped = false;
            silent.RunningSince = null;
            silent.Kick = new Kick { Since = now, Pwm = kick, Tachometer = tach, Rescue = rescue };
            _mayStand.TryAdd(id, false); // until it is seen turning
            // A rescue is a start like any other until its own check fails (HoldKick); a failed restart the loop still
            // remembers is reported all the same (SilentStopReport).
            actions.Add(new FanAction(id, FanActionKind.Applied, setpoint.Temp, kick, state, curveId, note)
            { SilentStop = SilentStopPhase.Starting });
        }
        catch (Exception ex)
        {
            WriteFailed(id, ex.Message, curveId, actions);
        }
    }

    /// <summary>
    /// Holds a kick for <see cref="SilentStop.KickTime"/>, then until the fan's speed sensor shows it turning. One that does
    /// not turn within <see cref="SilentStop.RestartFailTicks"/> ticks and <see cref="SilentStop.RestartFailTime"/> (an
    /// unreadable speed or a tach glitch counts as standing) failed to start: it gets full speed until it turns, and its
    /// silent stop is off until what it depends on changes (<see cref="StopKey"/>: a recalibration, the switch, the speed
    /// sensor). A rescue (<see cref="Kick.Rescue"/>) is held at full speed throughout and reports the failed restart only
    /// once its own check fails. A curve that asks for more than the kick meanwhile gets it. Returns
    /// whether the kick goes on; <c>false</c> hands the fan back to its curve.
    /// </summary>
    /// <param name="tach">The fan's speed sensor now, if it has one: it checks the start from now on - a config change
    /// may have corrected the one the kick began with, and with the switch off that change does not end the kick.</param>
    private bool HoldKick(
        FanConfig fan, string curveId, double temp, SilentState silent, Kick kick, StopKey key, string? tach, byte? wanted,
        bool pump, ISensorBackend readings, List<FanAction> actions)
    {
        string id = fan.FanId;
        FanControlState state = double.IsNaN(temp) ? FanControlState.CurveHolding : FanControlState.Curve;
        kick.Tachometer = tach ?? kick.Tachometer;
        long now = _time.GetTimestamp();
        if (_time.GetElapsedTime(kick.Since, now) >= SilentStop.KickTime)
        {
            if (kick.Tachometer is null || Turns(fan, kick.Tachometer, readings))
                return false;
            if (!kick.Failed && StandsStill(kick, now))
            {
                _restartFailed[id] = key;
                _mayStand[id] = true;
                try
                {
                    WritePwm(new FanId(id), byte.MaxValue);
                    _driven.Add(id);
                    _writeFailures.Remove(id);
                    // A rescue already runs at full speed: it keeps its time, only what it reports changes.
                    if (kick.Rescue)
                        kick.Failed = true;
                    else
                        silent.Kick = new Kick
                        {
                            Since = now,
                            Pwm = byte.MaxValue,
                            Tachometer = kick.Tachometer,
                            Rescue = true,
                            Failed = true,
                        };
                    actions.Add(new FanAction(id, FanActionKind.Applied, temp, byte.MaxValue, state, curveId,
                        $"did not start at pwm {kick.Pwm} - full speed, silent stop off until recalibrated")
                    { SilentStop = SilentStopPhase.RestartFailed });
                }
                catch (Exception ex)
                {
                    WriteFailed(id, ex.Message, curveId, actions); // the next tick tries again
                }
                return true;
            }
        }

        SilentStopPhase phase = kick.Failed ? SilentStopPhase.RestartFailed : SilentStopPhase.Starting;
        // A pump's value is written every tick, as without a kick: its firmware auto may stand it still.
        if (wanted > kick.Pwm || pump)
        {
            byte write = wanted > kick.Pwm ? wanted.Value : kick.Pwm;
            try
            {
                WritePwm(new FanId(id), write);
                _driven.Add(id);
                _writeFailures.Remove(id);
                kick.Pwm = write;
                actions.Add(new FanAction(id, FanActionKind.Applied, temp, write, state, curveId) { SilentStop = phase });
            }
            catch (Exception ex)
            {
                WriteFailed(id, ex.Message, curveId, actions);
            }
            return true;
        }
        actions.Add(new FanAction(id, FanActionKind.Held, temp, kick.Pwm, state, curveId) { SilentStop = phase });
        return true;
    }

    /// <summary>Counts one more tick without a turn since the kick's time ran out; whether the restart failed.</summary>
    private bool StandsStill(Kick kick, long now)
    {
        if (kick.StillTicks++ == 0)
            kick.StillSince = now;
        return kick.StillTicks >= SilentStop.RestartFailTicks
               && _time.GetElapsedTime(kick.StillSince, now) >= SilentStop.RestartFailTime;
    }

    /// <summary>
    /// Whether <paramref name="sensor"/> shows the fan turning: a readable speed from
    /// <see cref="CalibrationService.SpinThresholdRpm"/> on that is no tach glitch (<see cref="PumpProtection.GlitchCeiling"/>).
    /// </summary>
    private static bool Turns(FanConfig fan, string sensor, ISensorBackend readings)
    {
        double rpm;
        try { rpm = readings.ReadValue(new SensorId(sensor)); }
        catch { return false; }
        return !double.IsNaN(rpm) && rpm >= CalibrationService.SpinThresholdRpm
               && rpm <= PumpProtection.GlitchCeiling(fan, sensor);
    }

    /// <summary>
    /// The speed sensor each fan is read from this tick (<see cref="FanTachometers"/>), looked up once per tick and only
    /// when a fan asks for the silent stop. A backend that cannot list its fans gives none - no fan is eligible then.
    /// </summary>
    private string? CurrentTachometer(string fanId, AppConfig config)
    {
        if (_tachometers is null)
        {
            _tachometers = new Dictionary<string, string?>(StringComparer.Ordinal);
            try
            {
                var resolver = new FanTachometers(config.Fans);
                foreach (FanDescriptor descriptor in _fans.DiscoverFans())
                    _tachometers.TryAdd(descriptor.Id.Value, resolver.Of(descriptor)?.Value);
            }
            catch
            {
                _tachometers.Clear();
            }
        }
        return _tachometers.GetValueOrDefault(fanId);
    }

    /// <summary>
    /// A failed restart is reported only while the fan still asks for the silent stop: an entry that is gone or has the
    /// switch off has none to lose, whatever drives the fan now (the curve step, which compares the rest, may never run).
    /// </summary>
    private void ForgetFailedRestartsWithoutTheSwitch(AppConfig config)
    {
        if (_restartFailed.Count == 0)
            return;
        foreach (string fanId in _restartFailed.Keys.ToList())
        {
            if (!config.Fans.Any(f => f.FanId == fanId && f.StopAtZero))
                _restartFailed.Remove(fanId);
        }
    }

    private static StopKey KeyOf(FanConfig fan, bool pump, string? tach)
    {
        FanCalibration? cal = fan.Calibration;
        return new StopKey(fan.StopAtZero, pump || fan.IsPump, cal?.StopPwm, SilentStop.CalibratedStart(cal),
            SilentStop.KickPwm(cal), cal?.Tachometer, tach);
    }

    /// <summary>
    /// Whether a fan whose curve step failed with an unexpected error may stand where the curve left it: stopped, below its
    /// calibrated start point, or - without one - at 0. Reads only what the loop stored; never throws.
    /// </summary>
    private bool MayStand(FanConfig fan)
    {
        if (_mayStand.ContainsKey(fan.FanId))
            return true; // the silent stop stopped or kicked it and has not seen it turn since, whatever was reset
        if (!_lastAppliedTemp.TryGetValue(fan.FanId, out AppliedSetpoint last))
            return false; // the curve holds nothing: whatever drives the fan now is not its stop
        if (_silent.TryGetValue(fan.FanId, out SilentState? silent) && silent.Stopped)
            return true;
        return SilentStop.CalibratedStart(fan.Calibration) is { } start ? last.Pwm < start : last.Pwm == 0;
    }

    /// <summary>What a tick reports of the silent stop: the kicks it ran and the fans whose restart failed.</summary>
    private IReadOnlyDictionary<string, SilentStopPhase>? SilentStopReport(IEnumerable<FanAction> actions)
    {
        Dictionary<string, SilentStopPhase>? report = null;
        foreach (FanAction action in actions)
        {
            if (action.SilentStop is { } phase)
                (report ??= new Dictionary<string, SilentStopPhase>(StringComparer.Ordinal))[action.FanId] = phase;
        }
        foreach (string fanId in _restartFailed.Keys)
            (report ??= new Dictionary<string, SilentStopPhase>(StringComparer.Ordinal))[fanId] = SilentStopPhase.RestartFailed;
        return report;
    }

    /// <summary>
    /// The temperature a curve is evaluated at: its sources aggregated, then smoothed over the curve's
    /// window. Computed once per curve per tick and cached in <paramref name="cache"/> - several fans may
    /// share a curve, and the smoother must not be fed twice per tick (nor may the fans disagree about the
    /// value in the same tick).
    /// <para>
    /// An unreadable input (<see cref="double.NaN"/>) never reaches the smoother and is handed straight
    /// back: the caller then skips the fan exactly as before, instead of regulating on what is left in the
    /// buffer. "Temperature unknown" must not be smoothed into "temperature fine".
    /// </para>
    /// <para>
    /// A curve whose fans are all manual or suspended is not evaluated at all, so its sample series thins
    /// out for that stretch and the next mean leans on what is left. Accepted: sample ageing bounds it to
    /// one window, and feeding curves nobody is regulating would mean reading sensors for nothing.
    /// </para>
    /// <para>
    /// While some but not all of the sources read, the input never falls below what it was the last time all of them
    /// read: the lost one may have been the hot one (under Max as under Avg) and may still be heating up, unseen by the
    /// watchdog once it has no value. The remaining sources may still raise it. Like the hold for a curve whose every
    /// source is gone, only for a loss the loop saw happen: a source that never read since the start or the last change
    /// of the curve's sources or mix leaves the input to the ones that read. The floor is the input of the last tick the
    /// curve was evaluated with every source readable - not newer if all its fans were manual or suspended meanwhile.
    /// While the loss lasts, the curve's fans neither stop nor run below their start point (<see cref="CurveInput.IsPartialLoss"/>).
    /// </para>
    /// </summary>
    private CurveInput InputOf(CurveConfig curve, Dictionary<string, CurveInput> cache, ISensorBackend readings)
    {
        if (cache.TryGetValue(curve.Id, out CurveInput? cached))
            return cached;

        double[] values = curve.SourceSensorIds.Select(id => SensorAggregator.ReadOrNaN(readings, id)).ToArray();
        double raw = SensorAggregator.Aggregate(values, curve.Aggregation);
        if (!double.IsNaN(raw))
        {
            var sources = new FullInput(curve.SourceSensorIds, curve.Aggregation, raw);
            if (!values.Any(double.IsNaN))
                _lastFullInput[curve.Id] = sources;
            else if (_lastFullInput.TryGetValue(curve.Id, out FullInput full) && full.SameSources(sources))
                raw = Math.Max(raw, full.Input);
        }
        double value = double.IsNaN(raw) ? raw : _smoother.Smooth(curve.Id, raw, curve.SmoothingSeconds);
        var input = new CurveInput(value, curve.SourceSensorIds.Where((_, i) => double.IsNaN(values[i])).ToList());
        cache[curve.Id] = input;
        return input;
    }

    /// <summary>
    /// Remembers each temperature sensor's last readable value and returns a sensor that is unreadable now although it
    /// last read within <see cref="LostSensorMarginC"/> of <paramref name="limit"/>, or <c>null</c>. The value is kept
    /// while the sensor is unreadable, so the loss keeps counting until it reads again.
    /// </summary>
    private string? LostNearLimitSensor(ISensorBackend readings, double limit)
    {
        IReadOnlyList<SensorDescriptor> sensors;
        try { sensors = readings.DiscoverSensors(); }
        catch { return null; } // the watchdog already sees no temperature at all then

        string? lost = null;
        foreach (SensorDescriptor sensor in sensors)
        {
            if (sensor.Kind != SensorKind.Temperature)
                continue;
            string id = sensor.Id.Value;
            double value;
            try { value = readings.ReadValue(sensor.Id); }
            catch { value = double.NaN; }

            if (!double.IsNaN(value))
                _lastReadable[id] = value;
            else if (_lastReadable.TryGetValue(id, out double last) && last >= limit - LostSensorMarginC)
                lost ??= id;
        }
        return lost;
    }

    private ControlTick FailSafe(
        double hottest, FailSafeState cause, string reason, IReadOnlyDictionary<string, double> readings)
    {
        _heldFailSafe = cause;
        if (!_dryRun) // a dry run writes nothing - the fans are whoever else's, a live daemon's included
            _fans.RestoreDefaults();
        _driven.Clear(); // RestoreDefaults has handed every fan back
        _handedBackAtFullSpeed.Clear();
        // A pump never goes back to firmware auto (the guard keeps it at full speed); and if it also stands, so does
        // every other fan. After the clear: HoldFullSpeed tracks what it writes, so a fan without a config entry is handed
        // back later.
        if (!_dryRun && _pumps.Stopped)
            HoldFullSpeed();
        _lastAppliedTemp.Clear();
        _silent.Clear();
        _carried.Clear();
        _smoother.Reset(); // wie jeder „vergiss den Regelzustand"-Pfad: nach dem Fail-Safe nicht über Werte von davor mitteln
        _blindTicks = 0;
        lock (_gate)
            _manualOverride.Clear(); // nach Fail-Safe nicht automatisch in den Manual-Zustand zurück
        var tick = new ControlTick(FailSafeTriggered: true, hottest, Array.Empty<FanAction>(), reason, cause,
            _pumps.Unwatched, _pumps.Stopped ? null : LatchedPumps());
        return tick with { Readings = readings, SilentStop = SilentStopReport([]) ?? tick.SilentStop };
    }

    /// <summary>
    /// The pump fail-safe: every controllable fan at full speed, written again every tick (idempotent), the pump
    /// included. Nothing else writes in this tick - a manual value, a curve or a hand-back to auto would take the speed
    /// away again. A dry run only reports.
    /// </summary>
    private ControlTick PumpHold(double hottest, IReadOnlyDictionary<string, double> readings)
    {
        if (!_dryRun)
            HoldFullSpeed();
        _lastAppliedTemp.Clear();
        _silent.Clear();
        _carried.Clear();
        lock (_gate)
            _manualOverride.Clear();
        var tick = new ControlTick(FailSafeTriggered: true, hottest, Array.Empty<FanAction>(), _pumps.Reason,
            FailSafeState.PumpStopped, _pumps.Unwatched);
        return tick with { Readings = readings, SilentStop = SilentStopReport([]) ?? tick.SilentStop };
    }

    /// <summary>
    /// Writes full speed to a latched pump (<see cref="PumpMonitor.Latched"/>), every tick like the standstill hold. Its
    /// hysteresis is dropped, so its curve takes over afresh once the latch is released.
    /// </summary>
    private void HoldLatchedPump(string fanId, List<FanAction> actions)
    {
        _lastAppliedTemp.Remove(fanId);
        if (!CanControlSafe(fanId))
        {
            actions.Add(FanAction.Skipped(fanId, FanControlState.NotControllable, "read-only"));
            return;
        }
        if (_dryRun)
        {
            actions.Add(FanAction.PumpLatched(fanId));
            return;
        }
        try
        {
            WritePwm(new FanId(fanId), byte.MaxValue);
            _driven.Add(fanId);
            actions.Add(FanAction.PumpLatched(fanId));
        }
        catch (Exception ex)
        {
            actions.Add(FanAction.Failed(fanId, ex.Message));
        }
    }

    // A pump the loop cannot write is not held at anything - it is not reported as held either. A dry run writes nothing
    // and reports what it would hold (its channels read as not controllable without root).
    private IReadOnlyList<string>? LatchedPumps()
    {
        if (_pumps.Latched.Count == 0)
            return null;
        List<string> held = _pumps.Latched.Where(id => _dryRun || CanControlSafe(id)).Order(StringComparer.Ordinal).ToList();
        return held.Count == 0 ? null : held;
    }

    /// <summary>
    /// Writes full speed to every controllable fan. One channel failing does not skip the others; if the pump itself
    /// cannot be written (or the fans cannot be listed), the fans are handed to firmware auto as the last resort.
    /// </summary>
    private void HoldFullSpeed()
    {
        bool pumpFailed = false;
        try
        {
            foreach (FanDescriptor fan in _fans.DiscoverFans())
            {
                if (!CanControlSafe(fan.Id.Value))
                    continue;
                try
                {
                    WritePwm(fan.Id, byte.MaxValue);
                    _driven.Add(fan.Id.Value);
                }
                catch
                {
                    pumpFailed |= _pumps.PumpIds.Contains(fan.Id.Value);
                }
            }
        }
        catch
        {
            pumpFailed = true;
        }

        if (!pumpFailed)
            return;
        try
        {
            _fans.RestoreDefaults();
            _driven.Clear();
            _handedBackAtFullSpeed.Clear();
        }
        catch
        {
            // nothing left to try; the next tick writes again
        }
    }

    /// <summary>
    /// Stellt einen Lüfter aktiv auf Hardware-Auto (Firmware regelt) und verwirft seinen Hysterese-Cache,
    /// damit eine spätere (Wieder-)Zuordnung sofort greift. Idempotent je Tick (selbstheilend). Gemeinsam
    /// genutzt für „ohne Kurve" und „Kurve deaktiviert" - beide dürfen den Lüfter nicht eingefroren lassen.
    /// <paramref name="curveId"/> names the assigned curve that cannot drive the fan (switched off, or no readable
    /// source), so the snapshot can tell it from "no curve".
    /// A channel without an auto mode (<see cref="NotSupportedException"/>; no <c>pwmN_enable</c>, e.g. corsair-cpro)
    /// is handed back the way <see cref="IFanController.RestoreDefaults"/> does it - full speed - once, and only if
    /// the loop drove it. After any other failure to set auto the fan gets full speed too, but stays tracked, so
    /// auto is retried next tick. Reported as <see cref="FanControlState.FullSpeed"/> where the fan is known to run at
    /// it. Returns <c>false</c> while the fan is not handed back yet.
    /// </summary>
    private bool FallBackToAuto(string fanId, string reason, List<FanAction> actions, string? curveId = null)
    {
        _lastAppliedTemp.Remove(fanId);
        _silent.Remove(fanId);

        // Read-only-Kanäle (kein Auto-Modus, z. B. GPU-Tacho) jeden Tick auf Auto stellen zu wollen würfe
        // pro Tick eine Backend-Exception → Failed → warn-Flut. „Nicht steuerbar" ist ein regulärer Zustand:
        // still überspringen statt vergeblich zu schreiben.
        if (!CanControlSafe(fanId))
        {
            actions.Add(FanAction.Skipped(fanId, FanControlState.NotControllable, "read-only"));
            return true;
        }
        if (_dryRun)
        {
            actions.Add(FanAction.Skipped(fanId, FanControlState.HardwareAuto, reason, curveId));
            return true;
        }
        var id = new FanId(fanId);
        // A pump is never handed to firmware auto - its auto curve may stand it still. It stays manual at full speed.
        if (_pumps.PumpIds.Contains(fanId))
        {
            try
            {
                WritePwm(id, byte.MaxValue);
                _driven.Add(fanId);
                actions.Add(FanAction.FullSpeed(fanId, $"pump: {reason} → full speed", curveId));
                return true;
            }
            catch (Exception ex)
            {
                actions.Add(FanAction.Failed(fanId, ex.Message, curveId));
                return false;
            }
        }
        try
        {
            _fans.SetMode(id, FanMode.Auto);
            _driven.Remove(fanId);
            _unconfirmed.Remove(fanId);
            _handedBackAtFullSpeed.Remove(fanId);
            actions.Add(FanAction.Skipped(fanId, FanControlState.HardwareAuto, reason, curveId));
            return true;
        }
        catch (Exception modeError)
        {
            // Nothing to hand back: the loop has not written the fan since it was last handed back - by this method or by
            // a RestoreDefaults (daemon start, fail-safe, coordinators), which on such a channel already set full speed -
            // or, on Windows, left a USB controller channel no one in this process wrote as it was.
            // Writing it again every tick would only fight whatever controls it now.
            // Full speed only where it is known: a backend that kept the fan there says so, and so does the loop's own
            // hand-back. A channel without any auto mode otherwise had it from the last restore, which nothing confirms
            // (a failed write, a device that came back since).
            if (!_driven.Contains(fanId) && !_unconfirmed.Contains(fanId))
            {
                // Any other failure leaves the fan's state unknown, whatever the loop wrote before.
                if (modeError is not NotSupportedException)
                    _handedBackAtFullSpeed.Remove(fanId);
                FanControlState state = modeError is KeptAtFullSpeedException || _handedBackAtFullSpeed.Contains(fanId)
                    ? FanControlState.FullSpeed
                    : FanControlState.HardwareAuto;
                actions.Add(FanAction.Skipped(fanId, state, $"{reason} ({modeError.Message})", curveId));
                return true;
            }

            // Driven by the loop: left alone it would keep its last PWM - after a manual release possibly 0. After a sleep
            // it may run at anything.
            bool noAutoMode = modeError is NotSupportedException;
            try
            {
                _fans.SetPwm(id, byte.MaxValue);
                _unconfirmed.Remove(fanId); // auto is tried every tick anyway, more writes would only fight it
                if (noAutoMode)
                {
                    _driven.Remove(fanId); // for good; a transient failure keeps it tracked and retries auto
                    _handedBackAtFullSpeed.Add(fanId);
                }
                actions.Add(FanAction.FullSpeed(fanId, modeError.Message, curveId));
                return noAutoMode;
            }
            catch (Exception ex)
            {
                actions.Add(FanAction.Failed(fanId, ex.Message));
                return false;
            }
        }
    }

    /// <summary>Whether pumps still run at full speed after a sleep (<see cref="PumpResumeHold"/>).</summary>
    private bool HoldsPumpsAfterResume()
    {
        if (_pumpsHeldSince is { } since && _time.GetElapsedTime(since) >= PumpResumeHold)
            _pumpsHeldSince = null;
        return _pumpsHeldSince is not null;
    }

    /// <summary>
    /// Every PWM write of the loop except the full-speed hand-back of a channel without an auto mode: whatever it leaves -
    /// a curve value, or nothing known if it fails - is no longer that hand-back's full speed.
    /// </summary>
    private void WritePwm(FanId id, byte value)
    {
        _handedBackAtFullSpeed.Remove(id.Value);
        _fans.SetPwm(id, value);
        _unconfirmed.Remove(id.Value);
    }

    private static bool HasConfigEntry(AppConfig config, string fanId)
    {
        foreach (FanConfig fan in config.Fans)
        {
            if (fan.FanId == fanId)
                return true;
        }
        return false;
    }

    private bool CanControlSafe(string fanId)
    {
        try { return _fans.CanControl(new FanId(fanId)); }
        catch { return false; } // unknown/faulty channel → not controllable
    }

    private static byte ClampToFan(byte pwm, FanConfig fan)
    {
        // A fan that may stop is never driven below where it starts by a curve that does not stop it (SilentStop.Floor).
        byte min = SilentStop.Floor(fan);
        byte max = fan.MaxPwm >= min ? fan.MaxPwm : min;
        byte clamped = (byte)Math.Clamp(pwm, min, max);
        // After the cap: a MaxPwm below the floor must not hold a pump under it.
        return fan.IsPump ? PumpProtection.Floor(clamped) : clamped;
    }

    private byte LastPwm(FanConfig fan) => ReadPwm(fan.FanId);

    private byte ReadPwm(string fanId)
    {
        try { return _fans.GetPwm(new FanId(fanId)); }
        catch { return 0; }
    }

    /// <summary>
    /// Writes a setpoint the curve holds again once it is <see cref="LatchRefreshInterval"/> old - its own value, never
    /// what the channel reads back (after a takeover that is the firmware's). Manual mode is set explicitly first: a
    /// driver may read its mode back as manual while the hardware is not (a register cache, an EC that keeps the mode
    /// only as driver state), and the value write alone skips the mode then. A fan reading back clearly above the
    /// setpoint is left alone - something else cools harder. <paramref name="everyTick"/> (a pump) writes it every tick,
    /// whatever it reads back: firmware auto may stand a pump still. Returns <c>false</c> only when the write failed
    /// (recorded as such); the caller records the hold otherwise.
    /// </summary>
    private bool RefreshSetpoint(
        string fanId, AppliedSetpoint held, string curveId, List<FanAction> actions, bool everyTick = false)
    {
        if (_dryRun)
            return true;
        if (!everyTick)
        {
            if (_time.GetElapsedTime(held.At) < LatchRefreshInterval)
                return true;
            if (ReadPwm(fanId) > held.Pwm + RefreshNeverLowerTolerance)
                return true; // checked again next tick; the entry keeps its age
        }
        var id = new FanId(fanId);
        try
        {
            _handedBackAtFullSpeed.Remove(fanId); // the mode write below changes the channel too
            _fans.SetMode(id, FanMode.Manual);
            WritePwm(id, held.Pwm);
            _driven.Add(fanId);
            _writeFailures.Remove(fanId);
            _lastAppliedTemp[fanId] = held with { At = _time.GetTimestamp() };
            return true;
        }
        catch (Exception ex)
        {
            WriteFailed(fanId, ex.Message, curveId, actions);
            return false;
        }
    }

    /// <summary>
    /// Whether the fan rests after repeated failed writes (recorded as <see cref="FanAction.Failed"/>: the curve does
    /// not drive it). A rest that ran out lets the next write try again; a pump never rests.
    /// </summary>
    private bool IsResting(string fanId, string curveId, List<FanAction> actions)
    {
        if (!_writeFailures.TryGetValue(fanId, out WriteFailures failures) || failures.Rest is not { } rest)
            return false;
        if (_pumps.PumpIds.Contains(fanId) || _time.GetElapsedTime(rest.Since) >= WriteRetryInterval)
        {
            _writeFailures[fanId] = failures with { Rest = null }; // the count stays: one more failure rests it again
            return false;
        }
        actions.Add(FanAction.Failed(fanId, $"{failures.LastError} - writes keep failing, {rest.HandedBackAs} until the next "
            + "try", curveId));
        return true;
    }

    /// <summary>
    /// Records a failed curve write. At <see cref="WriteFailureLimit"/> in a row the fan is handed back - firmware auto,
    /// else full speed - and rests for <see cref="WriteRetryInterval"/>, but only once that hand-back went through: a fan
    /// whose state is unknown keeps being written every tick. Never a pump: resting would leave it unwritten for a
    /// minute, on firmware auto that may stand it still.
    /// </summary>
    private void WriteFailed(string fanId, string error, string curveId, List<FanAction> actions)
    {
        int count = (_writeFailures.TryGetValue(fanId, out WriteFailures failures) ? failures.Count : 0) + 1;
        if (count < WriteFailureLimit || _pumps.PumpIds.Contains(fanId))
        {
            _writeFailures[fanId] = new WriteFailures(count, error, null);
            actions.Add(FanAction.Failed(fanId, error, curveId));
            return;
        }
        var (handedBack, problem) = HandBackAfterFailures(fanId);
        if (handedBack is null)
        {
            _writeFailures[fanId] = new WriteFailures(count, error, null);
            actions.Add(FanAction.Failed(fanId, $"{error} - {count}× in a row, hand-back failed: {problem}", curveId));
            return;
        }
        _lastAppliedTemp.Remove(fanId); // the next try writes the curve's value afresh
        _writeFailures[fanId] = new WriteFailures(count, error, (_time.GetTimestamp(), handedBack));
        FanAction rested = FanAction.Failed(fanId, $"{error} - {count}× in a row, {handedBack}, next try in "
            + $"{WriteRetryInterval.TotalSeconds:0} s", curveId);
        actions.Add(rested with { HandedBack = true });
    }

    /// <summary>
    /// Firmware auto, else full speed. Returns what the fan got, or <c>null</c> and why neither write went through.
    /// A transient auto failure rests the fan at full speed too - the safe direction, retried with the curve.
    /// </summary>
    private (string? HandedBack, string? Problem) HandBackAfterFailures(string fanId)
    {
        var id = new FanId(fanId);
        try
        {
            _fans.SetMode(id, FanMode.Auto);
            _driven.Remove(fanId);
            _unconfirmed.Remove(fanId);
            _handedBackAtFullSpeed.Remove(fanId);
            return ("hardware auto", null);
        }
        catch (Exception autoError)
        {
            try
            {
                WritePwm(id, byte.MaxValue);
                _driven.Add(fanId); // manual at full speed: handed back like any driven fan if it leaves the config
                return ("full speed", null);
            }
            catch (Exception fullSpeedError)
            {
                return (null, $"auto: {autoError.Message}; full speed: {fullSpeedError.Message}");
            }
        }
    }

    /// <param name="Rest">Since when and how the fan was handed back; <c>null</c> while it is written every tick.</param>
    private readonly record struct WriteFailures(int Count, string LastError, (long Since, string HandedBackAs)? Rest);

    /// <summary>
    /// One reading per sensor and tick, shared by the watchdog and every curve that uses the sensor. A hwmon read
    /// can take a millisecond, and curves may list many sources - several curves often the same ones - so reading
    /// per use let a large config stretch the tick, and with it the watchdog's cadence.
    /// </summary>
    private sealed class TickReadings : ISensorBackend
    {
        private readonly ISensorBackend _inner;
        private readonly Dictionary<string, double> _values = new(StringComparer.Ordinal);

        public TickReadings(ISensorBackend inner) => _inner = inner;

        /// <summary>What was read so far, by sensor id.</summary>
        public IReadOnlyDictionary<string, double> Values => _values;

        public IReadOnlyList<SensorDescriptor> DiscoverSensors() => _inner.DiscoverSensors();

        public double ReadValue(SensorId id)
        {
            // A throw (an id the backend does not know) is not cached - it costs no hardware access anyway.
            if (!_values.TryGetValue(id.Value, out double value))
                _values[id.Value] = value = _inner.ReadValue(id);
            return value;
        }

        public void Dispose() { }
    }
}
