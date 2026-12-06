// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary>
/// A channel the driver keeps refusing is handed back after <see cref="ControlLoop.WriteFailureLimit"/> failed writes
/// and left alone for <see cref="ControlLoop.WriteRetryInterval"/> - instead of flipping between manual and auto every
/// tick - but only once the hand-back went through, and never a pump.
/// </summary>
public class ControlLoopWriteFailureTests
{
    private static AppConfig Config(bool pump = false) => new()
    {
        FailSafeTempC = 90,
        Curves = new[]
        {
            new CurveConfig
            {
                Id = "c", Name = "c", SourceSensorIds = new[] { "t" }, SmoothingSeconds = 0,
                Points = new[] { new CurvePoint(30, 0), new CurvePoint(80, 100) },
            },
        },
        Fans = new[] { new FanConfig { FanId = "f", Name = "f", AssignedCurveId = "c", IsPump = pump } },
    };

    private static (FakeHardware Hw, FakeTimeProvider Clock, ControlLoop Loop) Setup()
    {
        var hw = new FakeHardware { ThrowOnSetPwm = true };
        hw.AddTempSensor("t", 60);
        hw.AddFan("f");
        var clock = new FakeTimeProvider();
        return (hw, clock, new ControlLoop(hw, hw, time: clock));
    }

    private static void Ticks(ControlLoop loop, AppConfig config, FakeTimeProvider clock, int count)
    {
        for (int i = 0; i < count; i++)
        {
            loop.Tick(config);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
    }

    private static readonly TimeSpan JustBefore = ControlLoop.WriteRetryInterval - TimeSpan.FromSeconds(1);

    [Fact]
    public void RepeatedFailures_HandTheFanBack_AndRestItBeforeTryingAgain()
    {
        var (hw, clock, loop) = Setup();
        AppConfig config = Config();

        Ticks(loop, config, clock, ControlLoop.WriteFailureLimit - 1);
        Assert.Empty(hw.ModeWrites);                            // not yet: a single bad write is no pattern

        ControlTick handBack = loop.Tick(config);
        Assert.Equal(("f", FanMode.Auto), Assert.Single(hw.ModeWrites));
        FanAction failed = Assert.Single(handBack.Actions);
        Assert.Equal(FanControlState.Failed, failed.State);     // the curve does not drive it - the GUI shows that
        Assert.Contains("hardware auto", failed.Note);
        Assert.True(failed.HandedBack);                         // the daemon warns about it

        int attempts = hw.PwmAttempts;
        clock.Advance(JustBefore);
        ControlTick resting = loop.Tick(config);
        Assert.Equal(attempts, hw.PwmAttempts);                 // left alone
        Assert.Equal(FanControlState.Failed, Assert.Single(resting.Actions).State);

        clock.Advance(TimeSpan.FromSeconds(1));
        loop.Tick(config);
        Assert.Equal(attempts + 1, hw.PwmAttempts);             // one more try ...
        Assert.Equal(2, hw.ModeWrites.Count);                   // ... failed: handed back at once, resting again
    }

    [Fact]
    public void AWriteThatGoesThroughAgain_StartsTheCountOver()
    {
        var (hw, clock, loop) = Setup();
        AppConfig config = Config();
        Ticks(loop, config, clock, ControlLoop.WriteFailureLimit);
        clock.Advance(ControlLoop.WriteRetryInterval);

        hw.ThrowOnSetPwm = false;
        Assert.Equal(FanActionKind.Applied, Assert.Single(loop.Tick(config).Actions).Kind);

        hw.ThrowOnSetPwm = true;
        hw.Values["t"] = 70;                                    // outside the hysteresis: the curve writes again
        Ticks(loop, config, clock, ControlLoop.WriteFailureLimit - 1);
        Assert.Single(hw.ModeWrites);                           // only the first hand-back
    }

    [Fact]
    public void AChannelWithoutAutoMode_RestsAtFullSpeed()
    {
        var (hw, clock, loop) = Setup();
        hw.ThrowOnSetPwm = false;
        hw.RejectPwm = v => v != byte.MaxValue;
        hw.ThrowOnSetMode = true;
        AppConfig config = Config();

        Ticks(loop, config, clock, ControlLoop.WriteFailureLimit - 1);
        FanAction handBack = Assert.Single(loop.Tick(config).Actions);

        Assert.Equal(("f", byte.MaxValue), Assert.Single(hw.Writes));
        Assert.Contains("full speed", handBack.Note);
        int attempts = hw.PwmAttempts;
        Ticks(loop, config, clock, 10);
        Assert.Equal(attempts, hw.PwmAttempts);
    }

    [Fact]
    public void AHandBackThatFails_KeepsTheFanWrittenEveryTick()
    {
        // Its state is unknown - possibly manual at a low value: resting would leave it there.
        var (hw, clock, loop) = Setup();
        hw.FailSetModeTransiently = true;
        AppConfig config = Config();

        Ticks(loop, config, clock, ControlLoop.WriteFailureLimit - 1);
        FanAction handBack = Assert.Single(loop.Tick(config).Actions);
        int attempts = hw.PwmAttempts;
        loop.Tick(config);

        Assert.Contains("hand-back failed", handBack.Note);
        Assert.False(handBack.HandedBack);
        Assert.Equal(attempts + 2, hw.PwmAttempts);             // the curve's write and the full-speed hand-back
    }

    [Fact]
    public void APump_IsNeverRested()
    {
        var (hw, clock, loop) = Setup();
        AppConfig config = Config(pump: true);

        Ticks(loop, config, clock, ControlLoop.WriteFailureLimit + 5);

        Assert.Empty(hw.ModeWrites);                            // never handed to firmware auto either
        Assert.Equal(ControlLoop.WriteFailureLimit + 5, hw.PwmAttempts);
    }

    [Fact]
    public void AConfigChange_EndsTheRest()
    {
        var (hw, clock, loop) = Setup();
        AppConfig config = Config();
        Ticks(loop, config, clock, ControlLoop.WriteFailureLimit);
        int attempts = hw.PwmAttempts;

        loop.ResetFilters();
        loop.Tick(config);

        Assert.Equal(attempts + 1, hw.PwmAttempts);
        Assert.Single(hw.ModeWrites);                           // the count started over: no hand-back yet
    }

    [Fact]
    public void HardwareThatCameBack_IsTriedAtOnce()
    {
        var (hw, clock, loop) = Setup();
        AppConfig config = Config();
        Ticks(loop, config, clock, ControlLoop.WriteFailureLimit);
        int attempts = hw.PwmAttempts;

        loop.ChannelAppeared("f", stateUnknown: true);
        loop.Tick(config);

        Assert.Equal(attempts + 1, hw.PwmAttempts);
        Assert.Single(hw.ModeWrites);                           // the count started over too
    }

    [Fact]
    public void AManualValueWritten_EndsTheRest()
    {
        // A manual 0 that goes through, then released: resting would leave the fan standing on it.
        var (hw, clock, loop) = Setup();
        AppConfig config = Config();
        Ticks(loop, config, clock, ControlLoop.WriteFailureLimit);
        hw.ThrowOnSetPwm = false;
        loop.SetManualOverride("f", 0);
        loop.Tick(config);

        loop.SetManualOverride("f", null);
        ControlTick released = loop.Tick(config);

        Assert.Equal(FanActionKind.Applied, Assert.Single(released.Actions).Kind);
        Assert.Equal(("f", (byte)153), hw.Writes[^1]);
    }

    [Fact]
    public void AnOwnerReleasingTheFans_EndsTheRest()
    {
        // Identification and coupling throttle every fan, a resting one included.
        var (hw, clock, loop) = Setup();
        AppConfig config = Config();
        Ticks(loop, config, clock, ControlLoop.WriteFailureLimit);
        hw.ThrowOnSetPwm = false;
        loop.Suspend("other", FanControlState.Identifying);
        loop.Resume("other");

        Assert.Equal(FanActionKind.Applied, Assert.Single(loop.Tick(config).Actions).Kind);
    }

    [Fact]
    public void AHeldSetpointWhoseRefreshKeepsFailing_RestsToo()
    {
        var (hw, clock, loop) = Setup();
        hw.ThrowOnSetPwm = false;
        AppConfig config = Config() with { Curves = [Config().Curves[0] with { HysteresisC = 2 }] };
        loop.Tick(config);                                      // written once, then held
        hw.ThrowOnSetPwm = true;

        for (int i = 0; i < ControlLoop.WriteFailureLimit; i++)
        {
            clock.Advance(ControlLoop.LatchRefreshInterval);
            loop.Tick(config);
        }

        Assert.Contains(("f", FanMode.Auto), hw.ModeWrites);
        int attempts = hw.PwmAttempts;
        clock.Advance(TimeSpan.FromSeconds(30));
        loop.Tick(config);
        Assert.Equal(attempts, hw.PwmAttempts);
    }

    [Fact]
    public void TheWatchdog_StillReachesARestingFan()
    {
        var (hw, clock, loop) = Setup();
        AppConfig config = Config();
        Ticks(loop, config, clock, ControlLoop.WriteFailureLimit);

        hw.Values["t"] = 95;
        Assert.True(loop.Tick(config).FailSafeTriggered);
        Assert.Equal(1, hw.RestoreCount);
    }
}
