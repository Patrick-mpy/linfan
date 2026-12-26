// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;

namespace LinFan.Core.Services;

/// <summary>
/// Compares each calibrated fan's measured speed with the speed its stored calibration gives for the same PWM, and reports
/// a lasting mismatch (<see cref="CalibrationMismatch"/>). It is the only way to notice a case fan swapped on the same
/// header, whose device does not change, and it covers a replaced fan that stands at the old start point. A notice only:
/// it takes what a tick already read and writes nothing, so nothing here changes how a fan is driven.
/// <para>
/// A reading counts only while the curve or the user drives the fan at or above its start point (see
/// <see cref="JudgedFrom(FanCalibration?)"/>), outside a dry run and the fail-safe. Below it a fan may stand on purpose - from
/// standstill it need not start there, and a fan held at its stop value stands by design - so a setting below it is
/// never a finding and ends the run.
/// </para>
/// <para>
/// A standing fan (<see cref="CalibrationMismatch.Stalls"/>) is counted across PWM changes: from the first standing
/// reading <see cref="SettleTime"/> after the run began until a turning one, so a curve or a user that keeps moving the
/// PWM does not hide it. A speed that merely differs needs a steady PWM past <see cref="SettleTime"/>, and below the
/// calibration's third turning sample only a speed no start boost explains counts - more than 1.3 × the fastest sample up
/// to it (a start boost distorts the lowest steps most, and a fan that turned before runs faster there than the
/// calibration measured from standstill). Either has to hold for <see cref="MismatchTime"/>. Once reported a finding
/// stays until the fan's calibration or speed sensor changes, its header changes between DC and PWM, or the process ends,
/// so it does not come and go with the PWM.
/// </para>
/// <para>
/// A header that drives the fan in another mode than the calibration measured in (<see cref="CalibrationMismatch.OutputMode"/>)
/// is reported at once, whoever drives the fan, and only while it lasts. It explains a speed that differs, so it takes
/// the place of that finding, but never that of a standing fan.
/// </para>
/// <para>
/// The tolerances are wide on purpose: fans differ from their calibration with dust, temperature and age, and a notice
/// that comes and goes would teach the user to ignore it.
/// </para>
/// Not thread-safe: one caller, once per tick.
/// </summary>
public sealed class CalibrationPlausibility
{
    /// <summary>How far the read-back PWM may move and still count as one steady setting.</summary>
    private const int PwmTolerance = 3;

    /// <summary>Measured / expected speed below this is <see cref="CalibrationMismatch.Slower"/>.</summary>
    private const double MinRatio = 0.7;

    /// <summary>Measured / expected speed above this is <see cref="CalibrationMismatch.Faster"/>.</summary>
    private const double MaxRatio = 1.3;

    /// <summary>
    /// A smaller difference is never <see cref="CalibrationMismatch.Slower"/> or <see cref="CalibrationMismatch.Faster"/>:
    /// near the start point a ratio is large for a few hundred RPM.
    /// </summary>
    private const double MinDeviationRpm = 300;

    /// <summary>
    /// How far below its start point a read-back PWM may lie and still count as the fan held there: a driver that sets a
    /// percentage (2.55 raw steps per percent, e.g. LibreHardwareMonitor) reads back up to ~1.3 below the raw value written.
    /// </summary>
    private const int StartPointReadBackTolerance = 2;

    /// <summary>
    /// How long the PWM has to hold before a speed counts, and how long after a run began before a standing fan does - a
    /// fan takes a few seconds to settle, and to spin up from standstill.
    /// </summary>
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a mismatch has to hold, without a plausible reading between (for a stall: a turning one), to be reported.
    /// </summary>
    private static readonly TimeSpan MismatchTime = TimeSpan.FromSeconds(60);

    private readonly TimeSpan _maxGap;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, Track> _tracks = new(StringComparer.Ordinal);
    private static readonly List<PlausibilityReading> NoReadings = [];
    private List<PlausibilityReading> _readings = NoReadings;

    /// <summary>
    /// Whether <see cref="Readings"/> is filled: a diagnostic for tuning the tolerances, off by default so a normal tick
    /// allocates nothing for it.
    /// </summary>
    public bool RecordReadings { get; set; }

    /// <summary>
    /// The readings the last <see cref="Check"/> judged (a standing fan counted toward a stall, a turning one at a steady
    /// PWM past the settle time) - what each said and what was reported - or nothing while <see cref="RecordReadings"/>
    /// is off. A fan whose finding is already reported is no longer compared.
    /// </summary>
    public IReadOnlyList<PlausibilityReading> Readings => _readings;

    /// <param name="pollInterval">The tick interval: readings more than two intervals apart are no continuous run.</param>
    /// <param name="time">Monotonic time source, defaults to <see cref="TimeProvider.System"/>.</param>
    public CalibrationPlausibility(TimeSpan pollInterval, TimeProvider? time = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pollInterval, TimeSpan.Zero);
        _maxGap = 2 * pollInterval;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Takes one tick's readings of every fan and returns the fans whose calibration does not fit; a fan without a
    /// finding is absent. <paramref name="dryRun"/> and <paramref name="failSafe"/> pause the speed comparison: a dry run
    /// reports the curve's state without writing it, and the fail-safe hands the fans to the firmware.
    /// </summary>
    public IReadOnlyDictionary<string, CalibrationMismatch> Check(
        IReadOnlyList<FanObservation> fans, bool dryRun, bool failSafe)
    {
        ArgumentNullException.ThrowIfNull(fans);
        _readings = RecordReadings ? [] : NoReadings;
        long now = _time.GetTimestamp();
        var found = new Dictionary<string, CalibrationMismatch>(StringComparer.Ordinal);
        foreach (FanObservation fan in fans)
        {
            CalibrationMismatch? mismatch = Observe(fan, now, paused: dryRun || failSafe);
            if (mismatch != CalibrationMismatch.Stalls && OtherOutputMode(fan))
                mismatch = CalibrationMismatch.OutputMode;
            if (mismatch is { } reported)
                found[fan.FanId] = reported;
        }
        return found;
    }

    private static bool OtherOutputMode(FanObservation fan) =>
        fan.Calibration?.OutputMode is { } measuredIn && fan.OutputMode is { } now && measuredIn != now;

    private CalibrationMismatch? Observe(FanObservation fan, long now, bool paused)
    {
        if (!_tracks.TryGetValue(fan.FanId, out Track? track) || !track.Fits(fan.Calibration, fan.Tachometer, fan.OutputMode))
            _tracks[fan.FanId] = track = new Track(fan.Calibration, fan.Tachometer, fan.OutputMode);
        if (track.Reported is { } reported)
            return reported;

        // Needs no reading, so it holds whoever drives the fan. Without a sensor now there is nothing to compare with -
        // and nothing a new calibration could measure with either.
        if (fan.Calibration?.Tachometer is { } measuredWith && fan.Tachometer is { } readFrom
            && !string.Equals(measuredWith, readFrom, StringComparison.Ordinal))
            return track.Reported = CalibrationMismatch.OtherSensor;

        if (paused || !fan.ModeKnown || !Driven(fan.State))
            return null;
        if (track.ExpectedRpm(fan.Pwm) is not { } expected)
        {
            track.LastSeen = null; // below the start point: the next reading at or above it begins a new run
            return null;
        }
        if (fan.Rpm is not { } rpm || !double.IsFinite(rpm) || rpm < 0)
            return null;

        if (track.LastSeen is not { } last || _time.GetElapsedTime(last, now) > _maxGap)
            track.Restart(fan.Pwm, now);
        else if (Math.Abs(fan.Pwm - track.SteadyPwm) > PwmTolerance)
            track.Move(fan.Pwm, now);
        track.LastSeen = now;

        // A tach that counts next to nothing reads tens of thousands of RPM: that says neither "turns" nor "stands", and
        // it must not cover a stall (a stalling fan's tach glitches most), so it leaves the pending finding as it is.
        if (track.IsGlitch(rpm))
            return null;

        bool inStartRegion = track.InStartRegion(fan.Pwm);
        CalibrationMismatch? mismatch;
        long since;
        if (rpm < CalibrationService.SpinThresholdRpm)
        {
            track.Pending = null;
            if (_time.GetElapsedTime(track.RunSince, now) < SettleTime)
                return null;
            mismatch = CalibrationMismatch.Stalls;
            since = track.StallSince ??= now;
        }
        else
        {
            track.StallSince = null;
            if (_time.GetElapsedTime(track.SteadySince, now) < SettleTime)
                return null;
            mismatch = inStartRegion ? track.JudgeInStartRegion(rpm, expected) : Judge(rpm, expected);
            if (mismatch != track.Pending)
                (track.Pending, track.PendingSince) = (mismatch, now);
            since = track.PendingSince;
        }
        CalibrationMismatch? lasting = mismatch is not null && _time.GetElapsedTime(since, now) >= MismatchTime
            ? track.Reported = mismatch
            : null;
        if (RecordReadings)
            _readings.Add(new PlausibilityReading(fan.FanId, fan.Pwm, rpm, expected, inStartRegion, mismatch, lasting));
        return lasting;
    }

    // Hardware auto, the device actions and the fail-safe set speeds the calibration says nothing about.
    private static bool Driven(FanControlState state) =>
        state is FanControlState.Curve or FanControlState.CurveHolding or FanControlState.Manual;

    /// <summary>What a steady reading of a turning fan says, <c>null</c> = plausible.</summary>
    private static CalibrationMismatch? Judge(double rpm, double expected)
    {
        if (Math.Abs(rpm - expected) < MinDeviationRpm)
            return null;
        double ratio = rpm / expected;
        return ratio < MinRatio ? CalibrationMismatch.Slower
            : ratio > MaxRatio ? CalibrationMismatch.Faster
            : null;
    }

    /// <summary>
    /// The lowest PWM at which this check judges a fan with <paramref name="calibration"/>, <c>null</c> without a series
    /// it can compare with: the stored start PWM (unless <see cref="FanCalibration.NoSafeStart"/>) or the first turning
    /// sample, whichever is higher, less <see cref="StartPointReadBackTolerance"/> - and above the stop value
    /// (<see cref="CalibrationService.QuietPwm"/>) of a fan that does not start there. Below it a fan may stand on
    /// purpose, so a reported stall says nothing there either. Below 0 every PWM is judged. Never throws.
    /// </summary>
    public static int? JudgedFrom(FanCalibration? calibration) =>
        calibration?.Samples is { } samples && CurveOf(samples) is { } points ? JudgedFrom(calibration, points) : null;

    private static int JudgedFrom(FanCalibration calibration, CalibrationSample[] points)
    {
        int startPoint = calibration.StartPwm == FanCalibration.NoSafeStart
            ? points[0].Pwm
            : Math.Max(points[0].Pwm, calibration.StartPwm);
        // Never down to the stop value, where the calibration saw the fan stand (or as slow as it goes): a start point
        // stored right above it, or a series that never stood (NoSafeStart), would reach it otherwise. A fan that starts
        // at its stop value (a hardware floor, start point 0) turns there and is judged.
        int quiet = CalibrationService.QuietPwm(calibration);
        int judgedFrom = startPoint - StartPointReadBackTolerance;
        return calibration.StartPwm > quiet ? Math.Max(judgedFrom, quiet + 1) : judgedFrom;
    }

    /// <summary>
    /// The points the expected speed is read from: the driven samples that turn. A standing one after the start is a
    /// tach dropout, as the calibration itself treats it. <c>null</c> with fewer than two, or out of ramp order (a hand
    /// edit) - then there is no curve to compare with.
    /// </summary>
    private static CalibrationSample[]? CurveOf(IReadOnlyList<CalibrationSample> samples)
    {
        CalibrationSample[] points = CalibrationService.DrivenSamples(samples)
            .Where(s => s.Rpm >= CalibrationService.SpinThresholdRpm)
            .ToArray();
        if (points.Length < 2)
            return null;
        for (int i = 1; i < points.Length; i++)
        {
            if (points[i].Pwm <= points[i - 1].Pwm)
                return null;
        }
        return points;
    }

    /// <summary>One fan's run of readings, for the calibration and speed sensor it started with.</summary>
    private sealed class Track
    {
        private FanCalibration? _calibration;
        private readonly string? _tachometer;
        private FanOutputMode? _outputMode;
        private readonly CalibrationSample[]? _curve;
        private readonly int _maxRpm;
        private readonly int _startRegionEnd;
        private readonly double _startRegionCeiling;
        private readonly int _judgedFrom;

        public Track(FanCalibration? calibration, string? tachometer, FanOutputMode? outputMode)
        {
            _calibration = calibration;
            _tachometer = tachometer;
            _outputMode = outputMode;
            _curve = calibration?.Samples is { } samples ? CurveOf(samples) : null;
            _maxRpm = _curve?.Max(p => p.Rpm) ?? 0;
            if (_curve is { } points)
            {
                // A start search's probe lies below the stored start point (it keeps a margin above it) and was measured
                // from standstill: it does not move the region's end down to the first ramp steps.
                CalibrationSample[] fromStart = points.Where(p => p.Pwm >= calibration!.StartPwm).ToArray();
                if (fromStart.Length == 0)
                    fromStart = points;
                _startRegionEnd = fromStart[Math.Min(2, fromStart.Length - 1)].Pwm;
                _startRegionCeiling = points.Where(p => p.Pwm <= _startRegionEnd).Max(p => p.Rpm) * MaxRatio;
                _judgedFrom = JudgedFrom(calibration!, points);
            }
        }

        public CalibrationMismatch? Reported { get; set; }
        public long? LastSeen { get; set; }
        public long RunSince { get; private set; }
        public int SteadyPwm { get; private set; }
        public long SteadySince { get; private set; }
        public CalibrationMismatch? Pending { get; set; }
        public long PendingSince { get; set; }

        /// <summary>When the fan was first seen standing in this run without turning since, <c>null</c> = not standing.</summary>
        public long? StallSince { get; set; }

        /// <summary>A new run starts at or above the start point: nothing measured before it counts.</summary>
        public void Restart(int pwm, long now)
        {
            RunSince = now;
            StallSince = null;
            Move(pwm, now);
        }

        /// <summary>
        /// A new steady setting within the run: a speed measured before it no longer counts, a standing fan still does -
        /// it stands at either setting.
        /// </summary>
        public void Move(int pwm, long now)
        {
            (SteadyPwm, SteadySince) = (pwm, now);
            Pending = null;
        }

        /// <summary>
        /// Whether <paramref name="pwm"/> is below the third turning sample from the start point on (the second with only
        /// two). A measurement there is the one a fan's start boost and spin-up distort most, so a speed that merely differs
        /// is not judged (<see cref="JudgeInStartRegion"/> takes only one far above the region); a fan that stands still
        /// is, because that does not depend on how well the step was measured.
        /// </summary>
        public bool InStartRegion(int pwm) => _curve is not null && pwm < _startRegionEnd;

        /// <summary>
        /// What a steady reading in the start region says: <see cref="CalibrationMismatch.Faster"/> only above 1.3 × the
        /// fastest sample up to the region's end, and by <see cref="MinDeviationRpm"/> as everywhere - a fan that no longer
        /// follows its PWM, e.g. stuck at full speed. A start boost or a fan still turning from before stays below it; a
        /// slower one is not judged here. A stuck fan whose full speed lies within that of the region's end goes unnoticed.
        /// </summary>
        public CalibrationMismatch? JudgeInStartRegion(double rpm, double expected) =>
            rpm > _startRegionCeiling && rpm - expected >= MinDeviationRpm ? CalibrationMismatch.Faster : null;

        /// <summary>Whether <paramref name="rpm"/> is a tach glitch against the calibration's fastest sample (<see cref="TachGlitch"/>).</summary>
        public bool IsGlitch(double rpm) => rpm > TachGlitch.Ceiling(_maxRpm);

        public bool Fits(FanCalibration? calibration, string? tachometer, FanOutputMode? outputMode)
        {
            if (!string.Equals(tachometer, _tachometer, StringComparison.Ordinal) || !SameValue(calibration, _calibration))
                return false;
            if (outputMode is not null)
            {
                if (_outputMode is { } before && before != outputMode)
                    return false; // what was found in the other mode says nothing about this one
                _outputMode = outputMode; // a mode that cannot be read right now changes nothing
            }
            _calibration = calibration; // the same by value: from now on the reference check settles it
            return true;
        }

        // A reload or an import makes new objects of an unchanged calibration, and record equality compares the series by
        // reference - so the series by its samples, everything else by the record.
        private static bool SameValue(FanCalibration? a, FanCalibration? b) =>
            ReferenceEquals(a, b)
            || (a is not null && b is not null && a with { Samples = b.Samples } == b && a.Samples.SequenceEqual(b.Samples));

        /// <summary>
        /// The speed the calibration gives for <paramref name="pwm"/>, interpolated linearly. <c>null</c> below
        /// <see cref="JudgedFrom(FanCalibration?)"/>: there a fan stands or turns depending on whether it was turning
        /// before. Within the tolerance below the first turning sample it is that sample's
        /// speed; past the last sample the last segment goes on, but never below the last sample's speed.
        /// </summary>
        public double? ExpectedRpm(int pwm)
        {
            if (_curve is not { } points || pwm < _judgedFrom)
                return null;
            pwm = Math.Max(pwm, points[0].Pwm);
            int i = 1;
            while (i < points.Length - 1 && pwm > points[i].Pwm)
                i++;
            (CalibrationSample lo, CalibrationSample hi) = (points[i - 1], points[i]);
            double rpm = lo.Rpm + ((double)(hi.Rpm - lo.Rpm) * (pwm - lo.Pwm) / (hi.Pwm - lo.Pwm));
            return pwm > hi.Pwm ? Math.Max(rpm, hi.Rpm) : rpm;
        }
    }
}
