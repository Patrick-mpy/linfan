// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Localization;

namespace LinFan.App.Controllers;

/// <summary>
/// How the calibration texts of the settings and the setup assistant name what they measure: fans, pumps or both, one
/// device by its name. A marked pump is never counted as a fan, and „1 of 1 fans" never comes up.
/// </summary>
public static class CalibrationWording
{
    /// <summary>
    /// The key suffix for a set of <paramref name="devices"/> of which <paramref name="pumps"/> are pumps: <c>""</c> fans
    /// only, <c>"Pump"</c> fans and pumps, <c>"Pumps"</c> pumps only.
    /// </summary>
    public static string Mix(int devices, int pumps) => pumps <= 0 ? "" : pumps >= devices ? "Pumps" : "Pump";

    /// <summary>The devices' names in quotes, comma-separated („„CPU“, „Front“").</summary>
    public static string Names(IEnumerable<string> names) =>
        string.Join(", ", names.Select(n => Localizer.Instance.Format("Onboarding.Quoted", n)));

    /// <summary>
    /// The headline of a running sequence: the one device by name, else its position with the noun that fits the run
    /// ("Pump 1 of 2", a mixed run without a noun).
    /// </summary>
    public static string RunningTitle(CalibrationSequence sequence)
    {
        IReadOnlyList<ICalibrationFan> fans = sequence.Fans;
        if (fans.Count == 1)
            return Localizer.Instance.Format("OnboardingCtrl.CalibrationRunningTitleOne", fans[0].DisplayName);
        return Localizer.Instance.Format("OnboardingCtrl.CalibrationRunningTitle" + Mix(fans.Count, fans.Count(f => f.IsPump)),
            sequence.FanIndex, sequence.FanCount);
    }
}
