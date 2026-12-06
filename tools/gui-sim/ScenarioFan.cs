// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;

namespace LinFan.GuiSim;

/// <summary>
/// A fan output of a scenario: the hardware (PWM channel, speed sensor, how it answers a PWM) and, once set up, the
/// user's settings for it.
/// </summary>
internal sealed record ScenarioFan
{
    public string Id { get; init; } = "";

    /// <summary>The speed sensor; <c>null</c> = an output without one.</summary>
    public string? Tach { get; init; }

    /// <summary>The chip's labels of the output and of its speed sensor.</summary>
    public string Label { get; init; } = "pwm";
    public string TachLabel { get; init; } = "fan";

    public bool Controllable { get; init; } = true;

    /// <summary>Nothing plugged in: the speed sensor reads 0 whatever the PWM.</summary>
    public bool Empty { get; init; }

    /// <summary>The lowest PWM the fan starts at; below it stands.</summary>
    public byte StartPwm { get; init; } = 50;
    public int MinRpm { get; init; } = 400;
    public int MaxRpm { get; init; } = 1500;

    /// <summary>The PWM the firmware runs the fan at while it is on hardware auto.</summary>
    public byte AutoPwm { get; init; } = 102;

    // The user's settings (written into the config when the scenario has finished the setup).
    public string Name { get; init; } = "";
    public FanLocation Location { get; init; }
    public string? Curve { get; init; }
    public byte MinPwm { get; init; }
    public bool Pump { get; init; }
    public bool StopAtZero { get; init; }
}
