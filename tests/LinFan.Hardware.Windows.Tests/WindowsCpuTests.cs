// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Hardware.Windows;
using Xunit;

namespace LinFan.Hardware.Windows.Tests;

/// <summary>The processor from the registry's name and vendor (<see cref="WindowsCpu"/>).</summary>
public class WindowsCpuTests
{
    [Fact]
    public void AKnownAmdModel_GetsItsThrottlePoint() =>
        Assert.Equal(new CpuThermal("AMD Ryzen 7 7800X3D 8-Core Processor", 89),
            WindowsCpu.From("AMD Ryzen 7 7800X3D 8-Core Processor", "AuthenticAMD"));

    [Theory]
    [InlineData("AMD Ryzen 7 7840HS w/ Radeon 780M Graphics", "AuthenticAMD")] // not in the table
    [InlineData("13th Gen Intel(R) Core(TM) i7-13700K", "GenuineIntel")]       // Tjmax only in an MSR
    [InlineData("AMD Ryzen 9 7950X 16-Core Processor", "GenuineIntel")]        // the vendor decides, not the name
    public void OtherProcessors_HaveNoThrottlePoint(string name, string vendor) =>
        Assert.Equal(new CpuThermal(name, null), WindowsCpu.From(name, vendor));

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void ANamelessProcessor_IsNone(string? name) => Assert.Null(WindowsCpu.From(name, "AuthenticAMD"));
}
