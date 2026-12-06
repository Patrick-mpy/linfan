// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Hardware.Mac;

namespace LinFan.Daemon;

/// <summary>
/// Backend-Auswahl für <b>macOS</b>-Builds (IOKit/SMC). Wird nur in macOS-Builds kompiliert
/// (siehe <c>LinFan.Daemon.csproj</c>); dort ist auch <c>LinFan.Hardware.Mac</c> referenziert.
/// Implementierung des Backends = Phase 3 (auf Apple Silicon oft nur Best-Effort/read-only).
/// </summary>
internal static class BackendFactory
{
    public static void DumpInventory(TextWriter output) =>
        throw new PlatformNotSupportedException("hwdump is only available on Windows so far.");

    public static (ISensorBackend Sensors, IFanController Fans) Create()
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("This build was made for macOS.");

        var backend = new MacSmcBackend();
        return (backend, backend);
    }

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
