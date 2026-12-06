// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Controllers;

/// <summary>
/// What the assistant's fan list shows per fan: read-only, left to hardware auto, or where its calibration stands
/// (<see cref="OnboardingCalibrationState"/>).
/// </summary>
public enum OnboardingFanStatus
{
    ReadOnly,
    LeftAlone,
    Uncalibrated,
    Coupling,
    Running,
    Done,
    NoTacho,
    Ambiguous,
    Failed,
}
