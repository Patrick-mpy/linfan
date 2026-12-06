// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Conformance;
using LinFan.Hardware.Windows.Lhm;

namespace LinFan.Hardware.Windows.Tests;

/// <summary>
/// The shared conformance suite on <see cref="WindowsLhmBackend"/> with USB fan controllers only: channels without an
/// automatic mode, whose LHM SetDefault() sends a fixed value (LHM 0.9.6), so every hand-back of a written one is 100 %.
/// </summary>
public sealed class WindowsLhmUsbControllerConformanceTests : BackendConformanceTests
{
    // A USB controller gets whole percents (each device converts in its own way), so a write reads back within 3 steps.
    protected override int PwmRoundTripTolerance => 3;

    protected override BackendUnderTest CreateBackend()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("/usbhid/1e71/2007/0/control/0", "GRID Fan #1", "NZXT GRID+ V3",
            new FakeLhmControl { FixedDefaultPercent = 40f }, LhmHardwareType.Other));
        lhm.Add(FakeLhmSensor.Controllable("/usbhid/1e71/2007/0/control/1", "GRID Fan #2", "NZXT GRID+ V3",
            new FakeLhmControl { FixedDefaultPercent = 40f }, LhmHardwareType.Other));
        lhm.Add(FakeLhmSensor.ReadOnlyControl("/usbhid/1e71/2007/0/control/2", "GRID Fan #3", "NZXT GRID+ V3"));
        lhm.Add(FakeLhmSensor.Reading("/usbhid/1e71/2007/0/fan/0", "GRID Fan #1", "NZXT GRID+ V3", LhmSensorType.Fan, 900f));
        lhm.Add(FakeLhmSensor.Reading("/usbhid/1e71/2007/0/fan/1", "GRID Fan #2", "NZXT GRID+ V3", LhmSensorType.Fan, 1100f));
        lhm.Add(FakeLhmSensor.Reading("cpu/temperature/0", "CPU Package", "AMD Ryzen", LhmSensorType.Temperature, 47.5f));
        lhm.Add(FakeLhmSensor.Reading("cpu/temperature/9", "CPU CCD2", "AMD Ryzen", LhmSensorType.Temperature, null));

        var backend = new WindowsLhmBackend(lhm);
        return new BackendUnderTest(backend, backend, backend);
    }
}
