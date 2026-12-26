// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary>
/// A curve with several sources whose one source stops reading while the others still do: the lost one may have been
/// the hot one and may still be heating up, unseen. The curve goes on with the rest, but its input never falls below
/// what it was the last time every source read. The lost sensors stay cool here (below the watchdog's near-limit
/// margin), so only the curve decides.
/// </summary>
public class ControlLoopPartialSourceLossTests
{
    // 30..80 °C → 0..100 %: 70 °C = 80 % = 204, 40 °C = 20 % = 51, 55 °C = 50 % = 128.
    private static AppConfig Config(SensorAggregation mix, params string[] sources) => new()
    {
        FailSafeTempC = 90,
        Curves = new[]
        {
            new CurveConfig
            {
                Id = "c", Name = "c", SourceSensorIds = sources, Aggregation = mix, SmoothingSeconds = 0,
                HysteresisC = 0, Points = new[] { new CurvePoint(30, 0), new CurvePoint(80, 100) },
            },
        },
        Fans = new[] { new FanConfig { FanId = "f", Name = "f", AssignedCurveId = "c" } },
    };

    private static FakeHardware Hw(double cpu, double gpu)
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("cpu", cpu);
        hw.AddTempSensor("gpu", gpu);
        hw.AddFan("f", canControl: true);
        return hw;
    }

    private static byte? Pwm(ControlTick tick) => Assert.Single(tick.Actions).Pwm;

    [Theory]
    [InlineData(SensorAggregation.Max)]
    [InlineData(SensorAggregation.Avg)]
    public void TheHotSourceLost_TheFanKeepsWhatItHadWithAllSources(SensorAggregation mix)
    {
        var hw = Hw(cpu: 40, gpu: 70);
        var loop = new ControlLoop(hw, hw, dryRun: true);
        AppConfig config = Config(mix, "cpu", "gpu");
        byte? before = Pwm(loop.Tick(config));

        hw.Values["gpu"] = double.NaN;

        Assert.Equal(before, Pwm(loop.Tick(config)));
        Assert.Equal(before, Pwm(loop.Tick(config)));
    }

    [Fact]
    public void ASourceThatIsUnknownToTheBackend_CountsAsLostToo()
    {
        var hw = Hw(cpu: 40, gpu: 70);
        var loop = new ControlLoop(hw, hw, dryRun: true);
        AppConfig config = Config(SensorAggregation.Max, "cpu", "gpu");
        Assert.Equal((byte)204, Pwm(loop.Tick(config)));

        hw.Values.Remove("gpu");

        Assert.Equal((byte)204, Pwm(loop.Tick(config)));
    }

    [Fact]
    public void TheRemainingSources_MayStillRaiseIt()
    {
        var hw = Hw(cpu: 40, gpu: 70);
        var loop = new ControlLoop(hw, hw, dryRun: true);
        AppConfig config = Config(SensorAggregation.Max, "cpu", "gpu");
        loop.Tick(config);
        hw.Values["gpu"] = double.NaN;

        hw.Values["cpu"] = 80;

        Assert.Equal((byte)255, Pwm(loop.Tick(config)));
    }

    [Fact]
    public void ACoolSourceLostUnderAvg_RaisesTheInput_AsBefore()
    {
        var hw = Hw(cpu: 40, gpu: 70); // Avg 55 °C = 128
        var loop = new ControlLoop(hw, hw, dryRun: true);
        AppConfig config = Config(SensorAggregation.Avg, "cpu", "gpu");
        Assert.Equal((byte)128, Pwm(loop.Tick(config)));

        hw.Values["cpu"] = double.NaN;

        Assert.Equal((byte)204, Pwm(loop.Tick(config))); // the hot one alone
    }

    [Fact]
    public void OnceEverySourceReadsAgain_TheCurveFollowsThemDown()
    {
        var hw = Hw(cpu: 40, gpu: 70);
        var loop = new ControlLoop(hw, hw, dryRun: true);
        AppConfig config = Config(SensorAggregation.Max, "cpu", "gpu");
        loop.Tick(config);
        hw.Values["gpu"] = double.NaN;
        loop.Tick(config);

        hw.Values["gpu"] = 40;

        Assert.Equal((byte)51, Pwm(loop.Tick(config)));
    }

    [Fact]
    public void AConfigChangeThatKeepsTheSources_KeepsTheFloor()
    {
        var hw = Hw(cpu: 40, gpu: 70);
        var loop = new ControlLoop(hw, hw, dryRun: true);
        AppConfig config = Config(SensorAggregation.Max, "cpu", "gpu");
        loop.Tick(config);
        hw.Values["gpu"] = double.NaN;

        loop.ConfigChanged(); // a save, a calibration result …
        loop.ResetFilters();  // … or every fan restored to hardware auto

        Assert.Equal((byte)204, Pwm(loop.Tick(config)));
    }

    [Theory]
    [InlineData(SensorAggregation.Avg, new[] { "cpu", "gpu" })]
    [InlineData(SensorAggregation.Max, new[] { "cpu", "board" })]
    public void OtherSourcesOrAnotherMix_DoNotInheritIt(SensorAggregation mix, string[] sources)
    {
        var hw = Hw(cpu: 40, gpu: 70);
        var loop = new ControlLoop(hw, hw, dryRun: true);
        loop.Tick(Config(SensorAggregation.Max, "cpu", "gpu"));
        hw.Values["gpu"] = double.NaN;

        Assert.Equal((byte)51, Pwm(loop.Tick(Config(mix, sources)))); // cpu alone
    }

    [Fact]
    public void TheSameSourcesReordered_KeepTheFloor()
    {
        var hw = Hw(cpu: 40, gpu: 70);
        var loop = new ControlLoop(hw, hw, dryRun: true);
        loop.Tick(Config(SensorAggregation.Max, "cpu", "gpu"));
        hw.Values["gpu"] = double.NaN;

        Assert.Equal((byte)204, Pwm(loop.Tick(Config(SensorAggregation.Max, "gpu", "cpu"))));
    }

    [Fact]
    public void FansSharingTheCurve_AllGetTheFloor()
    {
        var hw = Hw(cpu: 40, gpu: 70);
        hw.AddFan("g", canControl: true);
        var loop = new ControlLoop(hw, hw, dryRun: true);
        AppConfig config = Config(SensorAggregation.Max, "cpu", "gpu") with
        {
            Fans = new[]
            {
                new FanConfig { FanId = "f", Name = "f", AssignedCurveId = "c" },
                new FanConfig { FanId = "g", Name = "g", AssignedCurveId = "c" },
            },
        };
        loop.Tick(config);
        hw.Values["gpu"] = double.NaN;

        Assert.All(loop.Tick(config).Actions, a => Assert.Equal((byte)204, a.Pwm));
    }

    [Fact]
    public void WrittenWithSmoothingAndHysteresis_TheFanStaysWhereItWas()
    {
        var hw = Hw(cpu: 40, gpu: 70);
        var time = new FakeTimeProvider();
        var loop = new ControlLoop(hw, hw, time: time);
        AppConfig config = Config(SensorAggregation.Max, "cpu", "gpu") with
        {
            Curves = new[] { Config(SensorAggregation.Max, "cpu", "gpu").Curves[0] with { SmoothingSeconds = 10, HysteresisC = 2 } },
        };
        for (int i = 0; i < 12; i++)
        {
            loop.Tick(config);
            time.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Equal((byte)204, hw.Pwm["f"]);

        hw.Values["gpu"] = double.NaN;
        for (int i = 0; i < 12; i++)
        {
            loop.Tick(config);
            time.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal((byte)204, hw.Pwm["f"]);
    }

    [Fact]
    public void ASourceLostNearTheLimit_StillTripsAsBlind()
    {
        var hw = Hw(cpu: 40, gpu: 82); // within the watchdog's margin of 90 °C
        var loop = new ControlLoop(hw, hw);
        AppConfig config = Config(SensorAggregation.Max, "cpu", "gpu");
        loop.Tick(config);

        hw.Values["gpu"] = double.NaN;
        ControlTick tick = loop.Tick(config);
        for (int i = 0; i < 5 && !tick.FailSafeTriggered; i++)
            tick = loop.Tick(config);

        Assert.Equal(FailSafeState.Blind, tick.FailSafe);
    }

    // --- no stop and nothing below the start point while a source is lost ---------------------------------------------

    private const string Tach = "fan1_rpm";

    // Stands at 32, starts at 64; the kick is 96.
    private static FanCalibration Cal() => new()
    {
        StartPwm = 64,
        MinRpm = 400,
        MaxRpm = 2000,
        Samples =
        [
            new(0, 0), new(32, 0), new(64, 400), new(96, 900), new(128, 1200), new(160, 1500), new(192, 1700),
            new(224, 1900), new(255, 2000),
        ],
        Tachometer = Tach,
        StopPwm = 0,
        Revision = CalibrationService.CurrentRevision,
    };

    // 0 % up to 40 °C, then linear to 100 % at 80 °C.
    private static AppConfig Quiet(FanConfig fan) => Config(SensorAggregation.Max, "cpu", "gpu") with
    {
        Curves = new[]
        {
            Config(SensorAggregation.Max, "cpu", "gpu").Curves[0] with
            {
                Points = new[] { new CurvePoint(40, 0), new CurvePoint(80, 100) },
            },
        },
        Fans = new[] { fan },
    };

    private static FakeHardware QuietRig()
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("cpu", 30);
        hw.AddTempSensor("gpu", 35);
        hw.AddFanSensor(Tach, 0);
        hw.AddFan("f", tachId: Tach);
        return hw;
    }

    [Fact]
    public void AStoppedFan_IsStartedAgain_AndRunsAtLeastItsStartPoint()
    {
        var hw = QuietRig();
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());
        AppConfig config = Quiet(new FanConfig
        {
            FanId = "f",
            AssignedCurveId = "c",
            MinPwm = 0,
            StopAtZero = true,
            Calibration = Cal(),
        });
        Assert.Equal(FanControlState.Stopped, Assert.Single(loop.Tick(config).Actions).State);

        hw.Values["gpu"] = double.NaN;
        FanAction a = Assert.Single(loop.Tick(config).Actions);

        Assert.NotEqual(FanControlState.Stopped, a.State);
        Assert.True(hw.Pwm["f"] >= 64, $"wrote {hw.Pwm["f"]}");
    }

    [Fact]
    public void ACalibratedFan_RunsNoLowerThanItsStartPoint()
    {
        var hw = QuietRig();
        hw.Values["cpu"] = 45; // 12.5 % = 32, below the start point
        var loop = new ControlLoop(hw, hw, dryRun: true, time: new FakeTimeProvider());
        AppConfig config = Quiet(new FanConfig { FanId = "f", AssignedCurveId = "c", MinPwm = 0, Calibration = Cal() });
        Assert.Equal((byte)32, Pwm(loop.Tick(config)));

        hw.Values["gpu"] = double.NaN;

        Assert.Equal((byte)64, Pwm(loop.Tick(config)));
    }

    [Fact]
    public void AnUncalibratedFanAtZero_GoesToTheFirmware()
    {
        var hw = QuietRig();
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());
        AppConfig config = Quiet(new FanConfig { FanId = "f", AssignedCurveId = "c", MinPwm = 0 });
        loop.Tick(config);
        Assert.Equal((byte)0, hw.Pwm["f"]);
        hw.ModeWrites.Clear();

        hw.Values["gpu"] = double.NaN;
        loop.Tick(config);

        Assert.Contains(("f", FanMode.Auto), hw.ModeWrites);
    }

    [Fact]
    public void ASourceThatNeverRead_LeavesTheInputToTheOthers()
    {
        var hw = Hw(cpu: 40, gpu: double.NaN);
        var loop = new ControlLoop(hw, hw, dryRun: true);

        Assert.Equal((byte)51, Pwm(loop.Tick(Config(SensorAggregation.Max, "cpu", "gpu"))));
    }

    [Fact]
    public void EverySourceLostAndOneBack_TheFloorStillHolds()
    {
        var hw = Hw(cpu: 40, gpu: 70);
        var loop = new ControlLoop(hw, hw, dryRun: true);
        AppConfig config = Config(SensorAggregation.Max, "cpu", "gpu");
        loop.Tick(config);
        hw.Values["gpu"] = double.NaN;
        hw.Values["cpu"] = double.NaN;
        loop.Tick(config); // held as before

        hw.Values["cpu"] = 40;

        Assert.Equal((byte)204, Pwm(loop.Tick(config)));
    }

    private static AppConfig Banded(FanConfig fan, double hysteresis = 2) => Quiet(fan) with
    {
        Curves = new[] { Quiet(fan).Curves[0] with { HysteresisC = hysteresis } },
    };

    [Fact]
    public void TheBand_DoesNotKeepAValueBelowTheStartPoint()
    {
        var hw = QuietRig();
        hw.Values["cpu"] = 45; // 32, below the start point
        var loop = new ControlLoop(hw, hw, dryRun: true, time: new FakeTimeProvider());
        AppConfig config = Banded(new FanConfig { FanId = "f", AssignedCurveId = "c", MinPwm = 0, Calibration = Cal() });
        Assert.Equal((byte)32, Pwm(loop.Tick(config)));

        hw.Values["gpu"] = double.NaN; // the floor keeps the input within the band

        Assert.Equal((byte)64, Pwm(loop.Tick(config)));
    }

    [Fact]
    public void TheBand_DoesNotKeepAnUncalibratedFanAtZero()
    {
        var hw = QuietRig();
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());
        AppConfig config = Banded(new FanConfig { FanId = "f", AssignedCurveId = "c", MinPwm = 0 });
        loop.Tick(config);
        Assert.Equal((byte)0, hw.Pwm["f"]);

        hw.Values["gpu"] = double.NaN;
        hw.Values["cpu"] = 41; // a little above the 0 % edge, within the band
        hw.ModeWrites.Clear();
        loop.Tick(config);

        Assert.True(hw.Pwm["f"] > 0 || hw.ModeWrites.Contains(("f", FanMode.Auto)), $"held at {hw.Pwm["f"]}");
    }

    [Fact]
    public void HandedToTheFirmware_ItStaysThere_WhileTheInputHoversAtTheZeroEdge()
    {
        var hw = QuietRig();
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());
        AppConfig config = Banded(new FanConfig { FanId = "f", AssignedCurveId = "c", MinPwm = 0 });
        hw.Values["cpu"] = 39.5;
        loop.Tick(config);
        hw.Values["gpu"] = double.NaN;
        loop.Tick(config); // 0 % at 39.5 °C → firmware
        int writes = hw.Writes.Count;

        foreach (double cpu in new[] { 40.5, 39.8, 41.0, 40.2 })
        {
            hw.Values["cpu"] = cpu;
            loop.Tick(config);
        }

        Assert.Equal(writes, hw.Writes.Count); // no manual write in between
        hw.Values["cpu"] = 45; // above the band: the curve drives it again
        loop.Tick(config);
        Assert.Equal((byte)32, hw.Pwm["f"]);
    }

    [Fact]
    public void AConfigChange_JudgesAFanHandedToTheFirmwareAnew()
    {
        var hw = QuietRig();
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());
        AppConfig config = Banded(new FanConfig { FanId = "f", AssignedCurveId = "c", MinPwm = 0 });
        hw.Values["cpu"] = 39.5;
        loop.Tick(config);
        hw.Values["gpu"] = double.NaN;
        loop.Tick(config); // 0 % at 39.5 °C → firmware
        int writes = hw.Writes.Count;

        loop.ConfigChanged();
        hw.Values["cpu"] = 40.5; // within the old band: the curve's value now
        loop.Tick(config);
        Assert.Equal(writes + 1, hw.Writes.Count);

        hw.ModeWrites.Clear();
        hw.Values["cpu"] = 39.8; // back at 0 % → firmware again, no write
        loop.Tick(config);
        Assert.Contains(("f", FanMode.Auto), hw.ModeWrites);
        Assert.Equal(writes + 1, hw.Writes.Count);
    }

    [Fact]
    public void AStartPointThatCameWithAConfigChange_HoldsAtOnce()
    {
        var hw = QuietRig();
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());
        hw.Values["cpu"] = 39.5;
        loop.Tick(Banded(new FanConfig { FanId = "f", AssignedCurveId = "c", MinPwm = 0 }));
        hw.Values["gpu"] = double.NaN;
        loop.Tick(Banded(new FanConfig { FanId = "f", AssignedCurveId = "c", MinPwm = 0 })); // → firmware

        loop.ConfigChanged();
        loop.Tick(Banded(new FanConfig { FanId = "f", AssignedCurveId = "c", MinPwm = 0, Calibration = Cal() }));

        Assert.Equal((byte)64, hw.Pwm["f"]); // its start point, not left on the firmware against the old band
    }

    [Fact]
    public void APumpOnTheCurve_StaysAtItsFloor_AndNeverGoesToTheFirmware()
    {
        var hw = QuietRig();
        var loop = new ControlLoop(hw, hw, time: new FakeTimeProvider());
        AppConfig config = Quiet(new FanConfig { FanId = "f", AssignedCurveId = "c", IsPump = true, MinPwm = 77 });
        loop.Tick(config);

        hw.Values["gpu"] = double.NaN;
        loop.Tick(config);

        Assert.True(hw.Pwm["f"] >= 77);
        Assert.DoesNotContain(("f", FanMode.Auto), hw.ModeWrites);
    }

    // --- what the tick reports about it --------------------------------------------------------------------------------

    [Fact]
    public void TheTickReports_TheLostSource_AndTheInputInEffect()
    {
        var hw = Hw(cpu: 40, gpu: 70);
        var loop = new ControlLoop(hw, hw, dryRun: true);
        AppConfig config = Config(SensorAggregation.Max, "cpu", "gpu");
        CurveInput full = loop.Tick(config).CurveInputs["c"];
        hw.Values["gpu"] = double.NaN;

        CurveInput partial = loop.Tick(config).CurveInputs["c"];

        Assert.Equal(70, full.Value);
        Assert.Empty(full.MissingSources);
        Assert.False(full.IsPartialLoss);
        Assert.Equal(70, partial.Value); // the floor, not the 40 of the source that still reads
        Assert.Equal(["gpu"], partial.MissingSources);
        Assert.True(partial.IsPartialLoss);
    }

    [Fact]
    public void EverySourceLost_IsReportedWithoutAnInput()
    {
        var hw = Hw(cpu: double.NaN, gpu: double.NaN);
        hw.AddTempSensor("board", 30);
        var loop = new ControlLoop(hw, hw, dryRun: true);

        CurveInput input = loop.Tick(Config(SensorAggregation.Max, "cpu", "gpu")).CurveInputs["c"];

        Assert.True(double.IsNaN(input.Value));
        Assert.Equal(["cpu", "gpu"], input.MissingSources);
        Assert.False(input.IsPartialLoss);
    }

    [Fact]
    public void ACurveTheTickDidNotEvaluate_IsNotReported()
    {
        var hw = Hw(cpu: 40, gpu: 70);
        var loop = new ControlLoop(hw, hw, dryRun: true);
        AppConfig config = Config(SensorAggregation.Max, "cpu", "gpu");
        loop.Tick(config);
        hw.Values["gpu"] = double.NaN;
        loop.Tick(config);

        loop.SetManualOverride("f", 128);
        Assert.Empty(loop.Tick(config).CurveInputs); // driven by hand
        loop.SetManualOverride("f", null);
        Assert.Empty(loop.Tick(config with { Curves = [config.Curves[0] with { Enabled = false }] }).CurveInputs);
        hw.Values["cpu"] = 95;
        Assert.Empty(loop.Tick(config).CurveInputs); // over the limit: the fail-safe drives every fan
    }
}
