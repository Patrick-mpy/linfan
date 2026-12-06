// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Ipc.Messages;

/// <summary>
/// Ursache, warum eine Kalibrierung abbrach/fehlschlug (für eine lokalisierbare GUI-Meldung).
/// Codifiziert die früher als <c>Error</c>-String transportierten Exception-Meldungen.
/// <para>
/// A GUI up to 0.5.0 knows the members up to <see cref="Unknown"/> only, and a member it does not know makes the whole
/// snapshot unreadable for it. So members are only appended after <see cref="Unknown"/>, and such a member travels by
/// name in <see cref="IpcCalibration.FailReasonName"/> while <see cref="IpcCalibration.FailReason"/> carries
/// <see cref="Unknown"/>.
/// </para>
/// </summary>
public enum CalibrationFailReason
{
    /// <summary>Nutzer-/Shutdown-Abbruch (OperationCanceledException). Früher: „Abgebrochen".</summary>
    Canceled,

    /// <summary>
    /// Watchdog-Abbruch wegen Übertemperatur (OverTemperatureException). Die Messwerte stehen in
    /// <see cref="IpcCalibration.OverTempC"/>/<see cref="IpcCalibration.OverLimitC"/>, damit die App
    /// „&lt;temp&gt; °C ≥ &lt;limit&gt; °C" selbst lokalisiert.
    /// </summary>
    OverTemperature,

    /// <summary>
    /// Lüfter ist nicht steuerbar (NotSupportedException, „nicht steuerbar (Root nötig)"). Einer von
    /// zwei NotSupportedException-Fällen - vom <see cref="NoTacho"/>-Fall nur über die Meldung trennbar
    /// (siehe Handoff: Producer muss die beiden NotSupportedException-Quellen unterscheiden).
    /// </summary>
    NotControllable,

    /// <summary>
    /// Kein Tachosignal - Drehzahl nicht messbar (NotSupportedException, „kein Tachosignal …"). Zweiter
    /// NotSupportedException-Fall, siehe <see cref="NotControllable"/>.
    /// </summary>
    NoTacho,

    /// <summary>
    /// Keine lesbare Temperatur während der Rampe → kein Watchdog möglich (InvalidOperationException).
    /// Früher: „Keine lesbare Temperatur während der Kalibrierung …".
    /// </summary>
    NoTemperatureReading,

    /// <summary>Sonstiger, nicht klassifizierter Fehler (generische Exception). Früher: <c>ex.Message</c>.</summary>
    Unknown,

    /// <summary>
    /// A device action (identification, coupling, or the previous calibration) was still running or winding down, so
    /// this request was refused. Reported instead of staying silent: the GUI would otherwise wait out its timeout and
    /// write the fan off as failed. Only by name on the wire (see the type).
    /// </summary>
    Busy,

    /// <summary>
    /// The speed sensor turned but did not follow the ramp - another fan's sensor, or a channel that does not drive this
    /// fan; the result was discarded. Only by name on the wire (see the type).
    /// </summary>
    NoSpeedResponse,

    /// <summary>
    /// The fan turned at no step of the ramp, full speed included - unplugged, blocked, or the wrong speed sensor; the
    /// result was discarded and the stored calibration kept. Only by name on the wire (see the type).
    /// </summary>
    NeverTurned,
}
