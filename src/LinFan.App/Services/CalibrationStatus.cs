// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Localization;
using LinFan.Ipc.Messages;

namespace LinFan.App.Services;

/// <summary>
/// A calibration's state as the GUI shows it, mirrored from the daemon's snapshot. Phase and failure reason come as
/// <b>codes</b> (enums, not finished strings); <see cref="IpcStatusText"/> makes the localized texts.
/// <see cref="OverTempC"/>/<see cref="OverLimitC"/> carry the readings for
/// <see cref="CalibrationFailReason.OverTemperature"/>, else <c>null</c>. <see cref="Irregular"/>: a finished run whose
/// speed fell while the PWM rose (<see cref="IpcCalibration.Irregular"/>). <see cref="SearchingStart"/>: the run probes
/// for the start point between two ramp steps (<see cref="IpcCalibration.SearchingStart"/>). <see cref="Pump"/>: the
/// service's config marks the fan a pump, whose ramp runs from full speed down - the GUI's source for it, not an editor's
/// unsaved draft.
/// </summary>
public sealed record CalibrationStatus(
    string FanId,
    CalibrationPhase Phase,
    int CurrentPwm,
    int CurrentRpm,
    bool Running,
    bool Done,
    int? StartPwm,
    CalibrationFailReason? FailReason,
    double? OverTempC = null,
    double? OverLimitC = null,
    string? FanName = null,
    bool Irregular = false,
    bool SearchingStart = false,
    bool Pump = false)
{
    /// <summary>The fan's display name if resolved (else the hardware id) - for readable messages.</summary>
    public string DisplayName => string.IsNullOrEmpty(FanName) ? FanId : FanName;

    /// <summary>
    /// Headline of the shared <c>CalibrationCard</c>: while it runs only "Calibrating &lt;name&gt;" (phase, PWM and speed
    /// come from <see cref="Detail"/>), afterwards the result or failure line.
    /// </summary>
    public string Headline => FailReason is { } reason
        // A cancel is its own message: „Calibration aborted: Aborted" would say it twice.
        ? reason == CalibrationFailReason.Canceled ? Localizer.Instance["CalibrationStatus.Canceled"]
            : Localizer.Instance.Format("CalibrationStatus.Aborted", IpcStatusText.Fail(reason, OverTempC, OverLimitC, Pump))
        : !Done
            ? Localizer.Instance.Format("CalibrationStatus.Calibrating", DisplayName)
            : StartPwm is { } start && !CalibrationBadge.HasSafeStart((byte)Math.Clamp(start, 0, 255))
                ? Localizer.Instance["CalibrationStatus.DoneNoSafeStart"]
                : Localizer.Instance.Format(
                    (Pump, Irregular) switch
                    {
                        (true, true) => "CalibrationStatus.DonePumpIrregular",
                        (true, false) => "CalibrationStatus.DonePump",
                        (false, true) => "CalibrationStatus.DoneIrregular",
                        _ => "CalibrationStatus.Done",
                    },
                    StartPwm is { } s ? PwmScale.ToPercent((byte)Math.Clamp(s, 0, 255)) : "");

    /// <summary>The live detail line (phase · PWM · RPM); filled only while the run goes.</summary>
    public string Detail => !Running ? ""
        : SearchingStart ? IpcStatusText.SearchingStart
        : $"{IpcStatusText.Phase(Phase, CurrentPwm)} · pwm {CurrentPwm} · {CurrentRpm} RPM";

    /// <summary>Progress in percent (0..100) along the ramp - a pump's walks down (<see cref="CalibrationRamp"/>).</summary>
    public double Progress => CalibrationRamp.Percent(Phase, CurrentPwm, Pump);

    /// <summary>The progress bar shows only while a run goes.</summary>
    public bool ShowProgress => Running;
}
