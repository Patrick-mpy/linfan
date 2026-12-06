// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Localization;
using LinFan.Core.Models;

namespace LinFan.App.Controllers;

/// <summary>
/// The choice „Bei mehreren Sensoren zählt" of Settings › Airflow and the setup assistant: <see cref="AirflowAggregation"/>
/// with its localized text. The instances are fixed, so the switch keeps its items (see the AlwaysSelected rule).
/// </summary>
public sealed record AirflowAggregationOption(AirflowAggregation Value, string Key)
{
    public static readonly IReadOnlyList<AirflowAggregationOption> All = new[]
    {
        new AirflowAggregationOption(AirflowAggregation.Automatic, "AirflowAggregation.Automatic"),
        new AirflowAggregationOption(AirflowAggregation.Maximum, "AirflowAggregation.Maximum"),
    };

    public string Display => Localizer.Instance[Key];

    /// <summary>Tooltip of the option: what it does.</summary>
    public string Hint => Localizer.Instance[Key + "Hint"];

    /// <summary>Short note next to the switch while the option is selected.</summary>
    public string Summary => Localizer.Instance[Key + "Summary"];

    public static AirflowAggregationOption For(AirflowAggregation value) =>
        All.FirstOrDefault(o => o.Value == value) ?? All[0];

    public override string ToString() => Display;
}
