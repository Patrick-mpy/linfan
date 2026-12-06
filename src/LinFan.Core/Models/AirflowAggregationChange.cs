// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Models;

/// <summary>
/// A role curve the profile already has whose sensors would count differently under the chosen
/// <see cref="AirflowAggregation"/>: it has <paramref name="SourceCount"/> sources (always more than one) and changes from
/// <paramref name="Current"/> to <paramref name="Proposed"/> only if the user takes it over.
/// </summary>
public sealed record AirflowAggregationChange(string CurveId, int SourceCount, SensorAggregation Current, SensorAggregation Proposed);
