// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;

namespace LinFan.Core.Services;

/// <summary>
/// The rules of the silent stop (<see cref="FanConfig.StopAtZero"/>): a curve at exactly 0 % stops an eligible fan at the
/// PWM its calibration saw it stand at, instead of holding it at its minimum. The control loop and the GUI share them, so
/// both judge a fan the same way. Every check is null-safe and never throws: any doubt means not eligible, and the fan
/// runs as it would without the flag.
/// <para>
/// A stopped fan is only started again with a kick (<see cref="KickPwm"/>) held for <see cref="KickTime"/>, then checked
/// for a turning speed; one that does not turn gets full speed and loses the silent stop until it is recalibrated (or
/// the switch or its speed sensor changes).
/// </para>
/// </summary>
public static class SilentStop
{
    /// <summary>
    /// How long a kick is held before the curve takes over and the speed is checked: the calibration's spin-up time
    /// (<see cref="CalibrationOptions.SpinUpTime"/>) - a fan at a low PWM needs that long to spin up from standstill.
    /// </summary>
    public static readonly TimeSpan KickTime = TimeSpan.FromSeconds(8);

    /// <summary>
    /// After a restart the fan runs at least this long before it may stop again: a temperature swinging across the 0 %
    /// edge by more than the curve's hysteresis would otherwise stop and kick it every few seconds. It only delays a stop,
    /// never a start.
    /// </summary>
    public static readonly TimeSpan MinRunTime = TimeSpan.FromSeconds(60);

    /// <summary>
    /// A kick that does not show a turning speed for this many ticks <i>and</i> <see cref="RestartFailTime"/> after
    /// <see cref="KickTime"/> counts as a failed restart - the same bounds as a pump's standstill, so one tach dropout is
    /// no failure.
    /// </summary>
    public const int RestartFailTicks = PumpProtection.StallTicks;

    /// <inheritdoc cref="RestartFailTicks"/>
    public static readonly TimeSpan RestartFailTime = PumpProtection.StallTime;

    /// <summary>The kick lies at least this far above the start point (one calibration ramp step, 12.5 %).</summary>
    private const int KickMargin = 32;

    /// <summary>Above the start point by this much where the series has no sample to kick at.</summary>
    private const int KickFallbackMargin = 64;

    /// <summary>
    /// The calibrated start point - the lowest PWM the calibration saw start the fan from standstill - or <c>null</c>
    /// without one (no calibration, <see cref="FanCalibration.NoSafeStart"/>, a series that never turned).
    /// </summary>
    public static byte? CalibratedStart(FanCalibration? calibration) =>
        calibration is { StartPwm: > 0 and not FanCalibration.NoSafeStart, MinRpm: > 0 } ? calibration.StartPwm : null;

    /// <summary>
    /// Whether the fan's config allows a silent stop, whatever the hardware says now: the flag is on, it is no pump, and
    /// its calibration saw it stand (<see cref="FanCalibration.StopPwm"/>) below a start point it measured, with a speed
    /// sensor recorded. Decides the fan's floor (<see cref="Floor"/>).
    /// </summary>
    public static bool HasStopEvidence(FanConfig? fan) =>
        fan is { StopAtZero: true, IsPump: false, Calibration: { StopPwm: { } stop } cal }
        && CalibratedStart(cal) is { } start
        && stop < start
        && !string.IsNullOrWhiteSpace(cal.Tachometer);

    /// <summary>
    /// Whether a curve at 0 % may stop the fan now: <see cref="HasStopEvidence"/>, the channel is not run as a pump
    /// (<paramref name="runsAsPump"/>: the loop's pump set, which any entry for the id can mark), and the fan's speed is
    /// read from the sensor its calibration measured with (<paramref name="currentTachometer"/>, the GUI's
    /// <c>IpcFan.Tachometer</c>) - only that sensor can tell whether it started again; without one it is not eligible.
    /// </summary>
    public static bool IsEligible(FanConfig? fan, string? currentTachometer, bool runsAsPump = false) =>
        !runsAsPump
        && HasStopEvidence(fan)
        && !string.IsNullOrWhiteSpace(currentTachometer)
        && string.Equals(fan!.Calibration!.Tachometer, currentTachometer, StringComparison.Ordinal);

    /// <summary>
    /// The lowest PWM a curve above 0 % drives the fan at: with <see cref="HasStopEvidence"/> its calibrated start point
    /// if that lies above <see cref="FanConfig.MinPwm"/> - a fan that may stop must never be held below where it starts -
    /// otherwise <see cref="FanConfig.MinPwm"/> as before.
    /// </summary>
    public static byte Floor(FanConfig fan)
    {
        ArgumentNullException.ThrowIfNull(fan);
        return HasStopEvidence(fan) ? Math.Max(fan.MinPwm, fan.Calibration!.StartPwm) : fan.MinPwm;
    }

    /// <summary>
    /// The PWM a fan is kicked at to start it from a stop (or from a state the loop does not know): the lowest sample of its
    /// series at least <see cref="KickMargin"/> above the start point at which it turned clearly faster than at its
    /// slowest (<see cref="FanCalibration.MinRpm"/>) - so the kick is a speed the fan was seen to reach, not just a higher
    /// number. On a driver with a few fixed levels a higher PWM can map to the same level as the start point (dell_smm
    /// rounds to the closest of its levels, 128 PWM apart: start + 32 may still be the start's level); there the speed
    /// tells the next level. Without such a sample the start point plus <see cref="KickFallbackMargin"/>, at most full
    /// speed; full speed without a start point. Where even that is the start's level, the check after the kick and the
    /// full speed after a failed restart still start the fan. It may lie above <see cref="FanConfig.MaxPwm"/> for the
    /// length of the kick.
    /// </summary>
    public static byte KickPwm(FanCalibration? calibration)
    {
        if (CalibratedStart(calibration) is not { } start)
            return byte.MaxValue;
        int from = start + KickMargin;
        int slowest = calibration!.MinRpm;
        double faster = slowest + Math.Max(KickMinRpm, KickFraction * slowest);
        byte? sample = null;
        foreach (CalibrationSample s in calibration.Samples ?? [])
        {
            if (s.Pwm >= from && s.Rpm > faster && s.Rpm <= TachGlitch.Ceiling(calibration.MaxRpm)
                && (sample is null || s.Pwm < sample))
                sample = s.Pwm;
        }
        return sample ?? (byte)Math.Min(byte.MaxValue, start + KickFallbackMargin);
    }

    /// <summary>A kick sample turns faster than the slowest by more than this (RPM, or fraction - the larger).</summary>
    private const int KickMinRpm = 50;

    private const double KickFraction = 0.1;

    /// <summary>
    /// Whether <paramref name="percent"/>, the curve's value at <paramref name="temperatureC"/>, lies in its leading 0 %
    /// zone: exactly 0, and the temperature below the first point (by temperature) with a value above 0. A curve that
    /// falls back to 0 above that point never stops a fan - hot, it would - and neither does one without any point
    /// above 0.
    /// </summary>
    public static bool InStopZone(IReadOnlyList<CurvePoint>? points, double temperatureC, double percent) =>
        points is not null && !double.IsNaN(temperatureC) && percent == 0 && FirstAbove(points) is { } edge && temperatureC < edge;

    /// <summary>
    /// Whether the curve has a leading 0 % zone at all: a point at 0 % below the first point (by temperature) with a value
    /// above 0 - the question for a whole curve (the airflow proposal), where <see cref="InStopZone"/> asks about one value.
    /// Both end the zone at the same point; below a curve's first point it keeps that point's value, so without such a point
    /// a silent stop does not happen on it - except where a 0 % point shares the lowest temperature with one above 0 %,
    /// which this answers no to (the conservative side: the proposal offers no stop the loop might still make).
    /// </summary>
    public static bool HasStopZone(IReadOnlyList<CurvePoint>? points) =>
        FirstAbove(points) is { } edge && points!.Any(p => p.TemperatureC < edge);

    // The lowest temperature with a value above 0 - the end of the leading 0 % zone; null without any point above 0.
    private static double? FirstAbove(IReadOnlyList<CurvePoint>? points)
    {
        double? firstAbove = null;
        foreach (CurvePoint p in points ?? [])
        {
            if (p.Percent > 0 && (firstAbove is null || p.TemperatureC < firstAbove))
                firstAbove = p.TemperatureC;
        }
        return firstAbove;
    }
}
