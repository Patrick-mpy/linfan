// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Hardware.Linux;
using Xunit;

namespace LinFan.Hardware.Linux.Tests;

/// <summary>The firmware's chassis type as the setup assistant's suggestion (<see cref="LinuxChassis"/>).</summary>
public class LinuxChassisTests
{
    [Theory]
    [InlineData(9, CaseType.Laptop)]
    [InlineData(10, CaseType.Laptop)]   // notebook - the ThinkPads
    [InlineData(31, CaseType.Laptop)]   // convertible
    [InlineData(3, CaseType.Tower)]     // desktop
    [InlineData(23, CaseType.Server)]   // rack mount
    [InlineData(13, null)]              // all in one: none of LinFan's case types
    [InlineData(2, null)]               // unknown
    public void FromSmbios_MapsTheChassisType(int type, CaseType? expected) =>
        Assert.Equal(expected, LinuxChassis.FromSmbios(type));

    [Theory]
    [InlineData("10\n", CaseType.Laptop)]
    [InlineData("garbage", null)]
    [InlineData("", null)]
    public void Detect_ReadsTheFile_AndNeverThrows(string content, CaseType? expected)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, content);
            Assert.Equal(expected, LinuxChassis.Detect(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Detect_WithoutTheFile_GivesNone() =>
        Assert.Null(LinuxChassis.Detect(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "chassis_type")));
}
