// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary>The device actions' temperature watchdog (<see cref="TemperatureGuard"/>).</summary>
public class TemperatureGuardTests
{
    private const string Blind = "keine Temperatur (Test)";

    [Fact]
    public void UnterDerGrenze_SetztDenBlindZählerZurück()
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 60);

        Assert.Equal(0, TemperatureGuard.Check(hw, 90, blindGuards: 2, Blind));
    }

    [Fact]
    public void AnDerGrenze_BrichtSofortAb_MitTemperaturUndGrenze()
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 90);

        var ex = Assert.Throws<OverTemperatureException>(() => TemperatureGuard.Check(hw, 90, 0, Blind));
        Assert.Equal((90.0, 90.0), (ex.TemperatureC, ex.LimitC));
    }

    [Fact]
    public void OhneLesbareTemperatur_ZähltHoch_UndBrichtBeimViertenMalAb_MitDerNachrichtDesAufrufers()
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", double.NaN);

        int blind = 0;
        for (int i = 1; i < TemperatureGuard.MaxBlindGuards; i++)
            Assert.Equal(i, blind = TemperatureGuard.Check(hw, 90, blind, Blind));

        var ex = Assert.Throws<NoTemperatureReadingException>(() => TemperatureGuard.Check(hw, 90, blind, Blind));
        Assert.Equal(Blind, ex.Message);
        Assert.Equal(4, TemperatureGuard.MaxBlindGuards);
    }
}
