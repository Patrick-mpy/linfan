// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using Xunit;

namespace LinFan.App.Tests;

/// <summary>Which words the calibration texts use for a set of devices (<see cref="CalibrationWording"/>).</summary>
public sealed class CalibrationWordingTests
{
    [Theory]
    [InlineData(3, 0, "")]
    [InlineData(3, 1, "Pump")]
    [InlineData(2, 2, "Pumps")]
    [InlineData(1, 1, "Pumps")]
    [InlineData(0, 0, "")]
    public void Mix_PicksFansPumpsOrBoth(int devices, int pumps, string expected) =>
        Assert.Equal(expected, CalibrationWording.Mix(devices, pumps));

    [Fact]
    public void Names_QuotesEachName() =>
        Assert.Equal("„CPU“, „Front“", CalibrationWording.Names(["CPU", "Front"]));
}
