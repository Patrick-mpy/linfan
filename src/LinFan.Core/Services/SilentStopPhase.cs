// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Services;

/// <summary>
/// What the silent stop (<see cref="SilentStop"/>) does to a fan beyond its control state, reported per tick
/// (<see cref="ControlTick.SilentStop"/>). The stop itself is a control state of its own,
/// <see cref="FanControlState.Stopped"/>.
/// </summary>
public enum SilentStopPhase
{
    /// <summary>
    /// The fan is kicked to start it from a stop or from a state the loop does not know (<see cref="SilentStop.KickPwm"/>,
    /// possibly above its maximum PWM), until it shows a turning speed; then its curve takes over. A fan that may still
    /// stand after a failed restart is kicked at full speed, and that kick too is starting until its own check fails.
    /// </summary>
    Starting,

    /// <summary>
    /// A kick did not start the fan: it got full speed until it turns, and the silent stop is off for it until it is
    /// recalibrated, the switch is seen off, or its speed sensor changes - an ordinary save keeps it off; the state lives
    /// in memory only, so a restart of the service tries the fan again.
    /// </summary>
    RestartFailed,
}
