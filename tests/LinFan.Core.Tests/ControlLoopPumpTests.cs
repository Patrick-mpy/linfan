// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

public class ControlLoopPumpTests
{
    private static AppConfig Config(byte pumpMin = 0, byte pumpMax = 255, string? pumpCurve = "c", bool pump = true,
        string? rpmSource = "tp") => new()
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
            Fans = new[]
        {
            new FanConfig
            {
                FanId = "p", Name = "p", AssignedCurveId = pumpCurve, IsPump = pump, RpmSource = rpmSource,
                MinPwm = pumpMin, MaxPwm = pumpMax,
            },
            new FanConfig { FanId = "f", Name = "f", AssignedCurveId = "c" },
        },
        };

    private static FakeHardware Hw(double temp = 40, double pumpRpm = 2500)
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", temp);
        hw.AddFanSensor("tp", pumpRpm);
        hw.AddFan("p", canControl: true, tachId: "tp");
        hw.AddFan("f", canControl: true);
        return hw;
    }

    /// <summary>Ticks once per second until the pump verdict has had time to trip.</summary>
    private static ControlTick TickUntilStopped(ControlLoop loop, FakeTimeProvider clock, AppConfig config)
    {
        ControlTick tick = loop.Tick(config);
        for (int i = 0; i < 8 && tick.FailSafe != FailSafeState.PumpStopped; i++)
        {
            clock.Advance(1);
            tick = loop.Tick(config);
        }
        return tick;
    }

    [Fact]
    public void APumpOnItsCurve_IsNeverWrittenBelowTheFloor()
    {
        FakeHardware hw = Hw(temp: 30); // the curve says 0 %
        var tick = new ControlLoop(hw, hw).Tick(Config());

        Assert.Equal(PumpProtection.MinPwm, hw.Pwm["p"]);
        Assert.Equal(PumpProtection.MinPwm, tick.Actions.Single(a => a.FanId == "p").Pwm);
        Assert.Equal((byte)0, hw.Pwm["f"]); // the case fan still follows its curve down
    }

    [Fact]
    public void AMaxPwmBelowTheFloor_DoesNotHoldThePumpUnderIt()
    {
        FakeHardware hw = Hw(temp: 30);

        new ControlLoop(hw, hw).Tick(Config(pumpMin: 0, pumpMax: 30));

        Assert.Equal(PumpProtection.MinPwm, hw.Pwm["p"]);
    }

    [Fact]
    public void AManualValueBelowTheFloor_IsWrittenAndReportedAtTheFloor()
    {
        FakeHardware hw = Hw();
        var loop = new ControlLoop(hw, hw);
        loop.SetManualOverride("p", 0);

        var tick = loop.Tick(Config());

        Assert.Equal(PumpProtection.MinPwm, hw.Pwm["p"]);
        Assert.Equal(PumpProtection.MinPwm, tick.Actions.Single(a => a.FanId == "p").Pwm);
    }

    [Fact]
    public void APumpWithoutACurve_GoesToFullSpeed_NotToFirmwareAuto()
    {
        FakeHardware hw = Hw();

        var tick = new ControlLoop(hw, hw).Tick(Config(pumpCurve: null));

        Assert.DoesNotContain(hw.ModeWrites, m => m.Fan == "p");
        Assert.Equal(byte.MaxValue, hw.Pwm["p"]);
        FanAction pump = tick.Actions.Single(a => a.FanId == "p");
        Assert.Equal((FanActionKind.FullSpeed, FanControlState.FullSpeed), (pump.Kind, pump.State)); // not "hardware auto"
    }

    [Fact]
    public void AStandingPump_PutsEveryFanOnFullSpeed_WithAReadableTemperature()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(temp: 40, pumpRpm: 0);
        var loop = new ControlLoop(hw, hw, time: clock);

        ControlTick tick = TickUntilStopped(loop, clock, Config());

        Assert.Equal(FailSafeState.PumpStopped, tick.FailSafe);
        Assert.True(tick.FailSafeTriggered);
        Assert.Contains("Pump p stopped", tick.FailSafeReason);
        Assert.Equal(byte.MaxValue, hw.Pwm["p"]);
        Assert.Equal(byte.MaxValue, hw.Pwm["f"]); // not the 20 % its curve asks for
    }

    [Fact]
    public void TheHold_IsWrittenAgainEveryTick_AndNotOverwrittenByACurve()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(temp: 40, pumpRpm: 0);
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config();
        TickUntilStopped(loop, clock, config);
        int before = hw.Writes.Count(w => w.Fan == "f" && w.Pwm == byte.MaxValue);

        clock.Advance(1);
        loop.Tick(config);
        clock.Advance(1);
        ControlTick tick = loop.Tick(config);

        Assert.Equal(FailSafeState.PumpStopped, tick.FailSafe);
        Assert.Equal(before + 2, hw.Writes.Count(w => w.Fan == "f" && w.Pwm == byte.MaxValue));
        Assert.Equal(byte.MaxValue, hw.Pwm["f"]);
    }

    [Fact]
    public void TheHold_BeatsAManualValue_AndEndsIt()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(pumpRpm: 0);
        var loop = new ControlLoop(hw, hw, time: clock);
        loop.SetManualOverride("f", 10);

        TickUntilStopped(loop, clock, Config());

        Assert.Equal(byte.MaxValue, hw.Pwm["f"]);
        Assert.Empty(loop.ManualFanIds());
    }

    [Fact]
    public void AStandingPump_AndOverTemperature_BothKeepThePumpAtFullSpeed()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(temp: 40, pumpRpm: 0);
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config();
        TickUntilStopped(loop, clock, config);

        hw.Values["t"] = 95; // the watchdog trips in the same tick the pump stands
        hw.Writes.Clear();
        clock.Advance(1);
        ControlTick tick = loop.Tick(config);

        Assert.Equal(FailSafeState.OverTemperature, tick.FailSafe);
        Assert.True(hw.RestoreCount > 0);
        Assert.Contains(hw.Writes, w => w is { Fan: "p", Pwm: byte.MaxValue }); // after the restore, not left on auto
    }

    [Fact]
    public void AStandingPump_IsSeenWhileAnotherOwnerDrivesTheFans()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(pumpRpm: 0);
        var loop = new ControlLoop(hw, hw, time: clock);
        loop.Suspend("p", FanControlState.Calibrating);

        ControlTick tick = TickUntilStopped(loop, clock, Config());

        Assert.Equal(FailSafeState.PumpStopped, tick.FailSafe);
    }

    [Fact]
    public void TheHold_DoesNotDependOnAControlledFan()
    {
        // A pump on firmware auto, no curve, no manual fan, nothing driven: still watched.
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(pumpRpm: 0);
        var config = new AppConfig
        {
            FailSafeTempC = 90,
            Fans = new[] { new FanConfig { FanId = "p", IsPump = true, RpmSource = "tp" } },
        };
        var loop = new ControlLoop(hw, hw, time: clock);

        ControlTick tick = TickUntilStopped(loop, clock, config);

        Assert.Equal(FailSafeState.PumpStopped, tick.FailSafe);
        Assert.Equal(byte.MaxValue, hw.Pwm["p"]);
    }

    [Fact]
    public void ADryRun_ReportsTheStandstill_AndWritesNothing()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(pumpRpm: 0);
        var loop = new ControlLoop(hw, hw, dryRun: true, time: clock);

        ControlTick tick = TickUntilStopped(loop, clock, Config());

        Assert.Equal(FailSafeState.PumpStopped, tick.FailSafe);
        Assert.Empty(hw.Writes);
        Assert.Equal(0, hw.RestoreCount);
    }

    [Fact]
    public void AFailingPumpWrite_FallsBackToFirmwareAuto_AndSkipsNoOtherFan()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(pumpRpm: 0);
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config();
        TickUntilStopped(loop, clock, config);
        hw.Writes.Clear();
        hw.ThrowOnSetPwm = true;

        clock.Advance(1);
        loop.Tick(config);

        Assert.True(hw.RestoreCount > 0); // nothing better is left when the pump cannot be written
    }

    [Fact]
    public void ARecoveredPump_ReleasesTheHold_AndTheCurvesTakeOver()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(temp: 40, pumpRpm: 0);
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config();
        TickUntilStopped(loop, clock, config);

        hw.Values["tp"] = 2500;
        ControlTick tick = loop.Tick(config);
        for (int i = 0; i < 12; i++)
        {
            clock.Advance(1);
            tick = loop.Tick(config);
        }

        Assert.Equal(FailSafeState.None, tick.FailSafe);
        Assert.False(tick.FailSafeTriggered);
        Assert.Equal((byte)51, hw.Pwm["f"]); // 40 °C on 30..80 → 20 %
    }

    [Fact]
    public void AFanWithoutAConfigEntry_HeldAtFullSpeedByTheHold_IsHandedBackAfterwards()
    {
        // The hold tracks what it writes: with a fail-safe in the same tick the tracking must survive, or this fan would
        // stay on its 255 until the daemon restarts.
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(pumpRpm: 0);
        hw.AddFan("orphan", canControl: true);
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config();
        TickUntilStopped(loop, clock, config);
        hw.Values["t"] = 95; // over-temperature while the pump stands: FailSafe() then the hold
        clock.Advance(1);
        loop.Tick(config);
        hw.Values["t"] = 40;
        hw.Values["tp"] = 2500;

        for (int i = 0; i < 14; i++)
        {
            clock.Advance(1);
            loop.Tick(config);
        }

        Assert.Contains(("orphan", FanMode.Auto), hw.ModeWrites);
    }

    [Fact]
    public void TheHold_EndsARunningCalibration_ByFailSafeTriggered()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(pumpRpm: 0);
        var loop = new ControlLoop(hw, hw, time: clock);

        ControlTick tick = TickUntilStopped(loop, clock, Config());

        // The daemon cancels every coordinator on FailSafeTriggered; the tick that holds must say so.
        Assert.True(tick.FailSafeTriggered);
    }

    [Fact]
    public void AnUnmarkedFanAtZeroRpm_NeverTriggers()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(pumpRpm: 0);
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config(pump: false);

        ControlTick tick = loop.Tick(config);
        for (int i = 0; i < 30; i++)
        {
            clock.Advance(1);
            tick = loop.Tick(config);
        }

        Assert.Equal(FailSafeState.None, tick.FailSafe);
    }

    [Fact]
    public void APumpWithoutAVerifiedSensor_IsReportedAsUnwatched()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(pumpRpm: 0);
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config(rpmSource: null);

        ControlTick tick = loop.Tick(config);
        for (int i = 0; i < 30; i++)
        {
            clock.Advance(1);
            tick = loop.Tick(config);
        }

        Assert.Equal(FailSafeState.None, tick.FailSafe);
        Assert.Equal(new[] { "p" }, tick.UnwatchedPumps);
        Assert.True(hw.Pwm["p"] >= PumpProtection.MinPwm); // the floor still holds
    }

    [Fact]
    public void AConfigChange_GivesAGraceWindow()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(pumpRpm: 0);
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config();

        for (int i = 0; i < 3; i++)
        {
            loop.Tick(config);
            clock.Advance(1);
        }
        loop.ConfigChanged(); // the daemon swapped in a new config
        ControlTick tick = default!;
        for (int i = 0; i < 3; i++)
        {
            tick = loop.Tick(config);
            clock.Advance(1);
        }

        Assert.NotEqual(FailSafeState.PumpStopped, tick.FailSafe);
    }

    /// <summary>Lets the pump stand until the hold trips, then turn until it releases.</summary>
    private static ControlTick StandAndRecover(ControlLoop loop, FakeTimeProvider clock, AppConfig config, FakeHardware hw)
    {
        hw.Values["tp"] = 0;
        Assert.Equal(FailSafeState.PumpStopped, TickUntilStopped(loop, clock, config).FailSafe);
        hw.Values["tp"] = 2500;
        ControlTick tick = loop.Tick(config);
        for (int i = 0; i < 15 && tick.FailSafe == FailSafeState.PumpStopped; i++)
        {
            clock.Advance(1);
            tick = loop.Tick(config);
        }
        Assert.Equal(FailSafeState.None, tick.FailSafe);
        return tick;
    }

    [Fact]
    public void AfterAStandstill_ThePumpStaysAtFullSpeed_WhileTheOtherFansReturnToTheirCurves()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(temp: 40); // the curve asks for 20 %
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config();

        ControlTick tick = StandAndRecover(loop, clock, config, hw);

        Assert.Equal(new[] { "p" }, tick.LatchedPumps);
        FanAction pump = tick.Actions.Single(a => a.FanId == "p");
        Assert.Equal(FanActionKind.PumpLatched, pump.Kind);
        Assert.Equal(FanControlState.FailSafe, pump.State);
        Assert.Null(pump.CurveId); // the fail-safe holds it, not its curve
        Assert.Equal(byte.MaxValue, hw.Pwm["p"]);
        Assert.Equal(FanControlState.Curve, tick.Actions.Single(a => a.FanId == "f").State);
        Assert.True(hw.Pwm["f"] < byte.MaxValue);

        hw.Pwm["p"] = 0; // written again every tick
        clock.Advance(1);
        loop.Tick(config);
        Assert.Equal(byte.MaxValue, hw.Pwm["p"]);
    }

    [Fact]
    public void ALatchedPump_IgnoresAManualValue()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw();
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config();
        StandAndRecover(loop, clock, config, hw);

        loop.SetManualOverride("p", 100);
        clock.Advance(1);
        ControlTick tick = loop.Tick(config);

        Assert.Equal(byte.MaxValue, hw.Pwm["p"]);
        Assert.Equal(FanActionKind.PumpLatched, tick.Actions.Single(a => a.FanId == "p").Kind);
    }

    [Fact]
    public void ReleasingTheLatch_HandsThePumpBackToItsCurveInTheNextTick()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(temp: 40);
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config();
        StandAndRecover(loop, clock, config, hw);

        loop.ReleasePumpLatch("p");
        clock.Advance(1);
        ControlTick tick = loop.Tick(config);

        Assert.Null(tick.LatchedPumps);
        Assert.Equal(FanControlState.Curve, tick.Actions.Single(a => a.FanId == "p").State);
        Assert.Equal(PumpProtection.MinPwm, hw.Pwm["p"]); // 20 % asked, the floor applies
    }

    [Fact]
    public void ALatchedPump_ACalibrationDrives_IsLeftToIt()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw();
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config();
        StandAndRecover(loop, clock, config, hw);

        loop.Suspend("p", FanControlState.Calibrating);
        hw.Writes.Clear();
        clock.Advance(1);
        ControlTick tick = loop.Tick(config);

        Assert.Equal(FanControlState.Calibrating, tick.Actions.Single(a => a.FanId == "p").State);
        Assert.DoesNotContain(hw.Writes, w => w.Fan == "p");
        Assert.Equal(new[] { "p" }, tick.LatchedPumps);
    }

    [Fact]
    public void ADryRun_ReportsTheLatch_WithoutWriting()
    {
        // As without root: no channel is controllable.
        var clock = new FakeTimeProvider();
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 40);
        hw.AddFanSensor("tp", 2500);
        hw.AddFan("p", canControl: false, tachId: "tp");
        hw.AddFan("f", canControl: false);
        var loop = new ControlLoop(hw, hw, dryRun: true, time: clock);
        AppConfig config = Config();

        ControlTick tick = StandAndRecover(loop, clock, config, hw);

        Assert.Equal(new[] { "p" }, tick.LatchedPumps);
        Assert.Empty(hw.Writes);
    }

    [Fact]
    public void TheLatch_IsReportedWithAnOverTemperature_ButNotWhileThePumpStands()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw();
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config();
        StandAndRecover(loop, clock, config, hw);

        hw.Values["t"] = 95;
        clock.Advance(1);
        ControlTick hot = loop.Tick(config);
        Assert.Equal(FailSafeState.OverTemperature, hot.FailSafe);
        Assert.Equal(new[] { "p" }, hot.LatchedPumps);

        hw.Values["t"] = 40;
        hw.Values["tp"] = 0;
        ControlTick stands = TickUntilStopped(loop, clock, config);
        Assert.Equal(FailSafeState.PumpStopped, stands.FailSafe);
        Assert.Null(stands.LatchedPumps);
    }

    [Fact]
    public void ARelease_DuringTheStandstill_DoesNotKeepThePumpFromBeingLatched()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(pumpRpm: 0);
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config();
        TickUntilStopped(loop, clock, config);

        loop.ReleasePumpLatch("p"); // an acknowledgement or config change while every fan is held
        loop.ResetFilters();
        ControlTick tick = StandAndRecover(loop, clock, config, hw);

        Assert.Equal(new[] { "p" }, tick.LatchedPumps);
    }

    [Fact]
    public void AfterAnOverTemperature_ALatchedPumpIsHeldAtFullSpeedAgain_NotPutOnItsCurve()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw(temp: 40);
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config();
        StandAndRecover(loop, clock, config, hw);
        hw.Values["t"] = 95;
        clock.Advance(1);
        loop.Tick(config);

        hw.Values["t"] = 40;
        clock.Advance(1);
        ControlTick tick = loop.Tick(config);

        Assert.Equal(FanActionKind.PumpLatched, tick.Actions.Single(a => a.FanId == "p").Kind);
        Assert.Equal(byte.MaxValue, hw.Pwm["p"]);
    }

    [Fact]
    public void ALatchedPump_KeepsTheLoopControlling_SoABlindLoopTrips()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw();
        var config = new AppConfig
        {
            FailSafeTempC = 90,
            Fans = new[] { new FanConfig { FanId = "p", Name = "p", IsPump = true, RpmSource = "tp" } },
        };
        var loop = new ControlLoop(hw, hw, time: clock);
        StandAndRecover(loop, clock, config, hw); // no curve, no manual fan: only the latch drives it

        hw.Values["t"] = double.NaN;
        ControlTick tick = loop.Tick(config);
        for (int i = 0; i < 5 && tick.FailSafe != FailSafeState.Blind; i++)
        {
            Assert.Equal(byte.MaxValue, hw.Pwm["p"]); // held while blind, until the watchdog trips
            clock.Advance(1);
            tick = loop.Tick(config);
        }

        Assert.Equal(FailSafeState.Blind, tick.FailSafe);
    }

    [Fact]
    public void AFailingWrite_ToALatchedPump_IsReportedAndRetried_NeverHandedToAuto()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw();
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config();
        StandAndRecover(loop, clock, config, hw);

        hw.ThrowOnSetPwm = true;
        clock.Advance(1);
        ControlTick failed = loop.Tick(config);
        hw.ThrowOnSetPwm = false;
        hw.Pwm["p"] = 0;
        clock.Advance(1);
        loop.Tick(config);

        Assert.Equal(FanActionKind.Failed, failed.Actions.Single(a => a.FanId == "p").Kind);
        Assert.DoesNotContain(hw.ModeWrites, m => m.Fan == "p");
        Assert.Equal(byte.MaxValue, hw.Pwm["p"]);
    }

    [Fact]
    public void APumpTheLoopCannotWrite_IsNotReportedAsHeld()
    {
        var clock = new FakeTimeProvider();
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 40);
        hw.AddFanSensor("tp", 2500);
        hw.AddFan("p", canControl: false, tachId: "tp");
        var config = new AppConfig
        {
            FailSafeTempC = 90,
            Fans = new[] { new FanConfig { FanId = "p", Name = "p", IsPump = true, RpmSource = "tp" } },
        };
        var loop = new ControlLoop(hw, hw, time: clock);

        ControlTick tick = StandAndRecover(loop, clock, config, hw);

        Assert.Null(tick.LatchedPumps);
        Assert.Equal(FanControlState.NotControllable, tick.Actions.Single(a => a.FanId == "p").State);
        Assert.Empty(hw.Writes);
    }

    [Fact]
    public void AManualValueBelowTheFloor_AppliesAtTheFloor_OnceTheLatchIsReleased()
    {
        var clock = new FakeTimeProvider();
        FakeHardware hw = Hw();
        var loop = new ControlLoop(hw, hw, time: clock);
        AppConfig config = Config();
        StandAndRecover(loop, clock, config, hw);
        loop.SetManualOverride("p", 0);
        clock.Advance(1);
        loop.Tick(config);
        Assert.Equal(byte.MaxValue, hw.Pwm["p"]);

        loop.ReleasePumpLatch("p");
        clock.Advance(1);
        loop.Tick(config);

        Assert.Equal(PumpProtection.MinPwm, hw.Pwm["p"]);
    }
}
