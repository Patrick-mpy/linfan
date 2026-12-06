// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Services;
using LinFan.Core.Models;

namespace LinFan.App.Controllers;

/// <summary>
/// Which temperature sensors have stayed close to the daemon's fail-safe limit for a while - for them the overview's
/// hot hint turns critical (<see cref="OverviewHints"/>). It needs the hold time, so it keeps state and lives beside the
/// pure hint builder. Every sensor counts, hidden ones included: the daemon's watchdog reads them all.
/// </summary>
public sealed class NearLimitWatch
{
    /// <summary>"Close" means at or above the limit minus this.</summary>
    public const double MarginC = 5.0;

    /// <summary>How long a sensor must stay close before it counts - a short load spike is no reason to alarm.</summary>
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(30);

    private static readonly IReadOnlySet<string> None = new HashSet<string>();

    private readonly TimeProvider _clock;
    private readonly Dictionary<string, long> _closeSince = new(StringComparer.Ordinal);

    public NearLimitWatch(TimeProvider clock) => _clock = clock;

    /// <summary>
    /// Starts every hold over - for a pause in the snapshots (window in the tray): the time a sensor was close before it
    /// says nothing about the time it spent unseen.
    /// </summary>
    public void Reset() => _closeSince.Clear();

    /// <param name="snapshot">The current snapshot.</param>
    /// <param name="connected">
    /// Without a live connection the snapshot is frozen - its values would keep accumulating time, so everything starts
    /// over.
    /// </param>
    /// <returns>The ids of the sensors that have been close to the limit for at least <see cref="Hold"/>.</returns>
    public IReadOnlySet<string> Update(MonitorSnapshot snapshot, bool connected)
    {
        // A daemon that does not report its limit (an older one) gets no escalation, only the plain hot notice.
        if (!connected || snapshot.FailSafeTempC is not { } limit)
        {
            _closeSince.Clear();
            return None;
        }

        long now = _clock.GetTimestamp();
        // A CPU that runs at its throttle point by design (Ryzen 7000/9000 under load) sits within the margin of a limit
        // suggested just above it - only a reading past the throttle point is close then.
        double threshold = snapshot.Cpu?.ThrottleTempC is { } throttle && limit > throttle
            ? Math.Max(limit - MarginC, throttle + 1)
            : limit - MarginC;
        var close = new HashSet<string>(StringComparer.Ordinal);
        var held = new HashSet<string>(StringComparer.Ordinal);
        foreach (SensorReading s in snapshot.Sensors)
        {
            if (s.Kind != SensorKind.Temperature || !(s.Value >= threshold)) // NaN is not close
                continue;
            close.Add(s.Id);
            if (!_closeSince.TryGetValue(s.Id, out long since))
                _closeSince[s.Id] = since = now;
            if (_clock.GetElapsedTime(since, now) >= Hold)
                held.Add(s.Id);
        }
        foreach (string id in _closeSince.Keys.Where(id => !close.Contains(id)).ToList())
            _closeSince.Remove(id);
        return held;
    }
}
