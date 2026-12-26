// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Controllers;

/// <summary>What the assistant's calibration card shows: not run yet, running, run through (with a result or without any), or stopped.</summary>
public enum OnboardingCalibrationCard
{
    Idle,
    Running,
    Finished,
    NothingMeasured,
    Stopped,
}
