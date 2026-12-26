// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;

namespace LinFan.Daemon;

/// <summary>
/// Baut aus dem aktuellen Hardware-Zustand eine <see cref="IpcSnapshot"/> für den IPC-Broadcast. Who controls each
/// fan and the fail-safe state come from the <paramref name="tick"/> just run (<see cref="ControlTick.ControlOf"/>), and
/// so do the values of the sensors it read (<see cref="ControlTick.Readings"/>) - only the others are read here.
/// The loop passes the config already mapped (<paramref name="ipcConfig"/>) with its revision and indexed
/// (<see cref="SnapshotConfigIndex"/>), so an unchanged config is not mapped or indexed again every tick.
/// <paramref name="goneFans"/> are the fan outputs a hardware rescan reported lost and not back since (<see cref="IpcFan.Gone"/>).
/// </summary>
internal static class SnapshotBuilder
{
    public static IpcSnapshot Build(
        ISensorBackend sensors, IFanController fans, DaemonStatus status, bool dryRun, ControlTick tick,
        SnapshotConfigIndex config, IpcConfig ipcConfig, long configRevision, IReadOnlySet<string> manualFans,
        IpcCalibration? calibration, IpcIdentify? identify = null, IpcTachMapping? tachMapping = null,
        ConfigLoadProblem? configProblem = null, string? configSetAsidePath = null,
        IReadOnlyList<IpcHardwareChange>? hardwareChanges = null, IReadOnlyList<IpcConfigResult>? configResults = null,
        string? configPath = null, string? logPath = null, CaseType? suggestedCaseType = null, CpuThermal? cpu = null,
        IpcSensorDriver? sensorDriver = null, IReadOnlySet<string>? goneFans = null)
    {
        var readings = sensors.DiscoverSensors()
            .Select(s => (Descriptor: s,
                Value: tick.Readings.TryGetValue(s.Id.Value, out double read) ? read : sensors.ReadValue(s.Id)))
            .ToList();

        var sensorDtos = readings
            .Select(r => new IpcSensor(r.Descriptor.Id.Value, config.SensorName(r.Descriptor.Id.Value, r.Descriptor.Name),
                r.Descriptor.Kind.ToString(), r.Descriptor.Unit, r.Value, r.Descriptor.Name))
            .ToList();

        Dictionary<string, double> rpmById = readings
            .Where(r => r.Descriptor.Kind == SensorKind.FanRpm)
            .ToDictionary(r => r.Descriptor.Id.Value, r => r.Value);

        var outputModes = sensors as IFanOutputModes; // the raw backend; the fan side is wrapped (guard, synchronizer)
        var fanDtos = fans.DiscoverFans().Select(f =>
        {
            SensorId? tach = config.Tachometers.Of(f);
            double? rpm = null;
            if (tach is { } t && rpmById.TryGetValue(t.Value, out double value) && !double.IsNaN(value))
                rpm = value;
            (FanControlState control, string? controlCurveId) = tick.ControlOf(f.Id.Value, f.CanControl);
            (int pwm, string mode) = ReadPwmAndMode(fans, f.Id);
            return new IpcFan(f.Id.Value, config.FanName(f.Id.Value, f.Name), rpm,
                pwm, mode, f.CanControl,
                ManualOverride: manualFans.Contains(f.Id.Value),
                ControlState: control.ToString(), ControlCurveId: controlCurveId,
                ReadOnlyReason: f.CanControl ? null : f.ReadOnlyReason?.ToString(), Tachometer: tach?.Value,
                PairedTachometer: f.Tachometer?.Value,
                SilentStop: tick.SilentStop.TryGetValue(f.Id.Value, out SilentStopPhase phase) ? phase.ToString() : null,
                Gone: goneFans?.Contains(f.Id.Value) == true,
                OutputMode: outputModes?.OutputModeOf(f.Id)?.ToString());
        }).ToList();

        return new IpcSnapshot(
            status, dryRun, tick.HottestTempC, sensorDtos, fanDtos, ipcConfig, calibration,
            identify, tachMapping, FailSafe: tick.FailSafe.ToString(), ConfigProblem: configProblem?.ToString(),
            ConfigSetAsidePath: configSetAsidePath, DaemonVersion: BuildVersion.Current, ConfigRevision: configRevision,
            HardwareChanges: hardwareChanges,
            UnwatchedPumps: tick.UnwatchedPumps is { Count: > 0 } unwatched ? unwatched : null,
            LatchedPumps: tick.LatchedPumps is { Count: > 0 } latched ? latched : null,
            ConfigResults: configResults,
            FailSafeTempC: config.Config.FailSafeTempC, ConfigPath: configPath, LogPath: logPath,
            SuggestedCaseType: suggestedCaseType?.ToString(), CpuName: cpu?.Name, CpuThrottleTempC: cpu?.ThrottleTempC,
            MaxFailSafeTempC: IpcCommand.MaxFailSafeTempC, SensorDriver: sensorDriver,
            CalibrationRevision: CalibrationService.CurrentRevision,
            CurveInputs: tick.CurveInputs
                .Select(c => new IpcCurveInput(c.Key, c.Value.Value, c.Value.MissingSources))
                .ToList());
    }

    /// <summary>
    /// Runs the calibration check over what <paramref name="snapshot"/> read - its fans' read-back PWM and mode, speed and
    /// speed sensor - and who controlled each fan (<see cref="IpcFan.ControlState"/>, from the tick that built it), and
    /// names each finding in the fan's <see cref="IpcFan.CalibrationMismatch"/>. Reads no hardware of its own. Returns
    /// <paramref name="snapshot"/> itself when there is no finding.
    /// </summary>
    public static IpcSnapshot WithCalibrationMismatches(
        IpcSnapshot snapshot, CalibrationPlausibility plausibility, ControlTick tick, SnapshotConfigIndex config, bool dryRun)
    {
        List<FanObservation> observed = snapshot.Fans
            .Select(f => new FanObservation(
                f.Id, Enum.Parse<FanControlState>(f.ControlState!), f.Pwm, ModeKnown: f.Mode != UnknownMode, f.Rpm,
                f.Tachometer, config.CalibrationOf(f.Id),
                f.OutputMode is { } mode ? Enum.Parse<FanOutputMode>(mode) : null))
            .ToList();
        IReadOnlyDictionary<string, CalibrationMismatch> found =
            plausibility.Check(observed, dryRun, failSafe: tick.FailSafe != FailSafeState.None);
        if (found.Count == 0)
            return snapshot;

        return snapshot with
        {
            Fans = snapshot.Fans
                .Select(f => found.TryGetValue(f.Id, out CalibrationMismatch m) ? f with { CalibrationMismatch = m.ToString() } : f)
                .ToList(),
        };
    }

    /// <summary>A hardware change as the snapshot carries it: the kind by name, each device as name and fingerprint.</summary>
    public static IpcHardwareChange ToIpc(HardwareChange change) => new(
        change.Key, change.Kind.ToString(), change.Old?.Name, change.Old?.Fingerprint, change.New?.Name,
        change.New?.Fingerprint, change.FanIds, change.SensorIds);

    /// <summary>
    /// The fan's current PWM and mode, or 0 and <see cref="UnknownMode"/> if they cannot be read right now - the
    /// fan controller gives up after a bounded wait while a write is wedged, and a backend throws for a mode it cannot
    /// read. One such fan must not cost every client the whole snapshot; who controls the fan comes from the tick
    /// either way.
    /// </summary>
    private static (int Pwm, string Mode) ReadPwmAndMode(IFanController fans, FanId id)
    {
        int pwm;
        try
        {
            pwm = fans.GetPwm(id);
        }
        catch (TimeoutException)
        {
            return (0, UnknownMode);
        }

        try
        {
            return (pwm, fans.GetMode(id).ToString());
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            return (pwm, UnknownMode);
        }
    }

    internal const string UnknownMode = "Unknown";
}
