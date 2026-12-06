// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.Versioning;
using LibreHardwareMonitor.Hardware;

namespace LinFan.Hardware.Windows;

/// <summary>
/// Read-only dump of everything LibreHardwareMonitor sees, with LHM's raw hardware and sensor types. The
/// backend maps only temperatures, fans and controls; this shows what it leaves out (flow, pumps, water
/// temperatures of AIO / controller hardware) so detection can be built against real devices. Never writes a
/// control. The computer is deliberately not closed: in LHM 0.9.6 the ARCTIC Fan Controller's Close() sends 30 % to
/// all of its channels, and the other controllers' Close() were not all read; the end of the process closes LHM's
/// handles as well (see <c>WindowsLhmBackend._closeWritesFans</c>). Opening alone can still write: LHM's NZXT GRID+ V3
/// sets its fans to 40 % when it is created.
/// </summary>
[SupportedOSPlatform("windows")]
public static class LhmInventory
{
    public static void Write(TextWriter output)
    {
        var computer = new Computer
        {
            IsMotherboardEnabled = true,
            IsControllerEnabled = true,
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsPsuEnabled = true,
            IsStorageEnabled = true,
            IsMemoryEnabled = false,
            IsNetworkEnabled = false,
            IsBatteryEnabled = false,
        };

        computer.Open();
        output.WriteLine($"LibreHardwareMonitorLib {typeof(Computer).Assembly.GetName().Version}");
        foreach (var hw in computer.Hardware)
            WriteHardware(hw, 0, output);
    }

    private static void WriteHardware(IHardware hw, int depth, TextWriter output)
    {
        hw.Update();
        string pad = new(' ', depth * 2);
        output.WriteLine($"{pad}[{hw.HardwareType}] {hw.Name}  ({hw.Identifier})");
        foreach (var s in hw.Sensors.OrderBy(s => s.SensorType).ThenBy(s => s.Index))
        {
            string value = s.Value is { } v ? v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : "-";
            string control = s.Control is null ? "" : "  control";
            output.WriteLine($"{pad}  {s.SensorType,-12} {s.Name,-30} {value,10}  {s.Identifier}{control}");
        }
        foreach (var sub in hw.SubHardware)
            WriteHardware(sub, depth + 1, output);
    }
}
