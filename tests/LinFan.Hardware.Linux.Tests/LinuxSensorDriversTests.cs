// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.Versioning;
using LinFan.Core.Models;
using Xunit;

namespace LinFan.Hardware.Linux.Tests;

/// <summary>
/// The Super-I/O drivers do not load by themselves: a desktop board without one shows neither its fans nor its
/// temperatures. The daemon names what is missing; loading is the setup assistant's root step outside the sandbox.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxSensorDriversTests : IDisposable
{
    private readonly FakeSysfs _rig = new();
    private readonly string _chassis = Path.GetTempFileName();

    public LinuxSensorDriversTests() => File.WriteAllText(_chassis, "3\n"); // desktop

    public void Dispose()
    {
        _rig.Dispose();
        File.Delete(_chassis);
    }

    private SensorDriverHint? Diagnose() => LinuxSensorDrivers.Diagnose(_rig.HwmonRoot, _rig.ModuleRoot, _chassis);

    [Fact]
    public void ADesktopWithoutASuperIoChip_LacksItsDriver()
    {
        _rig.Chip("k10temp");                               // the CPU's sensor loads by itself
        _rig.Chip("amdgpu");

        Assert.Equal(new SensorDriverHint(SensorDriverProblem.NotLoaded), Diagnose());
    }

    [Theory]
    [InlineData("nct6797")]
    [InlineData("it8728")]
    [InlineData("nct6687")]
    public void ABoundChip_NeedsNothing(string chip)
    {
        _rig.Chip("k10temp");
        _rig.Chip(chip);

        Assert.Null(Diagnose());
    }

    [Fact]
    public void ALoadedDriverWithoutAChip_IsNamed()
    {
        // it87 next to an ACPI firmware that claims the chip's registers: loading again would not help.
        Directory.CreateDirectory(Path.Combine(_rig.ModuleRoot, "it87"));

        Assert.Equal(new SensorDriverHint(SensorDriverProblem.LoadedWithoutChip, "it87"), Diagnose());
    }

    [Theory]
    [InlineData("10")]   // a laptop: its fans hang off the embedded controller, whose drivers load by themselves
    [InlineData("1")]    // "other": a VM
    [InlineData("35")]   // a mini PC
    [InlineData("13")]   // an all-in-one
    [InlineData("")]     // a board without DMI
    public void AMachineThatIsNoDesktopOrServer_IsLeftAlone(string chassis)
    {
        // A root prompt there would most likely end in "no chip".
        File.WriteAllText(_chassis, chassis);

        Assert.Null(Diagnose());
    }

    [Theory]
    [InlineData("dell_smm")]
    [InlineData("asus_wmi_sensors")]
    [InlineData("asusec")]
    public void TheBoardsFansReadAnotherWay_NeedNoSuperIoDriver(string chip)
    {
        _rig.Chip(chip);

        Assert.Null(Diagnose());
    }

    private readonly List<string> _modprobe = [];

    /// <summary>A modprobe whose <paramref name="loads"/> driver binds <paramref name="chip"/>; others fail or load empty.</summary>
    private int Load(string? loads = null, string chip = "nct6797", string? emptyLoad = null, string? busy = null)
    {
        string file = Path.Combine(_rig.ModuleRoot, "modules-load.d", "linfan.conf");
        return LinuxSensorDrivers.Load(TextWriter.Null, TextWriter.Null, _rig.HwmonRoot, _rig.ModuleRoot, file, args =>
        {
            _modprobe.Add(string.Join(' ', args));
            string driver = args[^1];
            if (args[0] == "-r")
                return (0, "");
            if (driver == loads)
            {
                _rig.Chip(chip);
                return (0, "");
            }
            if (driver == emptyLoad)
                return (0, "");
            return (1, driver == busy ? "modprobe: ERROR: could not insert 'it87': Device or resource busy" : "No such device");
        });
    }

    private string Recorded() => File.ReadAllText(Path.Combine(_rig.ModuleRoot, "modules-load.d", "linfan.conf"));

    [Fact]
    public void Load_TriesTheDriversInTurn_AndRecordsTheOneThatFindsAChip()
    {
        Assert.Equal(0, Load(loads: "it87", chip: "it8728"));

        Assert.Equal(["nct6775", "it87"], _modprobe);
        Assert.EndsWith("it87\n", Recorded());
    }

    [Fact]
    public void Load_UnloadsADriverThatBoundNothing_OnlyIfItLoadedIt()
    {
        Directory.CreateDirectory(Path.Combine(_rig.ModuleRoot, "it87")); // loaded before - by someone else

        Load(loads: "nct6683", chip: "nct6687", emptyLoad: "nct6775");

        Assert.Contains("-r nct6775", _modprobe);
        Assert.DoesNotContain("-r it87", _modprobe);
    }

    /// <summary>A chip bound by <paramref name="module"/>, linked as sysfs does (<c>device/driver/module</c>).</summary>
    private void BoundBy(string chip, string module)
    {
        string driver = Path.Combine(_rig.Chip(chip), "device", "driver");
        Directory.CreateDirectory(driver);
        Directory.CreateSymbolicLink(Path.Combine(driver, "module"), $"../../../../module/{module}");
    }

    [Fact]
    public void Load_RecordsAChipAlreadyBound()
    {
        // Loaded by hand: without the record it is gone after a reboot.
        BoundBy("nct6797", "nct6775");

        Assert.Equal(0, Load());

        Assert.Empty(_modprobe);
        Assert.EndsWith("nct6775\n", Recorded());
    }

    [Fact]
    public void Load_RecordsNoDriverFromOutsideTheKernel()
    {
        // nct6687d registers "nct6687": recording the in-tree nct6683 would load both at boot, racing for the chip.
        BoundBy("nct6687", "nct6687");

        Assert.Equal(0, Load());

        Assert.False(File.Exists(Path.Combine(_rig.ModuleRoot, "modules-load.d", "linfan.conf")));
    }

    [Fact]
    public void Load_WithoutAChip_SaysSo()
    {
        Assert.Equal(LinuxSensorDrivers.NoChipExitCode, Load());
        Assert.Equal(LinuxSensorDrivers.Candidates, _modprobe);
    }

    [Fact]
    public void Load_NamesAResourceConflict()
    {
        Assert.Equal(LinuxSensorDrivers.ResourceConflictExitCode, Load(busy: "it87"));
    }

    [Fact]
    public void Load_ThatCannotRecord_Fails()
    {
        // Bound now, gone after a reboot: not a success.
        Directory.CreateDirectory(Path.Combine(_rig.ModuleRoot, "modules-load.d", "linfan.conf"));

        Assert.Equal(1, Load(loads: "nct6775"));
    }

    [Theory]
    [InlineData("nct6797", "nct6775")]
    [InlineData("nct6687", "nct6683")]
    [InlineData("it8688", "it87")]
    [InlineData("w83667hg", "w83627ehf")]
    [InlineData("f71889fg", "f71882fg")]
    [InlineData("k10temp", null)]
    public void EachChip_BelongsToItsDriver(string chip, string? driver) =>
        Assert.Equal(driver, LinuxSensorDrivers.DriverOf(chip));

    [Fact]
    public void Persist_CreatesTheFileAndItsDirectory()
    {
        string file = Path.Combine(_rig.ModuleRoot, "etc", "modules-load.d", "linfan.conf");

        LinuxSensorDrivers.Persist("nct6775", file);

        Assert.Equal("nct6775", File.ReadAllLines(file)[^1]);
        Assert.StartsWith("#", File.ReadAllLines(file)[0]);
    }

    [Fact]
    public void Persist_AddsTheDriver_KeepingWhatIsThere()
    {
        string file = Path.Combine(_rig.ModuleRoot, "linfan.conf");
        File.WriteAllLines(file, ["# mine", "nct6775"]);

        LinuxSensorDrivers.Persist("it87", file);
        LinuxSensorDrivers.Persist("it87", file);

        Assert.Equal(["# mine", "nct6775", "it87"], File.ReadAllLines(file));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            File.GetUnixFileMode(file));
    }
}
