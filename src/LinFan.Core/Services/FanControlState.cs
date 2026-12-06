// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Services;

/// <summary>
/// Who controlled a fan in the last <see cref="ControlLoop.Tick"/>: what the daemon actually did, so the GUI can
/// show it instead of inferring it from the config. A dry run has no states of its own - <see cref="Curve"/> and
/// <see cref="HardwareAuto"/> then mean "would be", nothing is written.
/// </summary>
public enum FanControlState
{
    /// <summary>The assigned curve drives the fan: its value was written this tick or, within the hysteresis, kept.</summary>
    Curve,

    /// <summary>
    /// The assigned curve is on and has driven the fan, but none of its sources is readable now. The loop leaves the
    /// fan alone, so it keeps the curve's last value - never one below the fan's calibrated start point (a stop
    /// included): such a fan is written its start point instead. A curve that has not driven the fan since it was last reset
    /// (manual release, profile switch, config change, coordinator release, fail-safe) hands it back instead:
    /// <see cref="HardwareAuto"/>.
    /// </summary>
    CurveHolding,

    /// <summary>A fixed PWM from the GUI overrides the curve.</summary>
    Manual,

    /// <summary>
    /// No curve, an unknown one, one switched off, one without a readable source that has not driven the fan yet
    /// (see <see cref="CurveHolding"/>), or a fan the user does not let LinFan control
    /// (<see cref="FanControlScope.IsLeftAlone"/>): the fan is set to firmware auto. Also a channel without an auto
    /// mode the loop has not driven since its last hand-back: every
    /// <see cref="LinFan.Core.Abstractions.IFanController.RestoreDefaults"/> (daemon start, fail-safe, coordinators)
    /// sets such a channel to full speed, but nothing confirms it still runs there - see <see cref="FullSpeed"/>.
    /// </summary>
    HardwareAuto,

    /// <summary>The fan is being calibrated; the calibration drives it, not the loop.</summary>
    Calibrating,

    /// <summary>The fan is being identified (driven to 100 %).</summary>
    Identifying,

    /// <summary>Another fan is being identified; this one is throttled meanwhile.</summary>
    IdentifyThrottled,

    /// <summary>The fan is driven up to find its tachometer (sensor coupling).</summary>
    Coupling,

    /// <summary>Another fan's tachometer is being coupled; this one is throttled meanwhile.</summary>
    CouplingThrottled,

    /// <summary>The watchdog put the fans into the safe state (firmware auto) and nothing has driven this fan since.</summary>
    FailSafe,

    /// <summary>
    /// The loop could not carry out its decision for this fan this tick (a write or the evaluation failed); the fan
    /// keeps whatever the hardware has.
    /// </summary>
    Failed,

    /// <summary>The channel cannot be controlled (read-only); the loop never drives it.</summary>
    NotControllable,

    /// <summary>
    /// A fan the loop would hand to firmware auto runs at full speed instead, set by the loop or the backend: a pump
    /// (never on firmware auto), a fan the loop drove on a channel without an auto mode, or one whose auto is out of
    /// reach right now (<see cref="LinFan.Core.Abstractions.KeptAtFullSpeedException"/>: a mode-group member another
    /// member keeps manual, a firmware auto not trusted until a restart). Also after a transient failure to set auto,
    /// which is retried next tick.
    /// </summary>
    FullSpeed,

    /// <summary>
    /// The curve is at 0 % and the fan is stopped at the PWM its calibration saw it stand at (silent stop,
    /// <see cref="SilentStop"/>): written this tick or, within the hysteresis, kept. It starts again with a kick as soon
    /// as the curve leaves its 0 % zone. A speed of 0 is expected here, not a stall.
    /// </summary>
    Stopped,
}
