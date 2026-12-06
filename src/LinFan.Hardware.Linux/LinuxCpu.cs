// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.Hardware.Linux;

/// <summary>
/// The processor and the temperature it throttles at, for the fail-safe suggestion (readable without root). Intel's comes
/// from <c>coretemp</c> (<c>temp*_crit</c> is Tjmax), AMD's from the models known for certain
/// (<see cref="FailSafeSuggestion.AmdThrottleTempC"/>) - <c>k10temp</c> reports none. Read once at start.
/// </summary>
public static class LinuxCpu
{
    private const string CpuInfoPath = "/proc/cpuinfo";
    private const string HwmonRoot = "/sys/class/hwmon";

    /// <summary>The processor; <c>null</c> when <c>/proc/cpuinfo</c> names none. Never throws.</summary>
    public static CpuThermal? Detect() => Detect(CpuInfoPath, HwmonRoot);

    /// <summary>Test seam: reads <paramref name="cpuInfoPath"/> and the hwmon chips under <paramref name="hwmonRoot"/>.</summary>
    internal static CpuThermal? Detect(string cpuInfoPath, string hwmonRoot)
    {
        try
        {
            string? vendor = null, name = null;
            foreach (string line in File.ReadLines(cpuInfoPath))
            {
                int colon = line.IndexOf(':');
                if (colon < 0)
                {
                    if (line.Length == 0 && name is not null)
                        break; // the first processor is enough
                    continue;
                }
                string key = line[..colon].Trim(), value = line[(colon + 1)..].Trim();
                if (key == "vendor_id")
                    vendor = value;
                else if (key == "model name")
                    name = value;
            }
            if (string.IsNullOrWhiteSpace(name))
                return null;
            int? throttle = vendor switch
            {
                "GenuineIntel" => CoretempTjMax(hwmonRoot),
                "AuthenticAMD" => FailSafeSuggestion.AmdThrottleTempC(name),
                _ => null,
            };
            return new CpuThermal(name, throttle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // coretemp gives every core and the package the same crit (Tjmax); the package's is temp1. A value outside a plausible
    // range is no Tjmax.
    private static int? CoretempTjMax(string hwmonRoot)
    {
        if (!Directory.Exists(hwmonRoot))
            return null;
        foreach (string chip in Directory.EnumerateDirectories(hwmonRoot).Order(StringComparer.Ordinal))
        {
            try
            {
                if (File.ReadAllText(Path.Combine(chip, "name")).Trim() != "coretemp")
                    continue;
                string crit = Path.Combine(chip, "temp1_crit");
                if (int.TryParse(File.ReadAllText(crit).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int milli)
                    && milli / 1000 is var c and >= CpuThermal.MinPlausibleThrottleC and <= CpuThermal.MaxPlausibleThrottleC)
                    return c;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return null;
    }
}
