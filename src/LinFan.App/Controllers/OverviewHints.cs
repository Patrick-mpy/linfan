// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using System.Globalization;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.Controllers;

/// <summary>
/// Builds the overview's hint list from a snapshot - pure, so every rule is covered by plain unit tests. Heaviest
/// first; within a severity in the order of the rules below. What the daemon did (fail-safe, a curve holding its value,
/// a failed write) comes from its own report in the snapshot, not from a guess of the GUI.
/// </summary>
public static class OverviewHints
{
    /// <summary>The key of the hint to recalibrate fans whose calibration is outdated - the one hint the user may hide.</summary>
    public const string CalibrationOutdatedKey = "calibrationOutdated";

    /// <summary>Below this share a stopped fan is normal (many fans only start above it).</summary>
    public const int StandstillMinPercent = 20;

    /// <param name="snapshot">The last connected snapshot.</param>
    /// <param name="problem">
    /// The connection state now. Offline - or with data this GUI cannot read - the list holds only that hint: everything
    /// else would come from the frozen snapshot and could be stale. The dry run only counts while connected.
    /// </param>
    /// <param name="nearLimit">
    /// The sensors that have stayed close to the fail-safe limit for a while (<see cref="NearLimitWatch"/>): their hot
    /// hint is critical, below that it is a notice.
    /// </param>
    /// <param name="unsavedPump">The editor marks a pump the service does not know of yet (see <see cref="DeviceActionBlock.Reason"/>).</param>
    /// <param name="sensorDriverSetup">
    /// The sensor driver card has a load to offer that the user neither hid nor saw give up, or PawnIO to install that the
    /// user did not hide (<see cref="SensorDriverController.NeedsSetup"/>).
    /// </param>
    /// <param name="dismissedCalibrationRevision">
    /// The calibration revision whose „recalibrate" hint the user hid (<see cref="UiSettings.DismissedCalibrationRevision"/>):
    /// it stays hidden until <paramref name="currentCalibrationRevision"/> passes it.
    /// </param>
    /// <param name="currentCalibrationRevision">
    /// The revision the service stamps new calibrations with (<see cref="MonitorSnapshot.CalibrationRevision"/>) - the
    /// service's, not this GUI's: an older service would stamp its own, and the hint would never go. <c>null</c> (a service
    /// that does not report it) = no hint.
    /// </param>
    /// <param name="calibrating">
    /// This GUI runs a calibration of several fans (Settings › Fans): between two fans the service reports none running,
    /// yet the hints to calibrate must not come back for that moment.
    /// </param>
    public static IReadOnlyList<OverviewHint> Build(MonitorSnapshot snapshot, ConnectionProblem problem,
                                                    IReadOnlySet<string>? nearLimit = null, bool unsavedPump = false,
                                                    bool sensorDriverSetup = false, int? dismissedCalibrationRevision = null,
                                                    int? currentCalibrationRevision = null, bool calibrating = false)
    {
        Localizer l = Localizer.Instance;
        if (problem is ConnectionProblem.Unreachable or ConnectionProblem.AccessDenied)
        {
            // Denied, the service runs - the banner says so; only this user may not reach it.
            return new[]
            {
                new OverviewHint("offline", HintSeverity.Critical,
                    l[problem == ConnectionProblem.AccessDenied ? "Overview.HintAccessDenied" : "Overview.HintOffline"]),
            };
        }
        if (problem == ConnectionProblem.UnreadableData)
            return new[] { new OverviewHint("unreadable", HintSeverity.Critical, l["Overview.HintUnreadable"]) };

        var hints = new List<OverviewHint>();
        // A dry run reports the watchdog's verdict but writes nothing: the fans are not on hardware auto because of it.
        // Every state the snapshot can carry is mapped, Blind in a dry run included (today's daemon does not report it
        // there): the GUI shows what the daemon reports instead of relying on its internals.
        string? failSafe = (snapshot.FailSafe, snapshot.DryRun) switch
        {
            (FailSafeState.OverTemperature, false) => l["Overview.HintFailSafeOverTemperature"],
            (FailSafeState.OverTemperature, true) => l["Overview.HintFailSafeOverTemperatureDryRun"],
            (FailSafeState.Blind, false) => l["Overview.HintFailSafeBlind"],
            (FailSafeState.Blind, true) => l["Overview.HintFailSafeBlindDryRun"],
            (FailSafeState.Error, false) => l["Overview.HintFailSafeError"],
            (FailSafeState.Error, true) => l["Overview.HintFailSafeErrorDryRun"],
            (FailSafeState.PumpStopped, false) => l["Overview.HintFailSafePumpStopped"],
            (FailSafeState.PumpStopped, true) => l["Overview.HintFailSafePumpStoppedDryRun"],
            _ => null,
        };
        if (failSafe is not null)
            hints.Add(new OverviewHint("failSafe", HintSeverity.Critical, failSafe));
        if (problem == ConnectionProblem.None && snapshot.DryRun)
            hints.Add(new OverviewHint("dryRun", HintSeverity.Notice, l["Overview.HintDryRun"]));
        // Without it the curves seem to have vanished; the daemon drops it with the first saved change.
        if (snapshot.ConfigProblem is ConfigLoadProblem.NotLoaded)
            hints.Add(new OverviewHint("configProblem", HintSeverity.Notice, l["Overview.HintConfigNotLoaded"]));
        else if (snapshot is { ConfigProblem: ConfigLoadProblem.SetAside, ConfigSetAsidePath: { } path })
            hints.Add(new OverviewHint("configProblem", HintSeverity.Notice, l.Format("Overview.HintConfigSetAside", path)));

        AddHotSensors(hints, snapshot, l, nearLimit);
        foreach (FanReading fan in snapshot.Fans)
        {
            if (FailedHint(fan, l) is { } failed)
                hints.Add(failed);
        }
        // Calibrating starts only while the daemon is reachable, writes, runs no other device action and has every pump the
        // editor marked - the rule of the fan table's button (DeviceActionBlock). Otherwise a hint names the problem without
        // offering it.
        bool canCalibrate = DeviceActionBlock.Reason(problem, snapshot.DryRun, DeviceActionBlock.Busy(snapshot), unsavedPump)
            .Length == 0;
        AddFans(hints, snapshot, l, canCalibrate);
        AddGoneFans(hints, snapshot, l);
        AddLatchedPumps(hints, snapshot, l);
        AddUnwatchedPumps(hints, snapshot, l);
        AddCurves(hints, snapshot, l);
        // The driver line below, while the card has something to set up (or PawnIO to install) and the user has not hidden it.
        bool driverLine = sensorDriverSetup
            && (snapshot.SensorDriver is { Problem: SensorDriverProblem.NotLoaded } || SensorDriverController.IsPawnIoMissing(snapshot.SensorDriver));
        AddHardwareChanges(hints, snapshot, l, driverLine);

        // Unlike missing rights (the dry-run notice says that) a driver lock is invisible otherwise: the fan just reads
        // as not controllable. Hidden fans count too - the lock covers the driver, not one fan.
        if (snapshot.Fans.Any(f => f.ReadOnlyReason == FanReadOnlyReason.DriverLocked))
            hints.Add(new OverviewHint("driverLocked", HintSeverity.Notice, l["Overview.HintDriverLocked"]));

        // Once the setup assistant is done, the card lives only in Settings › Diagnostics - this line leads there, but only
        // while the card has something to set up: no driver loaded, a load or its command on offer, not hidden by the user
        // and not given up (no chip, conflict). A driver the firmware keeps from its chip is only explained there. A driver
        // to install (Windows: PawnIO) leads there too, to the link to its site.
        if (driverLine)
        {
            // Without PawnIO an installed system loses every mainboard fan at once: more than a setup step.
            bool install = SensorDriverController.IsPawnIoMissing(snapshot.SensorDriver);
            hints.Add(new OverviewHint("sensorDriver", install ? HintSeverity.Notice : HintSeverity.Info,
                l[install ? "Overview.HintPawnIo" : "Overview.HintSensorDriver"],
                HintAction.OpenSensorDriver, actionLabel: l["Overview.ActionToSensorDriver"]));
        }

        // While a calibration runs, the hints to calibrate would only repeat what is being done. They come back on their
        // own after a cancel or a failure: the fans still count then. A fan without a speed sensor to measure with does
        // not count: every calibration skips it, so the hint would never go.
        calibrating |= CalibrationRunning(snapshot);
        int uncalibrated = calibrating ? 0 : VisibleFans(snapshot)
            .Count(f => f.Reading.CanControl && f.Config?.Calibration is null
                && !DeviceActionBlock.LacksSpeedSensor(snapshot, f.Reading));
        if (uncalibrated > 0 && !snapshot.DryRun) // a dry run refuses to calibrate
        {
            // Calibrating lives in the fan table's "…" controls, so the action leads there.
            hints.Add(new OverviewHint("uncalibrated", HintSeverity.Info,
                uncalibrated == 1 ? l["Overview.HintUncalibratedOne"] : l.Format("Overview.HintUncalibrated", uncalibrated),
                HintAction.ShowFans, actionLabel: l["Overview.ActionToFans"]));
        }

        // Calibrations from before the current way of measuring: only a new one records what the silent stop needs. Info,
        // like "uncalibrated" - nothing is wrong, the fans run as before. The user may hide it until the next revision.
        if (!calibrating && currentCalibrationRevision is { } current && !(dismissedCalibrationRevision >= current))
        {
            int outdated = OutdatedCalibrations(snapshot, current);
            if (outdated > 0)
            {
                // Settings › Fans recalibrates the outdated fans in one go. Not the assistant: its finish replaces profiles and curves.
                hints.Add(new OverviewHint(CalibrationOutdatedKey, HintSeverity.Info,
                        outdated == 1 ? l["Overview.HintCalibrationOutdatedOne"] : l.Format("Overview.HintCalibrationOutdated", outdated),
                        HintAction.RecalibrateOutdated, actionLabel: l["Overview.ActionRecalibrateOutdated"])
                    .Dismissible());
            }
        }

        // OrderByDescending is stable: equal severities keep the rule order above.
        return hints.OrderByDescending(h => h.Severity).ToList();
    }

    /// <summary>
    /// Brings <paramref name="list"/> in line with <paramref name="fresh"/>: a hint with the same key keeps its instance
    /// and takes the new text, new ones are inserted, gone ones removed - adjusted in place, never cleared. Returns
    /// whether hints were added, removed or moved.
    /// </summary>
    public static bool Sync(ObservableCollection<OverviewHint> list, IReadOnlyList<OverviewHint> fresh)
    {
        var existing = new Dictionary<string, OverviewHint>(StringComparer.Ordinal);
        foreach (OverviewHint hint in list)
            existing.TryAdd(hint.Key, hint);
        List<OverviewHint> target = fresh
            .Select(f => existing.TryGetValue(f.Key, out OverviewHint? kept) ? kept.UpdateFrom(f) : f)
            .ToList();
        if (target.SequenceEqual(list))
            return false;

        FilteredListView.Reorder(list, target);
        return true;
    }

    private static void AddHotSensors(List<OverviewHint> hints, MonitorSnapshot snapshot, Localizer l,
                                      IReadOnlySet<string>? nearLimit)
    {
        foreach (SensorReading s in snapshot.Sensors.Where(s => s.Kind == SensorKind.Temperature))
        {
            SensorConfig? sc = snapshot.Config.Sensors.FirstOrDefault(c => c.SensorId == s.Id);
            bool hidden = sc?.Hidden == true;
            string value = s.Value.ToString("0.0", CultureInfo.InvariantCulture);
            // Same key either way, so the row changes its severity in place. A hidden sensor near the limit is named
            // too - the watchdog reads it - but has no tile to open.
            if (nearLimit?.Contains(s.Id) == true && snapshot.FailSafeTempC is { } limit)
            {
                string text = l.Format("Overview.HintNearLimit", s.Name, value, limit.ToString("0.#", CultureInfo.InvariantCulture));
                hints.Add(hidden
                    ? new OverviewHint($"hot:{s.Id}", HintSeverity.Critical, text)
                    : new OverviewHint($"hot:{s.Id}", HintSeverity.Critical, text,
                        HintAction.ShowTemperatureGroup, SensorGroup.KeyOf(sc?.Group), l["Overview.ActionShow"]));
            }
            else if (!hidden && TemperatureLevels.IsHot(s.Value))
            {
                hints.Add(new OverviewHint($"hot:{s.Id}", HintSeverity.Notice, l.Format("Overview.HintHot", s.Name, value),
                    HintAction.ShowTemperatureGroup, SensorGroup.KeyOf(sc?.Group), l["Overview.ActionShow"]));
            }
        }
    }

    /// <summary>
    /// The overview's hints about one fan's own state, without an action - for the fan's row in the settings: the failed
    /// decision, then the standstill or the calibration finding, under the same rules as in <see cref="Build"/>. Only a
    /// hidden pump differs: the overview leaves it out with its tile, but LinFan still controls it and its row can test
    /// it. Callers pass a connected snapshot only (offline the overview lists none of them either).
    /// </summary>
    public static IReadOnlyList<OverviewHint> FanFindings(MonitorSnapshot snapshot, FanReading fan, FanConfig? fc)
    {
        Localizer l = Localizer.Instance;
        var findings = new List<OverviewHint>(2);
        if (FailedHint(fan, l) is { } failed)
            findings.Add(failed);
        if ((fc is null || !FanControlScope.IsLeftAlone(fc))
            && StateHint(snapshot, fan, fc, DeviceActionRunning(snapshot), canCalibrate: false, l, withActions: false) is { } state)
            findings.Add(state);
        return findings;
    }

    // A failed decision matters for every fan, hidden ones included: nothing controls it as configured.
    private static OverviewHint? FailedHint(FanReading fan, Localizer l) =>
        fan.ControlState == FanControlState.Failed
            ? new OverviewHint($"failed:{fan.Id}", HintSeverity.Critical, l.Format("Overview.HintFailed", fan.Name))
            : null;

    /// <summary>
    /// A calibration runs: the hints to calibrate wait meanwhile. Only a calibration, not identification or coupling: those
    /// are short, and hiding the hints for them would only flicker. The fan's state counts too - the status reports the
    /// end while the run still hands its fan back.
    /// </summary>
    public static bool CalibrationRunning(MonitorSnapshot snapshot) =>
        snapshot.Calibration?.Running == true || snapshot.Fans.Any(f => f.ControlState == FanControlState.Calibrating);

    // Calibration, identification and coupling drive fans down on purpose - a standstill then says nothing.
    private static bool DeviceActionRunning(MonitorSnapshot snapshot) =>
        snapshot.Calibration?.Running == true || snapshot.Identify?.Running == true
        || snapshot.TachMapping?.Running == true
        || snapshot.Fans.Any(f => f.ControlState is FanControlState.Calibrating
            or FanControlState.Identifying or FanControlState.IdentifyThrottled
            or FanControlState.Coupling or FanControlState.CouplingThrottled);

    /// <summary>
    /// The fans whose calibration predates <paramref name="currentRevision"/> and that a new one could replace: controlled
    /// by LinFan, no pump (a pump never stops), with a speed sensor to measure with - none in a dry run, which refuses to
    /// calibrate. From the service's own config, not the editor's rows.
    /// </summary>
    public static int OutdatedCalibrations(MonitorSnapshot snapshot, int currentRevision) =>
        OutdatedCalibrationFanIds(snapshot, currentRevision).Count;

    /// <summary>The ids of <see cref="OutdatedCalibrations"/>' fans - what the notice's action asks to calibrate.</summary>
    public static IReadOnlyList<string> OutdatedCalibrationFanIds(MonitorSnapshot snapshot, int currentRevision) =>
        snapshot.Fans
            .Where(fan => SilentStopReason.IsOutdated(
                snapshot, fan, snapshot.Config.Fans.FirstOrDefault(c => c.FanId == fan.Id), currentRevision))
            .Select(fan => fan.Id)
            .ToList();

    /// <summary>
    /// The standstill, the failed restart or the calibration hint of a fan LinFan can control, <c>null</c> for none.
    /// <paramref name="withActions"/>: the overview's buttons (the settings row has its own).
    /// </summary>
    private static OverviewHint? StateHint(MonitorSnapshot snapshot, FanReading fan, FanConfig? fc, bool deviceActionRunning,
                                           bool canCalibrate, Localizer l, bool withActions = true)
    {
        if (!fan.CanControl)
            return null;

        int percent = PwmScale.ToPercent(fan.Pwm);
        // A silent stop's kick did not start the fan: the daemon gave it full speed and keeps reporting it until what its
        // silent stop depends on changes (a recalibration, the switch, the speed sensor), whoever drives the fan meanwhile. One hint for that cause - critical while its curve drives it and it
        // still stands (not while a device action or a manual value sets a speed of its own), a notice otherwise.
        if (fan.SilentStop == SilentStopPhase.RestartFailed)
        {
            bool stands = fan.Rpm == 0 && !deviceActionRunning
                          && fan.ControlState is FanControlState.Curve or FanControlState.CurveHolding;
            return new OverviewHint($"restartFailed:{fan.Id}", stands ? HintSeverity.Critical : HintSeverity.Notice,
                l.Format("Overview.HintSilentRestartFailed", fan.Name),
                withActions ? HintAction.ShowFans : HintAction.None, actionLabel: withActions ? l["Overview.ActionToFans"] : "");
        }

        bool fanCanCalibrate = canCalibrate && !DeviceActionBlock.LacksSpeedSensor(snapshot, fan);
        // A kick from a silent stop writes well above the start point while the fan still spins up - and the kick tick's
        // snapshot pairs the fresh PWM with the speed read before the write (0): the threshold says nothing then. A stall
        // the daemon reported still counts.
        bool startingFromStop = fan.SilentStop == SilentStopPhase.Starting;
        // Only a tachometer that reads 0 counts (null = no tachometer). Above the calibrated start-up point, if any:
        // below it the fan is not meant to turn - unless the daemon finds it standing where its calibration says it
        // turns, which covers a fan that no longer starts at that very start-up point.
        if (!deviceActionRunning && fan.Rpm == 0
            && ((!startingFromStop && percent > StandstillThreshold(fc)) || StallCounts(fan, fc)))
        {
            return FanHint($"standstill:{fan.Id}", HintSeverity.Critical,
                l.Format(fc?.IsPump == true ? "Overview.HintStandstillPump" : "Overview.HintStandstill", fan.Name, percent),
                fan.Id, fc, fanCanCalibrate, l);
        }
        // A fan a device action drives or throttles shows that action's PWM, not the curve's - "turns little at
        // 31 %" would name a calibration step. A fan no action drives keeps its notice; only its button waits.
        return !DrivenByDeviceAction(snapshot, fan) && MismatchText(fan, fc, fc?.IsPump == true, percent, l) is { } mismatch
            ? FanHint($"calibration:{fan.Id}", HintSeverity.Notice, mismatch, fan.Id, fc, fanCanCalibrate, l)
            : null;
    }

    private static void AddFans(List<OverviewHint> hints, MonitorSnapshot snapshot, Localizer l, bool canCalibrate)
    {
        bool deviceActionRunning = DeviceActionRunning(snapshot);
        foreach ((FanReading fan, FanConfig? fc) in VisibleFans(snapshot))
        {
            if (!fan.CanControl)
                continue;

            if (StateHint(snapshot, fan, fc, deviceActionRunning, canCalibrate, l) is { } state)
                hints.Add(state);

            if (fan.ManualOverride)
            {
                CurveConfig? overridden = FanControlResolver.AssignedCurve(fan.Id, snapshot.Config) is { Enabled: true } c ? c : null;
                hints.Add(new OverviewHint($"manual:{fan.Id}", HintSeverity.Notice,
                    overridden is null
                        ? l.Format("Overview.HintManual", fan.Name)
                        : l.Format("Overview.HintManualOverrides", fan.Name, overridden.Name),
                    HintAction.BackToCurve, fan.Id,
                    overridden is null ? l["Overview.BackToAuto"] : l["Overview.BackToCurve"]));
            }
        }
    }

    /// <summary>
    /// A fan output the hardware no longer reports while the service runs (device removed, driver unloaded): otherwise it
    /// would only read "n/a". Fans LinFan leaves alone are skipped (never a pump). A fan whose control failed already has
    /// its hint for the same cause.
    /// </summary>
    private static void AddGoneFans(List<OverviewHint> hints, MonitorSnapshot snapshot, Localizer l)
    {
        foreach (FanReading fan in snapshot.Fans)
        {
            if (!fan.Gone || fan.ControlState == FanControlState.Failed)
                continue;
            FanConfig? fc = snapshot.Config.Fans.FirstOrDefault(c => c.FanId == fan.Id);
            if (fc is not null && FanControlScope.IsLeftAlone(fc))
                continue;
            // A pump the daemon already latched after it stood still has that notice, with what to do.
            if (snapshot.LatchedPumps?.Contains(fan.Id, StringComparer.Ordinal) == true)
                continue;
            hints.Add(new OverviewHint($"gone:{fan.Id}", HintSeverity.Notice,
                l.Format(fc?.IsPump == true ? "Overview.HintPumpGone" : "Overview.HintFanGone", fan.Name),
                HintAction.ShowFans, fan.Id, l["Overview.ActionToFans"]));
        }
    }

    /// <summary>
    /// One info hint per pump the daemon reports as unwatched (no verified speed sensor): only the 30 % floor protects it.
    /// Leads to the fan's row in the settings, where the sensor is assigned. Hidden fans count - protection does not
    /// depend on visibility.
    /// </summary>
    private static void AddUnwatchedPumps(List<OverviewHint> hints, MonitorSnapshot snapshot, Localizer l)
    {
        foreach (string fanId in (snapshot.UnwatchedPumps ?? []).Distinct(StringComparer.Ordinal))
        {
            hints.Add(new OverviewHint($"pumpUnwatched:{fanId}", HintSeverity.Info,
                l.Format("Overview.HintPumpUnwatched", PumpName(snapshot, fanId)), HintAction.OpenFanSettings, fanId,
                l["Overview.ActionToFan"]));
        }
    }

    /// <summary>
    /// One notice per pump the daemon still holds at full speed after it stood still: the other fans are back on their
    /// curves, the pump stays at 100 % until the user acknowledges the stop or a change is saved. Hidden fans count, as
    /// with the unwatched hint.
    /// </summary>
    private static void AddLatchedPumps(List<OverviewHint> hints, MonitorSnapshot snapshot, Localizer l)
    {
        foreach (string fanId in (snapshot.LatchedPumps ?? []).Distinct(StringComparer.Ordinal))
        {
            hints.Add(new OverviewHint($"pumpLatched:{fanId}", HintSeverity.Notice,
                l.Format(snapshot.DryRun ? "Overview.HintPumpLatchedDryRun" : "Overview.HintPumpLatched", PumpName(snapshot, fanId)),
                HintAction.AcknowledgePumpStop, fanId, l["Overview.ActionAcknowledge"]));
        }
    }

    // The name the live list resolved; the id (shown, so stripped - the target stays as sent) when the fan is not there.
    private static string PumpName(MonitorSnapshot snapshot, string fanId) =>
        snapshot.Fans.FirstOrDefault(f => f.Id == fanId)?.Name is { Length: > 0 } shown ? shown : UntrustedText.Strip(fanId);

    /// <summary>
    /// The daemon's stall finding speaks to the fan's PWM now: at or above the line its calibration check judges from
    /// (<see cref="CalibrationPlausibility.JudgedFrom"/>). Below it - its stop value, a Min of 0 - a fan may stand on
    /// purpose, and a finding latched earlier says nothing about that.
    /// </summary>
    private static bool StallCounts(FanReading fan, FanConfig? fc) =>
        fan.CalibrationMismatch == CalibrationMismatch.Stalls
        && CalibrationPlausibility.JudgedFrom(fc?.Calibration) is { } judgedFrom && fan.Pwm >= judgedFrom;

    /// <summary>
    /// The text of the fan row's calibration warning: the overview's finding about it (<paramref name="findings"/>, from
    /// <see cref="FanFindings"/>) - for a stall at 0 RPM the standstill - or, while that is not shown, what the daemon
    /// found. Empty without a finding.
    /// </summary>
    /// <param name="pump">The fan is a marked pump (the service's marking): the texts call it a pump.</param>
    public static string CalibrationNotice(FanReading fan, IReadOnlyList<OverviewHint> findings, bool pump = false)
    {
        if (fan.CalibrationMismatch is not { } mismatch)
            return "";
        Localizer l = Localizer.Instance;
        string? shown = findings.FirstOrDefault(h => h.Key == $"calibration:{fan.Id}"
            || (mismatch == CalibrationMismatch.Stalls && h.Key == $"standstill:{fan.Id}"))?.Text;
        return shown
            ?? (mismatch == CalibrationMismatch.Stalls
                ? l.Format(pump ? "Overview.HintCalibrationStalledBeforePump" : "Overview.HintCalibrationStalledBefore", fan.Name)
                : MismatchText(fan, fc: null, pump, PwmScale.ToPercent(fan.Pwm), l))
            ?? "";
    }

    /// <summary>The fan is calibrated, identified or coupled right now, or throttled for one of those.</summary>
    public static bool DrivenByDeviceAction(MonitorSnapshot snapshot, FanReading fan) =>
        snapshot.Calibration is { Running: true } c && c.FanId == fan.Id
        || fan.ControlState is FanControlState.Calibrating or FanControlState.Identifying or FanControlState.IdentifyThrottled
            or FanControlState.Coupling or FanControlState.CouplingThrottled;

    /// <summary>
    /// What the daemon's calibration check found, as a notice; <c>null</c> for nothing. A fan that stands although its
    /// calibration says it turns reads 0 and gets the standstill hint instead - unless it still turns a little.
    /// </summary>
    private static string? MismatchText(FanReading fan, FanConfig? fc, bool pump, int percent, Localizer l) => fan.CalibrationMismatch switch
    {
        // "Was the fan replaced?" - a pump's own words.
        CalibrationMismatch.Slower => l.Format(pump ? "Overview.HintCalibrationSlowerPump" : "Overview.HintCalibrationSlower", fan.Name),
        CalibrationMismatch.Faster => l.Format(pump ? "Overview.HintCalibrationFasterPump" : "Overview.HintCalibrationFaster", fan.Name),
        CalibrationMismatch.OutputMode when fan.OutputMode is { } mode =>
            l.Format(mode == FanOutputMode.Dc ? "Overview.HintCalibrationNowDc" : "Overview.HintCalibrationNowPwm", fan.Name),
        CalibrationMismatch.OtherSensor => l.Format("Overview.HintCalibrationOtherSensor", fan.Name),
        CalibrationMismatch.Stalls when fan.Rpm > 0 && StallCounts(fan, fc) => l.Format("Overview.HintCalibrationStalls", fan.Name, percent),
        _ => null,
    };

    /// <summary>A hint about one fan that offers to (re)calibrate it while that can start.</summary>
    private static OverviewHint FanHint(string key, HintSeverity severity, string text, string fanId, FanConfig? fc,
                                        bool canCalibrate, Localizer l) =>
        canCalibrate
            ? new OverviewHint(key, severity, text, HintAction.Calibrate, fanId,
                l[fc?.Calibration is null ? "MainWindow.Calibrate" : "FanAssignRow.Recalibrate"])
            : new OverviewHint(key, severity, text);

    /// <summary>
    /// One hint for all replaced devices and one for all missing ones, both leading to the dialog that resolves them. A
    /// replaced device whose fans keep their old calibration needs a look - their start-up point may not suit the new one.
    /// Kinds this GUI does not know are left out.
    /// </summary>
    /// <param name="driverLine">
    /// The overview names a missing sensor driver, which explains entries of hardware it does not see - their "Review" would
    /// only invite deleting the curves and calibrations of fans that come back with the driver. Once the user hides the
    /// driver card (or a load gave up), the entries are listed again: this line is the only way to the hardware dialog.
    /// </param>
    private static void AddHardwareChanges(List<OverviewHint> hints, MonitorSnapshot snapshot, Localizer l, bool driverLine)
    {
        IReadOnlyList<HardwareChangeReading> changes = snapshot.HardwareChanges ?? [];
        List<HardwareChangeReading> replaced = changes.Where(c => c.Kind == HardwareChangeKind.Replaced).ToList();
        if (replaced.Count > 0)
        {
            bool fans = replaced.Any(c => c.FanIds.Count > 0);
            string text = replaced.Count == 1
                ? l.Format(fans ? "Overview.HintHardwareReplacedFansOne" : "Overview.HintHardwareReplacedOne",
                    HardwareChangeText.DeviceName(replaced[0]))
                : l.Format(fans ? "Overview.HintHardwareReplacedFans" : "Overview.HintHardwareReplaced", replaced.Count);
            hints.Add(new OverviewHint("hardwareReplaced", fans ? HintSeverity.Notice : HintSeverity.Info, text,
                HintAction.ReviewHardware, actionLabel: l["Overview.ActionReview"]));
        }

        int missing = changes.Where(c => c.Kind == HardwareChangeKind.Missing).Sum(c => c.FanIds.Count + c.SensorIds.Count);
        if (missing > 0 && !driverLine)
        {
            hints.Add(new OverviewHint("hardwareMissing", HintSeverity.Info,
                missing == 1 ? l["Overview.HintHardwareMissingOne"] : l.Format("Overview.HintHardwareMissing", missing),
                HintAction.ReviewHardware, actionLabel: l["Overview.ActionReview"]));
        }
    }

    /// <summary>The share above which a reading of 0 RPM means "stopped": 20 %, or the calibrated start-up point if higher.</summary>
    public static int StandstillThreshold(FanConfig? fan) =>
        fan?.Calibration is { } cal ? Math.Max(StandstillMinPercent, PwmScale.ToPercent(cal.StartPwm)) : StandstillMinPercent;

    private static void AddCurves(List<OverviewHint> hints, MonitorSnapshot snapshot, Localizer l)
    {
        // Curves the daemon reported holding: on, but without a readable source - their fans keep the last value.
        HashSet<string> holding = CurvesOf(snapshot, FanControlState.CurveHolding);
        // The same fault where the daemon handed the fans back instead (hardware auto, or full speed: a pump, or a
        // channel that cannot go to auto right now): it names the curve then too, and only an enabled one can lack its
        // source - the fans are safe, but the curve does not control them.
        HashSet<string> handedBack = CurvesOf(snapshot, FanControlState.HardwareAuto, FanControlState.FullSpeed);

        foreach (CurveConfig curve in snapshot.Config.Curves)
        {
            // A fan LinFan leaves to hardware auto is skipped by its curve, on or off.
            int fans = snapshot.Config.Fans.Count(f => f.AssignedCurveId == curve.Id && !FanControlScope.IsLeftAlone(f));
            IReadOnlyList<string> sources = CurveSourceResolver.ResolveSources(curve.SourceSensorId, curve.SourceSensorIds);
            // Some sources without a value, the others reading: a fan the curve hands to the firmware meanwhile (no start
            // point, 0 %) is that case too, not "no readable sensor".
            List<string> missing = MissingSources(snapshot, curve.Id, sources);
            bool partial = missing.Count > 0 && missing.Count < sources.Count;
            if (!curve.Enabled)
            {
                if (fans > 0)
                {
                    hints.Add(new OverviewHint($"curveOff:{curve.Id}", HintSeverity.Info,
                        fans == 1 ? l.Format("Overview.HintCurveOffOne", curve.Name) : l.Format("Overview.HintCurveOff", curve.Name, fans),
                        HintAction.EnableCurve, curve.Id, l["Overview.ActionEnable"]));
                }
                continue;
            }

            if (fans > 0 && sources.Count == 0)
            {
                hints.Add(new OverviewHint($"curveNoSensor:{curve.Id}", HintSeverity.Notice,
                    l.Format("Overview.HintCurveNoSensor", curve.Name),
                    HintAction.OpenCurve, curve.Id, l["Overview.ActionToCurve"]));
            }
            else if (fans > 0 && !partial && holding.Contains(curve.Id))
            {
                hints.Add(new OverviewHint($"curveHolding:{curve.Id}", HintSeverity.Critical,
                    l.Format("Overview.HintCurveUnreadable", curve.Name),
                    HintAction.OpenCurve, curve.Id, l["Overview.ActionToCurve"]));
            }
            else if (fans > 0 && !partial && handedBack.Contains(curve.Id))
            {
                hints.Add(new OverviewHint($"curveHandedBack:{curve.Id}", HintSeverity.Notice,
                    l.Format("Overview.HintCurveUnreadableHandedBack", curve.Name),
                    HintAction.OpenCurve, curve.Id, l["Overview.ActionToCurve"]));
            }
            else if (fans > 0 && partial)
            {
                // The service runs the curve on the rest, more cautiously (ARCHITECTURE §7.3). The snapshot does not
                // say whether a floor or a fan's start point holds it right now, so the text promises no more than that.
                hints.Add(new OverviewHint($"curvePartial:{curve.Id}", HintSeverity.Notice,
                    missing.Count == 1
                        ? l.Format("Overview.HintCurvePartialOne", curve.Name, SensorNames(snapshot, missing).Single())
                        : l.Format("Overview.HintCurvePartial", curve.Name, missing.Count, sources.Count,
                            CalibrationWording.Names(SensorNames(snapshot, missing))),
                    HintAction.OpenCurve, curve.Id, l["Overview.ActionToCurve"]));
            }
            else if (fans == 0 && sources.Count > 0)
            {
                hints.Add(new OverviewHint($"curveNoFan:{curve.Id}", HintSeverity.Info,
                    l.Format("Overview.HintCurveNoFan", curve.Name),
                    HintAction.OpenCurve, curve.Id, l["Overview.ActionToCurve"]));
            }
        }
    }

    /// <summary>
    /// The curve's <paramref name="sources"/> without a value: as the daemon reports them, else (a curve it did not evaluate,
    /// or a daemon that does not report it) those the snapshot has no value for.
    /// </summary>
    private static List<string> MissingSources(MonitorSnapshot snapshot, string curveId, IReadOnlyList<string> sources) =>
        sources.Where(snapshot.CurveInputs?.GetValueOrDefault(curveId) is { } reported
            ? id => reported.MissingSources.Contains(id, StringComparer.Ordinal)
            : id => !Readable(snapshot, id)).ToList();

    // The sensor's shown name; the id (stripped - it is shown) for one the snapshot no longer lists.
    private static IEnumerable<string> SensorNames(MonitorSnapshot snapshot, IEnumerable<string> ids) =>
        ids.Select(id => snapshot.Sensors.FirstOrDefault(s => s.Id == id)?.Name is { Length: > 0 } name ? name : UntrustedText.Strip(id));

    private static bool Readable(MonitorSnapshot snapshot, string id) =>
        snapshot.Sensors.FirstOrDefault(s => s.Id == id) is { } s && !double.IsNaN(s.Value);

    /// <summary>The curves the daemon names for fans in one of <paramref name="states"/>.</summary>
    private static HashSet<string> CurvesOf(MonitorSnapshot snapshot, params FanControlState[] states) =>
        snapshot.Fans
            .Where(f => f.ControlState is { } state && states.Contains(state) && f.ControlCurveId is not null)
            .Select(f => f.ControlCurveId!)
            .ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<(FanReading Reading, FanConfig? Config)> VisibleFans(MonitorSnapshot snapshot)
    {
        foreach (FanReading fan in snapshot.Fans)
        {
            FanConfig? fc = snapshot.Config.Fans.FirstOrDefault(c => c.FanId == fan.Id);
            if (fc?.Hidden != true)
                yield return (fan, fc);
        }
    }
}
