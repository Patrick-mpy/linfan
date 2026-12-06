// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Models;

/// <summary>Persistierte Konfiguration eines Lüfters: Name, PWM-Grenzen, zugeordnete Kurve, Kalibrierung.</summary>
public sealed record FanConfig
{
    public string FanId { get; init; } = "";
    public string Name { get; init; } = "";

    /// <summary>Untere PWM-Grenze (z. B. Anlaufpunkt), wird beim Anwenden der Kurve respektiert.</summary>
    public byte MinPwm { get; init; }

    public byte MaxPwm { get; init; } = 255;

    /// <summary>Id der zugeordneten Kurve, oder <c>null</c> wenn ungeregelt (Hardware-Auto).</summary>
    public string? AssignedCurveId { get; init; }

    /// <summary>Einbau-Position (für spätere Airflow-Optimierung).</summary>
    public FanLocation Location { get; init; } = FanLocation.Unspecified;

    /// <summary>
    /// LinFan leaves the fan alone (since schema 4, <see cref="FanControlScope.IsLeftAlone"/>). A controllable fan is not
    /// driven by any curve - it is handed back like a fan without one, to the firmware (hardware auto) or, on a channel
    /// without an auto mode, to full speed. It is left out of the overview and the curves, but still moves air and counts
    /// in the airflow analysis (without a proposal). A read-only one is only hidden: it stays out of everything but the
    /// settings' fan list. A pump is never left alone (<see cref="ConfigSanitizer"/> clears the flag): its firmware auto
    /// may stand it still.
    /// </summary>
    public bool Hidden { get; init; }

    /// <summary>
    /// Explizit zugeordneter Drehzahl-Sensor (Sensor-Id), der die Backend-Discovery-Heuristik
    /// <b>überschreibt</b> - gesetzt durch manuelles Zuordnen oder die automatische Sensor-Kopplung.
    /// <c>null</c> = keine Übersteuerung, es gilt der vom Backend gepaarte Tacho (oder keiner).
    /// Daemon-verwaltet: bleibt bei einem GUI-<c>SaveConfig</c>/Merge erhalten.
    /// </summary>
    public string? RpmSource { get; init; }

    /// <summary>
    /// The channel drives a water pump (set by the user - a pump on a mainboard header looks like any fan to the backend).
    /// A pump is never written below <see cref="PumpProtection.MinPwm"/>, is not calibrated with a stop test and trips
    /// the fail-safe when its speed sensor reports a standstill. Independent of any water-cooling switch: the flag alone
    /// decides.
    /// </summary>
    public bool IsPump { get; init; }

    /// <summary>
    /// The user lets a curve value of exactly 0 % stop the fan at its calibrated stop PWM (silent stop) instead of holding
    /// it at its minimum. Only where <see cref="Services.SilentStop.IsEligible"/> allows it - a fan, not a pump, whose
    /// calibration saw it stand still and start again; otherwise the flag is ignored and kept. While it applies, a curve
    /// value above 0 % never drives the fan below its calibrated start point.
    /// </summary>
    public bool StopAtZero { get; init; }

    public FanCalibration? Calibration { get; init; }

    /// <summary>
    /// The device the backend reported behind <see cref="FanId"/> when the entry was set up (or the user last accepted
    /// a replacement), <c>null</c> until it is known. Daemon-owned and never sent over IPC: another fingerprint behind
    /// the same id later means the calibration and limits above may belong to a device that is gone.
    /// </summary>
    public HardwareDevice? Device { get; init; }
}
