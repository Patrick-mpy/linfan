// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Hardware.Linux;

namespace LinFan.Daemon;

/// <summary>
/// Backend-Auswahl für <b>Linux</b>-Builds (sysfs/hwmon). Pro Ziel-OS wird genau eine
/// <c>BackendFactory.*.cs</c> kompiliert und nur das passende <c>LinFan.Hardware.*</c>-Projekt
/// referenziert (siehe <c>LinFan.Daemon.csproj</c>) - so zieht der Linux-Build nie die
/// Windows-only-NuGet <c>LibreHardwareMonitorLib</c>.
/// </summary>
internal static class BackendFactory
{
    public static (ISensorBackend Sensors, IFanController Fans) Create()
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("This build was made for Linux.");

        // Eine Instanz erfüllt beide Rollen (gemeinsamer hwmon-Scan).
        var backend = new LinuxHwmonBackend();
        return (backend, backend);
    }

    public static void DumpInventory(TextWriter output) =>
        throw new PlatformNotSupportedException("hwdump is only available on Windows so far.");

    /// <summary>The setup assistant's suggestion for the case type, from the firmware's chassis type.</summary>
    public static CaseType? DetectCaseType() => LinuxChassis.Detect();

    /// <summary>The processor and its throttle point, for the fail-safe suggestion.</summary>
    public static CpuThermal? DetectCpu() => LinuxCpu.Detect();

    /// <summary>Why the mainboard's sensor chip is missing, if it is - the setup assistant offers to load its driver.</summary>
    public static SensorDriverHint? DiagnoseSensorDrivers() => OperatingSystem.IsLinux() ? LinuxSensorDrivers.Diagnose() : null;

    /// <summary>The CLI's <c>load-driver</c>: loads the mainboard's sensor chip driver for good (root, outside the sandbox).</summary>
    public static int LoadSensorDriver(CancellationToken cancel) =>
        OperatingSystem.IsLinux() ? LinuxSensorDrivers.Load(Console.Out, Console.Error, cancel) : 2;
}
