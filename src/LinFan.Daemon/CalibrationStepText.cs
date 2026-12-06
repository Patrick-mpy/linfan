// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Services;

namespace LinFan.Daemon;

/// <summary>The texts for a calibration's progress reports, shared by the daemon's log and the CLI's live output.</summary>
internal static class CalibrationStepText
{
    /// <summary>
    /// How a run-out ended (<see cref="CalibrationStage.RunOut"/>): stood, turned steadily, or the run-out time ran out
    /// first - which <see cref="CalibrationProgress"/> encodes as <c>Settled</c> and the speed.
    /// </summary>
    public static string RunOut(CalibrationProgress p) =>
        !p.Settled ? $"Run-out at pwm={p.Pwm}: neither still nor steady when the run-out time ended, last {p.Rpm} RPM"
        : p.Rpm < CalibrationService.SpinThresholdRpm ? $"Run-out at pwm={p.Pwm}: stands"
        : $"Run-out at pwm={p.Pwm}: turns steadily at {p.Rpm} RPM";

    /// <summary>The start search begins (<see cref="CalibrationStage.StartSearchBegins"/>).</summary>
    public static string StartSearchBegins(CalibrationProgress p) => $"Start search begins, the fan is stopped at pwm={p.Pwm}";

    /// <summary>The name of a measuring stage (not <see cref="CalibrationStage.RunOut"/> or <see cref="CalibrationStage.StartSearchBegins"/>).</summary>
    public static string Stage(CalibrationStage stage) => stage switch
    {
        CalibrationStage.QuietProbe => "Quiet probe",
        CalibrationStage.StartSearch => "Start search",
        _ => "Step",
    };
}
