// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Ipc.Messages;

/// <summary>
/// GUI → Daemon: ein Kommando. <see cref="Command"/> ist die Art:
/// <list type="bullet">
/// <item><c>"reload"</c> - Konfiguration neu einlesen.</item>
/// <item><c>"saveConfig"</c> - mitgeschickte <see cref="Config"/> übernehmen und persistieren.</item>
/// <item><c>"setManualPwm"</c> - Lüfter <see cref="Target"/> auf festen PWM <see cref="Value"/> (0-255).</item>
/// <item><c>"setFanAuto"</c> - Lüfter <see cref="Target"/> zurück auf Kurven-/Auto-Regelung.</item>
/// <item><c>"startCalibration"</c> - Lüfter <see cref="Target"/> kalibrieren.</item>
/// <item><c>"cancelCalibration"</c> - laufende Kalibrierung abbrechen.</item>
/// <item><c>"identify"</c> - Lüfter <see cref="Target"/> kurz auf 100 % drehen, alle anderen drosseln (zum Zuordnen).</item>
/// <item><c>"setFanTachometer"</c> - Lüfter <see cref="Target"/> den Drehzahl-Sensor <see cref="RpmSource"/> fest zuordnen (leer/<c>null</c> ⇒ Zuordnung löschen, zurück auf Backend-Heuristik).</item>
/// <item><c>"startTachMapping"</c> - Lüfter <see cref="Target"/> automatisch mit seinem Drehzahl-Sensor koppeln (antreiben, reagierenden Tacho zuordnen).</item>
/// <item><c>"cancelTachMapping"</c> - laufende automatische Kopplung abbrechen (bzw. Abschluss-Status quittieren).</item>
/// <item><c>"setActiveProfile"</c> - Profil <see cref="Target"/> aktivieren (Zuordnungen übernehmen).</item>
/// <item><c>"setCurveEnabled"</c> - Kurve <see cref="Target"/> an/aus (<see cref="Value"/> 1/0); aus ⇒ zugeordnete Lüfter auf Hardware-Auto.</item>
/// <item><c>"replaceConfig"</c> - mitgeschickte <see cref="Config"/> die bestehende <b>vollständig ersetzen</b> (kein Merge; für Import/Restore inkl. eingehender Kalibrierung).</item>
/// <item><c>"configOnChange"</c> - protocol, answered by the IPC server itself: send this connection the config only
/// when it changed (see <see cref="IpcSnapshot.ConfigRevision"/>). <see cref="IpcClient"/> asks for it on connect and
/// fills the config back in.</item>
/// <item><c>"resetConfig"</c> - factory reset of what the GUI edits: sensors, fans, profiles, curves and calibration are cleared and the hardware is discovered afresh; the daemon-owned over-temperature limit and poll interval stay.</item>
/// <item><c>"acceptHardware"</c> - keep the entries of the replaced device <see cref="Target"/> (an
/// <see cref="IpcHardwareChange.Key"/> of the last snapshot) for the device behind them now; <see cref="Value"/> 1 also
/// clears the own names of its sensors (0 or none: they stay).</item>
/// <item><c>"forgetHardware"</c> - remove the entries of the device <see cref="Target"/> (an
/// <see cref="IpcHardwareChange.Key"/>) and the profile assignments of its fans; refused while a calibration,
/// identification or coupling runs on one of them.</item>
/// <item><c>"acknowledgePumpStop"</c> - the user has seen that the pump <see cref="Target"/> stood still: it leaves the
/// full speed it was held at after recovering (<see cref="IpcSnapshot.LatchedPumps"/>) and goes back to its curve.</item>
/// <item><c>"setFailSafeTemp"</c> - the over-temperature limit becomes <see cref="Value"/> °C; refused outside
/// <see cref="MinFailSafeTempC"/>..<see cref="MaxFailSafeTempC"/> (a value edited into the file by hand may lie wider).</item>
/// <item><c>"logStream"</c> - protocol, answered by the IPC server itself: snapshots for this connection carry the
/// daemon's log records it has not had yet (<see cref="IpcSnapshot.Log"/>); the first one carries the records the daemon
/// still holds.</item>
/// <item><c>"setVerboseLog"</c> - <see cref="Value"/> 1: the log records debug detail as well, for
/// <see cref="VerboseLogMinutes"/> minutes or until the daemon restarts (see <see cref="IpcSnapshot.VerboseLogUntil"/>);
/// 0: back to the normal level. Debug records go only to <c>logStream</c> connections, never to the file or journal.</item>
/// <item><c>"setPlausibilityTrace"</c> - <see cref="Value"/> 1/0: the daemon-owned diagnostic that writes what the
/// calibration check compares to <c>plausibility.log</c> on/off; saved to the config like the over-temperature limit
/// (see <see cref="IpcSnapshot.PlausibilityTrace"/>); refused by a daemon without a log folder. The GUI offers it in
/// development builds only.</item>
/// <item><c>"pauseSnapshots"</c> - protocol, answered by the IPC server itself: this connection gets no snapshots until
/// it sends <c>"resumeSnapshots"</c> (the GUI in the tray). Every new connection starts unpaused. A paused connection
/// does not count as watching the fans: without another one the daemon ends manual control, and its own
/// <c>setManualPwm</c> is dropped. A daemon that predates it logs it as unknown and keeps streaming.</item>
/// <item><c>"resumeSnapshots"</c> - protocol: ends the pause; the daemon's last tick follows at once (the next one if this
/// connection already had it), with the config if it changed and the log records this connection has not had.</item>
/// <item><c>"serviceLog"</c> - protocol, answered by the IPC server itself: the daemon reads its log file (without the
/// IPC layer's records) off its loop and answers under <see cref="RequestId"/> in <see cref="IpcSnapshot.ServiceLog"/>
/// of the next snapshot for this connection only. At most one answer per connection every
/// <see cref="ServiceLogIntervalSeconds"/> seconds - a request sooner is dropped - and a read that recent is sent again
/// instead of reading anew. Only for a daemon that reports <see cref="IpcSnapshot.ServesServiceLog"/>: an older one
/// would log it as unknown and never answer.</item>
/// </list>
/// <para>
/// <see cref="RequestId"/> is an opaque id the sender picks for a <c>replaceConfig</c> or <c>resetConfig</c>; the daemon
/// reports what it made of the command under that id in <see cref="IpcSnapshot.ConfigResults"/>. <c>null</c>: no answer
/// wanted (an older GUI). A <c>serviceLog</c> needs one, of printable ASCII; its answer carries it back
/// (<see cref="IpcServiceLog.RequestId"/>). Other commands ignore it, but like <see cref="Target"/> and
/// <see cref="RpmSource"/> a malformed one (control characters, too long) drops whatever command carries it.
/// </para>
/// </summary>
public sealed record IpcCommand(
    string Command,
    IpcConfig? Config = null,
    string? Target = null,
    int? Value = null,
    string? RpmSource = null,
    string? RequestId = null)
{
    public const string Reload = "reload";
    public const string SaveConfig = "saveConfig";
    public const string SetManualPwm = "setManualPwm";
    public const string SetFanAuto = "setFanAuto";
    public const string StartCalibration = "startCalibration";
    public const string CancelCalibration = "cancelCalibration";
    public const string Identify = "identify";
    public const string SetFanTachometer = "setFanTachometer";
    public const string StartTachMapping = "startTachMapping";
    public const string CancelTachMapping = "cancelTachMapping";
    public const string SetActiveProfile = "setActiveProfile";
    public const string SetCurveEnabled = "setCurveEnabled";

    /// <summary>Config vollständig ersetzen (Import/Restore) - anders als <see cref="SaveConfig"/> kein Merge.</summary>
    public const string ReplaceConfig = "replaceConfig";

    /// <summary>Factory reset of what the GUI edits; the daemon-owned limits stay (see the list above).</summary>
    public const string ResetConfig = "resetConfig";

    /// <summary>Snapshots for this connection carry the config only when it changed (see the list above).</summary>
    public const string ConfigOnChange = "configOnChange";

    /// <summary>Keep a replaced device's entries for the new device (see the list above).</summary>
    public const string AcceptHardware = "acceptHardware";

    /// <summary>Remove a replaced or missing device's entries (see the list above).</summary>
    public const string ForgetHardware = "forgetHardware";

    /// <summary>Release a pump held at full speed after a standstill (see the list above).</summary>
    public const string AcknowledgePumpStop = "acknowledgePumpStop";

    /// <summary>Set the over-temperature limit (see the list above).</summary>
    public const string SetFailSafeTemp = "setFailSafeTemp";

    /// <summary>Lowest limit <see cref="SetFailSafeTemp"/> accepts, in °C.</summary>
    public const int MinFailSafeTempC = 60;

    /// <summary>Highest limit <see cref="SetFailSafeTemp"/> accepts, in °C.</summary>
    public const int MaxFailSafeTempC = 105;
    /// <summary>Snapshots for this connection carry the log records it has not had (see the list above).</summary>
    public const string LogStream = "logStream";
    /// <summary>Switch debug detail in the streamed log on or off (see the list above).</summary>
    public const string SetVerboseLog = "setVerboseLog";
    /// <summary>How long <see cref="SetVerboseLog"/> keeps debug detail on.</summary>
    public const int VerboseLogMinutes = 30;
    /// <summary>Switch the plausibility trace on or off (see the list above).</summary>
    public const string SetPlausibilityTrace = "setPlausibilityTrace";
    /// <summary>Stop the snapshots for this connection (see the list above).</summary>
    public const string PauseSnapshots = "pauseSnapshots";
    /// <summary>Snapshots for this connection again, the last tick at once (see the list above).</summary>
    public const string ResumeSnapshots = "resumeSnapshots";
    /// <summary>Ask for the daemon's log file, answered to this connection alone (see the list above).</summary>
    public const string ServiceLog = "serviceLog";
    /// <summary>
    /// A connection gets at most one <see cref="ServiceLog"/> answer per this many seconds; a GUI uses the last one
    /// again meanwhile.
    /// </summary>
    public const int ServiceLogIntervalSeconds = 10;
}
