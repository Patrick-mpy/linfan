// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;

namespace LinFan.Core.Abstractions;

/// <summary>
/// Optional capability of a backend that can tell whether a header drives its fan by voltage or by PWM. Read only: the
/// mode belongs to the firmware's setup, and the wrong one can leave a fan standing or stuck at full speed.
/// </summary>
public interface IFanOutputModes
{
    /// <summary>The header's mode right now; <c>null</c> when it is not known. Never throws.</summary>
    FanOutputMode? OutputModeOf(FanId fan);
}
