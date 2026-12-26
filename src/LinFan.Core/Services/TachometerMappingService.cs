// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;

namespace LinFan.Core.Services;

/// <summary>
/// Automatische Sensor-Kopplung: treibt <b>einen</b> Lüfter hoch (alle anderen steuerbaren auf 0),
/// misst den Drehzahl-Anstieg aller Tacho-Sensoren und ordnet den dominant reagierenden Sensor zu.
/// So wird empirisch bestimmt, welcher Tacho zu welchem Lüfter gehört - robuster als die namensbasierte
/// Backend-Heuristik.
/// <para>
/// Fail-Safe: Das Drosseln der anderen Lüfter reduziert die Kühlung (gefährliche Richtung), daher läuft
/// während des kurzen Antreibens ein Temperatur-Watchdog (Übertemp ODER keine lesbare Temperatur →
/// sofortiger Abbruch), und der <c>finally</c>-Pfad ruft IMMER <see cref="IFanController.RestoreDefaults"/>
/// (alle Lüfter zurück auf Firmware-Auto) - auch bei Abbruch/Exception. Spiegelt das Watchdog-/Restore-
/// Muster des <see cref="CalibrationService"/>; die Suspend/Resume-Kopplung an den Regel-Loop liegt beim
/// aufrufenden Coordinator.
/// </para>
/// </summary>
public sealed class TachometerMappingService
{
    private readonly ISensorBackend _sensors;
    private readonly IFanController _fans;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <param name="delay">Wartefunktion (injizierbar für Tests); Standard ist <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</param>
    public TachometerMappingService(
        ISensorBackend sensors,
        IFanController fans,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _sensors = sensors;
        _fans = fans;
        _delay = delay ?? Task.Delay;
    }

    /// <param name="throttleFans">
    /// Controllable fans throttled to 0 for the measurement (the target fan excluded). The coordinator passes its
    /// <b>suspended</b> set in here, so the throttled and the suspended set are the same (no "driven but not
    /// suspended" second writer). <c>null</c> ⇒ determined here (standalone or test call).
    /// </param>
    public async Task<TachMappingResult> MapAsync(
        FanId fanId, TachMappingOptions options, CancellationToken ct = default,
        IReadOnlyCollection<FanId>? throttleFans = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        _ = _fans.DiscoverFans().FirstOrDefault(f => f.Id == fanId)
            ?? throw new KeyNotFoundException($"Unknown fan: {fanId}");
        if (!_fans.CanControl(fanId))
            throw new FanNotControllableException($"Fan {fanId} is not controllable (root needed).");

        // Kandidaten sind alle Drehzahl-Sensoren; gibt es keinen, kann nichts reagieren.
        var rpmSensors = _sensors.DiscoverSensors()
            .Where(s => s.Kind == SensorKind.FanRpm)
            .Select(s => s.Id)
            .ToList();
        if (rpmSensors.Count == 0)
            return new TachMappingResult(fanId, null, TachMappingOutcome.NoResponse, 0);

        // Alle anderen steuerbaren Lüfter drosseln → nur der Ziel-Lüfter ändert sich, klareres Signal.
        var others = (throttleFans ?? _fans.DiscoverFans().Where(f => _fans.CanControl(f.Id)).Select(f => f.Id).ToList())
            .Where(id => id != fanId)
            .ToList();

        TimeSpan interval = options.StabilizeInterval < MinInterval ? MinInterval : options.StabilizeInterval;
        int blind = 0;
        try
        {
            // Watchdog BEFORE any intervention: on over-temperature, do not throttle the other fans at all.
            // With a safety margin (StartMarginC): starting just below the limit would spend the whole
            // measurement window without airflow on its way into the watchdog. The abort during the run
            // keeps using the full limit - an already running attempt must not fail on the margin.
            blind = Guard(Math.Max(0, options.FailSafeTempC - options.StartMarginC), blind);
            ct.ThrowIfCancellationRequested();

            _fans.SetMode(fanId, FanMode.Manual);
            foreach (FanId o in others)
            {
                ct.ThrowIfCancellationRequested(); // canceled meanwhile (fail-safe, a resume): no further fan goes down
                _fans.SetMode(o, FanMode.Manual);
                _fans.SetPwm(o, options.QuietPwm(o));
            }

            // Baseline: Ziel niedrig, andere niedrig - engmaschig überwacht einpendeln, dann alle Drehzahlen lesen.
            // Dies ist der kühlungsärmste Zustand (alles nahe 0), daher slice-weiser Watchdog wie beim Identify-Hold.
            // Coasting down needs more time than spinning up (see BaselineSettleTime), else the baseline is too high.
            _fans.SetPwm(fanId, options.QuietPwm(fanId));
            blind = await SettleAsync(options.BaselineSettleTime, options.FailSafeTempC, blind, ct).ConfigureAwait(false);
            var baseline = new Readings(_sensors, rpmSensors);
            baseline.Read();
            // Wait while any sensor is still FALLING: a baseline that is too high under-reads the rise. A sensor that
            // RISES on its own meanwhile (firmware reacting to the missing airflow) is noted: whatever it shows
            // after the drive is not the target's.
            TimeSpan left = options.MaxBaselineExtraTime;
            while (left >= interval)
            {
                blind = await SettleAsync(interval, options.FailSafeTempC, blind, ct).ConfigureAwait(false);
                left -= interval;
                baseline.Read();
                if (!baseline.AnyFalling)
                    break;
            }

            // Ziel hochtreiben (andere bleiben niedrig) - einpendeln, dann erneut lesen.
            _fans.SetPwm(fanId, options.DrivePwm);
            blind = await SettleAsync(options.SettleTime, options.FailSafeTempC, blind, ct).ConfigureAwait(false);
            var driven = new Readings(_sensors, rpmSensors);
            driven.Read();
            // Wait while the leader is still rising. If it still rises at the cap the run is Ambiguous: a fan that is
            // not throttled and speeds up on its own (firmware, heat) looks exactly like a slow tach, and a wrong
            // match would be persisted. The cap is short - an inert real tach has settled by then.
            bool settled = true;
            left = options.MaxDriveExtraTime;
            while (left >= interval)
            {
                blind = await SettleAsync(interval, options.FailSafeTempC, blind, ct).ConfigureAwait(false);
                left -= interval;
                driven.Read();
                var rises = Rises(baseline, driven);
                settled = rises.Count == 0 || !driven.IsRising(rises[0].Id);
                if (settled)
                    break;
            }

            var final = Rises(baseline, driven);
            // Doubts that must never end in a match (a wrong one is persisted as the fan's speed sensor): a winner that
            // climbed on its own in the baseline, and a sensor readable in only one phase (it might be the real
            // answer, unreadable at standstill - leaving it out would hand the match to a neighbour).
            bool partial = baseline.Latest.Keys.Union(driven.Latest.Keys).Any(
                id => baseline.Latest.ContainsKey(id) != driven.Latest.ContainsKey(id));
            return Evaluate(fanId, final, options, baseline.Rose, settled, partial);
        }
        finally
        {
            _fans.RestoreDefaults(); // Fail-Safe: alle Lüfter zurück auf Firmware-Auto
        }
    }

    /// <summary>
    /// The rise per sensor, strongest first. A sensor that was unreadable in the baseline or after the drive is left
    /// out - an unknown value is not 0 (it would show a running fan's whole speed as a rise).
    /// </summary>
    private static List<(SensorId Id, int Rise)> Rises(Readings baseline, Readings driven) =>
        baseline.Latest
            .Where(kv => driven.Latest.ContainsKey(kv.Key))
            .Select(kv => (Id: kv.Key, Rise: driven.Latest[kv.Key] - kv.Value))
            .OrderByDescending(x => x.Rise)
            .ToList();

    /// <summary>
    /// Wertet die Drehzahl-Anstiege aus: stärkster Sensor gewinnt, muss aber (1) über <c>MinRiseRpm</c> und
    /// (2) um <c>DominanceFactor</c> über dem zweitstärksten liegen - sonst keine Reaktion bzw. mehrdeutig.
    /// A winner that was climbing on its own or is still rising at the end, or any sensor that was readable in
    /// only one phase, is never a match: a wrong match is persisted as the fan's speed sensor, so every doubt resolves to
    /// <see cref="TachMappingOutcome.Ambiguous"/>.
    /// </summary>
    private static TachMappingResult Evaluate(
        FanId fanId, IReadOnlyList<(SensorId Id, int Rise)> rises, TachMappingOptions options,
        IReadOnlyCollection<SensorId> drifting, bool settled, bool partial)
    {
        IReadOnlyList<SensorId> drift = drifting.ToList();
        if (rises.Count == 0)
            return new TachMappingResult(fanId, null, TachMappingOutcome.NoResponse, 0, null, settled, drift);

        var best = rises[0];
        if (best.Rise < options.MinRiseRpm)
            return new TachMappingResult(fanId, null, TachMappingOutcome.NoResponse, best.Rise, rises, settled, drift);

        int second = rises.Count > 1 ? Math.Max(0, rises[1].Rise) : 0;
        if ((second > 0 && best.Rise < second * options.DominanceFactor) || drifting.Contains(best.Id) || partial || !settled)
            return new TachMappingResult(fanId, null, TachMappingOutcome.Ambiguous, best.Rise, rises, settled, drift);

        return new TachMappingResult(fanId, best.Id, TachMappingOutcome.Matched, best.Rise, rises, settled, drift);
    }

    /// <summary>
    /// One phase's readings of every speed sensor. An unreadable or throwing sensor counts as "no value" (never 0),
    /// and <see cref="Latest"/> keeps its last readable value, so one lost reading does not drop the sensor.
    /// </summary>
    private sealed class Readings(ISensorBackend sensors, IReadOnlyList<SensorId> ids)
    {
        private Dictionary<SensorId, int> _previous = [];
        private Dictionary<SensorId, int> _current = [];

        public Dictionary<SensorId, int> Latest { get; } = [];

        /// <summary>Sensors that grew by more than the noise margin between two readings of this phase.</summary>
        public HashSet<SensorId> Rose { get; } = [];

        /// <summary>Whether any sensor fell by more than the noise margin between the last two readings.</summary>
        public bool AnyFalling { get; private set; }

        public void Read()
        {
            (_previous, _current) = (_current, []);
            foreach (SensorId id in ids)
            {
                double v = SensorAggregator.ReadOrNaN(sensors, id.Value);
                if (double.IsNaN(v))
                    continue;
                _current[id] = (int)Math.Round(v);
                Latest[id] = _current[id];
            }

            AnyFalling = false;
            foreach ((SensorId id, int before) in _previous)
            {
                if (!_current.TryGetValue(id, out int now))
                    continue;
                int change = now - before;
                if (change > Margin(before))
                    Rose.Add(id);
                else if (-change > Margin(before))
                    AnyFalling = true;
            }
        }

        /// <summary>Whether the sensor grew by more than the noise margin between the last two readings.</summary>
        public bool IsRising(SensorId id) =>
            _previous.TryGetValue(id, out int before) && _current.TryGetValue(id, out int now)
            && now - before > Margin(before);

        // Same noise margin as the calibration's steady-speed wait: two readings within it count as one speed.
        private static int Margin(int rpm) => Math.Max(25, (int)(0.03 * rpm));
    }

    /// <summary>Readings closer together than this return a backend's cached value (LHM refreshes every 500 ms).</summary>
    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1);

    /// <summary>Watchdog-/Abbruch-Intervall während der Settle-Fenster (wie der IdentifyCoordinator-Hold).</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Wartet <paramref name="total"/> in kleinen Slices und prüft in jedem den Temperatur-Watchdog und den
    /// Abbruch - damit ein Temperaturspike während des (kühlungsreduzierten) Einpendelns sofort greift, nicht
    /// erst am Fensterende. Ein finaler Guard läuft direkt vor dem Messen. Gibt den Blind-Zähler fort.
    /// </summary>
    private async Task<int> SettleAsync(TimeSpan total, double limitC, int blind, CancellationToken ct)
    {
        TimeSpan remaining = total;
        while (remaining > TimeSpan.Zero)
        {
            ct.ThrowIfCancellationRequested();
            blind = Guard(limitC, blind);
            TimeSpan slice = remaining < PollInterval ? remaining : PollInterval;
            await _delay(slice, ct).ConfigureAwait(false);
            remaining -= slice;
        }
        ct.ThrowIfCancellationRequested();
        return Guard(limitC, blind);
    }

    /// <summary>The coupling's temperature watchdog (<see cref="TemperatureGuard"/>); returns the updated blind counter.</summary>
    private int Guard(double limitC, int blindGuards) => TemperatureGuard.Check(_sensors, limitC, blindGuards,
        "No readable temperature during the tach coupling - aborted (no watchdog).");
}
