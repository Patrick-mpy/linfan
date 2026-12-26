// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.Versioning;
using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using Xunit;

namespace LinFan.Hardware.Linux.Tests;

/// <summary>
/// A channel goes back to the firmware's own auto mode (SmartFan IV's 5 on a Nuvoton chip the BIOS set up), not always
/// to 2 - Thermal Cruise there, with target temperatures the BIOS often leaves at 0 °C. The mode a channel had before
/// LinFan wrote it is kept for the boot in a file, so a later process hands back to it too.
/// </summary>
[SupportedOSPlatform("linux")]
public class LinuxAutoModeTests
{
    private static readonly FanId Pwm1 = new("nct6797/pwm1");

    private static string AutoModesPath(FakeSysfs rig) =>
        Path.Combine(Path.GetDirectoryName(rig.HwmonRoot)!, "run", "auto-modes");

    private static string NuvotonChip(FakeSysfs rig, string chip = "nct6797", string enable = "5")
    {
        string dir = rig.Chip(chip);
        File.WriteAllText(Path.Combine(dir, "pwm1"), "120");
        File.WriteAllText(Path.Combine(dir, "pwm1_enable"), enable);
        return dir;
    }

    private static string Enable(string chip) => File.ReadAllText(Path.Combine(chip, "pwm1_enable"));

    [Theory]
    [InlineData("nct6797", "5", "5")]   // SmartFan IV: the BIOS's curve
    [InlineData("nct6797", "2", "2")]
    [InlineData("nct6775", "4", "4")]   // SmartFan III
    [InlineData("nct6797", "3", "2")]   // Fan Speed Cruise holds a speed whatever the temperature: not handed back to
    [InlineData("nct6797", "0", "2")]   // full speed, nothing regulating
    [InlineData("nct6797", "1", "2")]   // manual: possibly a crashed run's
    [InlineData("it8728", "5", "2")]    // another driver: only 2 is known to be auto
    public void TheHandBack_GoesToTheAutoModeFoundAtTheScan(string chipName, string found, string expected)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = NuvotonChip(rig, chipName, found);
        var id = new FanId($"{chipName}/pwm1");
        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        backend.SetPwm(id, 40);
        backend.RestoreDefaults();
        Assert.Equal(expected, Enable(chip));

        backend.SetPwm(id, 40);
        backend.SetMode(id, FanMode.Auto);
        Assert.Equal(expected, Enable(chip));

        backend.SetPwm(id, 40);
        backend.Dispose();
        Assert.Equal(expected, Enable(chip));
    }

    /// <summary>
    /// A firmware that takes a stopped fan over may see no reason to start it (an NCT6776 held PWM 0 below its target
    /// temperature), so every way back leads over full speed.
    /// </summary>
    [Fact]
    public void AFanLinFanStopped_IsHandedBackFromFullSpeed()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = NuvotonChip(rig);
        string pwm = Path.Combine(chip, "pwm1");
        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        backend.SetPwm(Pwm1, 0);
        backend.SetMode(Pwm1, FanMode.Auto);
        Assert.Equal(("255", "5"), (File.ReadAllText(pwm), Enable(chip)));

        backend.SetPwm(Pwm1, 0);
        backend.RestoreDefaults();
        Assert.Equal(("255", "5"), (File.ReadAllText(pwm), Enable(chip)));

        // A killed daemon's fan: the CLI's restore wrote nothing itself, the mode alone tells.
        backend.SetPwm(Pwm1, 0);
        new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot).RestoreDefaults();
        Assert.Equal(("255", "2"), (File.ReadAllText(pwm), Enable(chip)));   // no record of the 5 without its file

        backend.SetPwm(Pwm1, 0);
        backend.Dispose();
        Assert.Equal(("255", "5"), (File.ReadAllText(pwm), Enable(chip)));
    }

    /// <summary>
    /// The mode is no proof the fan is fast: nct6775 may still report 0 (full speed) from its cache after a low value, and
    /// a firmware that took the fan over by itself did so at LinFan's low value.
    /// </summary>
    [Theory]
    [InlineData("0")]
    [InlineData("5")]
    [InlineData("garbage")]                       // unreadable
    public void ADrivenFan_IsHandedBackFromFullSpeed_WhateverItsModeReads(string mode)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = NuvotonChip(rig);
        string pwm = Path.Combine(chip, "pwm1");
        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        foreach (Action handBack in new Action[]
            { () => backend.SetMode(Pwm1, FanMode.Auto), backend.RestoreDefaults, backend.Dispose })
        {
            backend.SetPwm(Pwm1, 0);
            File.WriteAllText(Path.Combine(chip, "pwm1_enable"), mode);
            handBack();
            Assert.Equal(("255", "5"), (File.ReadAllText(pwm), Enable(chip)));
        }
    }

    /// <summary>A process that did not drive the fan (the CLI's auto after a killed run) cannot tell: full speed, once.</summary>
    [Fact]
    public void AFanWhoseModeCannotBeRead_GetsFullSpeedOnce_NotWithEveryTick()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = NuvotonChip(rig, enable: "garbage");
        string pwm = Path.Combine(chip, "pwm1");
        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        backend.SetMode(Pwm1, FanMode.Auto);
        Assert.Equal(("255", "2"), (File.ReadAllText(pwm), Enable(chip)));

        File.WriteAllText(pwm, "90");                                          // the firmware's own value
        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "garbage");
        backend.SetMode(Pwm1, FanMode.Auto);
        Assert.Equal(("90", "2"), (File.ReadAllText(pwm), Enable(chip)));

        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "garbage");
        backend.RestoreDefaults();                                             // a restore relies on nothing before it
        Assert.Equal("255", File.ReadAllText(pwm));
    }

    /// <summary>A driver that keeps reading manual is not driven to full speed every tick; a later manual is raised.</summary>
    [Fact]
    public void AFanReadingManualAfterItsHandBack_IsRaisedAgain_OnlyOnceItsModeReadAuto()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = NuvotonChip(rig);
        string pwm = Path.Combine(chip, "pwm1"), enable = Path.Combine(chip, "pwm1_enable");
        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        backend.SetPwm(Pwm1, 0);
        backend.SetMode(Pwm1, FanMode.Auto);

        File.WriteAllText(pwm, "90");
        File.WriteAllText(enable, "1");                 // the driver never says auto
        backend.SetMode(Pwm1, FanMode.Auto);
        Assert.Equal("90", File.ReadAllText(pwm));

        backend.SetMode(Pwm1, FanMode.Auto);            // reads auto
        File.WriteAllText(pwm, "0");
        File.WriteAllText(enable, "1");                 // another program stops the fan
        backend.SetMode(Pwm1, FanMode.Auto);
        Assert.Equal(("255", "5"), (File.ReadAllText(pwm), Enable(chip)));
    }

    [Fact]
    public void AHandBackThatFailedAltogether_IsMadeUpFor_FromFullSpeed()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/dev/full"))
            return;

        using var rig = new FakeSysfs();
        string chip = NuvotonChip(rig);
        string pwm = Path.Combine(chip, "pwm1"), enable = Path.Combine(chip, "pwm1_enable");
        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        backend.SetPwm(Pwm1, 0);
        foreach (string file in new[] { pwm, enable })
        {
            File.Delete(file);
            File.CreateSymbolicLink(file, "/dev/full");
        }
        Assert.ThrowsAny<Exception>(() => backend.SetMode(Pwm1, FanMode.Auto));

        File.Delete(pwm);
        File.WriteAllText(pwm, "0");
        File.Delete(enable);
        File.WriteAllText(enable, "1");
        backend.SetMode(Pwm1, FanMode.Auto);

        Assert.Equal("255", File.ReadAllText(pwm));
        Assert.NotEqual("1", Enable(chip));
    }

    /// <summary>Full speed after the auto mode would come too late: the firmware has taken the low value over then.</summary>
    [Fact]
    public void TheFullSpeed_GoesOutBeforeTheAutoMode()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = NuvotonChip(rig);
        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        backend.SetPwm(Pwm1, 0);
        // Both files the same one: it ends up holding the last write.
        File.Delete(Path.Combine(chip, "pwm1"));
        File.CreateSymbolicLink(Path.Combine(chip, "pwm1"), Path.Combine(chip, "pwm1_enable"));

        backend.SetMode(Pwm1, FanMode.Auto);

        Assert.Equal("5", Enable(chip).Trim());
    }

    [Fact]
    public void AFanThatTakesNoFullSpeed_StillGoesToTheFirmware_AndIsNamed()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/dev/full"))
            return;

        using var rig = new FakeSysfs();
        string chip = NuvotonChip(rig);
        string pwm = Path.Combine(chip, "pwm1");
        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        var warnings = new List<string>();
        backend.RuntimeWarning += warnings.Add;
        backend.SetPwm(Pwm1, 0);
        File.Delete(pwm);
        File.CreateSymbolicLink(pwm, "/dev/full");

        backend.SetMode(Pwm1, FanMode.Auto);
        Assert.Equal("5", Enable(chip));
        Assert.Contains("full speed not settable", Assert.Single(warnings));

        backend.SetMode(Pwm1, FanMode.Manual);
        backend.RestoreDefaults();
        Assert.Equal("5", Enable(chip));
        Assert.Contains("full speed not settable", Assert.Single(backend.LastRestoreProblems));
    }

    [Fact]
    public void AFanTheFirmwareAlreadyHas_KeepsItsValue()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = NuvotonChip(rig);
        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        backend.SetMode(Pwm1, FanMode.Auto);   // the loop, every tick, for a fan without a curve
        backend.RestoreDefaults();

        Assert.Equal(("120", "5"), (File.ReadAllText(Path.Combine(chip, "pwm1")), Enable(chip)));
    }

    [Fact]
    public void TheFirstProcessThatWrites_RecordsTheMode_AndALaterOneHandsBackToIt()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = NuvotonChip(rig);
        string file = AutoModesPath(rig);

        using (var reader = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot, file))
            reader.GetMode(Pwm1);
        Assert.False(File.Exists(file));                // a process that only reads records nothing

        var first = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot, file);
        first.SetPwm(Pwm1, 40);
        Assert.Equal("nct6797/pwm1\t-\t5\n", File.ReadAllText(file));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));

        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "2"); // what an older LinFan's restore left
        var second = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot, file);
        second.SetPwm(Pwm1, 40);
        Assert.Equal("nct6797/pwm1\t-\t5\n", File.ReadAllText(file)); // an entry is never overwritten
        second.RestoreDefaults();
        Assert.Equal("5", Enable(chip));

        File.WriteAllText(Path.Combine(chip, "pwm1_enable"), "1"); // the CLI restore behind ExecStopPost= after a crash
        using var restore = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot, file);
        restore.RestoreDefaults();
        Assert.Equal("5", Enable(chip));
    }

    [Theory]
    [InlineData("nct6797/pwm1\t-\t3\n")]            // not an auto mode of the driver
    [InlineData("nct6797/pwm1\t-\t1\n")]
    [InlineData("nct6797/pwm1\tnct6775.2592\t5\n")] // another device than the one at this id now
    [InlineData("nct6797/pwm9\t-\t5\n")]            // no such channel
    [InlineData("garbage\n")]
    public void AnEntryThatDoesNotFit_IsIgnored(string content)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = NuvotonChip(rig, enable: "2");
        string file = AutoModesPath(rig);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot, file);
        backend.SetPwm(Pwm1, 40);
        backend.RestoreDefaults();

        Assert.Equal("2", Enable(chip));
    }

    [Fact]
    public void AFileOthersCouldWrite_IsNotTrusted()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = NuvotonChip(rig, enable: "2");
        string file = AutoModesPath(rig);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "nct6797/pwm1\t-\t5\n");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherWrite);

        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot, file);
        backend.SetPwm(Pwm1, 40);
        backend.RestoreDefaults();

        Assert.Equal("2", Enable(chip));
    }

    [Fact]
    public void AKraken3Channel_HasNoAutoModeToHandBackTo_AndGoesToFullSpeed()
    {
        if (!OperatingSystem.IsLinux())
            return;

        // nzxt-kraken3: 2 uploads the driver's own curve, zero-filled until userspace sets its points.
        using var rig = new FakeSysfs();
        string chip = NuvotonChip(rig, "z53", "2");
        var id = new FanId("z53/pwm1");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        backend.SetPwm(id, 40);
        Assert.Throws<NotSupportedException>(() => backend.SetMode(id, FanMode.Auto));
        backend.RestoreDefaults();

        Assert.Equal("0", Enable(chip));                // the driver's full speed
    }
    [Fact]
    public void AReloadedDriver_KeepsTheModeRecordedBeforeIt()
    {
        if (!OperatingSystem.IsLinux())
            return;

        // nct6775 keeps its registers over a reload: the scan after it finds LinFan's own manual, not the BIOS's 5.
        using var rig = new FakeSysfs();
        string chip = NuvotonChip(rig);
        string file = AutoModesPath(rig);
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot, file);
        backend.SetPwm(Pwm1, 40);

        Directory.Delete(chip, recursive: true);
        Assert.Equal([Pwm1], backend.Rescan()!.Lost);
        string reloaded = NuvotonChip(rig, enable: "1");
        HardwareRescan back = backend.Rescan()!;
        Assert.Equal([Pwm1], back.Appeared);
        Assert.True(back.AppearedStateUnknown); // a device that came back powered up: the daemon brings it to a known state

        backend.RestoreDefaults();
        Assert.Equal("5", Enable(reloaded));
        Assert.Equal("nct6797/pwm1\t-\t5\n", File.ReadAllText(file));
    }

    [Fact]
    public void AKraken3HandBackWhoseModeWriteFails_IsReported()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var rig = new FakeSysfs();
        string chip = NuvotonChip(rig, "z53", "2");
        var id = new FanId("z53/pwm1");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        backend.SetPwm(id, 40);

        string enable = Path.Combine(chip, "pwm1_enable");
        File.Delete(enable);
        Directory.CreateDirectory(enable);              // fails for root too
        backend.RestoreDefaults();

        Assert.Equal("255", File.ReadAllText(Path.Combine(chip, "pwm1")));
        Assert.Contains(backend.LastRestoreProblems, p => p.StartsWith("z53/pwm1:", StringComparison.Ordinal));
    }
}
