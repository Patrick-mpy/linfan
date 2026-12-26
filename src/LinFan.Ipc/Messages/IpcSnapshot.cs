// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Ipc.Messages;

/// <summary>
/// Daemon → GUI: vollständige Momentaufnahme, einmal pro Regel-Tick gepusht. Enthält neben den
/// Live-Werten auch die aktuelle (editierbare) <see cref="Config"/>, damit die GUI den Editor aus
/// der autoritativen Daemon-Konfiguration befüllt, statt selbst die Datei zu lesen.
/// <para>
/// <paramref name="FailSafe"/> is the fail-safe as the watchdog of the last tick sees it: the name of a
/// <c>LinFan.Core.Services.FailSafeState</c> member (<c>None</c> included), <c>null</c> from a daemon that predates
/// it. A name rather than a contract enum for the reason given on <see cref="IpcFan"/>.
/// </para>
/// <para>
/// <paramref name="ConfigProblem"/> says why the daemon runs without the configuration it found at start: the name of a
/// <c>LinFan.Core.Services.ConfigLoadProblem</c> member, <c>null</c> when it loaded fine or a change has been saved (or
/// a reload read the file) since.
/// <paramref name="ConfigSetAsidePath"/> is where an unusable file was moved to.
/// </para>
/// <para>
/// <paramref name="DaemonVersion"/> is the daemon's informational version (<c>X.Y.Z[-pre]+&lt;commit&gt;</c>), <c>null</c>
/// from a daemon that predates it - the GUI shows it when it differs from its own.
/// </para>
/// <para>
/// <paramref name="ConfigRevision"/> numbers the daemon's config within one run; it changes whenever the config does,
/// <c>null</c> from a daemon that predates it. A connection that asked for <see cref="IpcCommand.ConfigOnChange"/> gets
/// <paramref name="Config"/> only with a revision it has not had yet - <see cref="IpcClient"/> puts the last one back in,
/// so its readers always see the config.
/// </para>
/// <para>
/// <paramref name="HardwareChanges"/> lists the devices whose configured entries no longer match the hardware, until the
/// user resolves them; <c>null</c> when there are none or from a daemon that predates it.
/// </para>
/// <para>
/// <paramref name="UnwatchedPumps"/> lists the pump channels without a verified speed sensor (only the PWM floor protects
/// them); <paramref name="LatchedPumps"/> the pumps that stood still and are held at full speed after recovering, until
/// the user acknowledges it (<see cref="IpcCommand.AcknowledgePumpStop"/>) or saves a change that keeps the pump's speed
/// sensor. Both <c>null</c> when empty
/// or from a daemon that predates them.
/// </para>
/// <para>
/// <paramref name="ConfigResults"/> answers the <c>replaceConfig</c>/<c>resetConfig</c> commands that carried an
/// <see cref="IpcCommand.RequestId"/>: the latest few, oldest first, from whichever connection sent them - each GUI picks
/// its own id. An answer stays listed until newer ones push it out, so a reader that skips snapshots still finds it.
/// Unlike the lists above, a daemon that answers always sends the list, empty included: <c>null</c> means the daemon
/// predates the answers, and the GUI has to judge a change by the config it reports instead.
/// </para>
/// <para>
/// <paramref name="FailSafeTempC"/> is the over-temperature limit the daemon runs with (changed through
/// <see cref="IpcCommand.SetFailSafeTemp"/>); <paramref name="ConfigPath"/> is its config file and <paramref name="LogPath"/>
/// its log file, <c>null</c> when it writes none. All three <c>null</c> from a daemon that predates them.
/// </para>
/// <para>
/// <paramref name="Log"/> carries the daemon's log records, oldest first, to a connection that asked for them
/// (<see cref="IpcCommand.LogStream"/>): only those it has not had, an empty list when there are none - <c>null</c> from a
/// daemon that predates it, and for every other connection. Records from the IPC layer (connections, peers, who sent
/// which command) are never among them: those stay in the daemon's own log, which only an administrator reads.
/// <paramref name="VerboseLogUntil"/> is when debug detail ends (<see cref="IpcCommand.SetVerboseLog"/>), <c>null</c>
/// while it is off.
/// </para>
/// <para>
/// <paramref name="SuggestedCaseType"/> is the case type the machine's firmware points to (the name of the Core enum, like
/// <see cref="IpcConfig.CaseType"/>) - the setup assistant's first choice, nothing more. <c>null</c> when the daemon cannot
/// tell, on a platform without it, and from a daemon that predates it.
/// </para>
/// <para>
/// <paramref name="PlausibilityTrace"/> is whether the daemon traces its calibration check to <c>plausibility.log</c>
/// (<see cref="IpcCommand.SetPlausibilityTrace"/>); <c>null</c> from a daemon that predates the switch or has no log
/// folder to write the trace to (it then refuses the command).
/// </para>
/// <para>
/// <paramref name="CpuName"/> is the processor the daemon found at start, <paramref name="CpuThrottleTempC"/> the temperature
/// it throttles itself at where that is known for certain (Intel's from the hardware, a few AMD models by name) - the base of
/// the fail-safe limit the GUI suggests, nothing more. <c>null</c> when unknown and from a daemon that predates them.
/// </para>
/// <para>
/// <paramref name="MaxFailSafeTempC"/> is the highest limit this daemon's <see cref="IpcCommand.SetFailSafeTemp"/>
/// accepts; <c>null</c> from a daemon that predates it, which accepts 100 °C at most.
/// </para>
/// <para>
/// <paramref name="SensorDriver"/> says why the mainboard's own fans and temperatures are missing (Linux: no Super-I/O
/// driver bound; Windows: no usable PawnIO); <c>null</c> when nothing is missing, on macOS and from a daemon that predates
/// it.
/// </para>
/// <para>
/// <paramref name="CalibrationRevision"/> is the revision this daemon stamps a new calibration with
/// (<c>CalibrationService.CurrentRevision</c>): a fan whose stored calibration (<see cref="IpcFanCalibration.Revision"/>)
/// lies below it was measured the old way and should be calibrated again. The GUI compares with this value, never with
/// its own constant - a newer GUI would otherwise ask for a recalibration the older daemon cannot make any better.
/// <c>null</c> from a daemon that predates it: no such hint.
/// </para>
/// <para>
/// <paramref name="ServiceLog"/> answers a <see cref="IpcCommand.ServiceLog"/> request: only in a snapshot for the
/// connection that asked, the first one queued for it once the daemon has read the file - <c>null</c> in every other
/// snapshot and for every other connection. Unlike <paramref name="ConfigResults"/> it is not listed again: the reader
/// of the connection takes it, not the GUI's poll. <paramref name="ServesServiceLog"/> says whether this daemon answers
/// such a request at all; <c>null</c> from one that predates it, which a GUI then does not ask.
/// </para>
/// <para>
/// <paramref name="CurveInputs"/> says what the daemon evaluated each curve at in this tick. A curve that is not listed was
/// not evaluated (off, or something else drives all its fans); <c>null</c> from a daemon that predates it - the GUI then
/// works the input out from the sensor values.
/// </para>
/// </summary>
public sealed record IpcSnapshot(
    DaemonStatus Status,
    bool DryRun,
    double HottestTempC,
    IReadOnlyList<IpcSensor> Sensors,
    IReadOnlyList<IpcFan> Fans,
    IpcConfig? Config = null,
    IpcCalibration? Calibration = null,
    IpcIdentify? Identify = null,
    IpcTachMapping? TachMapping = null,
    string? FailSafe = null,
    string? ConfigProblem = null,
    string? ConfigSetAsidePath = null,
    string? DaemonVersion = null,
    long? ConfigRevision = null,
    IReadOnlyList<IpcHardwareChange>? HardwareChanges = null,
    IReadOnlyList<string>? UnwatchedPumps = null,
    IReadOnlyList<string>? LatchedPumps = null,
    IReadOnlyList<IpcConfigResult>? ConfigResults = null,
    double? FailSafeTempC = null,
    string? ConfigPath = null,
    string? LogPath = null,
    IReadOnlyList<IpcLogRecord>? Log = null,
    DateTimeOffset? VerboseLogUntil = null,
    string? SuggestedCaseType = null,
    bool? PlausibilityTrace = null,
    string? CpuName = null,
    int? CpuThrottleTempC = null,
    int? MaxFailSafeTempC = null,
    IpcSensorDriver? SensorDriver = null,
    int? CalibrationRevision = null,
    IpcServiceLog? ServiceLog = null,
    bool? ServesServiceLog = null,
    IReadOnlyList<IpcCurveInput>? CurveInputs = null);

/// <summary>What the daemon evaluated a curve at (<see cref="IpcSnapshot.CurveInputs"/>).</summary>
/// <param name="CurveId">The curve.</param>
/// <param name="Input">The temperature (°C) in effect: the sources mixed, never below the last full reading while some of
/// them are lost, then smoothed. NaN when no source read.</param>
/// <param name="MissingSources">The ids of the curve's sources without a value.</param>
public sealed record IpcCurveInput(string CurveId, double Input, IReadOnlyList<string> MissingSources);

/// <summary>
/// Why the mainboard's sensor chip is missing (<see cref="IpcSnapshot.SensorDriver"/>).
/// </summary>
/// <param name="Problem">The name of the Core enum <c>SensorDriverProblem</c>: <c>NotLoaded</c> - no Super-I/O driver is
/// loaded, loading one may find the chip; <c>LoadedWithoutChip</c> - <paramref name="Driver"/> is loaded but found none
/// (it87: the firmware claims its registers; the way around it is a risk LinFan only explains); <c>NotInstalled</c> -
/// Windows: <paramref name="Driver"/> (PawnIO) is missing or too old, the user installs it. An unknown name is a newer
/// daemon's: show it as missing, offer nothing.</param>
/// <param name="Driver">The driver loaded without a chip, or the one not installed; <c>null</c> otherwise.</param>
/// <param name="LoadCommand">The command that loads the driver for good, as root (<c>load-driver</c> of this daemon's own
/// executable), one argument per entry - for <c>pkexec</c>, never through a shell. <c>null</c> where none is offered.</param>
public sealed record IpcSensorDriver(string Problem, string? Driver = null, IReadOnlyList<string>? LoadCommand = null);

/// <summary>
/// Zustand einer (laufenden oder abgeschlossenen) Kalibrierung. <c>null</c> im Snapshot = inaktiv.
/// <para>
/// <paramref name="FailReason"/> trägt im Fehlerfall den Grund (statt eines fertigen Strings), damit die
/// App ihn lokalisiert. Bei <see cref="CalibrationFailReason.OverTemperature"/> liefern
/// <paramref name="OverTempC"/>/<paramref name="OverLimitC"/> die Messwerte für die Meldung
/// „&lt;temp&gt; °C ≥ &lt;limit&gt; °C"; sonst sind sie <c>null</c>. Der Prozentwert der Mess-Phase
/// ist aus <paramref name="CurrentPwm"/> ableitbar (pwm·100/255).
/// </para>
/// <para>
/// <paramref name="FailReasonName"/> names the reason as a member name and wins over <paramref name="FailReason"/>;
/// <paramref name="FailReason"/> only carries reasons a GUI up to 0.5.0 knows, a newer one as
/// <see cref="CalibrationFailReason.Unknown"/> (see there). <c>null</c> = a daemon before 0.6.
/// </para>
/// <para>
/// <paramref name="Irregular"/>: a finished run whose speed fell somewhere while the PWM rose - stored, but worth checking
/// (sensor, connection). <c>null</c> from a daemon that does not report it.
/// </para>
/// <para>
/// <paramref name="SearchingStart"/>: the run probes between two ramp steps for the start point. <paramref name="CurrentPwm"/>
/// and <paramref name="CurrentRpm"/> stay on the ramp step that started the fan (the progress keeps rising), while the fan
/// runs out and starts again at other PWMs - a GUI names the search instead of that step. <c>null</c> from a daemon that
/// does not report it.
/// </para>
/// </summary>
public sealed record IpcCalibration(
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
    string? FailReasonName = null,
    bool? Irregular = null,
    bool? SearchingStart = null);

/// <summary>
/// Zustand einer Lüfter-Identifikation (Ziel kurz auf 100 %, andere gedrosselt). <c>null</c> = inaktiv.
/// <see cref="FailReason"/> trägt im Fehlerfall (z. B. Übertemperatur-Abbruch) den Grund; bei
/// <see cref="IdentifyFailReason.OverTemperature"/> liefern <see cref="OverTempC"/>/<see cref="OverLimitC"/>
/// die Messwerte, sonst <c>null</c>.
/// </summary>
public sealed record IpcIdentify(
    string FanId,
    bool Running,
    IdentifyFailReason? FailReason = null,
    double? OverTempC = null,
    double? OverLimitC = null);

/// <summary>
/// Zustand einer automatischen Sensor-Kopplung (Ziel-Lüfter hochtreiben, Rest drosseln, reagierenden
/// Tacho zuordnen). <c>null</c> im Snapshot = inaktiv. <see cref="Phase"/> trägt Verlauf/Ergebnis:
/// <see cref="TachMappingPhase.Matched"/> setzt <see cref="MatchedTachId"/>, <see cref="TachMappingPhase.Failed"/>
/// setzt <see cref="FailReason"/> (bei Übertemperatur zusätzlich <see cref="OverTempC"/>/<see cref="OverLimitC"/>).
/// <see cref="RiseRpm"/> ist der Drehzahl-Anstieg des stärksten Sensors (Diagnose/Anzeige).
/// </summary>
public sealed record IpcTachMapping(
    string FanId,
    TachMappingPhase Phase,
    bool Running,
    string? MatchedTachId = null,
    int RiseRpm = 0,
    TachMappingFailReason? FailReason = null,
    double? OverTempC = null,
    double? OverLimitC = null);
