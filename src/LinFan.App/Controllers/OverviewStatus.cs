// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Services;

namespace LinFan.App.Controllers;

/// <summary>
/// The status tile: "OK" while nothing needs a look (info hints included), "1 notice"/"N notices" when the heaviest
/// hint is a notice, "Critical" when one is critical. N is <see cref="AttentionCount"/>, the same count the header's
/// badge on the overview tab shows. The second line is the service's state (<see cref="ServiceLine"/>) - the hints
/// themselves stand in the hint strip below the tiles, so the tile does not quote them.
/// </summary>
/// <param name="AttentionCount">The hints that need a look: notices and critical ones, not plain infos.</param>
public sealed record OverviewStatus(OverviewLevel Level, string Headline, string Detail, int AttentionCount = 0)
{
    /// <summary>The tile's accessible name: caption, headline and detail.</summary>
    public string Name => Localizer.Instance.Format("Overview.TileName", Localizer.Instance["Overview.Status"], Headline, Detail);

    /// <param name="hints">Sorted heaviest first (as <see cref="OverviewHints.Build"/> returns them).</param>
    /// <param name="serviceLine">The second line, from <see cref="ServiceLine"/>.</param>
    public static OverviewStatus From(IReadOnlyList<OverviewHint> hints, string serviceLine)
    {
        Localizer l = Localizer.Instance;
        int attention = hints.Count(h => h.Severity >= HintSeverity.Notice);
        HintSeverity heaviest = hints.Count == 0 ? HintSeverity.Info : hints[0].Severity;
        return heaviest switch
        {
            HintSeverity.Critical => new OverviewStatus(OverviewLevel.Critical, l["Overview.StatusCritical"], serviceLine, attention),
            HintSeverity.Notice => new OverviewStatus(OverviewLevel.Notice,
                attention == 1 ? l["Overview.StatusNoticeOne"] : l.Format("Overview.StatusNotices", attention), serviceLine,
                attention),
            _ => new OverviewStatus(OverviewLevel.Ok, l["Overview.StatusOk"], serviceLine),
        };
    }

    /// <summary>
    /// What the service is doing: unreachable (or not readable), in the fail-safe, in a dry run, or running - with curves
    /// in control or without. Offline the connection problem wins - the other flags are then of the frozen snapshot.
    /// </summary>
    /// <param name="failSafe">From the last snapshot; <c>null</c> (a daemon that does not report it) counts as none.</param>
    /// <param name="curvesDrive">The daemon reported at least one fan driven by its curve.</param>
    public static string ServiceLine(ConnectionProblem problem, bool dryRun, FailSafeState? failSafe, bool curvesDrive)
    {
        Localizer l = Localizer.Instance;
        return problem switch
        {
            ConnectionProblem.None when failSafe is { } state && state != FailSafeState.None
                => dryRun ? l["Overview.ServiceFailSafeDryRun"] : l["Overview.ServiceFailSafe"],
            ConnectionProblem.None when dryRun => l["Overview.ServiceDryRun"],
            ConnectionProblem.None => curvesDrive ? l["Overview.ServiceCurves"] : l["Overview.ServiceNoCurve"],
            ConnectionProblem.Connecting => l["MainCtrl.Connecting"],
            ConnectionProblem.AccessDenied => l["Overview.ServiceAccessDenied"],
            ConnectionProblem.UnreadableData => l["Overview.ServiceUnreadable"],
            _ => l["Overview.ServiceUnreachable"],
        };
    }
}
