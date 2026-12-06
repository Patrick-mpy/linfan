// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.Core.Tests;

/// <summary>
/// The suggested silent stop (<see cref="AirflowTuneService.SuggestsSilentStop"/>): on only for a case fan in a desktop
/// case that could stop now - in doubt off.
/// </summary>
public sealed class SilentStopSuggestionTests
{
    private const string Tach = "nct6798/fan2";

    private static FanConfig Fan(FanLocation location, bool isPump = false, byte? stopPwm = 0, string tach = Tach) => new()
    {
        FanId = "nct6798/pwm2",
        Location = location,
        IsPump = isPump,
        Calibration = new FanCalibration
        {
            StartPwm = 80,
            MinRpm = 400,
            MaxRpm = 1500,
            StopPwm = stopPwm,
            Tachometer = tach,
            Revision = CalibrationService.CurrentRevision,
        },
    };

    [Theory]
    [InlineData(FanLocation.CaseFrontIntake)]
    [InlineData(FanLocation.CaseRearExhaust)]
    [InlineData(FanLocation.CaseTopExhaust)]
    [InlineData(FanLocation.CaseBottomIntake)]
    [InlineData(FanLocation.CaseSideIntake)]
    public void ACaseFanInATower_IsSuggested(FanLocation location) =>
        Assert.True(AirflowTuneService.SuggestsSilentStop(Fan(location), CaseType.Tower, Tach));

    [Theory]
    [InlineData(FanLocation.CpuCooler)]
    [InlineData(FanLocation.Radiator)]
    [InlineData(FanLocation.GpuCooler)]
    [InlineData(FanLocation.Motherboard)]
    [InlineData(FanLocation.Psu)]
    [InlineData(FanLocation.Other)]
    [InlineData(FanLocation.Unspecified)]
    [InlineData(FanLocation.NotConnected)]
    [InlineData((FanLocation)999)]
    public void AnythingButACaseFan_IsNotSuggested(FanLocation location) =>
        Assert.False(AirflowTuneService.SuggestsSilentStop(Fan(location), CaseType.Tower, Tach));

    [Theory]
    [InlineData(CaseType.Laptop, FanLocation.CaseRearExhaust)]
    [InlineData(CaseType.Server, FanLocation.CaseFrontIntake)]
    [InlineData(CaseType.Open, FanLocation.CaseFrontIntake)]
    public void LaptopServerAndOpenBench_SuggestNothing(CaseType caseType, FanLocation location) =>
        Assert.False(AirflowTuneService.SuggestsSilentStop(Fan(location), caseType, Tach));

    [Fact]
    public void AFanThatCouldNotStop_IsNotSuggested()
    {
        Assert.False(AirflowTuneService.SuggestsSilentStop(Fan(FanLocation.CaseFrontIntake, isPump: true), CaseType.Tower, Tach));
        Assert.False(AirflowTuneService.SuggestsSilentStop(Fan(FanLocation.CaseFrontIntake, stopPwm: null), CaseType.Tower, Tach));
        Assert.False(AirflowTuneService.SuggestsSilentStop(Fan(FanLocation.CaseFrontIntake), CaseType.Tower, "nct6798/fan5"));
        Assert.False(AirflowTuneService.SuggestsSilentStop(Fan(FanLocation.CaseFrontIntake), CaseType.Tower, null));
        Assert.False(AirflowTuneService.SuggestsSilentStop(Fan(FanLocation.CaseFrontIntake) with { Calibration = null }, CaseType.Tower, Tach));
        Assert.False(AirflowTuneService.SuggestsSilentStop(null, CaseType.Tower, Tach));
    }

    [Fact]
    public void TheSwitchOfTheConfig_DoesNotMatter()
    {
        // A suggestion, not the state: the same answer whether the switch is on or off now.
        FanConfig fan = Fan(FanLocation.CaseRearExhaust);
        Assert.True(AirflowTuneService.SuggestsSilentStop(fan with { StopAtZero = false }, CaseType.Tower, Tach));
        Assert.True(AirflowTuneService.SuggestsSilentStop(fan with { StopAtZero = true }, CaseType.Tower, Tach));
    }

    // ── SilentStop.HasStopZone: the leading 0 % zone the airflow proposal and the loop share ──

    [Fact]
    public void ACurveStartingAtZero_HasAStopZone()
    {
        Assert.True(SilentStop.HasStopZone([new CurvePoint(35, 0), new CurvePoint(55, 10), new CurvePoint(80, 100)]));
        Assert.True(SilentStop.HasStopZone([new CurvePoint(55, 10), new CurvePoint(35, 0)])); // order does not matter
    }

    [Fact]
    public void ACurveWithoutALeadingZero_HasNone()
    {
        Assert.False(SilentStop.HasStopZone([new CurvePoint(30, 20), new CurvePoint(80, 100)]));
        Assert.False(SilentStop.HasStopZone([new CurvePoint(30, 20), new CurvePoint(80, 0)])); // 0 % when hot is no stop zone
        Assert.False(SilentStop.HasStopZone([new CurvePoint(30, 0), new CurvePoint(80, 0)])); // never above 0
        Assert.False(SilentStop.HasStopZone([]));
        Assert.False(SilentStop.HasStopZone(null));
    }

    [Fact]
    public void InStopZone_FollowsTheZone()
    {
        CurvePoint[] curve = [new(35, 0), new(55, 10), new(80, 100)];
        Assert.True(SilentStop.InStopZone(curve, 30, 0));
        Assert.True(SilentStop.InStopZone(curve, 50, 0)); // 0 % reached there by hysteresis or smoothing - still the zone
        Assert.False(SilentStop.InStopZone(curve, 60, 0));
        Assert.False(SilentStop.InStopZone(curve, 30, 5));
        // Two points at the lowest temperature, 0 % first: the loop's answer stays what it was before HasStopZone existed.
        Assert.True(SilentStop.InStopZone([new CurvePoint(40, 0), new CurvePoint(40, 50)], 30, 0));
    }
}
