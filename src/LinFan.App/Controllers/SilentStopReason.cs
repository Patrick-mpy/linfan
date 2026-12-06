// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.Controllers;

/// <summary>
/// Why the silent stop (<c>SilentStop.Label</c>) is locked for a fan, in words for the settings and the assistant alike. Only asked after
/// <see cref="SilentStop.IsEligible"/> said no; it asks the Core's own checks (<see cref="SilentStop.CalibratedStart"/>,
/// <see cref="SilentStop.HasStopEvidence"/>) instead of repeating them, and falls back to a general text.
/// </summary>
internal static class SilentStopReason
{
    /// <summary>The note under the switch: the reason, as „not active right now" while the switch is on.</summary>
    /// <param name="fan">The fan's config as the service would judge it (its stored calibration).</param>
    /// <param name="runsAsPump">Marked as a pump here or at the service.</param>
    /// <param name="currentTachometer">The sensor the daemon reads the fan from now; <c>null</c> = none, or not reported.</param>
    /// <param name="serviceRevision">The revision the service measures with (<see cref="MonitorSnapshot.CalibrationRevision"/>).</param>
    public static string Note(FanConfig fan, bool runsAsPump, string? currentTachometer, bool switchedOn, int? serviceRevision)
    {
        string reason = Localizer.Instance[Key(fan, runsAsPump, currentTachometer, serviceRevision)];
        return switchedOn ? Localizer.Instance.Format("SilentStop.Inactive", reason) : reason;
    }

    /// <summary>
    /// The stored calibration predates the way the service measures now (<see cref="FanCalibration.Revision"/> below
    /// <see cref="MonitorSnapshot.CalibrationRevision"/>): a new one records what the silent stop needs. Judged against the
    /// service, never against this GUI's own Core - a newer GUI with an older service would ask for a recalibration that
    /// changes nothing. <c>null</c> (no service, or one that predates revisions) = not outdated. Display only; the rows,
    /// the assistant and the overview's hint all ask here.
    /// </summary>
    public static bool IsOutdated(FanCalibration? calibration, int? serviceRevision) =>
        serviceRevision is { } revision && calibration is { } cal && cal.Revision < revision;

    /// <summary>
    /// Whether a fan asks for a recalibration - the one selection the settings row, the assistant's row, the overview's
    /// hint and its action share: the service drives it (controllable, not left to hardware auto, no pump), it has a speed
    /// sensor to calibrate with, no dry run, and its calibration is <see cref="IsOutdated(FanCalibration?, int?)"/>
    /// against the snapshot's <see cref="MonitorSnapshot.CalibrationRevision"/>.
    /// </summary>
    /// <param name="config">The fan's entry in the service's config; <c>null</c> = none (never calibrated).</param>
    public static bool IsOutdated(MonitorSnapshot snapshot, FanReading fan, FanConfig? config) =>
        IsOutdated(snapshot, fan, config, snapshot.CalibrationRevision);

    /// <inheritdoc cref="IsOutdated(MonitorSnapshot, FanReading, FanConfig?)"/>
    /// <param name="serviceRevision">The service's revision to judge against (the overview's hint passes it explicitly).</param>
    public static bool IsOutdated(MonitorSnapshot snapshot, FanReading fan, FanConfig? config, int? serviceRevision) =>
        !snapshot.DryRun && fan.CanControl && !DeviceActionBlock.LacksSpeedSensor(snapshot, fan)
        && config is not null && !FanControlScope.IsLeftAlone(config) && !config.IsPump
        && IsOutdated(config.Calibration, serviceRevision);

    // No speed first: without one, calibrating fails as well - „calibrate first" would be a dead end.
    private static string Key(FanConfig fan, bool runsAsPump, string? tach, int? serviceRevision) =>
        runsAsPump || fan.IsPump ? "SilentStop.ReasonPump"
        : string.IsNullOrWhiteSpace(tach) ? "SilentStop.ReasonNoSpeed"
        : fan.Calibration is not { } cal ? "SilentStop.ReasonUncalibrated"
        : IsOutdated(cal, serviceRevision) ? "SilentStop.ReasonOutdated"
        : SilentStop.CalibratedStart(cal) is null ? "SilentStop.ReasonNoStart"
        // No evidence: with a service that reports its revision the calibration is current, so the fan did not stand; without
        // one it may simply predate the evidence - then the note claims nothing about the fan.
        : !SilentStop.HasStopEvidence(fan with { StopAtZero = true, IsPump = false })
            ? serviceRevision is null ? "SilentStop.ReasonGeneric" : "SilentStop.ReasonNeverStood"
        : !string.Equals(cal.Tachometer, tach, StringComparison.Ordinal) ? "SilentStop.ReasonOtherSensor"
        : "SilentStop.ReasonGeneric";
}
