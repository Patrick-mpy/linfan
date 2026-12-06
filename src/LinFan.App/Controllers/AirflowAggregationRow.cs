// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using LinFan.Core.Models;

namespace LinFan.App.Controllers;

/// <summary>
/// One row of the airflow proposal that changes how a role curve the target profile has counts its sensors („CPU /
/// Radiator · 2 Sensoren: Mittelwert → Maximum"). It only appears after the user picked another aggregation than the
/// profile shows; <see cref="Apply"/> is the user's tick like on <see cref="AirflowChangeRow"/>.
/// </summary>
public sealed partial class AirflowAggregationRow : ObservableObject
{
    public AirflowAggregationRow(AirflowAggregationChange change, string title, string curveName, bool apply)
    {
        Change = change;
        Title = title;
        CurveName = curveName;
        _apply = apply;
    }

    public AirflowAggregationChange Change { get; }

    /// <summary>The role and its sensor count („CPU / Radiator · 2 Sensoren").</summary>
    public string Title { get; }

    public string CurveName { get; }

    public string FromText => AggregationOption.For(Change.Current).Display;

    public string ToText => AggregationOption.For(Change.Proposed).Display;

    [ObservableProperty] private bool _apply;

    /// <summary>The change the tick stands for, for screen readers.</summary>
    public string AutomationName => $"{Title}: {FromText} → {ToText}";
}
