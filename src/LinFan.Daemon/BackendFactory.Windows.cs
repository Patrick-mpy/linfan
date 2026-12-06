// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Hardware.Windows;

namespace LinFan.Daemon;

/// <summary>
/// Backend-Auswahl für <b>Windows</b>-Builds (LibreHardwareMonitorLib). Wird nur in
/// Windows-Builds kompiliert (siehe <c>LinFan.Daemon.csproj</c>); dort ist auch
/// <c>LinFan.Hardware.Windows</c> referenziert. Implementierung des Backends = Phase 2.
/// </summary>
internal static class BackendFactory
{
    public static (ISensorBackend Sensors, IFanController Fans) Create()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("This build was made for Windows.");

        // Same condition as the control loop's dry-run (ControlLoopService): a non-elevated instance must neither
        // judge nor touch the crash markers of a live daemon. Fixed machine-wide folder, deliberately independent of
        // LINFAN_CONFIG: every writing LinFan process must see every other one's marker.
        string? markerDirectory = Privileges.IsElevated()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "linfan")
            : null;
        var backend = new WindowsLhmBackend(markerDirectory);
        return (backend, backend);
    }

    /// <summary>Read-only inventory of everything LHM sees (the <c>hwdump</c> command); needs administrator rights.</summary>
    public static void DumpInventory(TextWriter output)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("This build was made for Windows.");
        LhmInventory.Write(output);
    }

    /// <summary>The setup assistant's suggestion for the case type; none on this platform.</summary>
    public static CaseType? DetectCaseType() => null;

    /// <summary>The processor and its throttle point, for the fail-safe suggestion.</summary>
    public static CpuThermal? DetectCpu() => OperatingSystem.IsWindows() ? WindowsCpu.Detect() : null;

    /// <summary>Linux only: the Super-I/O drivers that do not load by themselves.</summary>
    public static SensorDriverHint? DiagnoseSensorDrivers() => null;

    public static int LoadSensorDriver(CancellationToken cancel)
    {
        Console.Error.WriteLine("load-driver is only available on Linux.");
        return 2;
    }
}
