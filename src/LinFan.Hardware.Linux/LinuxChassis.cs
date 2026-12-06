// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using LinFan.Core.Models;

namespace LinFan.Hardware.Linux;

/// <summary>
/// The kind of computer the firmware reports (SMBIOS chassis type, readable without root): the setup assistant's
/// suggestion for the case type. Only a suggestion - it decides nothing about the fans, and whatever cannot be read or
/// is not clear (all-in-one, tablet, docking station …) gives none.
/// </summary>
public static class LinuxChassis
{
    private const string ChassisTypePath = "/sys/class/dmi/id/chassis_type";

    /// <summary>The case type the firmware's chassis type points to; <c>null</c> when unknown or unreadable. Never throws.</summary>
    public static CaseType? Detect() => Detect(ChassisTypePath);

    /// <summary>Test seam: reads the chassis type from <paramref name="path"/>.</summary>
    internal static CaseType? Detect(string path)
    {
        try
        {
            return int.TryParse(File.ReadAllText(path).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int type)
                ? FromSmbios(type)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>SMBIOS 3.x, table 17 (System Enclosure Type), mapped to the case types LinFan draws.</summary>
    internal static CaseType? FromSmbios(int type) => type switch
    {
        3 or 4 or 6 or 7 => CaseType.Tower,              // desktop, low-profile desktop, mini tower, tower
        8 or 9 or 10 or 14 or 31 or 32 => CaseType.Laptop, // portable, laptop, notebook, sub notebook, convertible, detachable
        17 or 23 or 28 => CaseType.Server,               // main server chassis, rack mount, blade
        _ => null,
    };
}
