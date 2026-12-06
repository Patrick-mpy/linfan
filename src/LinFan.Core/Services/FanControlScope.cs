// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;

namespace LinFan.Core.Services;

/// <summary>Whom a fan is left to - the one rule the control loop, the airflow analysis and the GUI share.</summary>
public static class FanControlScope
{
    /// <summary>
    /// The user does not let LinFan control the fan (<see cref="FanConfig.Hidden"/>): no curve drives it, whatever its
    /// profile assigns - the firmware does. Never a pump: its firmware auto may stand it still. The sanitizer clears the
    /// flag on a pump; this holds without it.
    /// </summary>
    public static bool IsLeftAlone(FanConfig fan) => fan.Hidden && !fan.IsPump;
}
