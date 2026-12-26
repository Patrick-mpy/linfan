// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary>
/// The silent stop (<see cref="SilentStop"/>): a curve at exactly 0 % stops an eligible fan at its calibrated stop PWM;
/// leaving the stop - or a state the loop does not know - kicks it, checks that it turns, and keeps it running a while.
/// </summary>
public class ControlLoopSilentStopTests
{
    private const string Tach = "fan1_rpm";

    // Starts at 64; the first turning sample at least 32 above it is 96 - the kick.
    private static readonly CalibrationSample[] Series =
    [
        new(0, 0), new(32, 0), new(64, 400), new(96, 900), new(128, 1200), new(160, 1500), new(192, 1700),
        new(224, 1900), new(255, 2000),
    ];

    private static FanCalibration Cal(byte start = 64, byte? stop = 0, string? tach = Tach) => new()
    {
        StartPwm = start,
        MinRpm = 400,
        MaxRpm = 2000,
        Samples = Series,
        Tachometer = tach,
        StopPwm = stop,
        Revision = CalibrationService.CurrentRevision,
    };

    private static FanConfig Fan(bool stopAtZero = true, FanCalibration? cal = null, byte minPwm = 30) => new()
    {
        FanId = "f",
        AssignedCurveId = "c",
        MinPwm = minPwm,
        StopAtZero = stopAtZero,
        Calibration = cal ?? Cal(),
    };

    // 0 % up to 40 °C, then linear to 100 % at 80 °C: 45 °C → 32 (floor 64), 60 °C → 128.
    private static CurveConfig Curve(double hysteresis = 2, string source = "cpu", params CurvePoint[] points) => new()
    {
        Id = "c",
        Name = "c",
        SourceSensorIds = new[] { source },
        SmoothingSeconds = 0,
        HysteresisC = hysteresis,
        Points = points.Length > 0 ? points : new[] { new CurvePoint(40, 0), new CurvePoint(80, 100) },
    };

    private static AppConfig Config(FanConfig fan, CurveConfig? curve = null) => new()
    {
        FailSafeTempC = 90,
        Curves = new[] { curve ?? Curve() },
        Fans = new[] { fan },
    };

    private static FakeHardware Rig(double temp = 30, double rpm = 0)
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("cpu", temp);
        hw.AddFanSensor(Tach, rpm);
        hw.AddFan("f", tachId: Tach);
        return hw;
    }

    private static FanAction Only(ControlTick tick) => Assert.Single(tick.Actions);

    private static byte[] Written(FakeHardware hw) => hw.Writes.Select(w => w.Pwm).ToArray();

    // --- the stop ----------------------------------------------------------------------------------------------------

    [Fact]
    public void ZeroPercent_StopsAnEligibleFan_AtItsStopPwm()
    {
        var hw = Rig(temp: 30);
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());

        FanAction a = Only(loop.Tick(Config(Fan())));

        Assert.Equal((FanControlState.Stopped, FanActionKind.Applied, (byte)0, "c"), (a.State, a.Kind, a.Pwm, a.CurveId));
        Assert.Equal(new byte[] { 0 }, Written(hw));
    }

    [Fact]
    public void WithoutTheSwitch_ZeroPercent_HoldsTheMinimum_AsBefore()
    {
        var hw = Rig(temp: 30);
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());

        FanAction a = Only(loop.Tick(Config(Fan(stopAtZero: false))));

        Assert.Equal((FanControlState.Curve, (byte)30), (a.State, a.Pwm));
        Assert.Equal(new byte[] { 30 }, Written(hw));
    }

    [Fact]
    public void ADryRun_ReportsTheStop_AndWritesNothing()
    {
        var hw = Rig(temp: 30);
        var loop = new ControlLoop(hw, hw, dryRun: true, time: new FakeTimeProvider());

        FanAction a = Only(loop.Tick(Config(Fan())));

        Assert.Equal((FanControlState.Stopped, FanActionKind.DryRun, (byte)0), (a.State, a.Kind, a.Pwm));
        Assert.Empty(hw.Writes);
    }

    [Fact]
    public void AboveZeroPercent_TheFloorIsTheCalibratedStartPoint()
    {
        var hw = Rig(temp: 60, rpm: 1200);
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());
        loop.Tick(Config(Fan()));                                   // 128, high enough not to need a kick

        hw.Values["cpu"] = 45;                                      // 12.5 % → 32, below the start point 64
        FanAction a = Only(loop.Tick(Config(Fan())));

        Assert.Equal((FanControlState.Curve, (byte)64), (a.State, a.Pwm));
        Assert.Equal(new byte[] { 128, 64 }, Written(hw));
    }

    [Fact]
    public void AFallingCurve_NeverStopsTheFan_WhenHot()
    {
        // Back to 0 % above 85 °C: the sanitizer does not enforce a rising curve, and a hot fan must not stand.
        CurveConfig falling = Curve(points: [new(40, 0), new(60, 50), new(85, 0)]);
        var hw = Rig(temp: 86, rpm: 900);
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());

        for (int i = 0; i < 3; i++)
        {
            FanAction a = Only(loop.Tick(Config(Fan(), falling)));
            Assert.NotEqual(FanControlState.Stopped, a.State);
        }
        Assert.DoesNotContain((byte)0, Written(hw));
    }

    [Fact]
    public void ACurveWithoutAPointAboveZero_NeverStopsTheFan()
    {
        CurveConfig flat = Curve(points: [new(40, 0), new(80, 0)]);
        var hw = Rig(temp: 30, rpm: 900);
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());

        loop.Tick(Config(Fan(), flat));

        Assert.DoesNotContain((byte)0, Written(hw));
    }

    // --- leaving it: asymmetric hysteresis and the kick --------------------------------------------------------------

    /// <summary>Stopped at 39 °C behind a hysteresis of 5 K; at 41.5 °C the curve gives about 21 % → 54, floor 64.</summary>
    private static (FakeHardware Hw, ControlLoop Loop, FakeTimeProvider Time, AppConfig Config) StoppedBehindAWideBand()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 39);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan(), Curve(hysteresis: 5, points: [new(40, 0), new(41, 20), new(80, 100)]));
        Assert.Equal(FanControlState.Stopped, Only(loop.Tick(config)).State);
        return (hw, loop, time, config);
    }

    [Fact]
    public void LeavingAStop_DoesNotWaitForTheHysteresis_AndKicks()
    {
        var (hw, loop, _, config) = StoppedBehindAWideBand();

        hw.Values["cpu"] = 41.5;                                    // 2.5 K: inside the band
        ControlTick tick = loop.Tick(config);

        FanAction a = Only(tick);
        Assert.Equal((FanControlState.Curve, (byte)96, SilentStopPhase.Starting), (a.State, a.Pwm, a.SilentStop));
        Assert.Equal(SilentStopPhase.Starting, tick.SilentStop["f"]);
        Assert.Equal(new byte[] { 0, 96 }, Written(hw));
    }

    [Fact]
    public void EnteringAStop_WaitsUntilItIsCoolerThanTheEdgeByTheHysteresis()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 41, rpm: 900);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan(), Curve(hysteresis: 5, points: [new(40, 0), new(41, 20), new(80, 100)]));
        loop.Tick(config);                                          // unknown state: a kick
        time.Advance(SilentStop.KickTime);
        loop.Tick(config);                                          // turns: 20 % → 51, floor 64
        time.Advance(SilentStop.MinRunTime);
        loop.Tick(config);

        hw.Values["cpu"] = 47;
        loop.Tick(config);
        hw.Values["cpu"] = 38;                                      // out of the band, but only 2 K below the edge
        FanAction a = Only(loop.Tick(config));

        Assert.Equal((FanActionKind.Applied, FanControlState.Curve), (a.Kind, a.State));
        Assert.DoesNotContain((byte)0, Written(hw));
    }

    [Fact]
    public void TheKick_IsHeldForTheKickTime_ThenTheCurveTakesOver_InsideTheBand()
    {
        var (hw, loop, time, config) = StoppedBehindAWideBand();
        hw.Values["cpu"] = 41.5;
        loop.Tick(config);
        hw.Values[Tach] = 900;

        time.Advance(SilentStop.KickTime - TimeSpan.FromSeconds(1));
        FanAction holding = Only(loop.Tick(config));
        Assert.Equal((FanActionKind.Held, (byte)96, SilentStopPhase.Starting), (holding.Kind, holding.Pwm, holding.SilentStop));

        time.Advance(1);
        ControlTick tick = loop.Tick(config);                       // the temperature has not moved: no hysteresis keeps the kick

        FanAction a = Only(tick);
        Assert.Equal((FanActionKind.Applied, FanControlState.Curve, (byte)64), (a.Kind, a.State, a.Pwm));
        Assert.Null(a.SilentStop);
        Assert.Empty(tick.SilentStop);
        Assert.Equal(new byte[] { 0, 96, 64 }, Written(hw));
    }

    [Fact]
    public void TheKick_SetsManualFirst()
    {
        var (hw, loop, _, config) = StoppedBehindAWideBand();
        hw.ModeWrites.Clear();

        hw.Values["cpu"] = 41.5;
        loop.Tick(config);

        Assert.Equal(("f", FanMode.Manual), Assert.Single(hw.ModeWrites));
    }

    [Fact]
    public void ACurveThatWantsMoreThanTheKick_GetsItAtOnce()
    {
        var (hw, loop, time, config) = StoppedBehindAWideBand();
        hw.Values["cpu"] = 41.5;
        loop.Tick(config);                                          // kick 96

        hw.Values["cpu"] = 70;                                      // about 79 %
        time.Advance(1);
        FanAction a = Only(loop.Tick(config));

        Assert.True(a.Pwm > 200);
        Assert.Equal(SilentStopPhase.Starting, a.SilentStop);
        Assert.Equal(new byte[] { 0, 96, a.Pwm }, Written(hw));
    }

    [Fact]
    public void AfterAnUnknownState_TheFirstLowWrite_IsAKick()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 45, rpm: 900);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());

        Assert.Equal(SilentStopPhase.Starting, Only(loop.Tick(config)).SilentStop); // daemon start: the fan may stand
        time.Advance(SilentStop.KickTime);
        Assert.Equal((byte)64, Only(loop.Tick(config)).Pwm);

        loop.ResetFilters();                                        // a config change
        Assert.Equal(SilentStopPhase.Starting, Only(loop.Tick(config)).SilentStop);
        time.Advance(SilentStop.KickTime);
        loop.Tick(config);

        loop.SetManualOverride("f", 0);                             // a manual 0 may have stopped it
        loop.Tick(config);
        loop.SetManualOverride("f", null);
        Assert.Equal(SilentStopPhase.Starting, Only(loop.Tick(config)).SilentStop);

        Assert.Equal(new byte[] { 96, 64, 96, 64, 0, 96 }, Written(hw));
    }

    [Fact]
    public void AfterAnUnknownState_AFanWithoutTheSwitch_GetsNoKick()
    {
        var hw = Rig(temp: 45, rpm: 900);
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());

        FanAction a = Only(loop.Tick(Config(Fan(stopAtZero: false))));

        Assert.Null(a.SilentStop);
        Assert.Equal(new byte[] { 32 }, Written(hw));
    }

    // --- the restart check and the run after it ----------------------------------------------------------------------

    [Fact]
    public void ARestartThatDoesNotTurn_GetsFullSpeed_AndTheSilentStopIsOff_UntilItIsRecalibrated()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 0);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);                                          // stopped
        hw.Values["cpu"] = 45;
        loop.Tick(config);                                          // kick 96

        // The kick's time, then three ticks and 4 s without a turn.
        time.Advance(SilentStop.KickTime);
        Assert.Equal(SilentStopPhase.Starting, Only(loop.Tick(config)).SilentStop);
        time.Advance(2);
        Assert.Equal(SilentStopPhase.Starting, Only(loop.Tick(config)).SilentStop);
        time.Advance(2);
        ControlTick failed = loop.Tick(config);

        FanAction a = Only(failed);
        Assert.Equal(((byte)255, SilentStopPhase.RestartFailed), (a.Pwm, a.SilentStop));
        Assert.Equal(SilentStopPhase.RestartFailed, failed.SilentStop["f"]);

        // Full speed until it turns, then its curve - without the stop.
        time.Advance(20);
        Assert.Equal((byte)255, Only(loop.Tick(config)).Pwm);
        hw.Values[Tach] = 900;
        Assert.Equal((byte)64, Only(loop.Tick(config)).Pwm);
        hw.Values["cpu"] = 30;
        ControlTick suspended = loop.Tick(config);
        Assert.Equal((FanControlState.Curve, (byte)64), (Only(suspended).State, Only(suspended).Pwm));
        Assert.Equal(SilentStopPhase.RestartFailed, suspended.SilentStop["f"]);
        Assert.Equal(new byte[] { 0, 96, 255, 64 }, Written(hw).Distinct().ToArray());

        loop.ConfigChanged();                                       // a save that changes nothing it depends on
        Assert.NotEqual(FanControlState.Stopped, Only(loop.Tick(config)).State);
        loop.ResetFilters();                                        // a restore
        Assert.NotEqual(FanControlState.Stopped, Only(loop.Tick(config)).State);

        loop.ConfigChanged();                                       // recalibrated: another stop evidence
        Assert.Equal(FanControlState.Stopped, Only(loop.Tick(Config(Fan(cal: Cal() with { StopPwm = 3 })))).State);
    }

    [Fact]
    public void LeavingAStop_ForAValueAboveTheKick_IsCheckedAsWell()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 0);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);                                          // stopped
        hw.Values["cpu"] = 60;                                      // 128: more than the kick

        FanAction start = Only(loop.Tick(config));
        Assert.Equal(((byte)128, SilentStopPhase.Starting), (start.Pwm, start.SilentStop));

        time.Advance(SilentStop.KickTime);
        loop.Tick(config);
        time.Advance(2);
        loop.Tick(config);
        time.Advance(2);
        FanAction failed = Only(loop.Tick(config));

        Assert.Equal(((byte)255, SilentStopPhase.RestartFailed), (failed.Pwm, failed.SilentStop));
    }

    [Fact]
    public void LeavingAStop_ForAValueAboveTheKick_StillRunsTheMinimumTime()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 900);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);                                          // stopped
        hw.Values["cpu"] = 60;
        loop.Tick(config);                                          // 128
        time.Advance(SilentStop.KickTime);
        loop.Tick(config);                                          // turns

        hw.Values["cpu"] = 30;
        time.Advance(10);

        Assert.Equal((FanControlState.Curve, (byte)64), (Only(loop.Tick(config)).State, hw.Writes[^1].Pwm));
    }

    [Fact]
    public void TheKick_DoesNotDependOnTheModeWrite()
    {
        var (hw, loop, _, config) = StoppedBehindAWideBand();
        hw.ThrowOnSetMode = true;                                   // a channel that cannot switch its mode on its own

        hw.Values["cpu"] = 41.5;
        FanAction a = Only(loop.Tick(config));

        Assert.Equal(((byte)96, SilentStopPhase.Starting), (a.Pwm, a.SilentStop));
        Assert.Equal((byte)96, hw.Writes[^1].Pwm);
    }

    [Fact]
    public void ASingleDropout_AfterTheKick_IsNoFailedRestart()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 0);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);
        hw.Values["cpu"] = 45;
        loop.Tick(config);

        time.Advance(SilentStop.KickTime);
        hw.Values[Tach] = double.NaN;                               // unreadable once
        loop.Tick(config);
        hw.Values[Tach] = 900;
        time.Advance(1);

        Assert.Equal((byte)64, Only(loop.Tick(config)).Pwm);
        Assert.DoesNotContain((byte)255, Written(hw));
    }

    [Fact]
    public void AfterARestart_TheFanRunsTheMinimumTime_ThenStopsEvenWithoutATemperatureChange()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 900);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);                                          // stopped
        hw.Values["cpu"] = 45;
        loop.Tick(config);                                          // kick
        time.Advance(SilentStop.KickTime);
        loop.Tick(config);                                          // restarted: 64

        hw.Values["cpu"] = 30;                                      // 0 % again, out of the band
        FanAction running = Only(loop.Tick(config));
        Assert.Equal((FanControlState.Curve, (byte)64), (running.State, running.Pwm));
        time.Advance(SilentStop.MinRunTime - TimeSpan.FromSeconds(1));
        Assert.NotEqual(FanControlState.Stopped, Only(loop.Tick(config)).State);

        time.Advance(1);
        FanAction a = Only(loop.Tick(config));

        Assert.Equal((FanControlState.Stopped, FanActionKind.Applied), (a.State, a.Kind));
        Assert.Equal((byte)0, hw.Writes[^1].Pwm);
    }

    /// <summary>Seen live: a temperature resting on the 0 % edge stopped and kicked the fan every 90 s.</summary>
    [Fact]
    public void ATemperatureRestingOnTheEdge_DoesNotStopAndKickTheFanOverAndOver()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 900);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);                                          // stopped

        for (int i = 0; i < 600; i++)
        {
            hw.Values["cpu"] = i % 5 == 0 ? 40.2 : 40.0;            // 0 % up to 40 °C
            loop.Tick(config);
            time.Advance(1);
        }

        Assert.Single(Written(hw), (byte)96);                       // one start
        Assert.Single(Written(hw), (byte)0);                        // and only the first stop
    }

    [Theory]
    [InlineData(InterpolationMode.Linear)]
    [InlineData(InterpolationMode.Step)]
    [InlineData(InterpolationMode.Spline)]
    public void ARunningFan_StopsOnceItIsCoolerThanTheEdgeByTheHysteresis_WhateverTheBandHolds(InterpolationMode mode)
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 900);
        var loop = new ControlLoop(hw, hw, time: time);
        // The edge is 40 °C in every mode: a step curve jumps there, the others rise from there.
        CurvePoint[] points = mode == InterpolationMode.Step
            ? [new(20, 0), new(40, 40), new(80, 100)]
            : [new(20, 0), new(40, 0), new(80, 100)];
        AppConfig config = Config(Fan(), Curve(points: points) with { InterpolationMode = mode });
        loop.Tick(config);                                          // stopped
        hw.Values["cpu"] = 41;
        loop.Tick(config);                                          // kick
        time.Advance(SilentStop.KickTime);
        loop.Tick(config);
        time.Advance(SilentStop.MinRunTime);

        hw.Values["cpu"] = 38.5;                                    // 0 %, but not 2 K below the edge; applied: the band is left
        Assert.Equal((FanControlState.Curve, (byte)64), (Only(loop.Tick(config)).State, hw.Writes[^1].Pwm));
        hw.Values["cpu"] = 37.9;                                    // inside the band around 38.5
        FanAction a = Only(loop.Tick(config));

        Assert.Equal((FanControlState.Stopped, FanActionKind.Applied), (a.State, a.Kind));
        Assert.Equal((byte)0, hw.Writes[^1].Pwm);
    }

    [Fact]
    public void ASave_KeepsWhetherTheFanRunsOrStands_BetweenTheTwoThresholds()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 900);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);                                          // stopped

        hw.Values["cpu"] = 39;                                      // between: 0 %, less than 2 K below the edge
        loop.ConfigChanged();
        Assert.Equal(FanControlState.Stopped, Only(loop.Tick(config)).State);

        hw.Values["cpu"] = 45;
        loop.Tick(config);                                          // kick
        time.Advance(SilentStop.KickTime);
        loop.Tick(config);
        time.Advance(SilentStop.MinRunTime);
        hw.Values["cpu"] = 39;
        loop.ConfigChanged();
        Assert.Equal(FanControlState.Curve, Only(loop.Tick(config)).State);
    }

    // --- the 30-s refresh and failed writes -------------------------------------------------------------------------

    [Fact]
    public void AStop_IsRefreshedLikeAnyHeldSetpoint()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);
        hw.ModeWrites.Clear();

        time.Advance(ControlLoop.LatchRefreshInterval - TimeSpan.FromSeconds(1));
        loop.Tick(config);
        Assert.Single(hw.Writes);
        time.Advance(1);
        FanAction a = Only(loop.Tick(config));

        Assert.Equal((FanControlState.Stopped, FanActionKind.Held), (a.State, a.Kind));
        Assert.Equal(new byte[] { 0, 0 }, Written(hw));
        Assert.Equal(("f", FanMode.Manual), Assert.Single(hw.ModeWrites));
    }

    [Fact]
    public void KicksThatKeepFailing_HandTheStoppedFanBack_AndTheRetryKicksIt()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 900);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);                                          // stopped
        hw.Values["cpu"] = 45;
        hw.ThrowOnSetPwm = true;

        FanAction last = Only(loop.Tick(config));
        for (int i = 1; i < ControlLoop.WriteFailureLimit; i++)
            last = Only(loop.Tick(config));
        Assert.True(last.HandedBack);
        Assert.Contains(("f", FanMode.Auto), hw.ModeWrites);

        hw.ThrowOnSetPwm = false;
        time.Advance(ControlLoop.WriteRetryInterval - TimeSpan.FromSeconds(1));
        Assert.Equal(FanControlState.Failed, Only(loop.Tick(config)).State); // resting
        time.Advance(1);
        FanAction retry = Only(loop.Tick(config));

        Assert.Equal(((byte)96, SilentStopPhase.Starting), (retry.Pwm, retry.SilentStop));
    }

    // --- a config change carries the silent stop over --------------------------------------------------------------

    [Fact]
    public void ASaveDuringAKick_KeepsTheKickAndItsCheck()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 0);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);                                          // stopped
        hw.Values["cpu"] = 60;
        loop.Tick(config);                                          // kick at 128
        time.Advance(4);

        loop.ConfigChanged();
        FanAction held = Only(loop.Tick(config));
        Assert.Equal((FanActionKind.Held, (byte)128, SilentStopPhase.Starting), (held.Kind, held.Pwm, held.SilentStop));

        time.Advance(4);                                            // the original kick's time is up
        loop.Tick(config);
        time.Advance(2);
        loop.Tick(config);
        time.Advance(2);
        FanAction failed = Only(loop.Tick(config));

        Assert.Equal(((byte)255, SilentStopPhase.RestartFailed), (failed.Pwm, failed.SilentStop));
        Assert.Equal(new byte[] { 0, 128, 255 }, Written(hw));
    }

    /// <summary>A fan whose restart failed: at full speed, rpm 0.</summary>
    private static (FakeHardware Hw, ControlLoop Loop, FakeTimeProvider Time, AppConfig Config) RestartFailed()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 0);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);
        hw.Values["cpu"] = 45;
        loop.Tick(config);
        time.Advance(SilentStop.KickTime);
        loop.Tick(config);
        time.Advance(2);
        loop.Tick(config);
        time.Advance(2);
        Assert.Equal(SilentStopPhase.RestartFailed, Only(loop.Tick(config)).SilentStop);
        return (hw, loop, time, config);
    }

    [Fact]
    public void ASaveDuringTheFullSpeedAfterAFailedRestart_KeepsIt_AndTheStopStaysOff()
    {
        var (hw, loop, time, config) = RestartFailed();

        loop.ConfigChanged();
        time.Advance(20);
        FanAction a = Only(loop.Tick(config));
        Assert.Equal(((byte)255, SilentStopPhase.RestartFailed), (a.Pwm, a.SilentStop));
        Assert.Equal((byte)255, hw.Writes[^1].Pwm);

        hw.Values[Tach] = 900;                                      // turns: back to its curve, without the stop
        loop.Tick(config);
        loop.ConfigChanged();
        hw.Values["cpu"] = 30;
        ControlTick tick = loop.Tick(config);

        Assert.Equal(FanControlState.Curve, Only(tick).State);
        Assert.Equal(SilentStopPhase.RestartFailed, tick.SilentStop["f"]);
        Assert.DoesNotContain((byte)0, Written(hw).Skip(1));
    }

    [Fact]
    public void ASaveDuringTheRunAfterARestart_StillDelaysTheStop()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 900);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);                                          // stopped
        hw.Values["cpu"] = 45;
        loop.Tick(config);                                          // kick
        time.Advance(SilentStop.KickTime);
        loop.Tick(config);                                          // restarted

        time.Advance(10);
        loop.ConfigChanged();
        hw.Values["cpu"] = 30;

        Assert.Equal(FanControlState.Curve, Only(loop.Tick(config)).State);
        Assert.Equal((byte)64, hw.Writes[^1].Pwm);
    }

    [Fact]
    public void ASave_GivesARunningFanNoKick()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 45, rpm: 900);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);                                          // daemon start: a kick
        time.Advance(SilentStop.KickTime);
        loop.Tick(config);                                          // 64

        loop.ConfigChanged();
        FanAction a = Only(loop.Tick(config));

        Assert.Equal((FanActionKind.Applied, (byte)64), (a.Kind, a.Pwm));
        Assert.Null(a.SilentStop);
    }

    /// <summary>The release check "save while a fan is silently stopped": no kick, no start, only its stop value.</summary>
    [Fact]
    public void ASave_GivesAStoppedFanNoKick_ItStaysStopped()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 0);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan(cal: Cal() with { StopPwm = 3 }));
        Assert.Equal(FanControlState.Stopped, Only(loop.Tick(config)).State);

        loop.ConfigChanged();                                       // a save that changes nothing the stop depends on

        // Through the kick's time and past the 30-s refresh of the stop.
        var ticks = new List<ControlTick>();
        for (int i = 0; i <= ControlLoop.LatchRefreshInterval.TotalSeconds; i++)
        {
            ticks.Add(loop.Tick(config));
            time.Advance(1);
        }

        Assert.All(ticks, t =>
        {
            FanAction a = Only(t);
            Assert.Equal((FanControlState.Stopped, (byte)3), (a.State, a.Pwm));
            Assert.Null(a.SilentStop);
            Assert.Empty(t.SilentStop);
        });
        Assert.Equal(new byte[] { 3, 3, 3 }, Written(hw));         // the stop, again after the save, the refresh
    }

    [Fact]
    public void AStoppedFan_AfterEveryFanWasRestored_IsKickedAndChecked_AtItsNextWrite()
    {
        // ReturnAllFansToSafeAuto: firmware auto may keep it standing (zero RPM).
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 0);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);                                          // stopped
        hw.RestoreDefaults();
        loop.ResetFilters();

        hw.Values["cpu"] = 60;                                      // 128: no kick needed after an unknown state alone
        FanAction a = Only(loop.Tick(config));

        Assert.Equal(((byte)128, SilentStopPhase.Starting), (a.Pwm, a.SilentStop));
    }

    [Fact]
    public void HardwareThatCameBackAfterASave_IsNotCarried_ButKicked()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 45, rpm: 900);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);
        time.Advance(SilentStop.KickTime);
        loop.Tick(config);                                          // running at 64

        loop.ConfigChanged();
        loop.ChannelAppeared("f", stateUnknown: true);

        Assert.Equal(SilentStopPhase.Starting, Only(loop.Tick(config)).SilentStop);
    }

    [Fact]
    public void AFailedRestart_IsNoLongerReported_OnceTheSwitchIsOff_EvenWithoutACurve()
    {
        var (_, loop, _, _) = RestartFailed();

        AppConfig off = Config(Fan(stopAtZero: false) with { AssignedCurveId = null });
        loop.ConfigChanged();
        ControlTick tick = loop.Tick(off);

        Assert.Equal(FanControlState.HardwareAuto, Only(tick).State);
        Assert.False(tick.SilentStop.ContainsKey("f"));
    }

    [Fact]
    public void AFailedRestart_IsNoLongerReported_OnceTheEntryIsGone()
    {
        var (_, loop, _, config) = RestartFailed();

        loop.ConfigChanged();

        Assert.False(loop.Tick(config with { Fans = [] }).SilentStop.ContainsKey("f"));
    }

    [Fact]
    public void AStopWhoseRefreshKeepsFailing_IsHandedBack_AndTheRetryStopsItAgain()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30);
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan());
        loop.Tick(config);                                          // stopped
        hw.ThrowOnSetPwm = true;
        time.Advance(ControlLoop.LatchRefreshInterval);

        FanAction last = Only(loop.Tick(config));
        for (int i = 1; i < ControlLoop.WriteFailureLimit; i++)
            last = Only(loop.Tick(config));
        Assert.True(last.HandedBack);
        Assert.Contains(("f", FanMode.Auto), hw.ModeWrites);

        hw.ThrowOnSetPwm = false;
        time.Advance(ControlLoop.WriteRetryInterval);
        FanAction retry = Only(loop.Tick(config));

        Assert.Equal((FanControlState.Stopped, FanActionKind.Applied), (retry.State, retry.Kind));
        Assert.Equal(new byte[] { 0, 0 }, Written(hw));
    }

    public static TheoryData<string> NoLongerEligible => new() { "switch off", "new speed sensor", "import" };

    [Theory]
    [MemberData(nameof(NoLongerEligible))]
    public void AStoppedFan_ThatAConfigChangeMakesIneligible_IsKickedAtItsNextWrite_AndCheckedWithItsSensor(string change)
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 0);
        hw.AddFanSensor("other_rpm", 0);
        var loop = new ControlLoop(hw, hw, time: time);
        loop.Tick(Config(Fan()));                                   // stopped
        AppConfig changed = change switch
        {
            "switch off" => Config(Fan(stopAtZero: false)),
            "new speed sensor" => Config(Fan() with { RpmSource = "other_rpm" }),
            _ => Config(Fan(stopAtZero: false)),                    // a backup from before the switch
        };
        if (change == "import")
        {
            hw.RestoreDefaults();                                   // the daemon returns every fan before an import
            loop.ResetFilters();
        }
        loop.ConfigChanged();

        hw.Values["cpu"] = 45;
        FanAction kick = Only(loop.Tick(changed));
        Assert.Equal(((byte)96, SilentStopPhase.Starting), (kick.Pwm, kick.SilentStop));

        // It does not turn: the sensor it has now says so, eligible or not.
        time.Advance(SilentStop.KickTime);
        loop.Tick(changed);
        time.Advance(2);
        loop.Tick(changed);
        time.Advance(2);

        Assert.Equal((byte)255, Only(loop.Tick(changed)).Pwm);
    }

    [Fact]
    public void AStoppedFan_WithoutASpeedSensorNow_IsKickedForTheKickTime_ThenRunsOnItsCurve()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 0);
        var loop = new ControlLoop(hw, hw, time: time);
        loop.Tick(Config(Fan()));                                   // stopped
        hw.Fans[0] = hw.Fans[0] with { Tachometer = null };         // the pairing is gone
        AppConfig changed = Config(Fan(stopAtZero: false));
        loop.ConfigChanged();

        hw.Values["cpu"] = 45;
        Assert.Equal(SilentStopPhase.Starting, Only(loop.Tick(changed)).SilentStop);
        time.Advance(SilentStop.KickTime);
        FanAction after = Only(loop.Tick(changed));

        Assert.Equal((FanControlState.Curve, (byte)32), (after.State, after.Pwm));
        Assert.DoesNotContain((byte)255, Written(hw));
    }

    [Fact]
    public void AFanStillStandingAfterAFailedRestart_GoesBackToFullSpeedUntilItTurns_AfterARestore()
    {
        var (hw, loop, time, config) = RestartFailed();
        hw.RestoreDefaults();
        loop.ResetFilters();

        // What the GUI is sent: the restart that failed before still counts, while the rescue's own check runs.
        ControlTick rescue = loop.Tick(config);
        Assert.Equal(((byte)255, SilentStopPhase.RestartFailed), (Only(rescue).Pwm, rescue.SilentStop["f"]));
        time.Advance(20);                                           // still standing
        ControlTick held = loop.Tick(config);
        Assert.Equal(((byte)255, SilentStopPhase.RestartFailed), (Only(held).Pwm, held.SilentStop["f"]));
        Assert.Equal((byte)255, hw.Writes[^1].Pwm);

        hw.Values[Tach] = 900;
        Assert.Equal((byte)64, Only(loop.Tick(config)).Pwm);
    }

    [Fact]
    public void AFullSpeedRestart_AfterARestoreWithTheSwitchOff_ReportsStarting_UntilItsOwnCheckFails()
    {
        var (hw, loop, time, _) = RestartFailed();
        AppConfig off = Config(Fan(stopAtZero: false));
        hw.RestoreDefaults();
        loop.ResetFilters();

        // Full speed at once - it may still stand - but nothing has failed yet: the speed read is from before the write.
        ControlTick start = loop.Tick(off);
        Assert.Equal(((byte)255, SilentStopPhase.Starting), (Only(start).Pwm, Only(start).SilentStop));
        Assert.Equal(SilentStopPhase.Starting, start.SilentStop["f"]);

        // The kick's time, then three ticks and 4 s without a turn.
        time.Advance(SilentStop.KickTime);
        Assert.Equal(SilentStopPhase.Starting, loop.Tick(off).SilentStop["f"]);
        time.Advance(2);
        Assert.Equal(SilentStopPhase.Starting, loop.Tick(off).SilentStop["f"]);
        time.Advance(2);
        ControlTick failed = loop.Tick(off);
        Assert.Equal(((byte)255, SilentStopPhase.RestartFailed), (Only(failed).Pwm, Only(failed).SilentStop));
        Assert.Equal(SilentStopPhase.RestartFailed, failed.SilentStop["f"]);

        time.Advance(20);                                           // still standing: still full speed
        Assert.Equal((byte)255, Only(loop.Tick(off)).Pwm);
        Assert.All(hw.Writes.Skip(3), w => Assert.Equal((byte)255, w.Pwm));

        hw.Values[Tach] = 900;                                      // turns: its curve, without the silent stop
        ControlTick back = loop.Tick(off);
        Assert.Equal((FanControlState.Curve, (byte)32), (Only(back).State, Only(back).Pwm));
        Assert.False(back.SilentStop.ContainsKey("f"));
    }

    [Fact]
    public void AFullSpeedRestart_AfterARecalibration_ThatTurns_NeverReportsAFailedRestart()
    {
        var (hw, loop, time, _) = RestartFailed();
        AppConfig recalibrated = Config(Fan(cal: Cal() with { StopPwm = 3 }));
        loop.ConfigChanged();

        ControlTick start = loop.Tick(recalibrated);
        Assert.Equal(((byte)255, SilentStopPhase.Starting), (Only(start).Pwm, Only(start).SilentStop));
        Assert.Equal(SilentStopPhase.Starting, start.SilentStop["f"]);

        hw.Values[Tach] = 900;
        time.Advance(SilentStop.KickTime);
        ControlTick back = loop.Tick(recalibrated);

        Assert.Equal((FanControlState.Curve, (byte)64), (Only(back).State, Only(back).Pwm));
        Assert.Null(Only(back).SilentStop);
        Assert.False(back.SilentStop.ContainsKey("f"));
    }

    /// <summary>
    /// A stopped fan whose switch went off together with a coupling to a wrong speed sensor (<c>other_rpm</c>, standing):
    /// its restart is checked with that sensor, so it fails and the fan runs at full speed - while its own sensor shows it
    /// turning. <paramref name="blindable"/>: the curve reads <c>gpu</c>, which a test may make unreadable.
    /// </summary>
    private static (FakeHardware Hw, ControlLoop Loop, FakeTimeProvider Time, string Source) RestartFailedOnAWrongSensor(
        bool blindable = false)
    {
        var time = new FakeTimeProvider();
        FakeHardware hw = blindable ? BlindRig() : Rig(temp: 30, rpm: 900);
        hw.AddFanSensor("other_rpm", 0);
        string source = blindable ? "gpu" : "cpu";
        var loop = new ControlLoop(hw, hw, time: time);
        loop.Tick(Config(Fan(), Curve(source: source)));            // stopped
        AppConfig wrong = Config(Fan(stopAtZero: false) with { RpmSource = "other_rpm" }, Curve(source: source));
        loop.ConfigChanged();
        hw.Values[source] = 45;
        loop.Tick(wrong);                                           // kick 96
        time.Advance(SilentStop.KickTime);
        loop.Tick(wrong);
        time.Advance(2);
        loop.Tick(wrong);
        time.Advance(2);
        ControlTick failed = loop.Tick(wrong);
        Assert.Equal(((byte)255, SilentStopPhase.RestartFailed), (Only(failed).Pwm, failed.SilentStop["f"]));
        return (hw, loop, time, source);
    }

    [Fact]
    public void AFailedRestart_WithTheSwitchOff_IsCheckedWithTheCorrectedSensor_AndGoesBackToItsCurve()
    {
        var (hw, loop, time, _) = RestartFailedOnAWrongSensor();
        AppConfig corrected = Config(Fan(stopAtZero: false) with { RpmSource = Tach });
        loop.ConfigChanged();
        time.Advance(SilentStop.KickTime);

        ControlTick back = loop.Tick(corrected);
        Assert.Equal((FanControlState.Curve, (byte)32), (Only(back).State, Only(back).Pwm));
        Assert.False(back.SilentStop.ContainsKey("f"));

        // It was seen turning: it may no longer stand, so a restore gives it no kick.
        hw.RestoreDefaults();
        loop.ResetFilters();
        FanAction after = Only(loop.Tick(corrected));
        Assert.Equal(((byte)32, (SilentStopPhase?)null), (after.Pwm, after.SilentStop));
    }

    [Fact]
    public void AFailedRestart_WithTheSwitchOff_WhoseSensorIsGone_StaysAtFullSpeed()
    {
        var (hw, loop, time, _) = RestartFailedOnAWrongSensor();
        hw.Fans[0] = hw.Fans[0] with { Tachometer = null };         // no sensor of its own to check with now
        AppConfig removed = Config(Fan(stopAtZero: false));
        loop.ConfigChanged();

        for (int i = 0; i < 3; i++)
        {
            time.Advance(SilentStop.KickTime);
            ControlTick tick = loop.Tick(removed);
            Assert.Equal(((byte)255, SilentStopPhase.RestartFailed), (Only(tick).Pwm, tick.SilentStop["f"]));
        }
        Assert.Equal((byte)255, hw.Writes[^1].Pwm);
    }

    [Fact]
    public void AFailedRestart_WithTheSwitchOff_AndAnUnreadableSource_StaysAtFullSpeedUntilTheCorrectedSensorTurns()
    {
        var (hw, loop, time, source) = RestartFailedOnAWrongSensor(blindable: true);
        AppConfig corrected = Config(Fan(stopAtZero: false) with { RpmSource = Tach }, Curve(source: source));
        hw.Values[Tach] = 0;                                        // does not turn yet
        loop.ConfigChanged();
        loop.Tick(corrected);                                       // carried over, with the curve's value as setpoint
        hw.Values[source] = double.NaN;

        for (int i = 0; i < 2; i++)
        {
            time.Advance(SilentStop.KickTime);
            ControlTick held = loop.Tick(corrected);
            Assert.Equal((FanControlState.CurveHolding, (byte)255), (Only(held).State, Only(held).Pwm));
            Assert.Equal(SilentStopPhase.RestartFailed, held.SilentStop["f"]);
        }

        hw.Values[Tach] = 900;
        ControlTick back = loop.Tick(corrected);

        // Turning, so the full speed ends; the source is unreadable, so the fan is held at its start point at least -
        // never lowered from where it runs faster.
        Assert.Equal((FanControlState.CurveHolding, FanActionKind.Skipped), (Only(back).State, Only(back).Kind));
        Assert.Contains("start point", Only(back).Note);
        Assert.False(back.SilentStop.ContainsKey("f"));
        Assert.Equal(new byte[] { 0, 96, 255 }, Written(hw));
    }

    [Fact]
    public void AStepThatThrows_AfterARestore_OnAFanThatMayStillStand_HandsItToTheFirmware()
    {
        var hw = Rig(temp: 30);
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());
        loop.Tick(Config(Fan()));                                   // stopped
        loop.ResetFilters();

        CurveConfig broken = Curve() with { SourceSensorIds = null! };
        FanAction a = Only(loop.Tick(Config(Fan(), broken)));

        Assert.Equal(FanControlState.HardwareAuto, a.State);
    }

    [Fact]
    public void ACarriedKick_ThatTheCurveWouldStop_RecordsTheFloor_SoAnUnreadableSourceDoesNotKickAgain()
    {
        var time = new FakeTimeProvider();
        var hw = BlindRig();
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan(), Curve(source: "gpu"));
        loop.Tick(config);                                          // stopped
        hw.Values["gpu"] = 45;
        loop.Tick(config);                                          // kick 96
        loop.ConfigChanged();
        hw.Values["gpu"] = 30;                                      // the curve would stop it now
        loop.Tick(config);                                          // the carried kick goes on

        hw.Values["gpu"] = double.NaN;
        time.Advance(SilentStop.KickTime);
        FanAction a = Only(loop.Tick(config));

        Assert.Equal(FanControlState.CurveHolding, a.State);
        Assert.Null(a.SilentStop);                                  // no second kick
        Assert.Equal(new byte[] { 0, 96, 64 }, Written(hw));
    }

    [Fact]
    public void AKickOnAFanMarkedAsAPumpSinceItStopped_IsWrittenEveryTick()
    {
        var time = new FakeTimeProvider();
        var hw = Rig(temp: 30, rpm: 900);
        var loop = new ControlLoop(hw, hw, time: time);
        loop.Tick(Config(Fan()));                                   // stopped
        AppConfig pump = Config(Fan() with { IsPump = true });
        loop.ConfigChanged();
        hw.Values["cpu"] = 45;

        Assert.Equal(SilentStopPhase.Starting, Only(loop.Tick(pump)).SilentStop);
        for (int i = 0; i < 2; i++)
        {
            time.Advance(1);
            int before = hw.Writes.Count;
            FanAction a = Only(loop.Tick(pump));
            Assert.Equal(SilentStopPhase.Starting, a.SilentStop);
            Assert.Equal(before + 1, hw.Writes.Count);
        }
    }

    // --- an unreadable source: never hold a stop blind ---------------------------------------------------------------

    private static FakeHardware BlindRig()
    {
        var hw = Rig(temp: 60, rpm: 900);                           // "cpu" keeps the watchdog seeing
        hw.AddTempSensor("gpu", 30);
        return hw;
    }

    [Fact]
    public void AStoppedFan_WhoseSourceTurnsUnreadable_IsKicked_ThenHeldAtItsStartPoint()
    {
        var time = new FakeTimeProvider();
        var hw = BlindRig();
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan(), Curve(source: "gpu"));
        Assert.Equal(FanControlState.Stopped, Only(loop.Tick(config)).State);

        hw.Values["gpu"] = double.NaN;
        FanAction kick = Only(loop.Tick(config));
        Assert.Equal((FanControlState.CurveHolding, (byte)96, SilentStopPhase.Starting), (kick.State, kick.Pwm, kick.SilentStop));

        time.Advance(SilentStop.KickTime);
        FanAction held = Only(loop.Tick(config));
        Assert.Equal(FanControlState.CurveHolding, held.State);
        Assert.Equal(new byte[] { 0, 96, 64 }, Written(hw));

        time.Advance(1);
        Assert.Equal(FanControlState.CurveHolding, Only(loop.Tick(config)).State);
        Assert.Equal(3, hw.Writes.Count);                           // held, not written every tick
    }

    [Fact]
    public void AStoppedFan_HeldBlind_RunsAtItsMinimum_WhereThatIsAboveTheStartPoint_AlsoOnceTheSourceIsBack()
    {
        var time = new FakeTimeProvider();
        var hw = BlindRig();
        hw.Values["gpu"] = 37;
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(Fan(minPwm: 102), Curve(source: "gpu"));
        Assert.Equal(FanControlState.Stopped, Only(loop.Tick(config)).State);

        hw.Values["gpu"] = double.NaN;
        loop.Tick(config);                                          // kick
        time.Advance(SilentStop.KickTime);
        loop.Tick(config);
        Assert.Equal((byte)102, hw.Writes[^1].Pwm);

        hw.Values["gpu"] = 38.5;                                    // inside the band around 37, too warm to stop
        loop.Tick(config);
        Assert.Equal((byte)102, hw.Writes[^1].Pwm);
    }

    [Fact]
    public void ACalibratedFanWithoutTheSwitch_HeldBlindBelowItsStartPoint_RunsAtTheStartPoint()
    {
        var hw = BlindRig();
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());
        AppConfig config = Config(Fan(stopAtZero: false, minPwm: 0), Curve(source: "gpu"));
        loop.Tick(config);                                          // 0 %, no minimum: 0

        hw.Values["gpu"] = double.NaN;
        FanAction a = Only(loop.Tick(config));

        Assert.Equal(FanControlState.CurveHolding, a.State);
        Assert.Null(a.SilentStop);                                  // no kick: that is the silent stop's
        Assert.Equal(new byte[] { 0, 64 }, Written(hw));
        Assert.DoesNotContain(("f", FanMode.Auto), hw.ModeWrites);
    }

    [Fact]
    public void HoldingBlindAtTheStartPoint_NeverLowersAFanSomethingElseRunsFaster()
    {
        var hw = BlindRig();
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());
        AppConfig config = Config(Fan(stopAtZero: false, minPwm: 0), Curve(source: "gpu"));
        loop.Tick(config);                                          // 0
        hw.Pwm["f"] = 200;                                          // an EC cools harder

        hw.Values["gpu"] = double.NaN;
        FanAction a = Only(loop.Tick(config));

        Assert.Equal(FanControlState.CurveHolding, a.State);
        Assert.Equal(new byte[] { 0 }, Written(hw));
    }

    // --- a step that throws ------------------------------------------------------------------------------------------

    [Fact]
    public void AStepThatThrows_OnAStoppedFan_HandsItToTheFirmware_InsteadOfFreezingIt()
    {
        var hw = Rig(temp: 30);
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());
        loop.Tick(Config(Fan()));                                   // stopped

        CurveConfig broken = Curve() with { SourceSensorIds = null! };
        FanAction a = Only(loop.Tick(Config(Fan(), broken)));

        Assert.Equal(FanControlState.HardwareAuto, a.State);
        Assert.Contains(("f", FanMode.Auto), hw.ModeWrites);
    }

    [Fact]
    public void AStepThatThrows_OnAFanRunningAboveItsStartPoint_IsReportedAsBefore()
    {
        var hw = Rig(temp: 60, rpm: 1200);
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());
        loop.Tick(Config(Fan()));                                   // 128

        CurveConfig broken = Curve() with { SourceSensorIds = null! };
        FanAction a = Only(loop.Tick(Config(Fan(), broken)));

        Assert.Equal(FanControlState.Failed, a.State);
        Assert.Empty(hw.ModeWrites);
    }

    // --- not eligible: the flag is ignored and kept ------------------------------------------------------------------

    public static TheoryData<string> Ineligible => new()
    {
        "pump", "no stop evidence", "no safe start", "stop not below start", "other speed sensor", "no speed sensor",
    };

    [Theory]
    [MemberData(nameof(Ineligible))]
    public void AnIneligibleFan_IsNeverStopped(string why)
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("cpu", 30);
        hw.AddFanSensor(Tach, 900);
        hw.AddFanSensor("other_rpm", 900);
        hw.AddFan("f", tachId: why == "no speed sensor" ? null : Tach);
        FanConfig fan = why switch
        {
            "pump" => Fan() with { IsPump = true },
            "no stop evidence" => Fan(cal: Cal(stop: null)),
            "no safe start" => Fan(cal: Cal(start: FanCalibration.NoSafeStart)),
            "stop not below start" => Fan(cal: Cal(start: 64, stop: 64)),
            "other speed sensor" => Fan() with { RpmSource = "other_rpm" },
            _ => Fan(),
        };
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());

        for (int i = 0; i < 3; i++)
        {
            FanAction a = Only(loop.Tick(Config(fan)));
            Assert.NotEqual(FanControlState.Stopped, a.State);
            Assert.Null(a.SilentStop);
        }
        Assert.DoesNotContain((byte)0, Written(hw));
    }
}
