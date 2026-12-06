// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Services;

/// <summary>
/// A calibration whose speed sensor turned but did not follow the ramp: the sensor belongs to another fan, or the
/// channel does not drive this one (a 3-pin fan on a header in PWM mode runs at full speed whatever it is given). Stored,
/// such a series would claim a start point at the lowest PWM and a curve the fan does not have.
/// </summary>
public sealed class NoSpeedResponseException : Exception
{
    public NoSpeedResponseException(string message) : base(message) { }
}
