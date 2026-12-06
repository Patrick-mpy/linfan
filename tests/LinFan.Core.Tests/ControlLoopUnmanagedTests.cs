// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary>
/// A fan the user does not let LinFan control (<see cref="FanConfig.Hidden"/>): its curve is skipped and the firmware
/// regulates it - except a pump, which LinFan always controls.
/// </summary>
public class ControlLoopUnmanagedTests
{
    private static AppConfig Config(bool hidden = true, bool pump = false) => new()
    {
        FailSafeTempC = 90,
        Curves = new[]
        {
            new CurveConfig
            {
                Id = "c", Name = "c", SourceSensorIds = new[] { "t" }, HysteresisC = 0, SmoothingSeconds = 0,
                Points = new[] { new CurvePoint(30, 0), new CurvePoint(80, 100) },
            },
        },
        Fans = new[] { new FanConfig { FanId = "f", Name = "f", AssignedCurveId = "c", Hidden = hidden, IsPump = pump } },
    };

    private static FakeHardware Hw(double temp = 55)
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", temp);
        hw.AddFan("f", canControl: true);
        return hw;
    }

    [Fact]
    public void AFanLinFanDoesNotControl_GoesToTheFirmware_ThoughItsProfileStillGivesItACurve()
    {
        FakeHardware hw = Hw(); // the curve would say 50 %

        FanAction a = Assert.Single(new ControlLoop(hw, hw).Tick(Config()).Actions);

        Assert.Equal(FanActionKind.Skipped, a.Kind);
        Assert.Equal(FanControlState.HardwareAuto, a.State);
        Assert.Equal(("f", FanMode.Auto), Assert.Single(hw.ModeWrites));
        Assert.Empty(hw.Writes);
    }

    [Fact]
    public void SwitchedOff_WhileItsCurveDrivesIt_ItIsHandedBackAtTheNextTick()
    {
        FakeHardware hw = Hw();
        var loop = new ControlLoop(hw, hw);
        loop.Tick(Config(hidden: false));
        Assert.Equal(("f", (byte)128), Assert.Single(hw.Writes));

        loop.Tick(Config());

        Assert.Single(hw.Writes); // nothing written any more
        Assert.Equal(("f", FanMode.Auto), Assert.Single(hw.ModeWrites));
    }

    [Fact]
    public void APump_StaysOnItsCurve_EvenMarkedAsNotControlled()
    {
        // The sanitizer clears the flag on a pump; without it the loop still must not hand a pump to the firmware.
        FakeHardware hw = Hw(temp: 80); // the curve says 100 %

        FanAction a = Assert.Single(new ControlLoop(hw, hw).Tick(Config(pump: true)).Actions);

        Assert.Equal(FanActionKind.Applied, a.Kind);
        Assert.Equal(("f", (byte)255), Assert.Single(hw.Writes));
        Assert.Empty(hw.ModeWrites);
    }

    [Fact]
    public void AManualValue_StillWins_AndItsReleaseHandsTheFanToTheFirmware()
    {
        // The case diagram's nudge works on any fan; once it ends, the fan goes back to the firmware, not to its curve.
        FakeHardware hw = Hw();
        var loop = new ControlLoop(hw, hw);
        loop.SetManualOverride("f", 200);

        Assert.Equal(FanActionKind.Manual, Assert.Single(loop.Tick(Config()).Actions).Kind);
        Assert.Equal(("f", (byte)200), Assert.Single(hw.Writes));

        loop.SetManualOverride("f", null);
        loop.Tick(Config());

        Assert.Single(hw.Writes);
        Assert.Equal(("f", FanMode.Auto), Assert.Single(hw.ModeWrites));
    }

    [Fact]
    public void BlindWithOnlyFansLinFanDoesNotControl_IsNoFailSafe_ThereIsNothingToGuard()
    {
        FakeHardware hw = Hw(temp: double.NaN);
        var loop = new ControlLoop(hw, hw);

        for (int i = 0; i < 5; i++)
            Assert.False(loop.Tick(Config()).FailSafeTriggered);
        Assert.Equal(0, hw.RestoreCount);
    }

    [Fact]
    public void BlindWithAPumpMarkedAsNotControlled_StillTripsTheFailSafe_ThePumpRunsOnItsCurve()
    {
        FakeHardware hw = Hw(temp: double.NaN);
        var loop = new ControlLoop(hw, hw);

        Assert.False(loop.Tick(Config(pump: true)).FailSafeTriggered); // blind 1
        Assert.False(loop.Tick(Config(pump: true)).FailSafeTriggered); // blind 2
        ControlTick tick = loop.Tick(Config(pump: true));             // blind 3

        Assert.True(tick.FailSafeTriggered);
        Assert.Equal(FailSafeState.Blind, tick.FailSafe);
    }

    [Fact]
    public void SwitchedOff_ButTheHandBackFails_TheFanRunsAtFullSpeed_AndTheBlindWatchdogStillCounts()
    {
        // Driven by its curve, then switched off: while auto cannot be set the fan is written to full speed and stays
        // tracked, so a blind loop still trips although no curve drives anything any more.
        FakeHardware hw = Hw();
        var loop = new ControlLoop(hw, hw);
        loop.Tick(Config(hidden: false));

        hw.FailSetModeTransiently = true;
        hw.Values["t"] = double.NaN;
        Assert.Equal(FanActionKind.FullSpeed, Assert.Single(loop.Tick(Config()).Actions).Kind);   // blind 1
        Assert.Equal(("f", (byte)255), hw.Writes[^1]);
        Assert.False(loop.Tick(Config()).FailSafeTriggered);                                       // blind 2
        ControlTick tick = loop.Tick(Config());                                                    // blind 3

        Assert.True(tick.FailSafeTriggered);
        Assert.Equal(FailSafeState.Blind, tick.FailSafe);
    }

    [Fact]
    public void Overheating_StillTripsTheFailSafe_WhoeverControlsTheFans()
    {
        FakeHardware hw = Hw(temp: 95);

        ControlTick tick = new ControlLoop(hw, hw).Tick(Config());

        Assert.True(tick.FailSafeTriggered);
        Assert.Equal(1, hw.RestoreCount);
    }
}
