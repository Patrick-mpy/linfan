// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Hardware.Windows.Lhm;

namespace LinFan.Hardware.Windows.Tests;

/// <summary>
/// Gezielte Unit-Tests des <see cref="WindowsLhmBackend"/> über das Fake-LHM: PWM-Mapping (Round-Trip
/// samt Toleranz-Begründung), Discovery-Pairing und Stabilität. Ergänzt die Conformance-Suite, die das
/// allgemeine Vertragsverhalten abdeckt.
/// </summary>
public sealed class WindowsLhmBackendTests
{
    // --- PWM-Mapping: ToPercent / ToByte -------------------------------------

    [Fact]
    public void ToPercent_And_ToByte_AreExactAtBounds()
    {
        foreach (var hardware in new[] { LhmHardwareType.SuperIO, LhmHardwareType.GpuNvidia, LhmHardwareType.Other })
        {
            Assert.Equal(0f, WindowsLhmBackend.ToPercent(0, hardware));
            Assert.Equal(100f, WindowsLhmBackend.ToPercent(255, hardware));
            Assert.Equal((byte)0, WindowsLhmBackend.ToByte(0, hardware));
            Assert.Equal((byte)255, WindowsLhmBackend.ToByte(100, hardware));
        }
    }

    /// <summary>
    /// On a Super-I/O channel, through LHM 0.9.6's own conversion <c>(byte)(percent * 2.55f)</c>, the chip gets the larger
    /// of the requested byte and the one the whole percent of earlier versions gave - never below either, at most one step
    /// above the request - and the backend reads back what the chip got.
    /// </summary>
    [Fact]
    public void OnASuperIoChannel_TheChipGetsNeitherLessThanRequestedNorLessThanEarlierVersionsSent()
    {
        for (int value = 0; value <= 255; value++)
        {
            float percent = WindowsLhmBackend.ToPercent((byte)value, LhmHardwareType.SuperIO);
            Assert.InRange(percent, 0f, 100f);
            byte chip = (byte)(percent * 2.55f);
            byte earlier = (byte)((float)Math.Round(value * 100.0 / 255.0) * 2.55f);
            Assert.Equal(Math.Max(value, earlier), chip);
            Assert.InRange(chip - value, 0, 1);
            Assert.Equal(chip, WindowsLhmBackend.ToByte(percent, LhmHardwareType.SuperIO));
        }
    }

    /// <summary>
    /// The pump floor reaches the chip as itself (whole percents sent it as 76); a start point that earlier versions sent
    /// one step higher keeps that step, the duty it was calibrated at.
    /// </summary>
    [Theory]
    [InlineData(77, 77)]
    [InlineData(32, 33)]
    [InlineData(88, 89)]
    [InlineData(255, 255)]
    public void OnASuperIoChannel_KnownValuesReachTheChipAs(int requested, int chip) =>
        Assert.Equal(chip, (byte)(WindowsLhmBackend.ToPercent((byte)requested, LhmHardwareType.SuperIO) * 2.55f));

    /// <summary>Other devices convert in their own way: the whole percent as before, within 3 steps on the way back.</summary>
    [Fact]
    public void OnOtherDevices_TheWholePercentStays_WithinTolerance()
    {
        Assert.Equal(30f, WindowsLhmBackend.ToPercent(77, LhmHardwareType.Other));
        for (int value = 0; value <= 255; value++)
        {
            float percent = WindowsLhmBackend.ToPercent((byte)value, LhmHardwareType.GpuNvidia);
            Assert.Equal(MathF.Round(percent), percent);
            Assert.InRange(WindowsLhmBackend.ToByte(percent, LhmHardwareType.GpuNvidia) - value, -3, 3);
        }
    }

    // --- Discovery-Pairing ----------------------------------------------------

    [Fact]
    public void Discovery_PairsControlWithSiblingRpmSensor_BySharedIndex()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", new FakeLhmControl()));
        lhm.Add(FakeLhmSensor.Reading("io/fan/1", "Fan #1", "SuperIO", LhmSensorType.Fan, 1500f));

        using var backend = new WindowsLhmBackend(lhm);

        var fan = Assert.Single(backend.DiscoverFans());
        Assert.True(fan.CanControl);
        Assert.Equal(new SensorId("io/fan/1"), fan.Tachometer);
    }

    [Fact]
    public void Discovery_LeavesTachometerNull_WhenNoSiblingRpmSensor()
    {
        var lhm = new FakeLhmComputer();
        // Control #1, aber der einzige RPM-Sensor trägt einen anderen Index (#7) → kein eindeutiger Match.
        lhm.Add(FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", new FakeLhmControl()));
        lhm.Add(FakeLhmSensor.Reading("io/fan/7", "Fan #7", "SuperIO", LhmSensorType.Fan, 900f));

        using var backend = new WindowsLhmBackend(lhm);

        var fan = Assert.Single(backend.DiscoverFans());
        Assert.Null(fan.Tachometer);
    }

    [Fact]
    public void Discovery_LeavesTachometerNull_OnAmbiguousIndexMatch()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", new FakeLhmControl()));
        // Zwei RPM-Sensoren mit demselben Index #1 an derselben Hardware → mehrdeutig, lieber null.
        lhm.Add(FakeLhmSensor.Reading("io/fan/1a", "Fan #1", "SuperIO", LhmSensorType.Fan, 1000f));
        lhm.Add(FakeLhmSensor.Reading("io/fan/1b", "Fan #1", "SuperIO", LhmSensorType.Fan, 1100f));

        using var backend = new WindowsLhmBackend(lhm);

        var fan = Assert.Single(backend.DiscoverFans());
        Assert.Null(fan.Tachometer);
    }

    [Fact]
    public void Discovery_DoesNotPairAcrossDifferentHardware()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", new FakeLhmControl()));
        // Gleicher Index, aber andere Hardware → kein Pairing-Scope.
        lhm.Add(FakeLhmSensor.Reading("gpu/fan/1", "Fan #1", "GPU", LhmSensorType.Fan, 1500f));

        using var backend = new WindowsLhmBackend(lhm);

        var fan = Assert.Single(backend.DiscoverFans());
        Assert.Null(fan.Tachometer);
    }

    [Fact]
    public void Discovery_ReadOnlyControl_HasCanControlFalse()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.ReadOnlyControl("io/control/9", "Fan Control #9", "SuperIO"));

        using var backend = new WindowsLhmBackend(lhm);

        var fan = Assert.Single(backend.DiscoverFans());
        Assert.False(fan.CanControl);
        Assert.Equal(FanReadOnlyReason.NoControlInterface, fan.ReadOnlyReason);
    }

    [Fact]
    public void Discovery_YieldsStableIds_AcrossRepeatedCalls()
    {
        using var backend = new WindowsLhmBackend(BuildMixedScenario());

        var fans1 = backend.DiscoverFans().Select(f => f.Id.Value).OrderBy(x => x, StringComparer.Ordinal);
        var fans2 = backend.DiscoverFans().Select(f => f.Id.Value).OrderBy(x => x, StringComparer.Ordinal);
        Assert.Equal(fans1, fans2);

        var s1 = backend.DiscoverSensors().Select(s => s.Id.Value).OrderBy(x => x, StringComparer.Ordinal);
        var s2 = backend.DiscoverSensors().Select(s => s.Id.Value).OrderBy(x => x, StringComparer.Ordinal);
        Assert.Equal(s1, s2);
    }

    [Fact]
    public void Discovery_DuplicateChipNames_YieldDistinctIds_ViaLhmInstanceIndex()
    {
        // Windows-Ids sind stabil: LHM-Identifier sind durch
        // den Instanz-Index (…/0/… vs …/1/…) selbst bei zwei gleichnamigen Chips kollisionsfrei.
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("/lpc/nct6797d/0/control/1", "Fan Control #1", "NCT6797D", new FakeLhmControl()));
        lhm.Add(FakeLhmSensor.Controllable("/lpc/nct6797d/1/control/1", "Fan Control #1", "NCT6797D", new FakeLhmControl()));

        using var backend = new WindowsLhmBackend(lhm);

        var ids = backend.DiscoverFans().Select(f => f.Id.Value).ToArray();
        Assert.Equal(2, ids.Length);
        Assert.Equal(2, ids.Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>LHM's hardware name is the device's name and its only fingerprint, on every channel of that hardware.</summary>
    [Fact]
    public void Discovery_NamesTheHardware_AsTheDeviceOfEveryChannel()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("/lpc/nct6798d/0/control/1", "Fan Control #1", "Nuvoton NCT6798D",
            new FakeLhmControl()));
        lhm.Add(FakeLhmSensor.ReadOnlyControl("/lpc/nct6798d/0/control/2", "Fan Control #2", "Nuvoton NCT6798D"));
        lhm.Add(FakeLhmSensor.Reading("/lpc/nct6798d/0/fan/1", "Fan #1", "Nuvoton NCT6798D", LhmSensorType.Fan, 900f));
        lhm.Add(FakeLhmSensor.Reading("/gpu-amd/0/temperature/0", "GPU Core", " AMD Radeon RX 7800 XT\n",
            LhmSensorType.Temperature, 50f));

        using var backend = new WindowsLhmBackend(lhm);

        var board = new HardwareDevice("Nuvoton NCT6798D", "Nuvoton NCT6798D");
        Assert.All(backend.DiscoverFans(), f => Assert.Equal(board, f.Device));
        var devices = backend.DiscoverSensors().ToDictionary(s => s.Id.Value, s => s.Device);
        Assert.Equal(board, devices["/lpc/nct6798d/0/fan/1"]);
        Assert.Equal(new HardwareDevice("AMD Radeon RX 7800 XT", "AMD Radeon RX 7800 XT"),
            devices["/gpu-amd/0/temperature/0"]); // trimmed, without control characters
    }

    // --- Discovery filter: Intel "Distance to TjMax" -------------------------

    [Fact]
    public void Discovery_SkipsDistanceToTjMaxSensors_ButKeepsRealCoreTemperatures()
    {
        // Sensor names as LHM 0.9.6 builds them for a hybrid Intel CPU (core name + " Distance to TjMax").
        var lhm = new FakeLhmComputer();
        lhm.Add(IntelCpuTemp("/intelcpu/0/temperature/0", "P-Core #1", 70f));
        lhm.Add(IntelCpuTemp("/intelcpu/0/temperature/1", "E-Core #1", 60f));
        lhm.Add(IntelCpuTemp("/intelcpu/0/temperature/2", "CPU Core #3", 65f));
        lhm.Add(IntelCpuTemp("/intelcpu/0/temperature/3", "CPU Package", 72f));
        lhm.Add(IntelCpuTemp("/intelcpu/0/temperature/4", "Core Max", 70f));
        lhm.Add(IntelCpuTemp("/intelcpu/0/temperature/5", "Core Average", 65f));
        lhm.Add(IntelCpuTemp("/intelcpu/0/temperature/6", "P-Core #1 Distance to TjMax", 30f));
        lhm.Add(IntelCpuTemp("/intelcpu/0/temperature/7", "E-Core #1 Distance to TjMax", 40f));
        lhm.Add(IntelCpuTemp("/intelcpu/0/temperature/8", "CPU Core #3 Distance to TjMax", 35f));

        using var backend = new WindowsLhmBackend(lhm);

        Assert.Equal(
            new[]
            {
                "/intelcpu/0/temperature/0", "/intelcpu/0/temperature/1", "/intelcpu/0/temperature/2",
                "/intelcpu/0/temperature/3", "/intelcpu/0/temperature/4", "/intelcpu/0/temperature/5",
            },
            backend.DiscoverSensors().Select(s => s.Id.Value));
    }

    [Fact]
    public void ConfigSourcePointingAtAFilteredSensor_JustStopsBeingASource()
    {
        // A CPU-average curve saved before the filter still lists the Distance sensor next to the real core.
        var lhm = new FakeLhmComputer();
        lhm.Add(IntelCpuTemp("/intelcpu/0/temperature/0", "CPU Core #1", 70f));
        lhm.Add(IntelCpuTemp("/intelcpu/0/temperature/2", "CPU Core #1 Distance to TjMax", 30f));

        using var backend = new WindowsLhmBackend(lhm);

        Assert.Throws<KeyNotFoundException>(() => backend.ReadValue(new SensorId("/intelcpu/0/temperature/2")));
        double avg = SensorAggregator.Aggregate(
            new[] { "/intelcpu/0/temperature/0", "/intelcpu/0/temperature/2" }, backend, SensorAggregation.Avg);
        Assert.Equal(70.0, avg);
    }

    // --- Startup diagnostics (PawnIO, GPU only) -------------------------------

    [Fact]
    public void StartupWarning_Set_WhenOnlyGpuChannelsFound()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(GpuReading("/gpu-nvidia/0/temperature/0", "GPU Core", LhmSensorType.Temperature, 45f));
        lhm.Add(GpuReading("/gpu-nvidia/0/fan/0", "GPU Fan", LhmSensorType.Fan, 1200f));

        using var backend = new WindowsLhmBackend(lhm);

        string warning = ((IBackendDiagnostics)backend).StartupWarning!;
        Assert.Contains("Only graphics-card sensors", warning);
        Assert.DoesNotContain("PawnIO", warning); // PawnIO is there - the suspicion is the chip or another program
    }

    [Fact]
    public void StartupWarning_Null_WhenMainboardOrCpuChannelsPresent()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(GpuReading("/gpu-nvidia/0/temperature/0", "GPU Core", LhmSensorType.Temperature, 45f));
        // Ein einziger Nicht-GPU-Kanal (CPU) genügt: der Treiber liest den Chip → kein Konflikt-Verdacht.
        lhm.Add(new FakeLhmSensor
        {
            Identifier = "/amdcpu/0/temperature/0",
            Name = "Core",
            HardwareName = "AMD Ryzen",
            Type = LhmSensorType.Temperature,
            Value = 50f,
            HardwareType = LhmHardwareType.Cpu,
        });

        using var backend = new WindowsLhmBackend(lhm);

        Assert.Null(((IBackendDiagnostics)backend).StartupWarning);
    }

    [Fact]
    public void StartupWarning_Null_WhenNothingFound()
    {
        // Leere Discovery ist NICHT „nur GPU" (Vakuar-Wahrheits-Falle): keine Warnung.
        using var backend = new WindowsLhmBackend(new FakeLhmComputer());

        Assert.Null(((IBackendDiagnostics)backend).StartupWarning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StartupWarning_WithoutPawnIo_SaysSo_WhateverWasFound(bool usbController)
    {
        // Without PawnIO LHM still sees what needs no driver - a USB controller is not a graphics card, so "GPU only"
        // would not even trigger.
        var lhm = new FakeLhmComputer { DriverVersion = null };
        lhm.Add(GpuReading("/gpu-nvidia/0/temperature/0", "GPU Core", LhmSensorType.Temperature, 45f));
        if (usbController)
        {
            lhm.Add(new FakeLhmSensor
            {
                Identifier = "/nzxt/kraken/0/temperature/0",
                Name = "Liquid",
                HardwareName = "NZXT Kraken",
                Type = LhmSensorType.Temperature,
                Value = 30f,
                HardwareType = LhmHardwareType.Other,
            });
        }

        using var backend = new WindowsLhmBackend(lhm);

        string warning = ((IBackendDiagnostics)backend).StartupWarning!;
        Assert.Contains("PawnIO driver is not installed", warning);
        Assert.DoesNotContain("Only graphics-card sensors", warning);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("1.2.0.0")]
    public void MissingDriver_WithoutAUsablePawnIo_NamesIt(string? version)
    {
        var lhm = new FakeLhmComputer { DriverVersion = version is null ? null : Version.Parse(version) };

        using var backend = new WindowsLhmBackend(lhm);

        Assert.Equal(new SensorDriverHint(SensorDriverProblem.NotInstalled, "PawnIO"), ((IBackendDiagnostics)backend).MissingDriver);
    }

    [Fact]
    public void MissingDriver_StaysAfterPawnIoIsInstalled_UntilTheBackendIsOpenedAgain()
    {
        // LHM found no chip without PawnIO, and Rescan does not reopen it: only a new start of the service sees the chip.
        var lhm = new FakeLhmComputer { DriverVersion = null };
        using var backend = new WindowsLhmBackend(lhm);

        lhm.DriverVersion = new Version(2, 2, 0, 0);
        backend.Rescan();

        Assert.NotNull(((IBackendDiagnostics)backend).MissingDriver);
    }

    [Fact]
    public void MissingDriver_None_WithPawnIo2()
    {
        using var backend = new WindowsLhmBackend(new FakeLhmComputer());

        Assert.Null(((IBackendDiagnostics)backend).MissingDriver);
    }

    [Fact]
    public void StartupWarning_WithAnOutdatedPawnIo_NamesBothVersions()
    {
        var lhm = new FakeLhmComputer { DriverVersion = new Version(1, 2, 0, 0) };
        lhm.Add(GpuReading("/gpu-nvidia/0/temperature/0", "GPU Core", LhmSensorType.Temperature, 45f));

        using var backend = new WindowsLhmBackend(lhm);

        string warning = ((IBackendDiagnostics)backend).StartupWarning!;
        Assert.Contains("outdated (version 1.2.0.0, LinFan needs 2.0 or newer)", warning);
    }

    [Fact]
    public void StartupWarning_None_ForPawnIo2_EvenReadWithoutABuildNumber()
    {
        // Version.Parse("2.0") has Build -1 and compares below 2.0.0.0.
        var lhm = new FakeLhmComputer { DriverVersion = new Version(2, 0) };
        lhm.Add(new FakeLhmSensor
        {
            Identifier = "/amdcpu/0/temperature/0",
            Name = "Core",
            HardwareName = "AMD Ryzen",
            Type = LhmSensorType.Temperature,
            Value = 50f,
            HardwareType = LhmHardwareType.Cpu,
        });

        using var backend = new WindowsLhmBackend(lhm);

        Assert.Null(((IBackendDiagnostics)backend).StartupWarning);
    }

    // --- Chips whose hand-back LHM 0.9.6 gets wrong ------------------------------------------

    [Theory]
    [InlineData("/lpc/nct6683d/0/control/0", true)]
    [InlineData("/lpc/nct6686d/0/control/3", true)]
    [InlineData("/lpc/nct6687d/1/control/7", true)]
    [InlineData("/lpc/nct6687dr/0/control/9", true)]
    [InlineData("/lpc/NCT6687D/0/control/1", true)]
    [InlineData("/lpc/w83627dhg/0/control/0", true)]  // W836XX: restore never runs
    [InlineData("/lpc/w83627dhgp/0/control/1", true)]
    [InlineData("/lpc/w83627ehf/0/control/2", true)]
    [InlineData("/lpc/w83627hf/0/control/0", true)]
    [InlineData("/lpc/w83627thf/0/control/1", true)]
    [InlineData("/lpc/w83667hg/0/control/2", true)]
    [InlineData("/lpc/w83667hgb/0/control/0", true)]
    [InlineData("/lpc/w83687thf/0/control/1", true)]
    [InlineData("/lpc/nct6797d/0/control/1", false)]  // Nct677X proper: the 0.9.6 restore path is correct
    [InlineData("/lpc/nct6687/0/control/1", false)]
    [InlineData("/lpc/it8688e/0/control/1", false)]
    [InlineData("/gpu-amd/nct6687d/control/1", false)] // only the Super-I/O path
    [InlineData("lpc/nct6687d/0/control/1", false)]
    [InlineData("io/control/1", false)]
    public void HasUnreliableAuto_MatchesTheAffectedSuperIoChipsOnly(string identifier, bool expected) =>
        Assert.Equal(expected, WindowsLhmBackend.HasUnreliableAuto(identifier));

    [Fact]
    public void TheUnreliableAutoChipList_IsBoundToLibreHardwareMonitor096()
    {
        // Bound to LHM 0.9.6, read in its source: the chip list (HasUnreliableAuto - Nct677X restore, fixed upstream in
        // #2527; W836XX restore never armed, #2529), the USB controllers' fixed SetDefault() values (HasFirmwareAuto), the
        // name "ARCTIC Fan Controller" and its Close() (_closeWritesFans), AMD GPU fans through ADL Overdrive 5, the ASUS
        // embedded controller's identifier prefix "/lpc/ec/" and PawnIo.Execute returning zeros on a failed read
        // (IsPawnIoTemperature), and SuperIOHardware.GetSoftwareValueAsByte's truncating (byte)(percent * 2.55f)
        // (ToPercent/ToByte). On an update re-read all of them, adjust, and move this pin.
        Version? lhm = typeof(WindowsLhmBackend).Assembly.GetReferencedAssemblies()
            .Single(a => a.Name == "LibreHardwareMonitorLib").Version;
        Assert.Equal(new Version(0, 9, 6, 0), lhm);
    }

    [Fact]
    public void StartupWarning_NamesAnAffectedChip_WithAControllableFan()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("/lpc/nct6687d/0/control/1", "Fan #1", "Nuvoton NCT6687D", new FakeLhmControl()));
        lhm.Add(FakeLhmSensor.Controllable("/lpc/nct6687d/0/control/2", "Fan #2", "Nuvoton NCT6687D", new FakeLhmControl()));
        lhm.Add(FakeLhmSensor.ReadOnlyControl("/lpc/nct6686d/0/control/1", "Fan #1", "Nuvoton NCT6686D"));

        using var backend = new WindowsLhmBackend(lhm);

        string? warning = ((IBackendDiagnostics)backend).StartupWarning;
        Assert.NotNull(warning);
        Assert.StartsWith("Nuvoton NCT6687D: ", warning);
        Assert.DoesNotContain("NCT6686D", warning); // read-only there: nothing to hand back
    }

    [Fact]
    public void StartupWarning_Null_ForAnUnaffectedChip()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("/lpc/nct6797d/0/control/1", "Fan #1", "Nuvoton NCT6797D", new FakeLhmControl()));

        using var backend = new WindowsLhmBackend(lhm);

        Assert.Null(((IBackendDiagnostics)backend).StartupWarning);
    }

    [Fact]
    public void SensorIds_KeepTheLhmHardwareClassFirst_WhereTheSensorClassifierReadsIt()
    {
        // The GUI groups sensors by the identifier's first segment; the ids must stay LHM's identifiers.
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Reading("/amdcpu/0/temperature/2", "Core (Tctl/Tdie)", "AMD Ryzen 7 5800X", LhmSensorType.Temperature, 50f));
        lhm.Add(GpuReading("/gpu-nvidia/0/temperature/0", "GPU Core", LhmSensorType.Temperature, 45f));
        lhm.Add(FakeLhmSensor.Reading("/lpc/nct6797d/0/temperature/1", "CPUTIN", "Nuvoton NCT6797D", LhmSensorType.Temperature, 38f));
        lhm.Add(FakeLhmSensor.Reading("/nvme/0/temperature/0", "Composite Temperature", "Samsung SSD 980", LhmSensorType.Temperature, 41f));

        using var backend = new WindowsLhmBackend(lhm);

        var categories = backend.DiscoverSensors().ToDictionary(s => s.Id.Value, s => SensorClassifier.Classify(s.Id.Value));
        Assert.Equal(SensorCategory.Cpu, categories["/amdcpu/0/temperature/2"]);
        Assert.Equal(SensorCategory.Gpu, categories["/gpu-nvidia/0/temperature/0"]);
        Assert.Equal(SensorCategory.Mainboard, categories["/lpc/nct6797d/0/temperature/1"]);
        Assert.Equal(SensorCategory.Storage, categories["/nvme/0/temperature/0"]);
    }

    private static FakeLhmSensor IntelCpuTemp(string id, string name, float value) =>
        new()
        {
            Identifier = id,
            Name = name,
            HardwareName = "Intel Core i7-12700K",
            Type = LhmSensorType.Temperature,
            Value = value,
            HardwareType = LhmHardwareType.Cpu,
        };

    // --- Failed PawnIO reads -----------------------------------------------------------------------------------------

    private static FakeLhmSensor Temperature(string id, LhmHardwareType hardware, float? value) => new()
    {
        Identifier = id,
        Name = "Temp",
        HardwareName = hardware.ToString(),
        Type = LhmSensorType.Temperature,
        Value = value,
        HardwareType = hardware,
    };

    /// <summary>
    /// LHM's PawnIO calls return zeros when the module is not loaded or the ioctl fails - with PawnIO missing, too old,
    /// or installed but not started. The version decides nothing here: the reading does.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("1.2.0.0")]
    [InlineData("2.0.1.0")]
    public void ACpuTemperatureAtZero_IsNoValue_WhateverPawnIoVersion(string? version)
    {
        var lhm = new FakeLhmComputer { DriverVersion = version is null ? null : Version.Parse(version) };
        lhm.Add(Temperature("/amdcpu/0/temperature/2", LhmHardwareType.Cpu, 0f));
        using var backend = new WindowsLhmBackend(lhm);

        Assert.True(double.IsNaN(backend.ReadValue(new SensorId("/amdcpu/0/temperature/2"))));
    }

    /// <summary>Offset CPUs (1800X, 2700X, Threadripper 1/2) and AMD family 0Fh land below zero on a failed read.</summary>
    [Theory]
    [InlineData(0f, true)]
    [InlineData(-10f, true)]
    [InlineData(-20f, true)]
    [InlineData(-27f, true)]
    [InlineData(-49f, true)]
    [InlineData(0.5f, false)]
    [InlineData(47f, false)]
    public void ACpuTemperature_AtOrBelowZero_IsNoValue_AboveItIsRead(float value, bool noValue)
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(Temperature("/amdcpu/0/temperature/2", LhmHardwareType.Cpu, value));
        using var backend = new WindowsLhmBackend(lhm);

        double read = backend.ReadValue(new SensorId("/amdcpu/0/temperature/2"));

        if (noValue)
            Assert.True(double.IsNaN(read));
        else
            Assert.Equal(value, read, 3);
    }

    /// <summary>
    /// The ASUS embedded controller is read through PawnIO too (all its temperatures read 0 without it); a USB controller
    /// and a graphics card are not, and their 0 °C is passed on as read.
    /// </summary>
    [Theory]
    [InlineData("/lpc/ec/temperature/0", "Other", true)]
    [InlineData("/lpc/nct6798d/0/temperature/0", "SuperIO", true)]
    [InlineData("/nzxt/kraken/0/temperature/0", "Other", false)]
    [InlineData("/gpu-nvidia/0/temperature/0", "GpuNvidia", false)]
    public void ATemperatureAtZero_IsNoValue_OnlyWhereLhmReadsItThroughPawnIo(string id, string hardware, bool noValue)
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(Temperature(id, Enum.Parse<LhmHardwareType>(hardware), 0f));
        using var backend = new WindowsLhmBackend(lhm);

        Assert.Equal(noValue, double.IsNaN(backend.ReadValue(new SensorId(id))));
    }

    /// <summary>0 RPM is a reading (a fan that stands, a pump the monitor must see as stopped), never "no value".</summary>
    [Fact]
    public void AFanSpeedAtZero_OnTheEmbeddedController_StaysZero()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(new FakeLhmSensor
        {
            Identifier = "/lpc/ec/fan/0",
            Name = "CPU Optional",
            HardwareName = "ASUS EC",
            Type = LhmSensorType.Fan,
            Value = 0f,
            HardwareType = LhmHardwareType.Other,
        });
        using var backend = new WindowsLhmBackend(lhm);

        Assert.Equal(0d, backend.ReadValue(new SensorId("/lpc/ec/fan/0")));
    }

    /// <summary>No value and a throwing getter stay "no value" on a CPU temperature too.</summary>
    [Fact]
    public void ACpuTemperature_WithoutAValueOrThrowing_IsNoValue()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(Temperature("/amdcpu/0/temperature/2", LhmHardwareType.Cpu, null));
        lhm.Add(new FakeLhmSensor
        {
            Identifier = "/amdcpu/0/temperature/3",
            Name = "Throws",
            HardwareName = "Cpu",
            Type = LhmSensorType.Temperature,
            HardwareType = LhmHardwareType.Cpu,
            ThrowOnValueRead = true,
        });
        using var backend = new WindowsLhmBackend(lhm);

        Assert.True(double.IsNaN(backend.ReadValue(new SensorId("/amdcpu/0/temperature/2"))));
        Assert.True(double.IsNaN(backend.ReadValue(new SensorId("/amdcpu/0/temperature/3"))));
    }

    /// <summary>Only temperatures: a fan speed on the CPU's hardware keeps its 0 RPM.</summary>
    [Fact]
    public void AFanSpeedAtZero_OnTheCpu_StaysZero()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(new FakeLhmSensor
        {
            Identifier = "/amdcpu/0/fan/0",
            Name = "Fan",
            HardwareName = "Cpu",
            Type = LhmSensorType.Fan,
            Value = 0f,
            HardwareType = LhmHardwareType.Cpu,
        });
        using var backend = new WindowsLhmBackend(lhm);

        Assert.Equal(0d, backend.ReadValue(new SensorId("/amdcpu/0/fan/0")));
    }

    /// <summary>The sensor stays in the catalog (no "missing hardware"), and reads again once PawnIO answers.</summary>
    [Fact]
    public void ACpuTemperature_StaysInTheCatalog_AndRecovers()
    {
        var lhm = new FakeLhmComputer();
        FakeLhmSensor tctl = Temperature("/amdcpu/0/temperature/2", LhmHardwareType.Cpu, 0f);
        lhm.Add(tctl);
        using var backend = new WindowsLhmBackend(lhm);
        var id = new SensorId("/amdcpu/0/temperature/2");

        Assert.Contains(backend.DiscoverSensors(), s => s.Id == id);
        Assert.True(double.IsNaN(backend.ReadValue(id)));
        Assert.Null(backend.Rescan());

        tctl.Value = 45f;
        Assert.Equal(45d, backend.ReadValue(id));
    }

    private static FakeLhmSensor GpuReading(string id, string name, LhmSensorType type, float value) =>
        new()
        {
            Identifier = id,
            Name = name,
            HardwareName = "NVIDIA GeForce",
            Type = type,
            Value = value,
            HardwareType = LhmHardwareType.GpuNvidia,
        };

    // --- Mode/PWM-Verhalten ---------------------------------------------------

    [Fact]
    public void SetPwm_ForcesSoftwareMode_AndRoundTripsWithinTolerance()
    {
        var control = new FakeLhmControl();
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", control));

        using var backend = new WindowsLhmBackend(lhm);
        var id = backend.DiscoverFans().Single().Id;

        Assert.Equal(FanMode.Auto, backend.GetMode(id)); // startet in Default = Auto
        backend.SetPwm(id, 128);

        Assert.Equal(FanMode.Manual, backend.GetMode(id));
        Assert.Equal(LhmControlMode.Software, control.Mode);
        Assert.InRange((int)backend.GetPwm(id), 128 - 3, 128 + 3);
    }

    /// <summary>A write reads back the byte the chip got: one step above for values earlier versions sent one higher.</summary>
    [Theory]
    [InlineData(32, 33)]
    [InlineData(88, 89)]
    [InlineData(77, 77)]
    [InlineData(255, 255)]
    public void SetPwm_OnASuperIoChannel_ReadsBackTheChipsByte(int requested, int chip)
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", new FakeLhmControl()));
        using var backend = new WindowsLhmBackend(lhm);
        var id = backend.DiscoverFans().Single().Id;

        backend.SetPwm(id, (byte)requested);

        Assert.Equal((byte)chip, backend.GetPwm(id));
    }

    [Fact]
    public void RestoreDefaults_CallsSetDefault_OnControllableChannelsOnly()
    {
        var ctl = new FakeLhmControl(LhmControlMode.Software, initialValue: 10f);
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", ctl));
        lhm.Add(FakeLhmSensor.ReadOnlyControl("io/control/2", "Fan Control #2", "SuperIO"));

        using var backend = new WindowsLhmBackend(lhm);
        backend.RestoreDefaults();

        Assert.Equal(LhmControlMode.Default, ctl.Mode);
        Assert.True(ctl.SetDefaultCalls >= 1);
    }

    [Fact]
    public void RestoreDefaults_FallsBackToFullSpeed_WhenSetDefaultLeavesSoftwareMode()
    {
        // Board/Treiber ignoriert SetDefault (Kanal bleibt im Software-Modus). Ohne Verifikation bliebe der
        // Lüfter ungeregelt auf dem letzten (evtl. niedrigen) Wert hängen → Überhitzungsgefahr. Erwartet:
        // Fallback auf Volllast (100 %), die sichere Richtung (analog zum Linux-255-Fallback).
        var ctl = new FakeLhmControl(LhmControlMode.Software, initialValue: 10f) { IgnoreSetDefault = true };
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", ctl));

        using var backend = new WindowsLhmBackend(lhm);
        backend.RestoreDefaults();

        Assert.True(ctl.SetDefaultCalls >= 1);              // Auto wurde zuerst versucht
        Assert.Equal(LhmControlMode.Software, ctl.Mode);    // SetDefault wirkungslos → Fallback greift
        Assert.Equal(100f, ctl.SoftwareValue);              // Volllast erzwungen (max. Kühlung)
    }

    [Fact]
    public void RestoreDefaults_FallsBackToFullSpeed_WhenSetDefaultThrows()
    {
        // SetDefault wirft (Kanal nicht sauber auf Auto zu bringen) → statt den Lüfter niedrig hängen zu
        // lassen, in die sichere Richtung erzwingen: Volllast.
        var failing = new FakeLhmControl(LhmControlMode.Software, initialValue: 40f) { ThrowOnSetDefault = true };
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", failing));

        using var backend = new WindowsLhmBackend(lhm);
        var ex = Record.Exception(() => backend.RestoreDefaults());

        Assert.Null(ex);                                    // wirft nie (INV-2)
        Assert.Equal(LhmControlMode.Software, failing.Mode);
        Assert.Equal(100f, failing.SoftwareValue);          // SetDefault warf → Fallback Volllast
    }

    // --- Fail-Safe: Best-Effort & Never-throw --------------------------------

    [Fact]
    public void RestoreDefaults_IsBestEffort_WhenOneChannelThrows()
    {
        var failing = new FakeLhmControl(LhmControlMode.Software, initialValue: 40f) { ThrowOnSetDefault = true };
        var healthy = new FakeLhmControl(LhmControlMode.Software, initialValue: 30f);
        var lhm = new FakeLhmComputer();
        // Werfender Kanal ZUERST - der gesunde danach muss trotzdem zurückgestellt werden.
        lhm.Add(FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", failing));
        lhm.Add(FakeLhmSensor.Controllable("io/control/2", "Fan Control #2", "SuperIO", healthy));

        using var backend = new WindowsLhmBackend(lhm);

        var ex = Record.Exception(() => backend.RestoreDefaults());
        Assert.Null(ex);                                    // wirft nie (INV-2)
        Assert.Equal(LhmControlMode.Default, healthy.Mode); // gesunder Kanal landet trotzdem auf Auto
    }

    [Fact]
    public void Dispose_DoesNotThrow_WhenChannelThrowsOnSetDefault()
    {
        var failing = new FakeLhmControl { ThrowOnSetDefault = true };
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", failing));

        var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(backend.DiscoverFans().Single().Id, 50); // an instance that never wrote hands nothing back (INV-2c)

        var ex = Record.Exception(() => backend.Dispose());
        Assert.Null(ex);                           // Dispose-Pfad (RestoreDefaults) reißt nicht (INV-2b)
        Assert.Equal(100f, failing.SoftwareValue); // fell back to full speed ...
        Assert.False(lhm.Disposed);                // ... so LHM's Close() must not write its saved state over it
    }

    [Fact]
    public void Dispose_ClosesLhm_WhenEveryChannelVerifiablyReachedFirmwareAuto()
    {
        var ctl = new FakeLhmControl();
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", ctl));
        lhm.Add(FakeLhmSensor.ReadOnlyControl("io/control/2", "Fan Control #2", "SuperIO"));
        var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(backend.DiscoverFans().First().Id, 50);

        backend.Dispose();

        Assert.Equal(LhmControlMode.Default, ctl.Mode);
        Assert.True(lhm.Disposed);
    }

    [Fact]
    public void GetMode_Throws_WhenLhmReadThrows()
    {
        using var backend = new WindowsLhmBackend(SingleControl(new FakeLhmControl { ThrowOnRead = true }));
        var id = backend.DiscoverFans().Single().Id;

        // An unreadable mode is no mode - a manual channel must not show as Auto (IFanController.GetMode).
        Assert.Throws<IOException>(() => backend.GetMode(id));
    }

    [Fact]
    public void GetPwm_ReturnsZero_WhenLhmReadThrows()
    {
        using var backend = new WindowsLhmBackend(SingleControl(new FakeLhmControl { ThrowOnRead = true }));
        var id = backend.DiscoverFans().Single().Id;

        Assert.Equal((byte)0, backend.GetPwm(id)); // werfender Getter → Default 0
    }

    /// <summary>
    /// Handed back to the firmware, a channel reads the chip's duty, not the last value this process wrote: a hidden fan
    /// kept reading 255 after a fail-safe while the board ran it on its own curve (a Part D run on an ITE IT8688E board).
    /// </summary>
    [Fact]
    public void GetPwm_OffSoftwareMode_ReadsTheChipsDuty_NotTheLastWrite()
    {
        var control = new FakeLhmControl();
        var sensor = FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", control);
        var lhm = new FakeLhmComputer();
        lhm.Add(sensor);
        using var backend = new WindowsLhmBackend(lhm);
        var id = backend.DiscoverFans().Single().Id;

        backend.SetPwm(id, 255); // a fail-safe's full speed
        Assert.Equal((byte)255, backend.GetPwm(id));

        backend.SetMode(id, FanMode.Auto);
        sensor.Value = 35f; // the board's own curve

        Assert.Equal((byte)89, backend.GetPwm(id));
    }

    [Fact]
    public void GetPwm_OffSoftwareMode_WithoutAReading_ReturnsZero()
    {
        // LHM's software value is not what the fan runs at off software mode; the old read returned it (128).
        var sensor = FakeLhmSensor.Controllable(
            "io/control/1", "Fan Control #1", "SuperIO", new FakeLhmControl(LhmControlMode.Default, initialValue: 50f));
        sensor.Value = null;
        var lhm = new FakeLhmComputer();
        lhm.Add(sensor);
        using var backend = new WindowsLhmBackend(lhm);

        Assert.Equal((byte)0, backend.GetPwm(backend.DiscoverFans().Single().Id));
    }

    [Fact]
    public void ReadValue_ReturnsNaN_WhenLhmReadThrows()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(new FakeLhmSensor
        {
            Identifier = "cpu/temperature/0",
            Name = "CPU",
            HardwareName = "AMD",
            Type = LhmSensorType.Temperature,
            ThrowOnValueRead = true,
        });

        using var backend = new WindowsLhmBackend(lhm);
        var id = backend.DiscoverSensors().Single().Id;

        Assert.True(double.IsNaN(backend.ReadValue(id))); // werfender Value-Getter → „kein Wert", kein Wurf
    }

    /// <summary>Ein steuerbarer Control-Sensor, inline gebaut (nicht über <c>Controllable</c>), damit ein
    /// <c>ThrowOnRead</c>-Control beim Aufbau nicht vorzeitig den SoftwareValue-Getter triggert.</summary>
    private static FakeLhmComputer SingleControl(FakeLhmControl control)
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(new FakeLhmSensor
        {
            Identifier = "io/control/1",
            Name = "Fan Control #1",
            HardwareName = "SuperIO",
            HardwareType = LhmHardwareType.SuperIO,
            Type = LhmSensorType.Control,
            Value = null,
            Control = control,
        });
        return lhm;
    }

    [Fact]
    public void ReadValue_NullSensorValue_YieldsNaN()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Reading("cpu/temperature/0", "CPU", "AMD", LhmSensorType.Temperature, null));

        using var backend = new WindowsLhmBackend(lhm);
        var id = backend.DiscoverSensors().Single().Id;

        Assert.True(double.IsNaN(backend.ReadValue(id)));
    }

    [Fact]
    public void Dispose_RestoresDefaults_AndIsRepeatable()
    {
        var ctl = new FakeLhmControl();
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", ctl));

        var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(backend.DiscoverFans().Single().Id, 50);
        backend.Dispose();

        Assert.Equal(LhmControlMode.Default, ctl.Mode);
        Assert.True(lhm.Disposed);

        // Nach Dispose erneut: RestoreDefaults darf nicht werfen (Shutdown-Pfad-Wiederholung).
        var ex = Record.Exception(() => backend.RestoreDefaults());
        Assert.Null(ex);
    }

    private static FakeLhmComputer BuildMixedScenario()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", new FakeLhmControl()));
        lhm.Add(FakeLhmSensor.ReadOnlyControl("io/control/2", "Fan Control #2", "SuperIO"));
        lhm.Add(FakeLhmSensor.Reading("io/fan/1", "Fan #1", "SuperIO", LhmSensorType.Fan, 1500f));
        lhm.Add(FakeLhmSensor.Reading("cpu/temperature/0", "CPU", "AMD", LhmSensorType.Temperature, 42f));
        return lhm;
    }

    private static FakeLhmComputer SampleComputer()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/1", "Fan Control #1", "SuperIO", new FakeLhmControl()));
        lhm.Add(FakeLhmSensor.Reading("io/fan/1", "Fan #1", "SuperIO", LhmSensorType.Fan, 1500f));
        lhm.Add(FakeLhmSensor.Reading("cpu/temperature/0", "CPU", "AMD", LhmSensorType.Temperature, 42f));
        return lhm;
    }

    // --- Rescan ---------------------------------------------------------------

    /// <summary>
    /// LHM activates a fan's speed sensor only once it read a speed above 0: a fan standing at start has a control but no
    /// tachometer. A rescan adds the sensor and pairs it to the control it belongs to.
    /// </summary>
    [Fact]
    public void Rescan_AddsASpeedSensorThatAppeared_AndPairsItToItsControl()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/4", "Fan Control #4", "SuperIO", new FakeLhmControl()));
        using var backend = new WindowsLhmBackend(lhm);
        Assert.Null(Assert.Single(backend.DiscoverFans()).Tachometer);
        Assert.Null(backend.Rescan());

        lhm.Add(FakeLhmSensor.Reading("io/fan/4", "Fan #4", "SuperIO", LhmSensorType.Fan, 900f));

        Assert.Empty(backend.Rescan()!.Appeared); // a sensor, no new fan
        Assert.Equal(new SensorId("io/fan/4"), Assert.Single(backend.DiscoverFans()).Tachometer);
        Assert.Equal(900, backend.ReadValue(new SensorId("io/fan/4")));
        Assert.Null(backend.Rescan());
    }

    /// <summary>
    /// A channel LHM lists late was never touched by this process: the daemon must leave one without an auto mode as the
    /// start does, not set it to full speed as for hardware that came back (Linux).
    /// </summary>
    [Fact]
    public void Rescan_ReportsTheAppearedChannels_AsUntouched()
    {
        var lhm = SampleComputer();
        using var backend = new WindowsLhmBackend(lhm);
        lhm.Add(FakeLhmSensor.Controllable("io/control/2", "Fan Control #2", "SuperIO", new FakeLhmControl()));

        Assert.False(backend.Rescan()!.AppearedStateUnknown);
    }

    [Fact]
    public void Rescan_AddsANewControl_WritableLikeTheOthers_AndKeepsKnownChannels()
    {
        var lhm = SampleComputer();
        using var backend = new WindowsLhmBackend(lhm);
        var before = backend.DiscoverFans().ToList();
        var control = new FakeLhmControl();
        lhm.Add(FakeLhmSensor.Controllable("io/control/2", "Fan Control #2", "SuperIO", control));

        Assert.Equal([new FanId("io/control/2")], backend.Rescan()!.Appeared);

        Assert.All(before, known => Assert.Contains(known, backend.DiscoverFans()));
        var added = Assert.Single(backend.DiscoverFans(), f => f.Id == new FanId("io/control/2"));
        Assert.True(added.CanControl);
        backend.SetPwm(added.Id, 128);
        Assert.Equal(LhmControlMode.Software, control.Mode);
        backend.RestoreDefaults();
        Assert.Equal(LhmControlMode.Default, control.Mode);
    }

    /// <summary>A rescan only adds: a pairing made at start stays even if a later sensor makes the index ambiguous.</summary>
    [Fact]
    public void Rescan_KeepsAKnownPairing()
    {
        var lhm = SampleComputer();
        using var backend = new WindowsLhmBackend(lhm);
        SensorId? paired = Assert.Single(backend.DiscoverFans()).Tachometer;
        Assert.NotNull(paired);
        lhm.Add(FakeLhmSensor.Reading("io/fan/1b", "Pump Fan #1", "SuperIO", LhmSensorType.Fan, 2000f));

        Assert.NotNull(backend.Rescan()); // the new sensor itself
        Assert.Equal(paired, Assert.Single(backend.DiscoverFans()).Tachometer);
    }

    [Fact]
    public void Rescan_AfterDispose_DoesNothing()
    {
        var lhm = SampleComputer();
        var backend = new WindowsLhmBackend(lhm);
        backend.Dispose();
        lhm.Add(FakeLhmSensor.Reading("io/fan/2", "Fan #2", "SuperIO", LhmSensorType.Fan, 900f));

        Assert.Null(backend.Rescan());
    }
}
