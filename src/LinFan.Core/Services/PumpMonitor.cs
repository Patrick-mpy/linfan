// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;

namespace LinFan.Core.Services;

/// <summary>
/// Watches the speed of every pump channel (<see cref="FanConfig.IsPump"/>) and holds a <see cref="Stopped"/> verdict
/// once one stands or cannot be read for longer than <see cref="PumpProtection"/> allows. The control loop answers it
/// with full speed on every fan; the verdict does not depend on any temperature and clears only when every watched
/// pump has turned again for <see cref="PumpProtection.RecoveryTicks"/> ticks.
/// <para>
/// A pump that tripped the verdict is then <see cref="Latched"/>: the loop keeps it at full speed while the other fans
/// return to their curves, until <see cref="ReleaseLatch"/> - otherwise a pump that stalls at the low end of its curve
/// would cycle between standstill, full speed and its curve.
/// </para>
/// <para>
/// A standstill and an unreadable speed are counted apart, and each needs its ticks <i>and</i> its time, so neither a
/// short poll interval nor a long one distorts it. A pump without a verified speed sensor
/// (<see cref="PumpProtection.WatchedSensor"/>) cannot be watched; it is listed in <see cref="Unwatched"/> and only the
/// PWM floor protects it. Loop thread only.
/// </para>
/// </summary>
public sealed class PumpMonitor
{
    private sealed class Watch
    {
        public int StoppedTicks;
        public long StoppedSince;
        public int UnreadableTicks;
        public long UnreadableSince;
        public int TurningTicks;
        public long TurningSince;
    }

    private readonly TimeProvider _time;
    private readonly Dictionary<string, Watch> _watches = new(StringComparer.Ordinal);
    // The pumps that met the trip condition while the verdict holds; latched when it clears.
    private readonly HashSet<string> _tripped = new(StringComparer.Ordinal);
    private readonly HashSet<string> _latched = new(StringComparer.Ordinal);
    private IReadOnlySet<string> _pumpIds = new HashSet<string>(StringComparer.Ordinal);

    public PumpMonitor(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>A pump stands (or cannot be read) and the fans are held at full speed.</summary>
    public bool Stopped { get; private set; }

    /// <summary>Why <see cref="Stopped"/> is set; <c>null</c> otherwise.</summary>
    public string? Reason { get; private set; }

    /// <summary>The pump channels of the last <see cref="Update"/> that have no verified speed sensor and so are not watched.</summary>
    public IReadOnlyList<string> Unwatched { get; private set; } = [];

    /// <summary>The pump channels of the last <see cref="Update"/>.</summary>
    public IReadOnlySet<string> PumpIds => _pumpIds;

    /// <summary>
    /// The pumps that stood (or could not be read) and have turned again since: held at full speed until
    /// <see cref="ReleaseLatch"/>. A pump that is no longer marked leaves the set.
    /// </summary>
    public IReadOnlySet<string> Latched => _latched;

    /// <summary>Releases the latch of a pump (the user acknowledged the standstill or changed the config).</summary>
    public void ReleaseLatch(string fanId) => _latched.Remove(fanId);

    /// <summary>
    /// Starts every count over (a config change, a fan handed back by another owner): the first reading after such a
    /// moment is often 0 or NaN and says nothing about the pump. A held <see cref="Stopped"/> verdict stays.
    /// </summary>
    public void Reset() => _watches.Clear();

    /// <summary>Holds the verdict because the monitor itself failed - a pump nobody watches is treated as a stopped one.</summary>
    public void Fail(string reason)
    {
        Stopped = true;
        Reason = reason;
    }

    /// <summary>Reads each watched pump's speed once and updates the verdict.</summary>
    public void Update(AppConfig config, ISensorBackend readings)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(readings);

        _pumpIds = PumpProtection.PumpIds(config);
        _latched.IntersectWith(_pumpIds);
        long now = _time.GetTimestamp();

        var watched = new Dictionary<string, (string Sensor, FanConfig Fan)>(StringComparer.Ordinal);
        var unwatched = new List<string>();
        foreach (FanConfig fan in config.Fans)
        {
            if (!fan.IsPump || string.IsNullOrEmpty(fan.FanId) || watched.ContainsKey(fan.FanId))
                continue;
            if (PumpProtection.WatchedSensor(fan) is { } sensor)
                watched[fan.FanId] = (sensor, fan);
            else if (!unwatched.Contains(fan.FanId))
                unwatched.Add(fan.FanId);
        }
        // A pump that has its sensor on another entry of the same id is watched, not listed here.
        unwatched.RemoveAll(watched.ContainsKey);
        Unwatched = unwatched;

        foreach (string gone in _watches.Keys.Where(id => !watched.ContainsKey(id)).ToList())
            _watches.Remove(gone);

        string? tripped = null;
        bool allTurning = watched.Count > 0;
        foreach ((string fanId, (string sensor, FanConfig fan)) in watched)
        {
            if (!_watches.TryGetValue(fanId, out Watch? w))
                _watches[fanId] = w = new Watch();

            double rpm;
            try { rpm = readings.ReadValue(new SensorId(sensor)); }
            catch { rpm = double.NaN; }
            bool unreadable = double.IsNaN(rpm);
            bool stopped = !unreadable && rpm < PumpProtection.StoppedBelowRpm;
            double ceiling = PumpProtection.GlitchCeiling(fan, sensor);
            // No speed, and no reason to think it turns: a stalling pump's tach glitches most.
            bool glitch = !unreadable && !stopped && rpm > ceiling;

            if (stopped)
            {
                Count(ref w.StoppedTicks, ref w.StoppedSince, now);
                w.TurningTicks = 0;
            }
            else if (unreadable)
            {
                w.StoppedTicks = w.TurningTicks = 0;
            }
            else if (glitch)
            {
                w.TurningTicks = 0; // a running standstill streak goes on: a glitch between two standing readings is no turn
            }
            else
            {
                Count(ref w.TurningTicks, ref w.TurningSince, now);
                w.StoppedTicks = w.UnreadableTicks = 0;
            }
            // Every reading that is no turn counts here, whatever mix of them - only a turning one starts it over, so a
            // stalled pump whose tach alternates between standing, unreadable and glitching still trips.
            if (unreadable || stopped || glitch)
                Count(ref w.UnreadableTicks, ref w.UnreadableSince, now);

            if (w.StoppedTicks >= PumpProtection.StallTicks && _time.GetElapsedTime(w.StoppedSince, now) >= PumpProtection.StallTime)
            {
                tripped ??= glitch
                    ? $"Pump {fanId} stopped (below {PumpProtection.StoppedBelowRpm} RPM, tach glitches in between on {sensor})"
                    : $"Pump {fanId} stopped ({rpm:0} RPM on {sensor})";
                _tripped.Add(fanId);
            }
            else if (w.UnreadableTicks >= PumpProtection.UnreadableTicks
                     && _time.GetElapsedTime(w.UnreadableSince, now) >= PumpProtection.UnreadableTime)
            {
                tripped ??= unreadable ? $"Pump {fanId}: speed on {sensor} not readable"
                    : glitch ? $"Pump {fanId}: {rpm:0} RPM on {sensor} is above {ceiling:0} - a tach glitch, or the "
                               + "calibration no longer fits the pump (recalibrate)"
                    : $"Pump {fanId} not turning ({rpm:0} RPM on {sensor}, not readable in between)";
                _tripped.Add(fanId);
            }

            allTurning &= w.TurningTicks >= PumpProtection.RecoveryTicks
                          && _time.GetElapsedTime(w.TurningSince, now) >= PumpProtection.RecoveryTime;
        }

        if (!Stopped)
        {
            if (tripped is not null)
            {
                Stopped = true;
                Reason = tripped;
            }
            return;
        }

        // Held. It clears when every watched pump has turned long enough - or when nothing is watched any more (the
        // user unmarked the pump or removed its coupling: that is theirs to decide, and nothing is left to wait for).
        // Only a recovery latches the pumps that stood: they turn again, but may stall again on their curve.
        if (watched.Count == 0 || allTurning)
        {
            if (allTurning)
                _latched.UnionWith(_tripped.Where(watched.ContainsKey));
            _tripped.Clear();
            Stopped = false;
            Reason = null;
            _watches.Clear();
        }
        else if (tripped is not null)
        {
            Reason = tripped;
        }
    }

    /// <summary>
    /// Counts one more consecutive tick, starting the clock with the first one. The caller zeroes the counters a reading
    /// breaks: a turn breaks every other streak; the unreadable count takes every reading that is no turn, standing ones
    /// included; a glitch breaks no standstill streak.
    /// </summary>
    private static void Count(ref int ticks, ref long since, long now)
    {
        if (ticks == 0)
            since = now;
        ticks++;
    }
}
