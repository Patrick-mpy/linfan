// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary>The fail-safe limit suggested for a processor (<see cref="FailSafeSuggestion"/>).</summary>
public class FailSafeSuggestionTests
{
    [Theory]
    [InlineData(95, 98)]
    [InlineData(89, 92)]
    [InlineData(100, 103)]
    [InlineData(105, 105)] // a laptop CPU at 105 °C: never above what setFailSafeTemp accepts
    [InlineData(null, 90)]
    public void For_LiesThreeDegreesAboveTheThrottlePoint_AtMost105(int? throttle, int expected) =>
        Assert.Equal(expected, FailSafeSuggestion.For(throttle));

    [Fact]
    public void For_AnUnknownCpu_IsTheDefault()
    {
        Assert.Equal((int)AppConfig.DefaultFailSafeTempC, FailSafeSuggestion.For((CpuThermal?)null));
        Assert.Equal((int)AppConfig.DefaultFailSafeTempC, FailSafeSuggestion.For(new CpuThermal("Some CPU", null)));
    }

    [Theory]
    [InlineData("AMD Ryzen 7 7800X3D 8-Core Processor", 89)]
    [InlineData("AMD Ryzen 9 7950X 16-Core Processor", 95)]
    [InlineData("AMD Ryzen 7 9800X3D 8-Core Processor", 95)] // Zen 5 X3D: unlike Zen 4 X3D
    [InlineData("AMD Ryzen 7 5800X 8-Core Processor", 90)]
    [InlineData("AMD Ryzen 5 5600X 6-Core Processor", 95)]
    [InlineData("AMD Ryzen 5 7600", 95)]
    [InlineData("AMD Ryzen 7 7800X3D", 89)]
    public void AmdThrottleTempC_KnowsTheConfirmedDesktopModels(string name, int expected) =>
        Assert.Equal(expected, FailSafeSuggestion.AmdThrottleTempC(name));

    [Theory]
    [InlineData("AMD Ryzen 7 7840HS w/ Radeon 780M Graphics")] // mobile
    [InlineData("AMD Ryzen 7 PRO 7745 8-Core Processor")]       // PRO
    [InlineData("AMD Ryzen 7 2700X Eight-Core Processor")]      // Tctl offset
    [InlineData("AMD Ryzen Threadripper 1950X 16-Core Processor")]
    [InlineData("AMD Ryzen 5 5600G with Radeon Graphics")]      // APU
    [InlineData("AMD Ryzen 7 5700X3D 8-Core Processor")]        // not confirmed
    [InlineData("AMD Ryzen 9 7950X3DX")]                        // no such model: no prefix match
    [InlineData("Intel(R) Core(TM) i7-13700K")]
    [InlineData("")]
    [InlineData(null)]
    public void AmdThrottleTempC_LeavesEverythingElseUnknown(string? name) =>
        Assert.Null(FailSafeSuggestion.AmdThrottleTempC(name));
}
