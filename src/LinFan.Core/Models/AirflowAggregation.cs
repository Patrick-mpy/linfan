// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Models;

/// <summary>
/// What counts when an airflow role curve has several sensors (<see cref="Services.AirflowTuneService.AggregationFor"/>).
/// Not stored in the config: <see cref="Services.AirflowTuneService.DeriveAggregation"/> reads it back from a profile's role
/// curves.
/// </summary>
public enum AirflowAggregation
{
    /// <summary>The component curves (CPU, GPU) average their sensors, the case curves follow the hottest.</summary>
    Automatic,

    /// <summary>Every role curve follows its hottest sensor - safer, louder.</summary>
    Maximum,
}
