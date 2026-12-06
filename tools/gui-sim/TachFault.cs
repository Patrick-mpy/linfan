// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.GuiSim;

/// <summary>What is wrong with a simulated fan's speed sensor.</summary>
internal enum TachFault
{
    None,

    /// <summary>Reads 0 RPM whatever the PWM: the fan unplugged from its header, or stalled.</summary>
    Zero,

    /// <summary>Reads nothing (NaN): the sensor itself is gone.</summary>
    NoReading,
}
