// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Services;

/// <summary>What the control loop evaluated a curve at in one tick (<see cref="ControlTick.CurveInputs"/>).</summary>
/// <param name="Value">
/// The temperature (°C) the curve was read at: its sources mixed, never below the last full reading while some of them are
/// lost, then smoothed. <see cref="double.NaN"/> when no source read.
/// </param>
/// <param name="MissingSources">The ids of the curve's sources that read no value.</param>
public sealed record CurveInput(double Value, IReadOnlyList<string> MissingSources)
{
    /// <summary>Some sources read no value while others still do.</summary>
    public bool IsPartialLoss => MissingSources.Count > 0 && !double.IsNaN(Value);
}
