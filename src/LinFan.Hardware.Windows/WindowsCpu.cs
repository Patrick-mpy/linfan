// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.Versioning;
using LinFan.Core.Models;
using LinFan.Core.Services;
using Microsoft.Win32;

namespace LinFan.Hardware.Windows;

/// <summary>
/// The processor and the temperature it throttles at, for the fail-safe suggestion. The name comes from the registry;
/// Tjmax only for the AMD models known for certain (<see cref="FailSafeSuggestion.AmdThrottleTempC"/>) - Intel's sits in
/// an MSR only LHM reads, so an Intel CPU gets the default here. Read once at start.
/// </summary>
public static class WindowsCpu
{
    private const string ProcessorKey = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";

    /// <summary>The processor; <c>null</c> when the registry names none. Never throws.</summary>
    [SupportedOSPlatform("windows")]
    public static CpuThermal? Detect()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(ProcessorKey);
            string? name = (key?.GetValue("ProcessorNameString") as string)?.Trim();
            string? vendor = key?.GetValue("VendorIdentifier") as string;
            return From(name, vendor);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>Test seam: the processor named <paramref name="name"/> by <paramref name="vendor"/>.</summary>
    internal static CpuThermal? From(string? name, string? vendor) =>
        string.IsNullOrWhiteSpace(name) ? null
        : new CpuThermal(name, vendor == "AuthenticAMD" ? FailSafeSuggestion.AmdThrottleTempC(name) : null);
}
