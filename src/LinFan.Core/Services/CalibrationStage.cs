// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Services;

/// <summary>Which part of a calibration a <see cref="CalibrationProgress"/> comes from.</summary>
public enum CalibrationStage
{
    /// <summary>
    /// A run-out ended: before the ramp at PWM 0, or before the start search at the ramp's first PWM. Its report is no
    /// sample: <see cref="CalibrationProgress.Rpm"/> 0 with <see cref="CalibrationProgress.Settled"/> means the fan stood,
    /// a speed with it that the fan turned steadily, and <c>Settled = false</c> that the run-out time ran out first.
    /// </summary>
    RunOut,

    /// <summary>A PWM tried after a fan still turned at 0, to find one that stops it.</summary>
    QuietProbe,

    /// <summary>A step of the ramp.</summary>
    Ramp,

    /// <summary>A PWM between a standing and a starting ramp step, tried from standstill.</summary>
    StartSearch,

    /// <summary>
    /// The start search begins: the fan is stopped again at <see cref="CalibrationProgress.Pwm"/>, the ramp's first PWM.
    /// No measurement - <see cref="CalibrationProgress.Rpm"/> is 0. Reported before the search's run-out, so a display
    /// of the run leaves the ramp step behind while the fan runs out, not only once the first probe ends.
    /// </summary>
    StartSearchBegins,
}
