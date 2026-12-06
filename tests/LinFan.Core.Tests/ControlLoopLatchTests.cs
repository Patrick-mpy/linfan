// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary>
/// A setpoint the hysteresis holds is written again every <see cref="ControlLoop.LatchRefreshInterval"/>: the firmware
/// may take a channel back unnoticed, and a steady temperature would otherwise never put it back.
/// </summary>
public class ControlLoopLatchTests
{
    private static AppConfig Config(bool pump = false) => new()
    {
        FailSafeTempC = 90,
        Curves = new[]
        {
            new CurveConfig
            {
                Id = "c", Name = "c", SourceSensorIds = new[] { "t" }, HysteresisC = 2, SmoothingSeconds = 0,
                Points = new[] { new CurvePoint(30, 0), new CurvePoint(80, 100) },
            },
        },
        Fans = new[] { new FanConfig { FanId = "f", Name = "f", AssignedCurveId = "c", IsPump = pump } },
    };

    private static (FakeHardware Hw, FakeTimeProvider Clock, ControlLoop Loop) Setup(bool dryRun = false)
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 60); // 60 % → pwm 153, constant: within the hysteresis
        hw.AddFan("f");
        var clock = new FakeTimeProvider();
        return (hw, clock, new ControlLoop(hw, hw, dryRun, clock));
    }

    private static readonly TimeSpan JustBefore = ControlLoop.LatchRefreshInterval - TimeSpan.FromSeconds(1);

    [Fact]
    public void AHeldSetpoint_IsWrittenAgainOnceItIsOld_ManualModeFirst()
    {
        var (hw, clock, loop) = Setup();
        AppConfig config = Config();
        loop.Tick(config);
        Assert.Single(hw.Writes);

        clock.Advance(JustBefore);
        loop.Tick(config);
        Assert.Single(hw.Writes);                       // held, not yet due
        Assert.Empty(hw.ModeWrites);

        clock.Advance(TimeSpan.FromSeconds(1));
        ControlTick tick = loop.Tick(config);
        Assert.Equal(2, hw.Writes.Count);
        Assert.Equal(("f", FanMode.Manual), Assert.Single(hw.ModeWrites));
        Assert.Equal(FanActionKind.Held, Assert.Single(tick.Actions).Kind);

        clock.Advance(JustBefore);
        loop.Tick(config);
        Assert.Equal(2, hw.Writes.Count);               // the refresh started the interval over
    }

    [Fact]
    public void TheRefresh_WritesTheCurvesSetpoint_NotWhatTheChannelReadsBack()
    {
        var (hw, clock, loop) = Setup();
        AppConfig config = Config();
        loop.Tick(config);

        hw.Pwm["f"] = 40;                               // the firmware took it back and runs it slower
        clock.Advance(ControlLoop.LatchRefreshInterval);
        loop.Tick(config);

        Assert.Equal(("f", (byte)153), hw.Writes[^1]);
    }

    [Fact]
    public void TheRefresh_NeverLowersAFanSomethingElseRunsFaster()
    {
        var (hw, clock, loop) = Setup();
        AppConfig config = Config();
        loop.Tick(config);

        hw.Pwm["f"] = 153 + ControlLoop.RefreshNeverLowerTolerance + 1; // an EC cools harder
        clock.Advance(ControlLoop.LatchRefreshInterval);
        loop.Tick(config);
        clock.Advance(ControlLoop.LatchRefreshInterval);
        loop.Tick(config);
        Assert.Single(hw.Writes);
        Assert.Empty(hw.ModeWrites);

        hw.Pwm["f"] = 153 + ControlLoop.RefreshNeverLowerTolerance; // back within the tolerance: due at once
        loop.Tick(config);
        Assert.Equal(2, hw.Writes.Count);
        Assert.Equal(("f", (byte)153), hw.Writes[^1]);
    }

    [Fact]
    public void APump_IsNeverHeldByTheHysteresis()
    {
        var (hw, _, loop) = Setup();
        AppConfig config = Config(pump: true);
        for (int i = 0; i < 3; i++)
            loop.Tick(config);

        Assert.Equal(3, hw.Writes.Count);
        Assert.All(hw.Writes, w => Assert.Equal(153, w.Pwm));
    }

    [Fact]
    public void ACurveHoldingOnAnUnreadableSource_IsRefreshedAndStaysHolding()
    {
        var (hw, clock, loop) = Setup();
        AppConfig config = Config();
        loop.Tick(config);

        hw.Values.Remove("t");                          // the source turns unreadable; another sensor keeps the watchdog seeing
        hw.AddTempSensor("other", 50);
        hw.Pwm["f"] = 0;
        clock.Advance(ControlLoop.LatchRefreshInterval);
        ControlTick tick = loop.Tick(config);

        Assert.Equal(("f", (byte)153), hw.Writes[^1]);
        Assert.Equal(FanControlState.CurveHolding, Assert.Single(tick.Actions).State);
    }

    [Fact]
    public void APumpHoldingOnAnUnreadableSource_IsWrittenEveryTick()
    {
        var (hw, _, loop) = Setup();
        AppConfig config = Config(pump: true);
        loop.Tick(config);

        hw.Values.Remove("t");
        hw.AddTempSensor("other", 50);
        hw.Pwm["f"] = 255;                              // also when it reads back faster: auto may stand it still next
        loop.Tick(config);
        loop.Tick(config);

        Assert.Equal(3, hw.Writes.Count);
        Assert.All(hw.Writes, w => Assert.Equal(153, w.Pwm));
    }

    [Fact]
    public void AFailedRefresh_IsReportedAsFailed()
    {
        var (hw, clock, loop) = Setup();
        AppConfig config = Config();
        loop.Tick(config);

        hw.ThrowOnSetPwm = true;
        clock.Advance(ControlLoop.LatchRefreshInterval);
        ControlTick tick = loop.Tick(config);

        Assert.Equal(FanControlState.Failed, Assert.Single(tick.Actions).State);
    }

    [Fact]
    public void ADryRun_NeverRefreshes()
    {
        var (hw, clock, loop) = Setup(dryRun: true);
        AppConfig config = Config();
        loop.Tick(config);
        clock.Advance(ControlLoop.LatchRefreshInterval * 3);
        loop.Tick(config);

        Assert.Empty(hw.Writes);
        Assert.Empty(hw.ModeWrites);
    }
}
