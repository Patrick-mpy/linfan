// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Services;

/// <summary>
/// One reading <see cref="CalibrationPlausibility"/> judged and compared with the fan's calibration: the speed read
/// (<paramref name="Rpm"/>) against the one the calibration gives for the PWM (<paramref name="ExpectedRpm"/>).
/// <paramref name="Verdict"/> is what this reading alone says (<c>null</c> = plausible), <paramref name="Reported"/> the
/// finding it made lasting (<c>null</c> = none yet) - the difference is what the tolerances' timing decides.
/// </summary>
public sealed record PlausibilityReading(
    string FanId,
    int Pwm,
    double Rpm,
    double ExpectedRpm,
    bool InStartRegion,
    CalibrationMismatch? Verdict,
    CalibrationMismatch? Reported)
{
    /// <summary>Measured / expected speed.</summary>
    public double Ratio => Rpm / ExpectedRpm;
}
