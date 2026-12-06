// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.GuiSim;

/// <summary>A temperature sensor of a scenario: what the chip reports and, once set up, what the user named it.</summary>
internal sealed record ScenarioSensor
{
    public string Id { get; init; } = "";

    /// <summary>The chip's own label (what the backend reports).</summary>
    public string Label { get; init; } = "";

    /// <summary>The user's name in the config; empty = the label.</summary>
    public string Name { get; init; } = "";

    public string? Group { get; init; }

    public double Value { get; init; } = 40;
}
