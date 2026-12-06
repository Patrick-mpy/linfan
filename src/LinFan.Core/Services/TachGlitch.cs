// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Services;

/// <summary>
/// The one rule for a speed reading that is no speed: a tach counting next to nothing reads tens of thousands of RPM
/// (25,000-43,000 seen on a Nuvoton chip under LHM, from a fan stuttering at its start point). Calibration, the
/// plausibility check and the pump watch all treat such a reading as unreadable, never as a fan that turns.
/// </summary>
public static class TachGlitch
{
    /// <summary>Above this a reading is a glitch whatever the fan: no case fan or pump turns that fast.</summary>
    public const int AboveRpm = 20000;

    /// <summary>A reading above this multiple of the fastest speed a calibration measured is a glitch too.</summary>
    private const double CalibratedFactor = 3;

    /// <summary>
    /// The speed above which a reading is a glitch: <see cref="CalibratedFactor"/> times <paramref name="calibratedMaxRpm"/>,
    /// never above <see cref="AboveRpm"/>. A maximum below <see cref="CalibrationService.SpinThresholdRpm"/> (a calibration
    /// that never saw the fan turn, or none: 0) gives <see cref="AboveRpm"/> - a few hundred RPM must not read as glitches.
    /// </summary>
    public static double Ceiling(int calibratedMaxRpm) =>
        calibratedMaxRpm >= CalibrationService.SpinThresholdRpm
            ? Math.Min(AboveRpm, CalibratedFactor * calibratedMaxRpm)
            : AboveRpm;
}
