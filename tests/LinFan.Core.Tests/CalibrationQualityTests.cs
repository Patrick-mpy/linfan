// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary><see cref="CalibrationQuality"/> reports a series whose turning steps do not rise with the PWM.</summary>
public class CalibrationQualityTests
{
    private static CalibrationSample[] Series(params (int Pwm, int Rpm)[] steps) =>
        steps.Select(s => new CalibrationSample((byte)s.Pwm, s.Rpm)).ToArray();

    [Fact]
    public void ARisingSeries_HasNoDrop() =>
        Assert.Empty(CalibrationQuality.FindDrops(Series((0, 0), (32, 900), (64, 1100), (96, 1300))));

    [Fact]
    public void AStepBelowItsPredecessor_IsReported()
    {
        // The stored CPU series of a start boost: 64 -> 1474 but 96 -> 1392.
        IReadOnlyList<CalibrationDrop> drops =
            CalibrationQuality.FindDrops(Series((0, 0), (32, 1403), (64, 1474), (96, 1392), (128, 1665)));

        CalibrationDrop drop = Assert.Single(drops);
        Assert.Equal((64, 1474, 96, 1392), (drop.Previous.Pwm, drop.Previous.Rpm, drop.Sample.Pwm, drop.Sample.Rpm));
    }

    [Theory]
    [InlineData(1000, 951, false)]   // 49 RPM: within the 50 RPM margin
    [InlineData(1000, 949, true)]    // 51 RPM
    [InlineData(2000, 1901, false)]  // 99 RPM: within 5 % of 2000
    [InlineData(2000, 1899, true)]   // 101 RPM
    public void TheNoiseMargin_IsTheLargerOfFiftyRpmAndFivePercent(int before, int after, bool reported) =>
        Assert.Equal(reported, CalibrationQuality.FindDrops(Series((32, before), (64, after))).Count == 1);

    [Fact]
    public void AStandingStep_IsNotComparedAndDoesNotHideALaterDrop()
    {
        // 32 stands (a tach dropout after the start); 96 is lower than 64.
        IReadOnlyList<CalibrationDrop> drops =
            CalibrationQuality.FindDrops(Series((0, 0), (32, 900), (64, 1500), (96, 0), (128, 1000)));

        CalibrationDrop drop = Assert.Single(drops); // 128 (1000) after 64 (1500); the standing 96 is skipped
        Assert.Equal(128, drop.Sample.Pwm);
    }

    [Fact]
    public void TheRunOutBeforeTheFirstStandingStep_IsNotASeries()
    {
        // Still turning down from its auto speed at the first steps (see DrivenSamples): not a drop.
        Assert.Empty(CalibrationQuality.FindDrops(Series((0, 1500), (32, 600), (64, 0), (96, 800), (128, 1000))));
    }

    [Fact]
    public void AnEmptyOrTinySeries_HasNoDrop()
    {
        Assert.Empty(CalibrationQuality.FindDrops([]));
        Assert.Empty(CalibrationQuality.FindDrops(Series((0, 900))));
    }
}
