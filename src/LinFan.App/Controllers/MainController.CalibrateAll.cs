// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Controllers;

public partial class MainController
{
    /// <summary>
    /// Shows Settings › Lüfter with the question to calibrate the fans whose calibration is outdated - the action of the
    /// overview's notice (<c>Overview.HintCalibrationOutdated</c>, <see cref="HintAction.RecalibrateOutdated"/>), the same fans it
    /// counts. Only asks: nothing starts before the user confirms, and while calibrating is locked (offline, dry run, a
    /// device action running) the question says why.
    /// </summary>
    public void ShowFansAndCalibrateOutdated()
    {
        OpenSettings();
        Settings.OpenSection(SettingsSection.Fans);
        IReadOnlyList<string> ids = _lastLive?.CalibrationRevision is { } current
            ? OverviewHints.OutdatedCalibrationFanIds(_lastLive, current)
            : [];
        Editor.RequestCalibrate(ids);
    }

    /// <summary>
    /// The calibration toast. Hidden on Settings › Fans while a run started from its bulk bar goes or reports, for a fan
    /// of that run: the run's banner shows the same progress and result, and the toast would cover the bulk bar that
    /// stays at the top while the list scrolls. Anywhere else the toast stays, so the progress is never out of sight.
    /// </summary>
    public bool ShowsCalibrationToast =>
        Calibration is { } status
        && !(IsSettingsOpen && Settings.SelectedSection == SettingsSection.Fans && Editor.ReportsCalibrationOf(status.FanId));
}
