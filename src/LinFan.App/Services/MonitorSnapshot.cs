// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.Services;

/// <summary>
/// Vollständige Momentaufnahme zu einem Zeitpunkt: Live-Werte (Sensoren/Lüfter) plus die aktuelle,
/// vom Daemon stammende <see cref="Config"/> (Kurven/Zuordnungen) zum Befüllen des Editors.
/// </summary>
/// <param name="DryRun">The daemon computes curves but writes no PWM (it runs without the rights to).</param>
/// <param name="ConnectionProblem">The reason the monitor reported. Read <see cref="Problem"/> instead, which stays
/// consistent with <paramref name="Connected"/>.</param>
/// <param name="FailSafe">The fail-safe as the daemon's watchdog saw it in the last tick; <c>null</c> = unknown (not
/// connected, a daemon that does not report it, or a state this GUI does not know).</param>
/// <param name="ConfigProblem">Why the daemon runs without the configuration it found at start; <c>null</c> = none (or
/// unknown).</param>
/// <param name="ConfigSetAsidePath">Where the daemon moved an unusable configuration file.</param>
/// <param name="DaemonVersion">The daemon's informational version; <c>null</c> = not connected, or a daemon that does
/// not report it (older than this GUI). With <see cref="Services.ConnectionProblem.UnreadableData"/> it is what the service
/// sent along with the data this GUI could not read.</param>
/// <param name="HardwareChanges">The devices whose configured entries no longer match the hardware, until the user
/// resolves them; <c>null</c> = none (or a daemon that does not report them).</param>
/// <param name="UnwatchedPumps">Ids of the fans marked as pumps that have no verified speed sensor, so nothing but the
/// floor protects them; <c>null</c> = none (or a daemon that does not report them).</param>
/// <param name="LatchedPumps">Ids of the pumps that stood still and are still held at full speed after turning again,
/// until the user acknowledges it or a change is saved; <c>null</c> = none (or a daemon that does not report them).</param>
/// <param name="ConfigResults">The daemon's answers to the latest imports and resets sent with a request id, from any GUI;
/// <c>null</c> = a daemon that does not answer them (empty when it does but has nothing to report).</param>
/// <param name="FailSafeTempC">The over-temperature limit the daemon runs with; <c>null</c> = not connected or a daemon
/// that does not report it (and cannot change it).</param>
/// <param name="ServiceConfigPath">The daemon's config file; <c>null</c> = unknown.</param>
/// <param name="ServiceLogPath">The daemon's log file; <c>null</c> = it writes none, or unknown.</param>
/// <param name="ServiceLogStreams">Whether the daemon sends its log for the live view (one that predates it does not).</param>
/// <param name="VerboseLogUntil">When the daemon's debug detail ends; <c>null</c> = off.</param>
/// <param name="SuggestedCaseType">
/// The case type the machine's firmware points to - the setup assistant's first choice; <c>null</c> = not known.
/// </param>
/// <param name="PlausibilityTrace">
/// Whether the daemon traces its calibration check; <c>null</c> = not connected or a daemon without the switch.
/// </param>
/// <param name="Cpu">
/// The processor the daemon found and the temperature it throttles at where known - the base of the suggested fail-safe
/// limit; <c>null</c> = not known (or a daemon that predates it).
/// </param>
/// <param name="FailSafeMaxC">The highest limit the daemon accepts; <c>null</c> = a daemon that predates the report.</param>
/// <param name="SensorDriver">Why the mainboard's own fans and temperatures are missing; <c>null</c> = nothing missing (or
/// not connected, another platform, a daemon that predates the report).</param>
/// <param name="CalibrationRevision">The revision the service stamps new calibrations with; <c>null</c> = a service that
/// does not report it (not mapped from the IPC snapshot yet).</param>
/// <param name="Connection">Counts the connections to the service: a command sent on an earlier one may never have arrived,
/// even if no snapshot ever said "not connected".</param>
/// <param name="CurveInputs">What the service evaluated each curve at, by curve id. A curve that is not in it was not
/// evaluated in that tick; <c>null</c> = a service that does not report it.</param>
public sealed record MonitorSnapshot(
    string Status,
    IReadOnlyList<SensorReading> Sensors,
    IReadOnlyList<FanReading> Fans,
    AppConfig Config,
    bool Connected = false,
    CalibrationStatus? Calibration = null,
    IdentifyStatus? Identify = null,
    TachMappingStatus? TachMapping = null,
    bool DryRun = false,
    ConnectionProblem ConnectionProblem = ConnectionProblem.None,
    FailSafeState? FailSafe = null,
    ConfigLoadProblem? ConfigProblem = null,
    string? ConfigSetAsidePath = null,
    string? DaemonVersion = null,
    IReadOnlyList<HardwareChangeReading>? HardwareChanges = null,
    IReadOnlyList<string>? UnwatchedPumps = null,
    IReadOnlyList<string>? LatchedPumps = null,
    IReadOnlyList<ConfigResultReading>? ConfigResults = null,
    double? FailSafeTempC = null,
    string? ServiceConfigPath = null,
    string? ServiceLogPath = null,
    bool ServiceLogStreams = false,
    DateTimeOffset? VerboseLogUntil = null,
    CaseType? SuggestedCaseType = null,
    bool? PlausibilityTrace = null,
    CpuThermal? Cpu = null,
    double? FailSafeMaxC = null,
    SensorDriverReading? SensorDriver = null,
    int? CalibrationRevision = null,
    int Connection = 0,
    IReadOnlyDictionary<string, CurveInput>? CurveInputs = null)
{
    /// <summary>
    /// Why there is no live data, and what consumers read: <see cref="Services.ConnectionProblem.None"/> exactly while
    /// <see cref="Connected"/>; a snapshot that is not connected but names no reason counts as unreachable.
    /// </summary>
    public ConnectionProblem Problem => Connected
        ? Services.ConnectionProblem.None
        : ConnectionProblem == Services.ConnectionProblem.None ? Services.ConnectionProblem.Unreachable : ConnectionProblem;

    public static MonitorSnapshot Unavailable(string status, ConnectionProblem problem) =>
        new(status, Array.Empty<SensorReading>(), Array.Empty<FanReading>(), AppConfig.Empty, ConnectionProblem: problem);
}
