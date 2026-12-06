// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;

namespace LinFan.App.Controllers;

/// <summary>
/// Why calibrate, identify, couple - and a manual fan test - cannot start right now. One order for every surface
/// (settings, overview, setup assistant): the daemon is unreachable, it runs dry and writes no fan, or it runs a device
/// action already (only one at a time). It refuses each of these, with at most a short busy status for a calibration or
/// coupling, so the GUI must not offer them.
/// </summary>
public static class DeviceActionBlock
{
    /// <summary>A calibration, identification or tach coupling is running (on any fan).</summary>
    public static bool Busy(MonitorSnapshot snapshot) =>
        snapshot.Calibration?.Running == true || snapshot.Identify?.Running == true || snapshot.TachMapping?.Running == true;

    /// <summary>The reason as the actions' tooltip; empty when they can start.</summary>
    /// <param name="problem">Why there is no live data (<see cref="ConnectionProblem.None"/> while connected).</param>
    /// <param name="unsavedPump">
    /// The editor marks a pump the service does not run as one yet (<see cref="CurveEditorController.HasUnsavedPumpMarking"/>):
    /// it does not protect it - a calibration would run it out at PWM 0, an identification or coupling throttle it.
    /// </param>
    public static string Reason(ConnectionProblem problem, bool dryRun, bool busy, bool unsavedPump = false) =>
        problem != ConnectionProblem.None ? Offline(problem)
        : dryRun ? Localizer.Instance["FanSections.BlockedDryRun"]
        : busy ? Localizer.Instance["FanSections.BlockedBusy"]
        : unsavedPump ? Localizer.Instance["FanSections.BlockedPumpUnsaved"]
        : "";

    /// <summary>
    /// Why the actions are locked while there is no live data: the service is out of reach, or this GUI cannot read what
    /// it sends - the second points elsewhere (another version) than "not reachable" would.
    /// </summary>
    public static string Offline(ConnectionProblem problem) => Localizer.Instance[
        problem == ConnectionProblem.UnreadableData ? "FanSections.BlockedUnreadable" : "FanSections.BlockedOffline"];

    /// <summary>
    /// The fan has no speed sensor a calibration could measure with: none of its own (none paired, or its pairing is
    /// coupled to another fan) or one that is not detected right now. The daemon refuses the calibration then, while
    /// identify and coupling - which finds a sensor - still work. Only a daemon that reports its version also reports the
    /// sensor it reads each fan from (both came with 0.5): with an older one this is not known, and nothing is locked.
    /// </summary>
    public static bool LacksSpeedSensor(MonitorSnapshot snapshot, FanReading fan) =>
        snapshot.DaemonVersion is not null
        && (fan.Tachometer is not { } tach || !snapshot.Sensors.Any(s => s.Kind == SensorKind.FanRpm && s.Id == tach));

    /// <summary>
    /// Why a calibration of <paramref name="fan"/> cannot start: <paramref name="shared"/> (<see cref="Reason"/>) first,
    /// then a missing speed sensor; empty when it can.
    /// </summary>
    public static string CalibrateReason(string shared, MonitorSnapshot snapshot, FanReading fan) =>
        shared.Length > 0 ? shared
        : LacksSpeedSensor(snapshot, fan) ? Localizer.Instance["FanSections.BlockedNoTach"]
        : "";
}
