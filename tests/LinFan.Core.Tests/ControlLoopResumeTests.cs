// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary>
/// The loop after the system slept (<see cref="ControlLoop.ResumedFromSleep"/>): pumps run at full speed for a while, a
/// channel the daemon's restore may not have reached is handed back again, and the blind watchdog judges as always. The
/// restore itself is the daemon's.
/// </summary>
public class ControlLoopResumeTests
{
    // 30..80 °C → 0..100 %: 55 °C = 50 % = 128.
    private static AppConfig Config(params FanConfig[] fans) => new()
    {
        FailSafeTempC = 90,
        Curves =
        [
            new CurveConfig
            {
                Id = "c", Name = "c", SourceSensorIds = ["t"], SmoothingSeconds = 0, HysteresisC = 2,
                Points = [new CurvePoint(30, 0), new CurvePoint(80, 100)],
            },
        ],
        Fans = fans,
    };

    private static FakeHardware Hw(double temp = 55)
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", temp);
        hw.AddFanSensor("rpm", 2500);
        hw.AddFan("f", tachId: "rpm");
        return hw;
    }

    private static void Resume(ControlLoop loop, params string[] stateUnknown)
    {
        loop.ResetFilters(); // what the daemon's restore does
        loop.ResumedFromSleep(stateUnknown);
    }

    [Theory]
    [InlineData("rpm")]
    [InlineData(null)] // a pump nobody can watch
    public void APump_RunsAtFullSpeed_ForAWhile_ThenOnItsCurve(string? speedSensor)
    {
        FakeHardware hw = Hw();
        if (speedSensor is null)
            hw.Fans[0] = hw.Fans[0] with { Tachometer = null };
        var time = new FakeTimeProvider();
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(new FanConfig { FanId = "f", AssignedCurveId = "c", IsPump = true, RpmSource = speedSensor });
        loop.Tick(config);
        Assert.Equal(128, hw.Pwm["f"]);

        Resume(loop);
        ControlTick held = loop.Tick(config);
        Assert.Equal(255, hw.Pwm["f"]);
        FanAction action = Assert.Single(held.Actions);
        Assert.Equal(FanControlState.FullSpeed, action.State);
        Assert.Null(action.CurveId); // with it the GUI would say the curve reads no sensor
        Assert.Equal(55, held.CurveInputs["c"].Value); // the curve still reports what it reads

        hw.Pwm["f"] = 0; // the controller dropped the write: the next tick makes it again
        time.Advance(ControlLoop.PumpResumeHold - TimeSpan.FromSeconds(1));
        loop.Tick(config);
        Assert.Equal(255, hw.Pwm["f"]);

        time.Advance(1);
        loop.Tick(config);
        Assert.Equal(128, hw.Pwm["f"]);
    }

    [Fact]
    public void AFan_IsNotHeld_ItsCurveWritesItAtOnce()
    {
        FakeHardware hw = Hw();
        var loop = new ControlLoop(hw, hw);
        AppConfig config = Config(new FanConfig { FanId = "f", AssignedCurveId = "c" });
        loop.Tick(config);
        hw.Pwm["f"] = 7; // what the sleep left

        Resume(loop, "f");
        loop.Tick(config);

        Assert.Equal(128, hw.Pwm["f"]);
    }

    [Fact]
    public void AChannelWithoutAutoMode_NoCurveDrives_GetsFullSpeedOnce()
    {
        FakeHardware hw = Hw();
        hw.ThrowOnSetMode = true;
        var loop = new ControlLoop(hw, hw);
        AppConfig config = Config(new FanConfig { FanId = "f" });
        loop.Tick(config);
        Assert.Empty(hw.Writes); // never driven: nothing to hand back

        Resume(loop, "f");
        ControlTick tick = loop.Tick(config);
        loop.Tick(config);

        Assert.Equal([("f", (byte)255)], hw.Writes);
        Assert.Equal(FanControlState.FullSpeed, Assert.Single(tick.Actions).State);
    }

    [Theory]
    [InlineData(true)]  // no auto mode: the full speed failed
    [InlineData(false)] // auto itself failed
    public void AHandBackThatFails_IsTriedAgain_WithoutArmingTheBlindWatchdog(bool noAutoMode)
    {
        FakeHardware hw = Hw();
        hw.ThrowOnSetMode = noAutoMode;
        hw.FailSetModeTransiently = !noAutoMode;
        hw.ThrowOnSetPwm = true;
        hw.Values["t"] = double.NaN;
        var loop = new ControlLoop(hw, hw);
        AppConfig config = Config(new FanConfig { FanId = "f" });

        Resume(loop, "f");
        for (int i = 0; i < 6; i++)
            Assert.False(loop.Tick(config).FailSafeTriggered); // the loop drives nothing, so there is nothing to guard

        hw.ThrowOnSetPwm = false;
        hw.FailSetModeTransiently = false;
        loop.Tick(config);
        int writes = hw.Writes.Count;
        if (noAutoMode)
            Assert.Equal(("f", (byte)255), Assert.Single(hw.Writes));
        else
            Assert.Contains(("f", FanMode.Auto), hw.ModeWrites);
        loop.Tick(config);
        Assert.Equal(writes, hw.Writes.Count);
    }

    /// <summary>Windows: a USB controller's channel this process never wrote is not named, so it is left alone.</summary>
    [Fact]
    public void AChannelNotNamed_IsNotWritten()
    {
        FakeHardware hw = Hw();
        hw.ThrowOnSetMode = true;
        var loop = new ControlLoop(hw, hw);

        Resume(loop);
        loop.Tick(Config(new FanConfig { FanId = "f" }));

        Assert.Empty(hw.Writes);
    }

    /// <summary>
    /// Until its source reads again a fan stays on the firmware; a source that was near the limit before the sleep counts as
    /// blind after the usual three ticks - no tolerance for a resume.
    /// </summary>
    [Fact]
    public void ASourceThatDoesNotReadAgain_LeavesTheFanOnTheFirmware_AndTripsTheBlindWatchdogAsAlways()
    {
        FakeHardware hw = Hw(temp: 80);
        hw.AddTempSensor("other", 40);
        var loop = new ControlLoop(hw, hw);
        AppConfig config = Config(new FanConfig { FanId = "f", AssignedCurveId = "c" });
        loop.Tick(config);
        hw.Writes.Clear();

        hw.Values["t"] = double.NaN;
        Resume(loop, "f");
        ControlTick[] ticks = [loop.Tick(config), loop.Tick(config), loop.Tick(config)];

        Assert.Empty(hw.Writes);
        Assert.Equal(("f", FanMode.Auto), hw.ModeWrites[0]);
        Assert.Equal([false, false, true], ticks.Select(t => t.FailSafeTriggered));
        Assert.Equal(FailSafeState.Blind, ticks[2].FailSafe);
    }

    [Fact]
    public void ADryRun_WritesNothing()
    {
        FakeHardware hw = Hw();
        hw.ThrowOnSetMode = true;
        var loop = new ControlLoop(hw, hw, dryRun: true);

        Resume(loop, "f");
        loop.Tick(Config(new FanConfig { FanId = "f", AssignedCurveId = "c", IsPump = true, RpmSource = "rpm" }));

        Assert.Empty(hw.Writes);
        Assert.Empty(hw.ModeWrites);
    }

    /// <summary>It has to start again whoever drives it: a low manual value waits for the hold's end.</summary>
    [Fact]
    public void AManualValue_OnAPump_WaitsUntilItRanAtFullSpeed()
    {
        FakeHardware hw = Hw();
        var time = new FakeTimeProvider();
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(new FanConfig { FanId = "f", IsPump = true, RpmSource = "rpm" });
        loop.Tick(config);

        Resume(loop);
        loop.SetManualOverride("f", 100);
        loop.Tick(config);
        Assert.Equal(255, hw.Pwm["f"]);

        time.Advance(ControlLoop.PumpResumeHold);
        loop.Tick(config);
        Assert.Equal(100, hw.Pwm["f"]);
    }

    /// <summary>A channel that keeps refusing auto is not the loop's: writing it every tick would fight what controls it.</summary>
    [Fact]
    public void AnAutoThatKeepsFailing_GetsFullSpeedOnce_AndIsStillTried()
    {
        FakeHardware hw = Hw();
        hw.FailSetModeTransiently = true;
        var loop = new ControlLoop(hw, hw);
        AppConfig config = Config(new FanConfig { FanId = "f" });

        Resume(loop, "f");
        for (int i = 0; i < 3; i++)
            loop.Tick(config);
        Assert.Equal([("f", (byte)255)], hw.Writes);

        hw.FailSetModeTransiently = false;
        loop.Tick(config);
        Assert.Contains(("f", FanMode.Auto), hw.ModeWrites);
    }
}
