// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Models;

/// <summary>How a fan header sets the speed. The firmware picks it per header (a BIOS setting).</summary>
public enum FanOutputMode
{
    /// <summary>By voltage, for 3-pin fans.</summary>
    Dc = 0,

    /// <summary>By a PWM signal, for 4-pin fans.</summary>
    Pwm = 1,
}
