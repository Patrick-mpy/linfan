// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Hardware.Linux;
using Xunit;

namespace LinFan.Hardware.Linux.Tests;

/// <summary>The processor and its throttle point from <c>/proc/cpuinfo</c> and <c>coretemp</c> (<see cref="LinuxCpu"/>).</summary>
public sealed class LinuxCpuTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("linfan-cpu-").FullName;
    private string CpuInfo => Path.Combine(_root, "cpuinfo");
    private string Hwmon => Path.Combine(_root, "hwmon");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void WriteCpuInfo(string vendor, string name) => File.WriteAllText(CpuInfo,
        $"processor\t: 0\nvendor_id\t: {vendor}\ncpu family\t: 25\nmodel name\t: {name}\n\n" +
        $"processor\t: 1\nvendor_id\t: {vendor}\nmodel name\t: Other\n\n");

    private void AddChip(string dir, string name, string? crit)
    {
        string chip = Path.Combine(Hwmon, dir);
        Directory.CreateDirectory(chip);
        File.WriteAllText(Path.Combine(chip, "name"), name + "\n");
        if (crit is not null)
            File.WriteAllText(Path.Combine(chip, "temp1_crit"), crit + "\n");
    }

    [Fact]
    public void Intel_TakesTjMaxFromCoretemp()
    {
        WriteCpuInfo("GenuineIntel", "13th Gen Intel(R) Core(TM) i7-13700K");
        AddChip("hwmon0", "acpitz", "120000");
        AddChip("hwmon1", "coretemp", "100000");
        Assert.Equal(new CpuThermal("13th Gen Intel(R) Core(TM) i7-13700K", 100), LinuxCpu.Detect(CpuInfo, Hwmon));
    }

    [Fact]
    public void Intel_WithoutCoretemp_OrAnImplausibleCrit_HasNoThrottlePoint()
    {
        WriteCpuInfo("GenuineIntel", "Intel(R) Core(TM) i5");
        Assert.Equal(new CpuThermal("Intel(R) Core(TM) i5", null), LinuxCpu.Detect(CpuInfo, Hwmon));
        AddChip("hwmon0", "coretemp", "0");
        Assert.Null(LinuxCpu.Detect(CpuInfo, Hwmon)!.ThrottleTempC);
    }

    [Fact]
    public void Amd_UsesTheModelTable_NotACritOfAnotherChip()
    {
        WriteCpuInfo("AuthenticAMD", "AMD Ryzen 7 7800X3D 8-Core Processor");
        AddChip("hwmon0", "coretemp", "100000"); // never read for an AMD CPU
        Assert.Equal(89, LinuxCpu.Detect(CpuInfo, Hwmon)!.ThrottleTempC);

        WriteCpuInfo("AuthenticAMD", "AMD Ryzen 7 7840HS w/ Radeon 780M Graphics");
        Assert.Equal(new CpuThermal("AMD Ryzen 7 7840HS w/ Radeon 780M Graphics", null), LinuxCpu.Detect(CpuInfo, Hwmon));
    }

    [Fact]
    public void Detect_WithoutAnyName_OrFile_IsNull()
    {
        Assert.Null(LinuxCpu.Detect(CpuInfo, Hwmon)); // no file
        File.WriteAllText(CpuInfo, "processor\t: 0\nvendor_id\t: ARM\n");
        Assert.Null(LinuxCpu.Detect(CpuInfo, Hwmon));
    }
}
