// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.Services;

/// <summary>
/// Momentaufnahme eines Lüfters für die Anzeige (<paramref name="Rpm"/> ist <c>null</c>, wenn kein
/// Tacho/lesbar). <paramref name="ManualOverride"/> = unter manueller GUI-Steuerung.
/// </summary>
/// <param name="ControlState">Who controlled the fan in the daemon's last tick; <c>null</c> = unknown (a daemon that
/// does not report it, or a state this GUI does not know).</param>
/// <param name="ControlCurveId">The assigned curve the state comes from (see <see cref="FanAction"/>), else <c>null</c>.</param>
/// <param name="ReadOnlyReason">Why a fan that cannot be controlled is read-only; <c>null</c> = controllable or unknown.</param>
/// <param name="Tachometer">The speed sensor <paramref name="Rpm"/> comes from; <c>null</c> = none, or a daemon that does
/// not report it.</param>
/// <param name="CalibrationMismatch">Why the stored calibration does not fit the fan as it runs now; <c>null</c> = it fits,
/// cannot be judged (yet), or a daemon or finding this GUI does not know.</param>
/// <param name="PairedTachometer">The backend's pairing, also when another fan is coupled to it and it does not count
/// (then <paramref name="Tachometer"/> is <c>null</c>); <c>null</c> = none, or a daemon that does not report it.</param>
/// <param name="SilentStop">What the silent stop does to the fan beyond its control state; <c>null</c> = nothing, or a
/// daemon or phase this GUI does not know.</param>
/// <param name="Gone">The fan output went away while the daemon ran and has not come back (device removed, driver
/// unloaded); <c>false</c> also with a daemon that does not report it.</param>
/// <param name="OutputMode">Whether the header drives the fan by voltage or by PWM; <c>null</c> = not known, or a daemon
/// that does not report it.</param>
public sealed record FanReading(
    string Id, string Name, double? Rpm, byte Pwm, bool CanControl, bool ManualOverride = false,
    FanControlState? ControlState = null, string? ControlCurveId = null, FanReadOnlyReason? ReadOnlyReason = null,
    string? Tachometer = null, CalibrationMismatch? CalibrationMismatch = null, string? PairedTachometer = null,
    SilentStopPhase? SilentStop = null, bool Gone = false, FanOutputMode? OutputMode = null);
