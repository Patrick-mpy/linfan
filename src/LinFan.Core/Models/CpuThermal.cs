// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Models;

/// <summary>
/// The processor as the daemon found it at start: its name and, where it is known for certain, the temperature at which it
/// throttles itself (Tjmax). Only a suggestion for the fail-safe limit (<see cref="Services.FailSafeSuggestion"/>) - nothing
/// on the fan side reads it.
/// </summary>
/// <param name="Name">The processor's name as the platform reports it (<c>/proc/cpuinfo</c>, the Windows registry).</param>
/// <param name="ThrottleTempC">Tjmax in °C; <c>null</c> when it is not known for certain.</param>
public sealed record CpuThermal(string Name, int? ThrottleTempC)
{
    /// <summary>
    /// The throttle points a CPU reports (°C). Below them a value is no Tjmax - it would suggest a limit that trips in
    /// normal work; above, the suggestion is capped anyway.
    /// </summary>
    public const int MinPlausibleThrottleC = 60, MaxPlausibleThrottleC = 125;
}
