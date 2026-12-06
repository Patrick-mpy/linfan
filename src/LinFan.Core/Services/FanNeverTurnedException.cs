// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Services;

/// <summary>
/// A calibration whose fan did not turn at any step, full speed included: it is unplugged, dead or blocked, or its speed
/// sensor reads another header. Stored, such a series would replace a good calibration with one the plausibility check
/// cannot compare with - and a fan that stands would no longer be reported as standing.
/// </summary>
public sealed class FanNeverTurnedException : Exception
{
    public FanNeverTurnedException(string message) : base(message) { }
}
