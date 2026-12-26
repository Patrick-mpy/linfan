// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.Versioning;
using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Hardware.Linux;
using Xunit;

namespace LinFan.Hardware.Linux.Tests;

// Linux-spezifische Tests; zur Laufzeit zusätzlich per OperatingSystem.IsLinux() abgesichert.
[SupportedOSPlatform("linux")]
public class LinuxHwmonBackendTests
{
    [Fact]
    public void Discovery_OnLinux_DoesNotThrow_AndValuesAreNeverInfinite()
    {
        if (!OperatingSystem.IsLinux())
            return; // Backend ist linux-spezifisch; Windows/macOS folgen in Phase 2/3

        using var backend = new LinuxHwmonBackend();

        var sensors = backend.DiscoverSensors();
        Assert.NotNull(sensors);

        // Lesen darf nie werfen: nicht lesbare Kanäle (z. B. EIO) liefern NaN.
        foreach (var s in sensors)
        {
            double v = backend.ReadValue(s.Id);
            Assert.True(double.IsNaN(v) || double.IsFinite(v), $"{s.Id} lieferte {v}");
        }

        // Lüfter-Discovery ist ebenfalls fehlerfrei und konsistent.
        var fans = backend.DiscoverFans();
        Assert.NotNull(fans);
        foreach (var f in fans)
            Assert.Equal(f.CanControl, backend.CanControl(f.Id));
    }

    [Fact]
    public void ReadValue_UnknownSensor_Throws()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var backend = new LinuxHwmonBackend();
        Assert.Throws<KeyNotFoundException>(() => backend.ReadValue(new SensorId("does/not-exist")));
    }

    [Theory]
    [InlineData(SensorKind.Temperature, 45000, 45.0)]
    [InlineData(SensorKind.Temperature, 51900, 51.9)]
    [InlineData(SensorKind.FanRpm, 1972, 1972.0)]
    [InlineData(SensorKind.FanRpm, 0, 0.0)]
    public void InterpretRaw_ConvertsKnownValues(SensorKind kind, long raw, double expected) =>
        Assert.Equal(expected, LinuxHwmonBackend.InterpretRaw(kind, raw), 3);

    [Fact]
    public void InterpretRaw_FanSentinel0xFFFF_IsNaN() =>
        Assert.True(double.IsNaN(LinuxHwmonBackend.InterpretRaw(SensorKind.FanRpm, 65535)));

    /// <summary>
    /// A channel whose auto write fails may still sit at a low manual value: it gets full speed, and the restore names
    /// it instead of passing over it silently. /dev/full fails every write, root's included.
    /// </summary>
    [Fact]
    public void RestoreDefaults_FallsBackToFullSpeed_AndReportsTheChannelsItCouldNotRestore()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/dev/full"))
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");                      // auto fails, full speed works
        File.CreateSymbolicLink(Path.Combine(chip, "pwm1_enable"), "/dev/full");
        File.WriteAllText(Path.Combine(chip, "pwm2"), "40");                      // healthy
        File.WriteAllText(Path.Combine(chip, "pwm2_enable"), "1");
        File.WriteAllText(Path.Combine(chip, "pwm3"), "40");                      // no auto mode at all
        File.CreateSymbolicLink(Path.Combine(chip, "pwm4"), "/dev/full");          // nothing works
        File.CreateSymbolicLink(Path.Combine(chip, "pwm4_enable"), "/dev/full");

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        backend.RestoreDefaults();

        Assert.Equal("255", File.ReadAllText(Path.Combine(chip, "pwm1")));
        Assert.Equal("2", File.ReadAllText(Path.Combine(chip, "pwm2_enable")));
        Assert.Equal("255", File.ReadAllText(Path.Combine(chip, "pwm2")));       // full speed first, then auto
        Assert.Equal("255", File.ReadAllText(Path.Combine(chip, "pwm3")));
        Assert.Collection(backend.LastRestoreProblems.Order(StringComparer.Ordinal),
            p => Assert.StartsWith("testchip/pwm1: hardware auto not settable", p),
            p => Assert.StartsWith("testchip/pwm4: neither hardware auto", p));

        File.Delete(Path.Combine(chip, "pwm1_enable"));
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "1");
        File.Delete(Path.Combine(chip, "pwm4"));
        File.Delete(Path.Combine(chip, "pwm4_enable"));
        File.WriteAllText(Path.Combine(chip, "pwm4"), "40");
        File.WriteAllText(Path.Combine(chip, "pwm4_enable"), "1");
        backend.RestoreDefaults();
        Assert.Empty(backend.LastRestoreProblems);
    }

    /// <summary>
    /// A mode that cannot be read is no mode: an unreadable manual channel used to show as Auto (security audit run-2,
    /// h6). Reading /proc/self/mem at offset 0 fails with EIO, root's read included - like a flaky driver.
    /// </summary>
    [Fact]
    public void GetMode_OfAnUnreadableEnableFile_Throws_InsteadOfReportingAuto()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/proc/self/mem"))
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        File.CreateSymbolicLink(Path.Combine(chip, "pwm1_enable"), "/proc/self/mem");
        File.WriteAllText(Path.Combine(chip, "pwm2"), "40");
        File.WriteAllText(Path.Combine(chip, "pwm2_enable"), "1");
        File.WriteAllText(Path.Combine(chip, "pwm3"), "40");                       // no enable file: no control mode

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        Assert.Throws<IOException>(() => backend.GetMode(new FanId("testchip/pwm1")));
        Assert.Equal(FanMode.Manual, backend.GetMode(new FanId("testchip/pwm2")));
        Assert.Equal(FanMode.Auto, backend.GetMode(new FanId("testchip/pwm3")));
    }

    /// <summary>
    /// The CLI's read-only commands dispose the backend too - as root, next to a running daemon. An instance that never
    /// wrote must leave that daemon's fans where they are.
    /// </summary>
    [Fact]
    public void Dispose_WithoutAWrite_LeavesTheChannelsAlone()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "1");

        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        Assert.True(backend.CanControl(new FanId("testchip/pwm1")));
        backend.Dispose();

        Assert.Equal("1", File.ReadAllText(Path.Combine(chip, "pwm1_enable")));
        Assert.Equal("40", File.ReadAllText(Path.Combine(chip, "pwm1")));
    }

    [Fact]
    public void Dispose_AfterAWrite_HandsEveryChannelBack()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "2");
        File.WriteAllText(Path.Combine(chip, "pwm2"), "40");
        File.WriteAllText(Path.Combine(chip, "pwm2_enable"), "1");

        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        backend.SetPwm(new FanId("testchip/pwm1"), 30);
        Assert.Equal("1", File.ReadAllText(Path.Combine(chip, "pwm1_enable")));
        backend.Dispose();

        Assert.Equal("2", File.ReadAllText(Path.Combine(chip, "pwm1_enable")));
        Assert.Equal("2", File.ReadAllText(Path.Combine(chip, "pwm2_enable"))); // like RestoreDefaults: every channel
    }

    [Fact]
    public void Dispose_AfterSettingManualMode_HandsTheChannelBack()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "2");

        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        backend.SetMode(new FanId("testchip/pwm1"), FanMode.Manual);
        backend.Dispose();

        Assert.Equal("2", File.ReadAllText(Path.Combine(chip, "pwm1_enable")));
    }

    // " 1\n" reads as manual (trimmed) but is not what the backend writes ("1"): the text tells whether it wrote.
    [Theory]
    [InlineData(" 1\n", 30, false, false)]      // manual already: no enable write (gpd-fan, dell_smm)
    [InlineData("2", 30, false, true)]           // auto: written
    [InlineData("0", 30, false, true)]           // full speed, nothing regulating: written
    [InlineData(" 1\n", 255, false, true)]      // a write to full speed always writes it
    [InlineData(" 1\n", 30, true, true)]        // so does one to a held channel (a pump)
    public void SetPwm_WritesTheEnableOnlyWhereItIsNotManualAlready(string enable, byte value, bool held, bool written)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), enable);
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        if (held)
            backend.SetHeldChannels(new HashSet<string> { "testchip/pwm1" });
        backend.SetPwm(new FanId("testchip/pwm1"), 20); // LinFan sets it manual first
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), enable);

        backend.SetPwm(new FanId("testchip/pwm1"), value);

        Assert.Equal(written ? "1" : enable, File.ReadAllText(Path.Combine(chip, "pwm1_enable")));
        Assert.Equal(value.ToString(), File.ReadAllText(Path.Combine(chip, "pwm1")));
    }

    [Fact]
    public void SetPwm_AManualItDidNotSet_OrOneSetLongAgo_IsWrittenAgain()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        string enable = Path.Combine(chip, "pwm1_enable");
        File.WriteAllText(enable, " 1\n");               // left manual by the BIOS or a crashed run
        var id = new FanId("testchip/pwm1");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        long now = 1_000_000;
        backend.Now = () => now;
        var warnings = new List<string>();
        backend.RuntimeWarning += warnings.Add;

        backend.SetPwm(id, 30);
        Assert.Equal("1", File.ReadAllText(enable));    // made its own

        File.WriteAllText(enable, " 1\n");
        now += LinuxHwmonBackend.ManualReassertIntervalMs - 1;
        backend.SetPwm(id, 31);
        Assert.Equal(" 1\n", File.ReadAllText(enable)); // recent: skipped

        now += 1;                                       // a driver may read 1 from a cache while the hardware is not
        backend.SetPwm(id, 32);
        Assert.Equal("1", File.ReadAllText(enable));
        Assert.Empty(warnings);
    }

    [Fact]
    public void SetModeManual_OnAChannelSomethingElseTookBack_Warns()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        string enable = Path.Combine(chip, "pwm1_enable");
        File.WriteAllText(enable, "2");
        var id = new FanId("testchip/pwm1");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        var warnings = new List<string>();
        backend.RuntimeWarning += warnings.Add;

        backend.SetMode(id, FanMode.Manual);
        Assert.Empty(warnings);                         // its own first switch

        File.WriteAllText(enable, "5");
        backend.SetMode(id, FanMode.Manual);
        Assert.Equal("1", File.ReadAllText(enable));
        Assert.Contains("testchip/pwm1", Assert.Single(warnings));
    }

    [Fact]
    public void SetPwm_AnUnreadableEnable_IsAlwaysWritten()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        string enable = Path.Combine(chip, "pwm1_enable");
        File.WriteAllText(enable, "garbage");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        backend.SetPwm(new FanId("testchip/pwm1"), 30);

        Assert.Equal("1", File.ReadAllText(enable));
    }

    [Fact]
    public void AModeSomethingElseChanged_IsSetAgainAndWarnedOnce_ButNotAModeItNeverSet()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        string enable = Path.Combine(chip, "pwm1_enable");
        File.WriteAllText(enable, "5");                 // the BIOS's SmartFan, before LinFan wrote anything
        var id = new FanId("testchip/pwm1");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        var warnings = new List<string>();
        backend.RuntimeWarning += warnings.Add;

        backend.SetPwm(id, 30);
        Assert.Empty(warnings);                         // the mode it found was not LinFan's to keep

        File.WriteAllText(enable, "5");                 // the firmware takes the channel back
        backend.SetPwm(id, 31);
        Assert.Equal("1", File.ReadAllText(enable));    // healed by the write
        Assert.Contains("testchip/pwm1", Assert.Single(warnings));

        File.WriteAllText(enable, "5");
        backend.SetPwm(id, 32);
        Assert.Single(warnings);                        // rate-limited
        Assert.Equal("1", File.ReadAllText(enable));
    }

    /// <summary>
    /// Two NVMe drives: each hwmon chip hangs off its class device (nvme0, nvme1), numbered in probe order, which swaps
    /// between boots. The key takes the PCI address the class device sits on. Laid out like sysfs: relative links, and
    /// /sys/class/hwmon/hwmonN a link itself.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the other probe order
    public void TwoNvmeDrives_AreKeyedByTheirPciAddress_WhateverOrderTheyProbeIn(bool swapped)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string devices = Path.Combine(Path.GetDirectoryName(rig.HwmonRoot)!, "devices");
        void Drive(string pci, string nvme, string hwmon, string model, string temp)
        {
            string classDir = Path.Combine(devices, pci, "nvme", nvme);
            string chip = Path.Combine(classDir, hwmon);
            Directory.CreateDirectory(chip);
            File.WriteAllText(Path.Combine(chip, "name"), "nvme");
            File.WriteAllText(Path.Combine(chip, "temp1_input"), temp);
            File.WriteAllText(Path.Combine(classDir, "model"), model);
            File.CreateSymbolicLink(Path.Combine(chip, "device"), Path.Combine("..", "..", nvme));
            File.CreateSymbolicLink(Path.Combine(classDir, "device"), Path.Combine("..", "..", "..", pci));
            string nvmeClass = Path.Combine(Path.GetDirectoryName(rig.HwmonRoot)!, "class", "nvme");
            Directory.CreateDirectory(nvmeClass);
            File.CreateSymbolicLink(Path.Combine(classDir, "subsystem"), Path.GetRelativePath(classDir, nvmeClass));
            Directory.CreateSymbolicLink(
                Path.Combine(rig.HwmonRoot, hwmon), Path.Combine("..", "devices", pci, "nvme", nvme, hwmon));
        }
        Drive("0000:01:00.0", swapped ? "nvme1" : "nvme0", swapped ? "hwmon1" : "hwmon0", "A2000", "35000");
        Drive("0000:22:00.0", swapped ? "nvme0" : "nvme1", swapped ? "hwmon0" : "hwmon1", "FURY", "28000");

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        Assert.Equal(35.0, backend.ReadValue(new SensorId("nvme@0000:01:00.0/temp1")));
        Assert.Equal(28.0, backend.ReadValue(new SensorId("nvme@0000:22:00.0/temp1")));
        Assert.Equal("nvme:A2000", backend.DiscoverSensors()
            .Single(s => s.Id.Value == "nvme@0000:01:00.0/temp1").Device?.Fingerprint);
    }

    /// <summary>
    /// Only a class device is replaced by the bus device under it: a bus device that happens to have a <c>device</c> link
    /// (its subsystem is under /sys/bus) keeps its own address - and with it its fans' ids, which no migration moves.
    /// </summary>
    [Fact]
    public void ABusDeviceWithADeviceLink_KeepsItsOwnAddress()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string hidBus = Path.Combine(Path.GetDirectoryName(rig.HwmonRoot)!, "bus", "hid");
        Directory.CreateDirectory(hidBus);
        foreach (string address in new[] { "0003:1B1C:0C10.0001", "0003:1B1C:0C10.0002" })
        {
            string usb = rig.Device($"pci0000:00/usb1/1-{address[^1]}");
            string hid = rig.Device($"pci0000:00/usb1/1-{address[^1]}/{address}");
            File.CreateSymbolicLink(Path.Combine(hid, "device"), Path.GetRelativePath(hid, usb));
            File.CreateSymbolicLink(Path.Combine(hid, "subsystem"), Path.GetRelativePath(hid, hidBus));
            string chip = rig.ChipOf("corsaircpro", hid);
            File.WriteAllText(Path.Combine(chip, "pwm1"), "100");
        }

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        Assert.Equal(
            ["corsaircpro@0003:1B1C:0C10.0001/pwm1", "corsaircpro@0003:1B1C:0C10.0002/pwm1"],
            backend.DiscoverFans().Select(f => f.Id.Value).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void FullSpeed_IsNoTakeover()
    {
        if (!OperatingSystem.IsLinux())
            return;

        // nct6775 reads its own manual mode at PWM 255 back as 0 (reg_to_pwm_enable) - live on an NCT6797D at a curve's
        // 100 %. 0 is full speed on every driver: the safe direction, nothing to warn about.
        using var rig = new FakeSysfs();
        string chip = rig.Chip("nct6797");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        string enable = Path.Combine(chip, "pwm1_enable");
        File.WriteAllText(enable, "5");
        var id = new FanId("nct6797/pwm1");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        var warnings = new List<string>();
        backend.RuntimeWarning += warnings.Add;

        backend.SetPwm(id, 255);
        File.WriteAllText(enable, "0");
        backend.SetPwm(id, 200);
        Assert.Equal("1", File.ReadAllText(enable));    // written again all the same
        File.WriteAllText(enable, "0");
        backend.SetMode(id, FanMode.Manual);

        Assert.Empty(warnings);
    }

    [Fact]
    public void AChannelHandedBack_IsNoLongerWarnedAbout()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        string enable = Path.Combine(chip, "pwm1_enable");
        File.WriteAllText(enable, "2");
        var id = new FanId("testchip/pwm1");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        var warnings = new List<string>();
        backend.RuntimeWarning += warnings.Add;

        backend.SetPwm(id, 30);
        backend.SetMode(id, FanMode.Auto);              // LinFan itself hands it back …
        backend.SetPwm(id, 30);                         // … and takes it again: no takeover
        backend.RestoreDefaults();
        backend.SetPwm(id, 30);

        Assert.Empty(warnings);
    }

    [Fact]
    public void ASetPwmThatFailsAfterSwitchingToManual_HandsTheChannelBack_AndThrows()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        string pwm = Path.Combine(chip, "pwm1");
        File.WriteAllText(pwm, "40");
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "2");
        var id = new FanId("testchip/pwm1");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        // The value write fails after the enable write went through (a directory fails for root too, unlike a mode).
        File.Delete(pwm);
        Directory.CreateDirectory(pwm);

        Assert.ThrowsAny<Exception>(() => backend.SetPwm(id, 30));
        Assert.Equal("2", File.ReadAllText(Path.Combine(chip, "pwm1_enable"))); // not left manual on the old value
    }

    [Fact]
    public void ASetModeManualThatFails_HandsTheChannelBack_AndNamesAFailedHandBack()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        string enable = Path.Combine(chip, "pwm1_enable");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        File.WriteAllText(enable, "2");
        var id = new FanId("testchip/pwm1");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        // The enable file refuses every write: neither manual nor the way back to auto works.
        File.Delete(enable);
        Directory.CreateDirectory(enable);

        var ex = Assert.ThrowsAny<Exception>(() => backend.SetMode(id, FanMode.Manual));
        Assert.Equal("255", File.ReadAllText(Path.Combine(chip, "pwm1"))); // full speed as the safe state instead
        Assert.Contains("full speed", ex.Message); // the caller learns that auto failed as well
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AHeldChannel_IsNotHandedBack_ByRestoreOrDispose_WhileTheOthersAre(bool viaDispose)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "0");
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "2");
        File.WriteAllText(Path.Combine(chip, "pwm2"), "0");
        File.WriteAllText(Path.Combine(chip, "pwm2_enable"), "2");
        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        backend.SetHeldChannels(new HashSet<string> { "testchip/pwm1" });
        backend.SetPwm(new FanId("testchip/pwm1"), 255);
        backend.SetPwm(new FanId("testchip/pwm2"), 40);

        if (viaDispose)
            backend.Dispose();
        else
            backend.RestoreDefaults();

        Assert.Equal("1", File.ReadAllText(Path.Combine(chip, "pwm1_enable"))); // manual, not handed to auto
        Assert.Equal("255", File.ReadAllText(Path.Combine(chip, "pwm1")));
        Assert.Equal("2", File.ReadAllText(Path.Combine(chip, "pwm2_enable"))); // the other channel is restored
        Assert.Empty(backend.LastRestoreProblems);
        backend.Dispose();
    }

    [Fact]
    public void AHeldChannelNeverWritten_IsNotTouched_ByRestore()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "77");
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "1");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        backend.SetHeldChannels(new HashSet<string> { "testchip/pwm1" });

        backend.RestoreDefaults();

        Assert.Equal("1", File.ReadAllText(Path.Combine(chip, "pwm1_enable")));
        Assert.Equal("77", File.ReadAllText(Path.Combine(chip, "pwm1")));
    }

    [Fact]
    public void AFailedWriteToAHeldChannel_IsStillThrown_AndTheChannelIsNotHandedToAuto()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        string pwm = Path.Combine(chip, "pwm1");
        File.WriteAllText(pwm, "40");
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "2");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        backend.SetHeldChannels(new HashSet<string> { "testchip/pwm1" });

        // The value write fails after the enable write went through.
        File.Delete(pwm);
        Directory.CreateDirectory(pwm);

        Assert.ThrowsAny<Exception>(() => backend.SetPwm(new FanId("testchip/pwm1"), 255));
        Assert.Equal("1", File.ReadAllText(Path.Combine(chip, "pwm1_enable"))); // stays manual: the caller rewrites it
    }

    [Fact]
    public void AHeldChannelWhoseEnableWriteFails_IsRolledBackToManualFullSpeed_NeverToAuto()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        string enable = Path.Combine(chip, "pwm1_enable");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "0");
        File.WriteAllText(enable, "2");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        backend.SetHeldChannels(new HashSet<string> { "testchip/pwm1" });

        // The enable file refuses writes (a directory fails for root too): the value is written anyway, best effort.
        File.Delete(enable);
        Directory.CreateDirectory(enable);

        var ex = Assert.ThrowsAny<Exception>(() => backend.SetPwm(new FanId("testchip/pwm1"), 200));
        Assert.Equal("255", File.ReadAllText(Path.Combine(chip, "pwm1"))); // full speed, not the 200 asked for, not auto
        Assert.Contains("full speed", ex.Message); // the caller learns that the manual-mode write failed as well
    }

    [Fact]
    public void AManualWriteAfterDispose_IsRefused_TheChannelStaysOnAuto()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("testchip");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "2");
        var id = new FanId("testchip/pwm1");

        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        backend.SetPwm(id, 30);
        backend.Dispose();

        Assert.Throws<ObjectDisposedException>(() => backend.SetPwm(id, 10));
        Assert.Throws<ObjectDisposedException>(() => backend.SetMode(id, FanMode.Manual));
        backend.SetMode(id, FanMode.Auto); // the safe direction stays open
        Assert.Equal("2", File.ReadAllText(Path.Combine(chip, "pwm1_enable")));
        Assert.Equal("255", File.ReadAllText(Path.Combine(chip, "pwm1"))); // the hand-back's full speed, not the refused 10
    }

    /// <summary>
    /// thinkpad_acpi without fan_control=1 refuses every fan write with EPERM, root's included - which access(2) does
    /// not show. The channel is read-only then: the restore leaves it alone instead of reporting it as a failure at every
    /// start, and the backend says why.
    /// </summary>
    [Fact]
    public void Thinkpad_WithFanControlOff_IsReadOnly_AndSaysWhy()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("thinkpad");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "255");
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "0"); // full speed; an unlocked restore would write 2
        rig.ThinkpadFanControl("N");

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        var id = new FanId("thinkpad/pwm1");

        Assert.False(backend.CanControl(id));
        FanDescriptor fan = Assert.Single(backend.DiscoverFans());
        Assert.False(fan.CanControl);
        Assert.Equal(FanReadOnlyReason.DriverLocked, fan.ReadOnlyReason);
        Assert.Contains("fan_control=1", backend.StartupWarning);
        Assert.Throws<NotSupportedException>(() => backend.SetPwm(id, 30));
        backend.RestoreDefaults();
        Assert.Empty(backend.LastRestoreProblems);
        Assert.Equal("0", File.ReadAllText(Path.Combine(chip, "pwm1_enable"))); // a read-only channel is not written
    }

    /// <summary>
    /// A ThinkPad fan the EC still holds on a manual level (the module reloaded without fan_control while it was manual)
    /// cannot be released either - but it must not pass for restored.
    /// </summary>
    [Fact]
    public void Thinkpad_WithFanControlOff_OnAManualLevel_IsReportedByTheRestore()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("thinkpad");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "1");
        rig.ThinkpadFanControl("N");

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        backend.RestoreDefaults();

        string problem = Assert.Single(backend.LastRestoreProblems);
        Assert.StartsWith("thinkpad/pwm1: stays on a manual level", problem);
        Assert.Equal("1", File.ReadAllText(Path.Combine(chip, "pwm1_enable")));
    }

    [Theory]
    [InlineData("Y")]
    [InlineData(null)] // parameter not readable: the write check decides, as before
    public void Thinkpad_WithFanControlOnOrUnknown_IsControllable_WithoutAWarning(string? fanControl)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("thinkpad");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "2");
        if (fanControl is not null)
            rig.ThinkpadFanControl(fanControl);

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        Assert.True(backend.CanControl(new FanId("thinkpad/pwm1")));
        Assert.Null(Assert.Single(backend.DiscoverFans()).ReadOnlyReason);
        Assert.Null(backend.StartupWarning);
    }

    /// <summary>
    /// Without write access (e.g. no root) a channel is read-only for lack of rights. Root writes anyway. The file stays
    /// writable for someone (here its group, like root's 0644 in sysfs) - otherwise the driver offers no write at all.
    /// </summary>
    [Fact]
    public void Channel_WithoutWriteAccess_IsReadOnly_ForLackOfRights()
    {
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root")
            return;

        using var rig = new FakeSysfs();
        string pwm = Path.Combine(rig.Chip("nct6798"), "pwm1");
        File.WriteAllText(pwm, "40");
        File.SetUnixFileMode(pwm,
            UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead);

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        FanDescriptor fan = Assert.Single(backend.DiscoverFans());
        Assert.False(fan.CanControl);
        Assert.Equal(FanReadOnlyReason.NoWriteAccess, fan.ReadOnlyReason);
    }

    /// <summary>
    /// A pwm file without any write bit is one the driver does not take writes on (amdgpu RDNA3+ on the RX 9070 test box:
    /// 0444, no pwm1_enable; nct6683, corsair-psu). access(2) would let root through, the driver would refuse each
    /// write - the channel is read-only for everyone, with no control interface as the reason.
    /// </summary>
    [Fact]
    public void Channel_WithoutAnyWriteBit_IsReadOnly_WithoutAControlInterface_EvenForRoot()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("amdgpu");
        string pwm = Path.Combine(chip, "pwm1");
        File.WriteAllText(pwm, "0");
        File.SetUnixFileMode(pwm, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        File.WriteAllText(Path.Combine(chip, "fan1_input"), "0");

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        FanDescriptor fan = Assert.Single(backend.DiscoverFans());
        Assert.False(fan.CanControl);
        Assert.Equal(FanReadOnlyReason.NoControlInterface, fan.ReadOnlyReason);
        Assert.Throws<NotSupportedException>(() => backend.SetMode(fan.Id, FanMode.Manual));
        Assert.Throws<NotSupportedException>(() => backend.SetPwm(fan.Id, 100));
        Assert.Equal(FanMode.Auto, backend.GetMode(fan.Id));
    }

    /// <summary>
    /// A value file without write bits next to a writable pwmN_enable (amdgpu drops the two write bits independently):
    /// manual must be refused before the enable write - it would leave the fan unregulated, and the restore skips
    /// read-only channels. One that something else left manual is handed to the firmware by the restore.
    /// </summary>
    [Fact]
    public void ReadOnlyValueFile_WithAWritableEnable_RefusesManual_AndTheRestoreHandsItToAuto()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("amdgpu");
        string pwm = Path.Combine(chip, "pwm1");
        string enable = Path.Combine(chip, "pwm1_enable");
        File.WriteAllText(pwm, "80");
        File.SetUnixFileMode(pwm, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        File.WriteAllText(enable, "2");
        var id = new FanId("amdgpu/pwm1");

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        Assert.Throws<NotSupportedException>(() => backend.SetMode(id, FanMode.Manual));
        Assert.Equal("2", File.ReadAllText(enable).Trim());

        File.WriteAllText(enable, "1"); // left manual by another process
        backend.RestoreDefaults();
        Assert.Equal("2", File.ReadAllText(enable).Trim());
        Assert.Equal("80", File.ReadAllText(pwm).Trim());
        Assert.Empty(backend.LastRestoreProblems);

        File.WriteAllText(enable, "1"); // held (a pump): never handed to firmware auto
        backend.SetHeldChannels(new HashSet<string> { id.Value });
        backend.RestoreDefaults();
        Assert.Equal("1", File.ReadAllText(enable).Trim());
    }

    /// <summary>
    /// A channel without pwmN_enable (corsair-cpro, aquacomputer) has no mode to switch: manual is no error - calibration
    /// and the CLI's set start with it. Auto stays unsupported (the callers fall back to full speed on it), the mode
    /// reads Manual only while this instance drives the channel, and Dispose hands it back at full speed.
    /// </summary>
    [Fact]
    public void Channel_WithoutEnable_TakesManual_AndIsHandedBackAtFullSpeed()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string pwm = Path.Combine(rig.Chip("corsaircpro"), "pwm1");
        File.WriteAllText(pwm, "40");
        var id = new FanId("corsaircpro/pwm1");

        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        Assert.Equal(FanMode.Auto, backend.GetMode(id));

        backend.SetMode(id, FanMode.Manual);
        Assert.Equal(FanMode.Manual, backend.GetMode(id));
        Assert.Throws<NotSupportedException>(() => backend.SetMode(id, FanMode.Auto));
        backend.SetPwm(id, 90);
        Assert.Equal("90", File.ReadAllText(pwm).Trim());

        backend.Dispose();
        Assert.Equal("255", File.ReadAllText(pwm).Trim());
        Assert.Equal(FanMode.Auto, backend.GetMode(id));
        Assert.Throws<ObjectDisposedException>(() => backend.SetMode(id, FanMode.Manual));
    }

    /// <summary>A manual mode set on a channel without pwmN_enable counts as a write: Dispose restores it.</summary>
    [Fact]
    public void Channel_WithoutEnable_SetToManualOnly_IsRestoredByDispose()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string pwm = Path.Combine(rig.Chip("corsaircpro"), "pwm1");
        File.WriteAllText(pwm, "40");

        using (var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot))
            backend.SetMode(new FanId("corsaircpro/pwm1"), FanMode.Manual);

        Assert.Equal("255", File.ReadAllText(pwm).Trim());
    }

    /// <summary>
    /// Only 1 is manual and 2-5 hand control to the firmware. 0 runs the fan at full speed with nothing regulating it -
    /// never Auto; a value the driver gives another meaning is not guessed at.
    /// </summary>
    [Theory]
    [InlineData("0", FanMode.Manual)]
    [InlineData("1", FanMode.Manual)]
    [InlineData("2", FanMode.Auto)]
    [InlineData("5", FanMode.Auto)]
    [InlineData("7", null)]
    public void GetMode_ReadsTheEnableValue(string enable, FanMode? expected)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("nct6797");
        File.WriteAllText(Path.Combine(chip, "pwm1"), "40");
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), enable + "\n");
        var id = new FanId("nct6797/pwm1");

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        if (expected is { } mode)
            Assert.Equal(mode, backend.GetMode(id));
        else
            Assert.Throws<IOException>(() => backend.GetMode(id));
    }

    /// <summary>
    /// The test box as dumped live: the RX 9070's pwm1 takes no writes, the NCT6797D's channels are controllable and on
    /// SmartFan IV (enable 5) read as Auto. Its open AUXTIN1 (dumped at −128 °C) reads as no reading.
    /// </summary>
    [Fact]
    public void TestBoxTree_ClassifiesItsChannels()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        rig.ChipFromFixture("testbox-nct6797");
        rig.ChipFromFixture("testbox-amdgpu-rx9070");

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        FanDescriptor gpu = backend.DiscoverFans().Single(f => f.Id.Value == "amdgpu/pwm1");
        Assert.False(gpu.CanControl);
        Assert.Equal(FanReadOnlyReason.NoControlInterface, gpu.ReadOnlyReason);
        var board = backend.DiscoverFans().Where(f => f.Id.Value.StartsWith("nct6797/", StringComparison.Ordinal)).ToList();
        Assert.Equal(7, board.Count);
        Assert.All(board, f => Assert.True(f.CanControl));
        Assert.All(board, f => Assert.Equal(FanMode.Auto, backend.GetMode(f.Id)));
        Assert.True(double.IsNaN(backend.ReadValue(new SensorId("nct6797/temp4"))));
        Assert.Equal(-2.0, backend.ReadValue(new SensorId("nct6797/temp6")));     // AUXTIN3: odd, but no sentinel
    }

    /// <summary>
    /// A Super-I/O chip reports an open input as −128 °C, or 127/127.5 °C where its register ends - the test box's AUXTIN1
    /// flips between them. −128 is never a reading; 127 only once the channel has read −128, since a real saturated
    /// sensor ends there too. A GPU's or NVMe's 127 °C, and other drivers' values, stay temperatures.
    /// </summary>
    [Theory]
    [InlineData("nct6797", new long[] { -128000 }, double.NaN)]
    [InlineData("nct6797", new long[] { 127000 }, 127.0)]                  // could be a saturated sensor
    [InlineData("nct6797", new long[] { -128000, 127000 }, double.NaN)]    // flips: an open input
    [InlineData("nct6797", new long[] { -128000, 127500 }, double.NaN)]
    [InlineData("nct6797", new long[] { -128000, 45000 }, 45.0)]            // a real reading still reads
    [InlineData("nct6797", new long[] { -2000 }, -2.0)]
    [InlineData("nct6687", new long[] { -128000 }, double.NaN)]
    [InlineData("it8689", new long[] { -128000, 127000 }, double.NaN)]
    [InlineData("w83627dhg", new long[] { -128000 }, double.NaN)]
    [InlineData("f81866a", new long[] { -128000 }, double.NaN)]
    [InlineData("amdgpu", new long[] { -128000, 127000 }, 127.0)]
    [InlineData("nvme", new long[] { 127000 }, 127.0)]
    [InlineData("k10temp", new long[] { -128000 }, -128.0)]
    [InlineData("nct7802", new long[] { -128000, 127000 }, 127.0)]           // an I2C monitor, not a Super-I/O chip
    public void OpenSuperIoInput_IsNoReading_OnlyOnSuperIoChips(string chip, long[] raws, double expected)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string input = Path.Combine(rig.Chip(chip), "temp1_input");
        File.WriteAllText(input, raws[0] + "\n");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        var id = new SensorId($"{chip}/temp1");

        double value = double.NaN;
        foreach (long raw in raws)
        {
            File.WriteAllText(input, raw + "\n");
            value = backend.ReadValue(id);
        }

        if (double.IsNaN(expected))
            Assert.True(double.IsNaN(value), $"{chip} {string.Join(",", raws)}: {value}");
        else
            Assert.Equal(expected, value);
    }

    /// <summary>
    /// The driver's own fault flag wins over the value: 1 is no reading, for temperatures and speeds alike (a pump's
    /// faulted tach counts toward its unreadable bound). 0, or a fault file that does not read, leaves the value.
    /// </summary>
    [Theory]
    [InlineData("temp1", "45000", "1", double.NaN)]
    [InlineData("temp1", "45000", "0", 45.0)]
    [InlineData("temp1", "45000", "!unreadable", 45.0)]
    [InlineData("fan1", "1200", "1", double.NaN)]
    [InlineData("fan1", "1200", "0", 1200.0)]
    public void FaultFlag_One_IsNoReading_AnUnreadableFlagIsNoFault(string channel, string input, string fault, double expected)
    {
        if (!OperatingSystem.IsLinux() || (fault == "!unreadable" && !File.Exists("/proc/self/mem")))
            return;

        using var rig = new FakeSysfs();
        string chip = rig.Chip("lm75");
        File.WriteAllText(Path.Combine(chip, channel + "_input"), input);
        string faultPath = Path.Combine(chip, channel + "_fault");
        if (fault == "!unreadable")
            File.CreateSymbolicLink(faultPath, "/proc/self/mem");
        else
            File.WriteAllText(faultPath, fault);

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        double value = backend.ReadValue(new SensorId($"lm75/{channel}"));
        if (double.IsNaN(expected))
            Assert.True(double.IsNaN(value));
        else
            Assert.Equal(expected, value);
    }

    /// <summary>
    /// Through the real loop: an open input flipping between −128 and 127 °C never trips the fail-safe; a sensor that read
    /// near the limit and then saturates at 127 trips it as over-temperature, one the driver flags as faulty as blind
    /// (lost near the limit); a GPU at 127 °C as over-temperature.
    /// </summary>
    [Fact]
    public void Sentinels_ThroughTheControlLoop_TripOnlyWhereTheyShould()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string board = rig.Chip("nct6797");
        File.WriteAllText(Path.Combine(board, "pwm1"), "100");
        File.WriteAllText(Path.Combine(board, "pwm1_enable"), "5");
        File.WriteAllText(Path.Combine(board, "temp1_input"), "45000");   // the curve's source
        File.WriteAllText(Path.Combine(board, "temp2_input"), "60000");   // will read near the limit
        File.WriteAllText(Path.Combine(board, "temp2_fault"), "0");
        string open = Path.Combine(board, "temp4_input");
        string gpu = Path.Combine(rig.Chip("amdgpu"), "temp1_input");
        File.WriteAllText(gpu, "40000");
        var config = new AppConfig
        {
            FailSafeTempC = 90,
            Curves = [new CurveConfig
            {
                Id = "c", Name = "c", SourceSensorIds = ["nct6797/temp1"], SmoothingSeconds = 0,
                Points = [new CurvePoint(30, 20), new CurvePoint(80, 100)],
            }],
            Fans = [new FanConfig { FanId = "nct6797/pwm1", AssignedCurveId = "c" }],
        };

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        var loop = new ControlLoop(backend, backend);

        for (int i = 0; i < 10; i++)
        {
            File.WriteAllText(open, i % 2 == 0 ? "-128000" : "127000");
            Assert.False(loop.Tick(config).FailSafeTriggered);
        }

        File.WriteAllText(Path.Combine(board, "temp2_input"), "86000");
        Assert.False(loop.Tick(config).FailSafeTriggered);
        File.WriteAllText(Path.Combine(board, "temp2_input"), "127000");
        Assert.Equal(FailSafeState.OverTemperature, loop.Tick(config).FailSafe);

        File.WriteAllText(Path.Combine(board, "temp2_input"), "86000");
        loop.Tick(config);
        File.WriteAllText(Path.Combine(board, "temp2_fault"), "1");
        ControlTick lost = loop.Tick(config);
        for (int i = 0; i < 4; i++)
            lost = loop.Tick(config);                                     // the blind count needs a few ticks
        Assert.Equal(FailSafeState.Blind, lost.FailSafe);
        Assert.Contains("nct6797/temp2", lost.FailSafeReason);

        File.WriteAllText(Path.Combine(board, "temp2_input"), "50000");
        File.WriteAllText(Path.Combine(board, "temp2_fault"), "0");
        Assert.False(loop.Tick(config).FailSafeTriggered);
        File.WriteAllText(gpu, "127000");
        Assert.Equal(FailSafeState.OverTemperature, loop.Tick(config).FailSafe);
    }

    [Fact]
    public void FanControlOff_OnlyLocksTheThinkpadChip()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        File.WriteAllText(Path.Combine(rig.Chip("nct6798"), "pwm1"), "40");
        rig.ThinkpadFanControl("N"); // module loaded, but no thinkpad fan in this machine's hwmon

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        Assert.True(backend.CanControl(new FanId("nct6798/pwm1")));
        Assert.Null(backend.StartupWarning);
    }

    /// <summary>
    /// Each chip's channels carry the device its <c>device</c> link leads to: PCI ids, an nvme model, a class device's
    /// PCI parent - and no fingerprint wherever the link leads nowhere useful.
    /// </summary>
    [Fact]
    public void Device_FingerprintsWhatTheDeviceLinkLeadsTo()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/proc/self/mem"))
            return;

        using var rig = new FakeSysfs();
        BuildMachine(rig, linked: true);

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        var expected = new Dictionary<string, string?>
        {
            ["amdgpu"] = "pci:1002:1114:17aa:5129",
            ["k10temp"] = "pci:1022:124b:0000:0000",
            ["nvme"] = "nvme:KBG6AZNV1T02 LA KIOXIA",           // the space-padded model, trimmed; no serial
            ["mt7925_phy0"] = "pci:14c3:7925:17aa:e0f4",        // class device: its PCI parent, hex in lowercase
            ["nosub"] = "pci:8086:5678",                        // no subsystem ids at all
            ["thinkpad"] = null,                                // platform device: no ids
            ["acpitz"] = null,                                  // class device with an ACPI parent
            ["odd"] = null,                                     // "device" is a file, but no vendor
            ["drivetemp"] = null,                               // SCSI: vendor is text, not an id
            ["flaky"] = null,                                   // vendor unreadable (EIO)
            ["halfsub"] = null,                                 // one subsystem id only
            ["dangling"] = null,                                // link to nothing
            ["loop"] = null,                                    // link to itself
        };
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal),
            backend.DiscoverSensors().Select(s => s.Id.Value.Split('/')[0]).Distinct().Order(StringComparer.Ordinal));
        foreach (SensorDescriptor sensor in backend.DiscoverSensors())
        {
            string chip = sensor.Id.Value.Split('/')[0];
            Assert.Equal(new HardwareDevice(chip, expected[chip]), sensor.Device);
        }
        foreach (FanDescriptor fan in backend.DiscoverFans())
        {
            string chip = fan.Id.Value.Split('/')[0];
            Assert.Equal(new HardwareDevice(chip, expected[chip]), fan.Device);
        }
    }

    /// <summary>
    /// The model names an nvme drive only where the nvme driver's chip has one that reads; otherwise the PCI parent, or
    /// - for a model that exists but does not read - no fingerprint rather than one that differs from the usual.
    /// </summary>
    [Fact]
    public void Device_NvmeModel_OnlyForTheNvmeChip_AndOnlyWhenItReads()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/proc/self/mem"))
            return;

        using var rig = new FakeSysfs();
        foreach (string nvme in new[] { "nvme0", "nvme1" })
        {
            string pci = rig.Device($"pci0000:00/0000:00:02.{nvme[^1]}/0000:c{nvme[^1]}:00.0",
                ("vendor", "0x1e0f"), ("device", "0x000c"), ("subsystem_vendor", "0x1e0f"), ("subsystem_device", "0x0001"));
            string controller = rig.ClassDevice(pci, $"nvme/{nvme}");
            File.WriteAllText(Path.Combine(rig.ChipOf("nvme", controller), "temp1_input"), "40000");
            if (nvme == "nvme0")
                File.CreateSymbolicLink(Path.Combine(controller, "model"), "/proc/self/mem"); // nvme1 has no model
        }
        string otherPci = rig.Device("pci0000:00/0000:00:03.0", ("vendor", "0x10ec"), ("device", "0x8168"));
        string otherClass = rig.ClassDevice(otherPci, "other/other0", ("model", "Something"));
        File.WriteAllText(Path.Combine(rig.ChipOf("other", otherClass), "temp1_input"), "40000");

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        var devices = backend.DiscoverSensors().ToDictionary(s => s.Id.Value, s => s.Device);

        Assert.Equal(new HardwareDevice("nvme", null), devices["nvme@0000:c0:00.0/temp1"]);
        Assert.Equal(new HardwareDevice("nvme", "pci:1e0f:000c:1e0f:0001"), devices["nvme@0000:c1:00.0/temp1"]);
        Assert.Equal(new HardwareDevice("other", "pci:10ec:8168"), devices["other/temp1"]);
    }

    /// <summary>
    /// Fail-safe: the device is read next to the channels, never into them. Ids, names, controllability and the channel
    /// count are the same whether the chips have device links (fingerprints, broken links, unreadable ids) or none.
    /// </summary>
    [Fact]
    public void Device_NeverChangesTheChannels()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/proc/self/mem"))
            return;

        using var plain = new FakeSysfs();
        BuildMachine(plain, linked: false);
        using var linked = new FakeSysfs();
        BuildMachine(linked, linked: true);

        using var withoutLinks = new LinuxHwmonBackend(plain.HwmonRoot, plain.ModuleRoot);
        using var withLinks = new LinuxHwmonBackend(linked.HwmonRoot, linked.ModuleRoot);

        Assert.Equal(13 * 2, withoutLinks.DiscoverSensors().Count);
        Assert.Equal(13, withoutLinks.DiscoverFans().Count);
        Assert.Equal(Channels(withoutLinks), Channels(withLinks));
        // No link, no fingerprint - but every channel still names its chip.
        Assert.All(withoutLinks.DiscoverSensors(), s => Assert.Equal(new HardwareDevice(Chip(s.Id.Value), null), s.Device));
        Assert.All(withoutLinks.DiscoverFans(), f => Assert.Equal(new HardwareDevice(Chip(f.Id.Value), null), f.Device));

        static string Chip(string id) => id.Split('/')[0];

        static IEnumerable<string> Channels(LinuxHwmonBackend backend) =>
            backend.DiscoverSensors().Select(s => $"{s.Id.Value} '{s.Name}' {s.Kind} {s.Unit}")
                .Concat(backend.DiscoverFans().Select(f =>
                    $"{f.Id.Value} '{f.Name}' {f.CanControl} {backend.CanControl(f.Id)} {f.Tachometer?.Value} {f.ReadOnlyReason}"));
    }

    /// <summary>
    /// The dev ThinkPad's chips plus the odd cases, one chip per kind of <c>device</c> link, each with a temperature, a
    /// tachometer and a PWM channel. Without <paramref name="linked"/> the same chips have no device link at all.
    /// </summary>
    private static void BuildMachine(FakeSysfs rig, bool linked)
    {
        string gpu = rig.Device("pci0000:00/0000:00:08.1/0000:c5:00.0",
            ("vendor", "0x1002"), ("device", "0x1114"), ("subsystem_vendor", "0x17aa"), ("subsystem_device", "0x5129"));
        string cpu = rig.Device("pci0000:00/0000:00:18.3",
            ("vendor", "0x1022"), ("device", "0x124b"), ("subsystem_vendor", "0x0000"), ("subsystem_device", "0x0000"));
        string ssdPci = rig.Device("pci0000:00/0000:00:02.4/0000:c1:00.0",
            ("vendor", "0x1e0f"), ("device", "0x000c"), ("subsystem_vendor", "0x1e0f"), ("subsystem_device", "0x0001"));
        string ssd = rig.ClassDevice(ssdPci, "nvme/nvme0",
            ("model", "KBG6AZNV1T02 LA KIOXIA                  "), ("serial", "SERIAL-NEVER-READ"));
        string wifiPci = rig.Device("pci0000:00/0000:00:02.2/0000:c3:00.0",
            ("vendor", "0x14C3"), ("device", "0x7925"), ("subsystem_vendor", "0x17AA"), ("subsystem_device", "0xE0F4"));
        string wifi = rig.ClassDevice(wifiPci, "ieee80211/phy0", ("macaddress", "00:11:22:33:44:55"));
        string noSub = rig.Device("pci0000:00/0000:00:01.3", ("vendor", "0x8086"), ("device", "0x5678"));
        string thinkpad = rig.Device("platform/thinkpad_hwmon", ("modalias", "platform:thinkpad_hwmon"));
        string acpi = rig.Device("LNXSYSTM:00/LNXSYBUS:01/LNXTHERM:00", ("hid", "LNXTHERM"));
        string thermalZone = rig.ClassDevice(acpi, "thermal_zone0", ("type", "acpitz"));
        string odd = rig.Device("platform/odd.0", ("device", "0x1234"));
        string scsi = rig.Device("pci0000:00/0000:00:17.0/ata1/host0/target0:0:0/0:0:0:0",
            ("vendor", "ATA     "), ("model", "Samsung SSD 860 "));
        string flaky = rig.Device("pci0000:00/0000:00:01.1", ("device", "0x14ee"));
        File.CreateSymbolicLink(Path.Combine(flaky, "vendor"), "/proc/self/mem");
        string halfSub = rig.Device("pci0000:00/0000:00:01.2",
            ("vendor", "0x8086"), ("device", "0x1234"), ("subsystem_vendor", "0x8086"));

        foreach ((string chip, string device) in new[]
                 {
                     ("amdgpu", gpu), ("k10temp", cpu), ("nvme", ssd), ("mt7925_phy0", wifi), ("nosub", noSub),
                     ("thinkpad", thinkpad), ("acpitz", thermalZone), ("odd", odd), ("drivetemp", scsi),
                     ("flaky", flaky), ("halfsub", halfSub),
                 })
            AddChannels(linked ? rig.ChipOf(chip, device) : rig.Chip(chip));

        string dangling = rig.Chip("dangling");
        string loop = rig.Chip("loop");
        if (linked)
        {
            File.CreateSymbolicLink(Path.Combine(dangling, "device"), "../../devices/gone");
            File.CreateSymbolicLink(Path.Combine(loop, "device"), "device");
        }
        AddChannels(dangling);
        AddChannels(loop);

        static void AddChannels(string chipDir)
        {
            File.WriteAllText(Path.Combine(chipDir, "temp1_input"), "45000");
            File.WriteAllText(Path.Combine(chipDir, "fan1_input"), "1800");
            File.WriteAllText(Path.Combine(chipDir, "pwm1"), "40");
            File.WriteAllText(Path.Combine(chipDir, "pwm1_enable"), "2");
        }
    }

    // --- Rescan ---------------------------------------------------------------

    /// <summary>A hwmon directory with a given number, one temperature, one speed sensor and one PWM channel.</summary>
    private static string HwmonDir(FakeSysfs rig, string hwmon, string chip, string pwm = "40")
    {
        string dir = Path.Combine(rig.HwmonRoot, hwmon);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "name"), chip);
        File.WriteAllText(Path.Combine(dir, "temp1_input"), "45000");
        File.WriteAllText(Path.Combine(dir, "fan1_input"), "1800");
        File.WriteAllText(Path.Combine(dir, "pwm1"), pwm);
        File.WriteAllText(Path.Combine(dir, "pwm1_enable"), "2");
        return dir;
    }

    [Fact]
    public void Rescan_AddsAChipLoadedAfterTheStart_AndKeepsTheKnownIds()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        HwmonDir(rig, "hwmon0", "k10temp");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        var before = backend.DiscoverSensors().ToList();
        Assert.DoesNotContain(backend.DiscoverFans(), f => f.Id.Value.StartsWith("nct", StringComparison.Ordinal));
        Assert.Null(backend.Rescan());

        HwmonDir(rig, "hwmon1", "nct6799");

        HardwareRescan found = backend.Rescan()!;
        Assert.Equal([new FanId("nct6799/pwm1")], found.Appeared);
        Assert.Empty(found.SensorsBack); // new sensors are not ones that came back
        Assert.All(before, known => Assert.Contains(known, backend.DiscoverSensors()));
        Assert.Contains(backend.DiscoverFans(), f => f.Id == new FanId("nct6799/pwm1"));
        Assert.Equal(45.0, backend.ReadValue(new SensorId("nct6799/temp1")));
        Assert.Null(backend.Rescan());
    }

    /// <summary>
    /// A second chip of a known name must not rename the first: its ids are in the config and in the loop. The newcomer
    /// gets a key of its own (here its hwmon name - the fake has no bus address).
    /// </summary>
    [Fact]
    public void Rescan_SecondChipOfAKnownName_GetsItsOwnKey_AndLeavesTheFirstAlone()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        HwmonDir(rig, "hwmon0", "fanctl");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        HwmonDir(rig, "hwmon1", "fanctl");

        Assert.NotNull(backend.Rescan());

        Assert.Equal(new[] { "fanctl/pwm1", "hwmon1/pwm1" },
            backend.DiscoverFans().Select(f => f.Id.Value).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// The kernel hands a freed hwmon number to the next device. The fan that went away stays listed but must not write
    /// into the files that now belong to another device; the newcomer is added under its own ids.
    /// </summary>
    [Fact]
    public void Rescan_DirectoryTakenOverByAnotherDevice_DetachesTheOldChannels()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string dir = HwmonDir(rig, "hwmon0", "usbfan");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        var old = new FanId("usbfan/pwm1");
        backend.SetPwm(old, 100);

        Directory.Delete(dir, recursive: true);
        HwmonDir(rig, "hwmon0", "amdgpu", pwm: "77");

        HardwareRescan found = backend.Rescan()!;
        Assert.Equal([old], found.Lost);
        Assert.Equal([new FanId("amdgpu/pwm1")], found.Appeared);
        Assert.Contains(backend.DiscoverFans(), f => f.Id == old); // never removed
        Assert.True(double.IsNaN(backend.ReadValue(new SensorId("usbfan/temp1"))));
        Assert.Throws<IOException>(() => backend.SetPwm(old, 200));
        Assert.Throws<IOException>(() => backend.GetMode(old));
        backend.RestoreDefaults(); // skips the detached channel, but names it ...
        Assert.Contains(backend.LastRestoreProblems, p => p.StartsWith("usbfan/pwm1:", StringComparison.Ordinal));
        Assert.Equal("77", File.ReadAllText(Path.Combine(dir, "pwm1")).Trim()); // ... and never writes the new owner's file
        Assert.Equal("2", File.ReadAllText(Path.Combine(dir, "pwm1_enable")).Trim());
        Assert.Contains(backend.DiscoverFans(), f => f.Id == new FanId("amdgpu/pwm1"));
    }

    [Fact]
    public void Rescan_DeviceThatComesBack_TakesOverItsIds()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string dir = HwmonDir(rig, "hwmon0", "usbfan");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        var fan = new FanId("usbfan/pwm1");

        Directory.Delete(dir, recursive: true);
        HardwareRescan lost = backend.Rescan()!;
        Assert.Equal([fan], lost.Lost); // detached, but listed as before
        Assert.Equal(new[] { "usbfan/fan1", "usbfan/temp1" }, lost.SensorsLost.Select(s => s.Value).Order(StringComparer.Ordinal));
        Assert.Empty(lost.SensorsBack);
        Assert.Throws<IOException>(() => backend.SetPwm(fan, 120));

        string back = HwmonDir(rig, "hwmon3", "usbfan");
        HardwareRescan returned = backend.Rescan()!;
        Assert.Equal([fan], returned.Appeared); // same ids, new paths, unknown state
        Assert.Equal(new[] { "usbfan/fan1", "usbfan/temp1" }, returned.SensorsBack.Select(s => s.Value).Order(StringComparer.Ordinal));
        Assert.Empty(returned.SensorsLost);

        backend.SetPwm(fan, 120);
        Assert.Equal("120", File.ReadAllText(Path.Combine(back, "pwm1")).Trim());
        Assert.Single(backend.DiscoverFans());
    }

    /// <summary>A sensor-only driver unloaded and loaded again between two rescans, under another hwmon number, is reported back.</summary>
    [Fact]
    public void Rescan_SensorChipReloadedWithinOneRescan_IsReportedBack()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string dir = Path.Combine(rig.HwmonRoot, "hwmon0");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "name"), "spd5118");
        File.WriteAllText(Path.Combine(dir, "temp1_input"), "30000");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        Directory.Delete(dir, recursive: true);
        string again = Path.Combine(rig.HwmonRoot, "hwmon4");
        Directory.CreateDirectory(again);
        File.WriteAllText(Path.Combine(again, "name"), "spd5118");
        File.WriteAllText(Path.Combine(again, "temp1_input"), "31000");

        HardwareRescan found = backend.Rescan()!;
        Assert.Equal([new SensorId("spd5118/temp1")], found.SensorsBack);
        Assert.Empty(found.SensorsLost);
        Assert.Equal(31.0, backend.ReadValue(new SensorId("spd5118/temp1")));
    }

    /// <summary>
    /// A USB HID controller plugged in again gets a new address (per-connection counter): as the only detached chip of
    /// its name it still takes over its ids - a pump on it keeps its config entry and protection.
    /// </summary>
    [Fact]
    public void Rescan_DeviceBackWithAnotherAddress_TakesOverItsIds_WhenItIsTheOnlyOneOfItsName()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string first = rig.ChipOf("corsaircpro", rig.Device("usb1/0003:1B1C:0C10.0005"));
        File.WriteAllText(Path.Combine(first, "pwm1"), "40");
        File.WriteAllText(Path.Combine(first, "pwm1_enable"), "1");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        var fan = new FanId("corsaircpro/pwm1");
        File.Delete(Path.Combine(rig.HwmonRoot, "hwmon0")); // unplugged
        Assert.Equal([fan], backend.Rescan()!.Lost);

        string again = rig.ChipOf("corsaircpro", rig.Device("usb1/0003:1B1C:0C10.0006"));
        File.WriteAllText(Path.Combine(again, "pwm1"), "40");
        File.WriteAllText(Path.Combine(again, "pwm1_enable"), "1");

        Assert.Equal([fan], backend.Rescan()!.Appeared);
        Assert.Single(backend.DiscoverFans());
        backend.SetPwm(fan, 150);
        Assert.Equal("150", File.ReadAllText(Path.Combine(again, "pwm1")).Trim());
    }

    /// <summary>A name that does not read right now must not detach a chip: the loop would lose control of its fans.</summary>
    [Fact]
    public void Rescan_UnreadableName_KeepsTheChip()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string dir = HwmonDir(rig, "hwmon0", "nct6799");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        File.Delete(Path.Combine(dir, "name"));

        Assert.Null(backend.Rescan());
        backend.SetPwm(new FanId("nct6799/pwm1"), 90);
        Assert.Equal("90", File.ReadAllText(Path.Combine(dir, "pwm1")).Trim());
    }

    /// <summary>
    /// An address that does not resolve right now is no other device: the chip stays (re-added under a new key, a pump's
    /// channel would lose its protection), and a new directory whose address does not resolve waits.
    /// </summary>
    [Fact]
    public void Rescan_UnresolvableAddress_KeepsTheChip_AndAddsNothing()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string device = rig.Device("pci0000:00/0000:c5:00.0", ("vendor", "0x1002"), ("device", "0x1114"));
        string dir = rig.ChipOf("amdgpu", device);
        File.WriteAllText(Path.Combine(dir, "pwm1"), "40");
        File.WriteAllText(Path.Combine(dir, "pwm1_enable"), "2");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        File.Delete(Path.Combine(dir, "device"));
        File.CreateSymbolicLink(Path.Combine(dir, "device"), "device"); // a loop: never resolves

        string other = HwmonDir(rig, "hwmon9", "amdgpu");
        File.CreateSymbolicLink(Path.Combine(other, "device"), "device");

        Assert.Null(backend.Rescan());
        backend.SetPwm(new FanId("amdgpu/pwm1"), 90);
        Assert.Equal("90", File.ReadAllText(Path.Combine(dir, "pwm1")).Trim());
        Assert.Single(backend.DiscoverFans());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoDimmSensors_AreKeyedByTheirSlot_WhateverBusNumberTheSmbusGot(bool shifted)
    {
        // The SMBus controller's adapters get their numbers in registration order - another driver first shifts them.
        using var rig = new FakeSysfs();
        int port0 = shifted ? 9 : 5;
        rig.Device($"pci0000:00/0000:00:14.0/i2c-{port0 + 1}");                  // port 2, registered after port 0
        foreach (string slot in new[] { "0050", "0052" })
        {
            string client = rig.Device($"pci0000:00/0000:00:14.0/i2c-{port0}/{port0}-{slot}");
            File.WriteAllText(Path.Combine(rig.ChipOf("spd5118", client), "temp1_input"), "41000");
        }

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        Assert.Equal(
            ["spd5118@0000:00:14.0-i2c0-0050/temp1", "spd5118@0000:00:14.0-i2c0-0052/temp1"],
            backend.DiscoverSensors().Select(d => d.Id.Value).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ADimmBehindAMux_IsKeyedThroughIt()
    {
        // A pca954x on the SMBus (an i2c client itself) with its own adapters below.
        using var rig = new FakeSysfs();
        foreach (string channel in new[] { "i2c-12", "i2c-13" })
        {
            string client = rig.Device($"pci0000:00/0000:00:1f.4/i2c-0/0-0070/{channel}/{channel[4..]}-0050");
            File.WriteAllText(Path.Combine(rig.ChipOf("jc42", client), "temp1_input"), "38000");
        }

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        Assert.Equal(
            ["jc42@0000:00:1f.4-i2c0-0070-i2c0-0050/temp1", "jc42@0000:00:1f.4-i2c0-0070-i2c1-0050/temp1"],
            backend.DiscoverSensors().Select(d => d.Id.Value).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ADimmBelowAPlatformController_KeepsItsBusNumber()
    {
        // An LPSS designware's own name carries a probe-order number: nothing stable to key by.
        using var rig = new FakeSysfs();
        foreach (string slot in new[] { "0050", "0051" })
        {
            string client = rig.Device($"pci0000:00/0000:00:15.0/i2c_designware.1/i2c-2/2-{slot}");
            File.WriteAllText(Path.Combine(rig.ChipOf("spd5118", client), "temp1_input"), "40000");
        }

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        Assert.Equal(["spd5118@2-0050/temp1", "spd5118@2-0051/temp1"],
            backend.DiscoverSensors().Select(d => d.Id.Value).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ADimmWhoseAdaptersCannotBeListed_IsNotTakenForAnotherDevice()
    {
        // A read that fails for a moment is "cannot tell": the rescan must not detach the chip and add it under the
        // bus-number form (a curve source would read nothing).
        using var rig = new FakeSysfs();
        string controller = rig.Device("pci0000:00/0000:00:14.0");
        foreach (string slot in new[] { "0050", "0051" })
        {
            string client = rig.Device($"pci0000:00/0000:00:14.0/i2c-5/5-{slot}");
            File.WriteAllText(Path.Combine(rig.ChipOf("spd5118", client), "temp1_input"), "40000");
        }
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        File.SetUnixFileMode(controller, UnixFileMode.UserWrite | UnixFileMode.UserExecute); // listable no more
        try
        {
            Assert.Null(backend.Rescan());
        }
        finally
        {
            File.SetUnixFileMode(controller, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Assert.Equal(40.0, backend.ReadValue(new SensorId("spd5118@0000:00:14.0-i2c0-0050/temp1")));
    }

    [Fact]
    public void AnI2cChipWithFans_KeepsItsKey()
    {
        // A fan id must not change - a pump's protection hangs on it.
        using var rig = new FakeSysfs();
        foreach (string addr in new[] { "002e", "002f" })
        {
            string client = rig.Device($"pci0000:00/0000:00:14.0/i2c-3/3-{addr}");
            string chip = rig.ChipOf("emc2305", client);
            File.WriteAllText(Path.Combine(chip, "pwm1"), "128");
        }

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        Assert.Equal(["emc2305@3-002e/pwm1", "emc2305@3-002f/pwm1"],
            backend.DiscoverFans().Select(f => f.Id.Value).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("/sys/devices/pci0000:00/0000:c5:00.0")]
    [InlineData("/sys/devices/platform/nct6775.2592")]
    [InlineData("/sys/devices/pci0000:00/0000:00:14.0/i2c-5/6-0050")]   // a client not on the adapter it names
    public void AnythingButAnI2cClient_KeepsItsAddress(string device)
    {
        Assert.True(LinuxHwmonBackend.TryStableI2cAddress(device, out string? address));
        Assert.Null(address);
    }

    // --- output mode (DC / PWM) ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData("0", FanOutputMode.Dc)]
    [InlineData("1", FanOutputMode.Pwm)]
    [InlineData("2", null)]    // not in the hwmon ABI
    [InlineData("", null)]
    [InlineData(null, null)]   // a driver without the file
    public void OutputModeOf_ReadsPwmMode_AndNothingEverWritesIt(string? content, FanOutputMode? expected)
    {
        using var sys = new FakeSysfs();
        string dir = sys.Chip("nct6775");
        File.WriteAllText(Path.Combine(dir, "pwm1"), "128");
        File.WriteAllText(Path.Combine(dir, "pwm1_enable"), "5");
        string mode = Path.Combine(dir, "pwm1_mode");
        if (content is not null)
            File.WriteAllText(mode, content);
        var id = new FanId("nct6775/pwm1");
        using (var backend = new LinuxHwmonBackend(sys.HwmonRoot, sys.ModuleRoot))
        {
            Assert.Equal(id, Assert.Single(backend.DiscoverFans()).Id); // the mode file is no channel of its own
            Assert.Equal(expected, backend.OutputModeOf(id));
            Assert.Null(backend.OutputModeOf(new FanId("nct6775/pwm9")));

            backend.SetPwm(id, 100);
            backend.RestoreDefaults();
        }
        if (content is null)
            Assert.False(File.Exists(mode));
        else
            Assert.Equal(content, File.ReadAllText(mode));
    }

    [Fact]
    public void OutputModeOf_FollowsTheFile()
    {
        using var sys = new FakeSysfs();
        string dir = sys.Chip("nct6775");
        File.WriteAllText(Path.Combine(dir, "pwm1"), "128");
        string mode = Path.Combine(dir, "pwm1_mode");
        File.WriteAllText(mode, "0");
        using var backend = new LinuxHwmonBackend(sys.HwmonRoot, sys.ModuleRoot);
        var id = new FanId("nct6775/pwm1");
        Assert.Equal(FanOutputMode.Dc, backend.OutputModeOf(id));

        File.WriteAllText(mode, "1");

        Assert.Equal(FanOutputMode.Pwm, backend.OutputModeOf(id));
    }
}
