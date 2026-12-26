// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Ipc.Messages;

/// <summary>
/// A fan's state across the IPC boundary (<paramref name="Rpm"/> is <c>null</c> without a tachometer).
/// <paramref name="ManualOverride"/> = the fan is under manual GUI control (a fixed PWM).
/// <para>
/// <paramref name="ControlState"/> says who controlled the fan in the daemon's last tick: the name of a
/// <c>LinFan.Core.Services.FanControlState</c> member. <paramref name="ControlCurveId"/> names the assigned curve
/// where that state comes from it (driving, holding, failed write, or handed back - hardware auto or full speed -
/// because it is switched off or on without a readable source; the config's Enabled flag tells which of the two).
/// Both are <c>null</c> from a daemon that predates them. The state travels as a name rather than as a contract enum,
/// like <paramref name="Mode"/>: an enum member the GUI does not know would fail the whole snapshot line, whereas an
/// unknown name only reads as "unknown".
/// </para>
/// <para>
/// <paramref name="ReadOnlyReason"/> says why a fan with <paramref name="CanControl"/> == <c>false</c> is read-only: the
/// name of a <c>LinFan.Core.Models.FanReadOnlyReason</c> member, by name for the same reason; <c>null</c> when the fan
/// is controllable, the backend cannot tell, or the daemon predates it.
/// </para>
/// <para>
/// <paramref name="Tachometer"/> is the id of the speed sensor <paramref name="Rpm"/> comes from: the fan's explicit
/// coupling, else the backend's pairing unless another fan is coupled to that sensor (one sensor, one fan). <c>null</c>
/// when the fan has none or the daemon predates the field.
/// <paramref name="PairedTachometer"/> is the backend's pairing itself, whether it counts or not - so the GUI can tell a
/// fan whose paired sensor another fan is coupled to from one without any. <c>null</c> when the backend pairs none or
/// the daemon predates the field.
/// </para>
/// <para>
/// <paramref name="CalibrationMismatch"/> says the stored calibration does not fit the fan as it runs now (its speed, its speed sensor or its
/// output mode): the name of a
/// <c>LinFan.Core.Services.CalibrationMismatch</c> member, by name for the same reason as <paramref name="ControlState"/>.
/// A notice only - the daemon drives the fan as before. <c>null</c> when it fits, cannot be judged (yet), or the daemon
/// predates the field.
/// </para>
/// <para>
/// <paramref name="SilentStop"/> is what the silent stop does to the fan beyond its control state: the name of a
/// <c>LinFan.Core.Services.SilentStopPhase</c> member - <c>Starting</c> while a kick starts it from a stop (its PWM may lie
/// above its maximum then), also for the full speed of a fan whose restart failed before until its own check fails,
/// <c>RestartFailed</c> once a kick did not start it (full speed until it turns; its silent stop
/// stays off until it is recalibrated, the switch is seen off, its speed sensor changes or the service restarts). The
/// stop itself is the control state <c>Stopped</c>. <c>null</c> = nothing to
/// report, or a daemon that predates the field.
/// </para>
/// <para>
/// <paramref name="Gone"/> says the fan output went away while the daemon ran (device removed, driver unloaded): a
/// hardware rescan reported it lost and it has not come back since. It stays listed with whatever its reads give (no
/// speed, PWM 0, mode unknown), and its writes fail. <c>true</c> = gone; <c>false</c> = not reported gone (also from a
/// backend that never reports a lost output, as on Windows and macOS); <c>null</c> = a daemon that predates the field.
/// </para>
/// <para>
/// <paramref name="OutputMode"/> is how the header drives the fan right now: the name of a
/// <c>LinFan.Core.Models.FanOutputMode</c> member (by voltage or by PWM). Only Linux reads it, where the driver tells.
/// <c>null</c> = not known, or a daemon that predates the field.
/// </para>
/// </summary>
public sealed record IpcFan(
    string Id, string Name, double? Rpm, int Pwm, string Mode, bool CanControl, bool ManualOverride = false,
    string? ControlState = null, string? ControlCurveId = null, string? ReadOnlyReason = null, string? Tachometer = null,
    string? CalibrationMismatch = null, string? PairedTachometer = null, string? SilentStop = null, bool? Gone = null,
    string? OutputMode = null);
