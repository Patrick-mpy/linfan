// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;

namespace LinFan.Core.Services;

/// <summary>
/// The fixed limits of a water pump channel (<see cref="FanConfig.IsPump"/>). Constants, not settings: a pump that is
/// switched off or starved heats the loop within seconds, so no config value may lower them.
/// </summary>
public static class PumpProtection
{
    /// <summary>The lowest PWM a pump is ever written: 30 %.</summary>
    public const byte MinPwm = 77;

    /// <summary>A pump slower than this (RPM) counts as stopped - the same threshold calibration uses for "spinning".</summary>
    public const int StoppedBelowRpm = CalibrationService.SpinThresholdRpm;

    /// <summary>
    /// A standstill counts only after this many consecutive ticks <i>and</i> this long: the poll interval is
    /// configurable (200 ms - 5 s), and neither a single tick of a short interval nor a count of long ones is a fair
    /// measure alone.
    /// </summary>
    public const int StallTicks = 3;

    public static readonly TimeSpan StallTime = TimeSpan.FromSeconds(4);

    /// <summary>
    /// No readable speed (a failing read, NaN) is told apart from a measured standstill and gets more time: the first
    /// LHM reading is often NaN, and a sensor that cannot be read is not a pump that has stopped. Still bounded - a pump
    /// nobody can read is not watched. The same bound holds for any run of readings without a turn (unreadable, a tach
    /// glitch, standing - mixed), which a standstill count alone would miss.
    /// </summary>
    public const int UnreadableTicks = 5;

    public static readonly TimeSpan UnreadableTime = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Above this speed a reading from <paramref name="sensor"/> is a tach glitch, not a speed (<see cref="TachGlitch"/>):
    /// measured against the pump's calibration only if it was measured with that sensor.
    /// </summary>
    public static double GlitchCeiling(FanConfig fan, string sensor)
    {
        ArgumentNullException.ThrowIfNull(fan);
        return TachGlitch.Ceiling(
            fan.Calibration is { } cal && string.Equals(cal.Tachometer, sensor, StringComparison.Ordinal) ? cal.MaxRpm : 0);
    }

    /// <summary>A pump that has turned for this many ticks and this long releases the fail-safe a standstill caused.</summary>
    public const int RecoveryTicks = 5;

    public static readonly TimeSpan RecoveryTime = TimeSpan.FromSeconds(10);

    /// <summary>The PWM a pump is written at: <paramref name="pwm"/>, but never below <see cref="MinPwm"/>.</summary>
    public static byte Floor(byte pwm) => Math.Max(pwm, MinPwm);

    /// <summary>
    /// The minimum PWM a calibration that found the start point <paramref name="calibratedStart"/> leaves a pump with:
    /// it only raises <paramref name="current"/> to the new start point, never lowers it - a minimum the user raised above
    /// the calibrated floor stays - and never below <see cref="MinPwm"/>. A pump turning at a lower duty is no reason to
    /// starve the loop of flow the user asked for. An ordinary fan takes the start point as it is.
    /// </summary>
    public static byte MinAfterCalibration(byte current, byte calibratedStart) => Floor(Math.Max(current, calibratedStart));

    /// <summary>
    /// The ids of the pump channels. An id counts as a pump if <i>any</i> entry for it is marked - the sanitizer keeps
    /// only the first of duplicate entries, and a second one must not take the protection away.
    /// </summary>
    public static IReadOnlySet<string> PumpIds(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (FanConfig fan in config.Fans)
        {
            if (fan.IsPump && !string.IsNullOrEmpty(fan.FanId))
                ids.Add(fan.FanId);
        }
        return ids;
    }

    /// <summary>Whether <paramref name="fanId"/> is a pump in <paramref name="fans"/> - any entry for it marked, as in <see cref="PumpIds"/>.</summary>
    public static bool IsPump(IEnumerable<FanConfig> fans, string fanId)
    {
        ArgumentNullException.ThrowIfNull(fans);
        return fans.Any(f => f.IsPump && f.FanId == fanId);
    }

    /// <summary>
    /// The speed sensor a pump is watched with, or <c>null</c> if it is not watched: only a sensor the user coupled to
    /// the channel (<see cref="FanConfig.RpmSource"/>) or a calibration measured with counts. The backend's own pairing
    /// is a heuristic - it may pair the pump with a case fan's tachometer (a standstill never seen) or an unused header
    /// (a standstill always seen) - and protection that silently watches the wrong sensor is worse than none.
    /// </summary>
    public static string? WatchedSensor(FanConfig fan)
    {
        ArgumentNullException.ThrowIfNull(fan);
        if (!string.IsNullOrWhiteSpace(fan.RpmSource))
            return fan.RpmSource;
        return string.IsNullOrWhiteSpace(fan.Calibration?.Tachometer) ? null : fan.Calibration!.Tachometer;
    }
}
