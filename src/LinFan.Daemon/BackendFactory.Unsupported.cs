// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;

namespace LinFan.Daemon;

/// <summary>
/// Fallback für Builds auf Betriebssystemen ohne Hardware-Backend (weder Linux noch Windows
/// noch macOS) - hält den Build überall lauffähig. <see cref="DaemonHost"/> fängt die
/// <see cref="PlatformNotSupportedException"/> sauber ab.
/// </summary>
internal static class BackendFactory
{
    public static (ISensorBackend Sensors, IFanController Fans) Create() =>
        throw new PlatformNotSupportedException(
            "No hardware backend for this operating system. Supported: Linux, Windows, macOS.");

    public static void DumpInventory(TextWriter output) =>
        throw new PlatformNotSupportedException("hwdump is only available on Windows so far.");

    /// <summary>The setup assistant's suggestion for the case type; none on this platform.</summary>
    public static CaseType? DetectCaseType() => null;

    /// <summary>The processor and its throttle point, for the fail-safe suggestion; none on this platform.</summary>
    public static CpuThermal? DetectCpu() => null;

    /// <summary>Linux only: the Super-I/O drivers that do not load by themselves.</summary>
    public static SensorDriverHint? DiagnoseSensorDrivers() => null;

    public static int LoadSensorDriver(CancellationToken cancel)
    {
        Console.Error.WriteLine("load-driver is only available on Linux.");
        return 2;
    }
}
