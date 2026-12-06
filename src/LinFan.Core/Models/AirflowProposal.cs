// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Models;

/// <summary>
/// The airflow proposal for one profile (<see cref="LinFan.Core.Services.AirflowTuneService.Propose"/>): per fan the
/// current and the suggested curve, plus all role curves - the profile's own where it has one, templates otherwise. Where the
/// user picked another sensor aggregation, the role curves it would change are listed as aggregation changes.
/// Nothing is written until the GUI takes picked changes over with
/// <see cref="LinFan.Core.Services.AirflowTuneService.ApplyTo"/> or <see cref="LinFan.Core.Services.AirflowTuneService.AsNewProfile"/>.
/// </summary>
public sealed record AirflowProposal
{
    /// <summary>One entry per requested fan, in the requested order - changed or not.</summary>
    public IReadOnlyList<AirflowChange> Changes { get; init; } = [];

    /// <summary>The five role curves in a fixed order (CPU/radiator, GPU, intake, exhaust, default).</summary>
    public IReadOnlyList<AirflowRoleCurve> RoleCurves { get; init; } = [];

    /// <summary>What counts with several sensors: the one asked for, or the one the profile's role curves show.</summary>
    public AirflowAggregation Aggregation { get; init; }

    /// <summary>
    /// The profile's multi-source role curves that count differently under <see cref="Aggregation"/>, in the order of
    /// <see cref="RoleCurves"/> - only when the aggregation asked for differs from the one derived from the profile.
    /// </summary>
    public IReadOnlyList<AirflowAggregationChange> AggregationChanges { get; init; } = [];
}
