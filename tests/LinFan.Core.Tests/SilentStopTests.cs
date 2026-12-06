// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary>The silent stop's shared rules: eligibility, floor, kick and the 0 % zone - null-safe, never throwing.</summary>
public class SilentStopTests
{
    private static FanCalibration Cal(byte start = 64, byte? stop = 0, int minRpm = 400, string? tach = "rpm",
        params CalibrationSample[] samples) => new()
        {
            StartPwm = start,
            MinRpm = minRpm,
            MaxRpm = 2000,
            Tachometer = tach,
            StopPwm = stop,
            Samples = samples,
        };

    private static FanConfig Fan(FanCalibration? cal, bool stopAtZero = true, bool pump = false, byte minPwm = 30) =>
        new() { FanId = "f", StopAtZero = stopAtZero, IsPump = pump, MinPwm = minPwm, Calibration = cal };

    [Fact]
    public void AnEligibleFan_HasStopEvidence_AndItsSpeedFromTheCalibrationsSensor()
    {
        Assert.True(SilentStop.IsEligible(Fan(Cal()), "rpm"));
    }

    public static TheoryData<string, FanConfig?, string?, bool> NotEligible => new()
    {
        { "no fan", null, "rpm", false },
        { "switch off", Fan(Cal(), stopAtZero: false), "rpm", false },
        { "pump", Fan(Cal(), pump: true), "rpm", false },
        { "runs as a pump", Fan(Cal()), "rpm", true },
        { "no calibration", Fan(null), "rpm", false },
        { "no stop evidence", Fan(Cal(stop: null)), "rpm", false },
        { "no safe start", Fan(Cal(start: FanCalibration.NoSafeStart)), "rpm", false },
        { "start 0", Fan(Cal(start: 0)), "rpm", false },
        { "never turned", Fan(Cal(minRpm: 0)), "rpm", false },
        { "stop at the start", Fan(Cal(start: 64, stop: 64)), "rpm", false },
        { "stop above the start", Fan(Cal(start: 64, stop: 80)), "rpm", false },
        { "no recorded sensor", Fan(Cal(tach: null)), "rpm", false },
        { "no sensor now", Fan(Cal()), null, false },
        { "another sensor now", Fan(Cal()), "other", false },
    };

    [Theory]
    [MemberData(nameof(NotEligible))]
    public void AnyDoubt_IsNotEligible(string why, FanConfig? fan, string? tach, bool runsAsPump)
    {
        Assert.False(SilentStop.IsEligible(fan, tach, runsAsPump), why);
    }

    [Fact]
    public void ACalibrationWithoutASeries_IsReadWithoutThrowing()
    {
        FanCalibration cal = Cal() with { Samples = null! };

        Assert.True(SilentStop.IsEligible(Fan(cal), "rpm"));
        Assert.Equal((byte)128, SilentStop.KickPwm(cal));
    }

    [Fact]
    public void TheFloor_IsTheStartPoint_OnlyWithStopEvidence()
    {
        Assert.Equal((byte)64, SilentStop.Floor(Fan(Cal())));
        Assert.Equal((byte)80, SilentStop.Floor(Fan(Cal(), minPwm: 80)));            // a higher minimum stays
        Assert.Equal((byte)30, SilentStop.Floor(Fan(Cal(), stopAtZero: false)));
        Assert.Equal((byte)30, SilentStop.Floor(Fan(Cal(stop: null))));
        Assert.Equal((byte)30, SilentStop.Floor(Fan(Cal(), pump: true)));          // the pump's floor is PumpProtection's
    }

    [Theory]
    // thinkpad_acpi-like levels: 96 and 128 turn the fan at one speed, so the kick is 160 - the first sample a step above
    // the start where it turned clearly faster.
    [InlineData(96, 2000, 160)]
    // The next faster sample above start + 32 lies off the margin: it is taken, not start + 32.
    [InlineData(200, 3000, 255)]
    public void TheKick_IsTheFirstSampleAStepAboveTheStart_ThatTurnedFaster(int start, int minRpm, int kick)
    {
        CalibrationSample[] stepped =
        [
            new(0, 0), new(32, 0), new(64, 0), new(96, 2000), new(128, 2000), new(160, 3000), new(192, 3000),
            new(200, 3000), new(224, 4500), new(255, 4500),
        ];

        Assert.Equal((byte)kick, SilentStop.KickPwm(Cal(start: (byte)start, minRpm: minRpm, samples: stepped)));
    }

    [Fact]
    public void OnDellSmmLevels_StartPlusAStepIsStillTheStartsLevel_SoTheKickIsTheNextLevel()
    {
        // dell_smm rounds to the closest of its levels 128 PWM apart: 160 is still the level of 128.
        CalibrationSample[] levels =
        [
            new(0, 0), new(32, 0), new(64, 0), new(96, 0), new(128, 2500), new(160, 2500), new(192, 4800),
            new(224, 4800), new(255, 4800),
        ];

        Assert.Equal((byte)192, SilentStop.KickPwm(Cal(start: 128, minRpm: 2500, samples: levels)));
    }

    [Fact]
    public void TheKick_SkipsASampleThatDidNotTurn()
    {
        FanCalibration cal = Cal(start: 64, samples: [new(64, 400), new(96, 0), new(128, 1200)]);

        Assert.Equal((byte)128, SilentStop.KickPwm(cal));
    }

    [Theory]
    [InlineData(100, 164)]
    [InlineData(220, 255)]
    public void WithoutASample_TheKickLiesTwoStepsAboveTheStart_AtMostFullSpeed(int start, int kick)
    {
        Assert.Equal((byte)kick, SilentStop.KickPwm(Cal(start: (byte)start)));
    }

    [Fact]
    public void WithoutAStartPoint_TheKickIsFullSpeed()
    {
        Assert.Equal((byte)255, SilentStop.KickPwm(null));
        Assert.Equal((byte)255, SilentStop.KickPwm(Cal(start: FanCalibration.NoSafeStart)));
    }

    [Theory]
    [InlineData(30, 0, true)]
    [InlineData(39.9, 0, true)]
    [InlineData(40, 0, false)]     // at the first point above 0 %
    [InlineData(30, 0.1, false)]   // not exactly 0 - even though it rounds to PWM 0
    [InlineData(90, 0, false)]     // falling back to 0 when hot
    public void TheStopZone_IsTheLeadingZeroOnly(double temp, double percent, bool inZone)
    {
        CurvePoint[] points = [new(20, 0), new(60, 0), new(40, 10), new(80, 0)]; // unsorted on purpose

        Assert.Equal(inZone, SilentStop.InStopZone(points, temp, percent));
    }

    [Fact]
    public void NoPointAboveZero_NoNaN_NoPoints_MeanNoStop()
    {
        Assert.False(SilentStop.InStopZone([new(20, 0), new(80, 0)], 30, 0));
        Assert.False(SilentStop.InStopZone([new(20, 0), new(80, 100)], double.NaN, 0));
        Assert.False(SilentStop.InStopZone(null, 30, 0));
    }

    [Fact]
    public void TheCalibratedStart_NeedsAMeasuredStart()
    {
        Assert.Equal((byte?)64, SilentStop.CalibratedStart(Cal()));
        Assert.Null(SilentStop.CalibratedStart(null));
        Assert.Null(SilentStop.CalibratedStart(Cal(start: FanCalibration.NoSafeStart)));
        Assert.Null(SilentStop.CalibratedStart(Cal(minRpm: 0)));
    }
}
