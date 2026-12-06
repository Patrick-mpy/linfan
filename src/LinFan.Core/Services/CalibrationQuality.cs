// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;

namespace LinFan.Core.Services;

/// <summary>A step of a calibration whose speed is clearly below that of the step before it, at a higher PWM.</summary>
public sealed record CalibrationDrop(CalibrationSample Previous, CalibrationSample Sample);

/// <summary>
/// Looks at a finished calibration series for signs that a step was not measured well. It only reports - the series is
/// stored as measured, and nothing here changes how a fan is driven.
/// </summary>
public static class CalibrationQuality
{
    /// <summary>A fan's speed does not fall with a rising PWM: a drop of up to this fraction is read-out noise.</summary>
    private const double DropFraction = 0.05;

    /// <summary>... and up to this many RPM, whichever is larger (a slow fan jitters by more than its fraction).</summary>
    private const int DropMinRpm = 50;

    /// <summary>
    /// The turning steps of <paramref name="samples"/> whose speed is lower than the one before by more than the noise
    /// margin, although the PWM is higher. Such a series is a start boost or a spin-up still in the reading of an
    /// earlier step, a fan held by a minimum speed, or a fan that was disturbed. Standing steps (see
    /// <see cref="CalibrationService.DrivenSamples"/>) are not compared.
    /// </summary>
    public static IReadOnlyList<CalibrationDrop> FindDrops(IReadOnlyList<CalibrationSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var drops = new List<CalibrationDrop>();
        CalibrationSample? previous = null;
        foreach (CalibrationSample s in CalibrationService.DrivenSamples(samples))
        {
            if (s.Rpm < CalibrationService.SpinThresholdRpm)
                continue;
            if (previous is { } p && s.Pwm > p.Pwm && p.Rpm - s.Rpm > Math.Max(DropMinRpm, DropFraction * p.Rpm))
                drops.Add(new CalibrationDrop(p, s));
            previous = s;
        }
        return drops;
    }
}
