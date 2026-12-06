// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Services;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;
using Xunit;

namespace LinFan.App.Tests;

public sealed class CalibrationRampTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(128, 50)]
    [InlineData(255, 100)]
    public void AFan_RunsForward_AsItsRampClimbs(int pwm, double percent) =>
        Assert.Equal(percent, CalibrationRamp.Percent(CalibrationPhase.Measuring, pwm, pump: false), 0);

    [Fact]
    public void APump_RunsForward_AsItsRampWalksDown()
    {
        Assert.Equal(0, CalibrationRamp.Percent(CalibrationPhase.Measuring, 255, pump: true));
        Assert.Equal(100, CalibrationRamp.Percent(CalibrationPhase.Measuring, PumpProtection.MinPwm, pump: true));
        double half = CalibrationRamp.Percent(CalibrationPhase.Measuring, (255 + PumpProtection.MinPwm) / 2, pump: true);
        Assert.InRange(half, 49, 51);
    }

    // The daemon reports the start with PWM 0, which a pump's ramp would read as its end.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BeforeTheFirstStep_NothingIsDone(bool pump) =>
        Assert.Equal(0, CalibrationRamp.Percent(CalibrationPhase.Starting, 0, pump));

    [Fact]
    public void OutsideTheRamp_StaysWithinTheBar()
    {
        Assert.Equal(100, CalibrationRamp.Percent(CalibrationPhase.Measuring, 0, pump: true));
        Assert.Equal(0, CalibrationRamp.Percent(CalibrationPhase.Measuring, -5, pump: false));
        Assert.Equal(100, CalibrationRamp.Percent(CalibrationPhase.Measuring, 300, pump: false));
    }
}
