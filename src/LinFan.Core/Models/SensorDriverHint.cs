// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Models;

/// <summary>
/// Why the mainboard's own fans and temperatures are missing (Linux: no Super-I/O driver bound; Windows: no usable PawnIO)
/// - a diagnosis for the setup assistant and the settings, nothing on the fan side reads it.
/// </summary>
/// <param name="Problem">What is missing.</param>
/// <param name="Driver">The driver that is loaded without finding its chip (<see cref="SensorDriverProblem.LoadedWithoutChip"/>)
/// or that is not installed (<see cref="SensorDriverProblem.NotInstalled"/>); <c>null</c> otherwise.</param>
public sealed record SensorDriverHint(SensorDriverProblem Problem, string? Driver = null);

/// <summary>See <see cref="SensorDriverHint"/>.</summary>
public enum SensorDriverProblem
{
    /// <summary>No Super-I/O driver is loaded: most of them do not load by themselves. Loading one may find the chip.</summary>
    NotLoaded,

    /// <summary>
    /// A Super-I/O driver is loaded but found no chip - typically it87, whose registers the ACPI firmware claims (a resource
    /// conflict). The way around it (<c>ignore_resource_conflict=1</c>) lets both access the chip at once: LinFan never sets
    /// it, it only explains it.
    /// </summary>
    LoadedWithoutChip,

    /// <summary>
    /// Windows: the driver the hardware library reaches the sensor chip and the CPU through (PawnIO) is missing or too old.
    /// LinFan does not install it; the user does, from its own site, and the service sees the chip after its next start.
    /// </summary>
    NotInstalled,
}
