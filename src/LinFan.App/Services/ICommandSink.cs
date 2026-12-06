// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;

namespace LinFan.App.Services;

/// <summary>
/// Steuerbefehle, die die GUI an den Daemon sendet (über IPC). Der <see cref="MainController"/> hängt an
/// dieser Abstraktion statt am konkreten <see cref="IpcLiveMonitor"/> - so bleibt die GUI-seitige
/// Befehlsrichtung testbar (Fake-Sink) und MVC-konform (kein Hardware-/Transport-Detail im Controller).
/// </summary>
public interface ICommandSink
{
    /// <summary>
    /// Sends an edited config; the daemon merges it into its own. <paramref name="baseMinPwm"/> holds each fan's MinPwm as
    /// the daemon reported it last: a sent MinPwm still equal to it counts as untouched, and the daemon keeps its own value
    /// (a calibration may have changed it meanwhile). A fan without an entry has no base - its sent value wins.
    /// </summary>
    Task<bool> SendConfigAsync(AppConfig config, IReadOnlyDictionary<string, byte> baseMinPwm);
    Task SendManualPwmAsync(string fanId, byte pwm);
    Task SendFanAutoAsync(string fanId);
    Task SendStartCalibrationAsync(string fanId);
    Task SendCancelCalibrationAsync();
    Task SendActiveProfileAsync(string profileId);

    /// <summary>Dreht einen Lüfter kurz auf 100 % (andere gedrosselt), um ihn physisch zu identifizieren.</summary>
    Task SendIdentifyAsync(string fanId);

    /// <summary>Startet die automatische Tacho-Kopplung eines Lüfters (antreiben, reagierenden Drehzahl-Sensor zuordnen).</summary>
    Task SendStartTachMappingAsync(string fanId);

    /// <summary>Bricht eine laufende automatische Tacho-Kopplung ab (bzw. quittiert einen Abschluss-Status).</summary>
    Task SendCancelTachMappingAsync();

    /// <summary>Ordnet einem Lüfter fest einen Drehzahl-Sensor zu (<paramref name="sensorId"/> leer/<c>null</c> ⇒ Zuordnung löschen).</summary>
    Task SendSetFanTachometerAsync(string fanId, string? sensorId);

    /// <summary>Schaltet eine Kurve live an/aus (aus ⇒ zugeordnete Lüfter fallen im Daemon auf Hardware-Auto).</summary>
    Task SendSetCurveEnabledAsync(string curveId, bool enabled);

    /// <summary>
    /// Replaces the daemon config <b>wholesale</b> with <paramref name="config"/> (import/restore) - unlike
    /// <see cref="SendConfigAsync"/> (merge) including the calibration sent along. Returns whether the command went out
    /// - not whether the daemon took it (it may refuse it, e.g. past its limits); it answers under
    /// <paramref name="requestId"/> in <see cref="MonitorSnapshot.ConfigResults"/>. A config that cannot be put on the wire
    /// (a damaged backup) throws: that is the file's fault, not the connection's.
    /// </summary>
    Task<bool> SendReplaceConfigAsync(AppConfig config, string requestId);

    /// <summary>
    /// Resets the daemon config to factory state (clears everything; the hardware is discovered afresh). Returns whether the
    /// command went out; the daemon answers under <paramref name="requestId"/> like <see cref="SendReplaceConfigAsync"/>.
    /// </summary>
    Task<bool> SendResetConfigAsync(string requestId);

    /// <summary>
    /// Keeps the entries of a replaced device (<see cref="HardwareChangeReading.Key"/>) for the device behind them now;
    /// <paramref name="resetSensorNames"/> also clears its sensors' own names. Returns whether the command went out - the
    /// daemon answers only by no longer reporting the change.
    /// </summary>
    Task<bool> SendAcceptHardwareAsync(string key, bool resetSensorNames);

    /// <summary>
    /// Removes the entries of a replaced or missing device (<see cref="HardwareChangeReading.Key"/>) and its fans' profile
    /// assignments. Returns whether the command went out; the daemon refuses it while a device action runs on one of the
    /// fans (the change then stays).
    /// </summary>
    Task<bool> SendForgetHardwareAsync(string key);

    /// <summary>
    /// Releases a pump the daemon still holds at full speed after it stood still (<see cref="MonitorSnapshot.LatchedPumps"/>):
    /// it goes back to its curve. The daemon answers only by no longer listing it.
    /// </summary>
    Task SendAcknowledgePumpStopAsync(string fanId);

    /// <summary>
    /// Sets the over-temperature limit in whole °C. Returns whether the command went out; the daemon refuses a value
    /// outside the range it offers and answers only through <see cref="MonitorSnapshot.FailSafeTempC"/>.
    /// </summary>
    Task<bool> SendFailSafeTempAsync(int celsius);

    /// <summary>
    /// Switches the service's debug detail on (for a while, see <see cref="MonitorSnapshot.VerboseLogUntil"/>) or off.
    /// Returns whether the command went out.
    /// </summary>
    Task<bool> SendVerboseLogAsync(bool on);

    /// <summary>
    /// Switches the daemon's plausibility trace on or off (see <see cref="MonitorSnapshot.PlausibilityTrace"/>). Returns
    /// whether the command went out.
    /// </summary>
    Task<bool> SendPlausibilityTraceAsync(bool on);

    /// <summary>
    /// Asks the service for its log file, for the diagnosis ZIP - a service that is older than the request is not
    /// asked. Waits a bounded time and never throws: what went wrong is the <see cref="ServiceLogReading.Outcome"/>.
    /// </summary>
    Task<ServiceLogReading> RequestServiceLogAsync();
}
