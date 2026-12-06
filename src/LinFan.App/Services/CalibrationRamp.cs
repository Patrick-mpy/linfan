// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Services;
using LinFan.Ipc.Messages;

namespace LinFan.App.Services;

/// <summary>
/// How far a running calibration got, from the power it is at: a fan's ramp climbs 0 → 255, a pump's walks down from
/// 255 to <see cref="PumpProtection.MinPwm"/> (it is never stopped) - so both bars run forward.
/// </summary>
public static class CalibrationRamp
{
    /// <summary>The share of the ramp done (0..1). Before the first step (<see cref="CalibrationPhase.Starting"/>) it is 0.</summary>
    public static double Fraction(CalibrationPhase phase, int currentPwm, bool pump)
    {
        if (phase == CalibrationPhase.Starting)
            return 0;
        double done = pump
            ? (255.0 - currentPwm) / (255 - PumpProtection.MinPwm)
            : currentPwm / 255.0;
        return Math.Clamp(done, 0, 1);
    }

    /// <summary><see cref="Fraction"/> in percent (0..100), for a progress bar.</summary>
    public static double Percent(CalibrationPhase phase, int currentPwm, bool pump) => Fraction(phase, currentPwm, pump) * 100;
}
