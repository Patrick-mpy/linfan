// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

public class PumpMonitorTests
{
    private static AppConfig Config(bool pump = true, string? rpmSource = "tp") => new()
    {
        Fans = new[] { new FanConfig { FanId = "p", IsPump = pump, RpmSource = rpmSource } },
    };

    private static FakeHardware Hw(double rpm)
    {
        var hw = new FakeHardware();
        hw.AddFan("p", canControl: true, tachId: "tp");
        hw.AddFanSensor("tp", rpm);
        return hw;
    }

    /// <summary>Updates once per step of <paramref name="seconds"/>, advancing the clock after each.</summary>
    private static void Run(PumpMonitor monitor, FakeTimeProvider clock, AppConfig config, FakeHardware hw,
        int ticks, double seconds)
    {
        for (int i = 0; i < ticks; i++)
        {
            monitor.Update(config, hw);
            clock.Advance(seconds);
        }
    }

    [Fact]
    public void ATurningPump_NeverTrips()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);

        Run(monitor, clock, Config(), Hw(2500), ticks: 30, seconds: 1);

        Assert.False(monitor.Stopped);
        Assert.Empty(monitor.Unwatched);
    }

    [Fact]
    public void AStandstill_NeedsItsTicksAndItsTime()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(0);

        // Five ticks, but only 1 s: a short poll interval must not trip on a single hiccup.
        Run(monitor, clock, Config(), hw, ticks: 5, seconds: 0.2);
        Assert.False(monitor.Stopped);

        // Time is there (4 s) but only two ticks: a long poll interval needs its count too.
        clock = new FakeTimeProvider();
        monitor = new PumpMonitor(clock);
        monitor.Update(Config(), hw);
        clock.Advance(4);
        monitor.Update(Config(), hw);
        Assert.False(monitor.Stopped);

        // Both: three ticks that span 4 s.
        clock.Advance(2);
        monitor.Update(Config(), hw);
        Assert.True(monitor.Stopped);
        Assert.Contains("Pump p stopped", monitor.Reason);
    }

    [Fact]
    public void AnUnreadableSpeed_IsToldApartFromAStandstillAndGetsMoreTime()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(double.NaN);

        // 6 s of NaN would have tripped a standstill; an unreadable speed is not a stopped pump yet.
        Run(monitor, clock, Config(), hw, ticks: 7, seconds: 1);
        Assert.False(monitor.Stopped);

        Run(monitor, clock, Config(), hw, ticks: 6, seconds: 1);
        Assert.True(monitor.Stopped);
        Assert.Contains("not readable", monitor.Reason);
    }

    [Fact]
    public void ATachGlitch_IsNoTurningPump_AndTripsLikeAnUnreadableSpeed()
    {
        // 36,000 RPM is a nearly empty pulse count, not a speed: read as "turning" it would hide a standstill for good.
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);

        Run(monitor, clock, Config(), Hw(36000), ticks: 13, seconds: 1);

        Assert.True(monitor.Stopped);
        Assert.Contains("tach glitch", monitor.Reason);
    }

    [Fact]
    public void AGlitchBetweenStandingReadings_DoesNotResetTheStandstill()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(0);

        foreach (double rpm in new double[] { 0, 36000, 0, 36000, 0 })
        {
            hw.Values["tp"] = rpm;
            monitor.Update(Config(), hw);
            clock.Advance(1);
        }

        Assert.True(monitor.Stopped);                                    // three standing ticks over 4 s
        Assert.Contains("Pump p stopped", monitor.Reason);
    }

    /// <summary>One update per value, a second apart.</summary>
    private static void Feed(PumpMonitor monitor, FakeTimeProvider clock, AppConfig config, FakeHardware hw, params double[] rpms)
    {
        foreach (double rpm in rpms)
        {
            hw.Values["tp"] = rpm;
            monitor.Update(config, hw);
            clock.Advance(1);
        }
    }

    [Fact]
    public void StandingAndUnreadableInTurn_StillTrips()
    {
        // Each kind alone never reaches its count: a NaN breaks the standstill streak, a 0 used to break the other one.
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(0);

        Feed(monitor, clock, Config(), hw, 0, double.NaN, 0, double.NaN, 0, double.NaN, 0, double.NaN, 0, double.NaN, 0);

        Assert.True(monitor.Stopped);
        Assert.Contains("not turning", monitor.Reason);
    }

    [Fact]
    public void GlitchesAndUnreadableReadings_TripAsUnreadable()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(0);

        Feed(monitor, clock, Config(), hw, 36000, double.NaN, 36000, double.NaN, 36000, double.NaN, 36000, double.NaN,
            36000, double.NaN, 36000);

        Assert.True(monitor.Stopped);
    }

    [Fact]
    public void Glitches_NeverReleaseAHeldVerdict()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(0);
        Feed(monitor, clock, Config(), hw, 0, 0, 0, 0, 0);
        Assert.True(monitor.Stopped);

        Feed(monitor, clock, Config(), hw, Enumerable.Repeat(36000.0, 30).ToArray());

        Assert.True(monitor.Stopped);
        Assert.Empty(monitor.Latched);
    }

    [Fact]
    public void AGlitchOnlyRun_SaysTheCalibrationMayNoLongerFit()
    {
        // A pump calibrated at 1,800 RPM, replaced on the same header by one that turns at 5,600: every reading lies above
        // 3 × 1,800. Full speed is the safe answer; the reason has to say why.
        AppConfig config = new()
        {
            Fans = [new FanConfig
            {
                FanId = "p", IsPump = true, RpmSource = "tp",
                Calibration = new FanCalibration { MaxRpm = 1800, Tachometer = "tp" },
            }],
        };
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);

        Run(monitor, clock, config, Hw(5600), ticks: 13, seconds: 1);

        Assert.True(monitor.Stopped);
        Assert.Contains("recalibrate", monitor.Reason);
    }

    [Fact]
    public void ACalibrationThatNeverSawThePumpTurn_GivesNoGlitchCeiling()
    {
        // A pump ramp that stalled at once stores MaxRpm 20: 3 × 20 would put a standing 80 RPM above the ceiling and a
        // turning pump among the glitches.
        AppConfig config = new()
        {
            Fans = [new FanConfig
            {
                FanId = "p", IsPump = true, RpmSource = "tp",
                Calibration = new FanCalibration { MaxRpm = 20, Tachometer = "tp" },
            }],
        };
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);

        Run(monitor, clock, config, Hw(80), ticks: 3, seconds: 2);    // standing: 3 ticks over 4 s
        Assert.True(monitor.Stopped);
        Assert.Contains("Pump p stopped", monitor.Reason);

        Assert.Equal(TachGlitch.AboveRpm, PumpProtection.GlitchCeiling(config.Fans[0], "tp"));
    }

    [Fact]
    public void TheGlitchCeiling_FollowsThePumpsCalibration_WithTheSameSensor()
    {
        FanConfig calibrated = new()
        {
            FanId = "p",
            IsPump = true,
            RpmSource = "tp",
            Calibration = new FanCalibration { MaxRpm = 2000, Tachometer = "tp" },
        };

        Assert.Equal(6000, PumpProtection.GlitchCeiling(calibrated, "tp"));                    // 3 × 2000
        Assert.Equal(TachGlitch.AboveRpm, PumpProtection.GlitchCeiling(calibrated, "other"));  // another sensor
        Assert.True(PumpProtection.GlitchCeiling(new FanConfig { FanId = "p" }, "tp") > 4800);  // a fast D5, uncalibrated
    }

    [Fact]
    public void ASensorTheBackendDoesNotKnow_CountsAsUnreadable()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        var hw = new FakeHardware();
        hw.AddFan("p", true, "tp"); // no sensor "tp": FakeHardware answers NaN

        Run(monitor, clock, Config(), hw, ticks: 14, seconds: 1);

        Assert.True(monitor.Stopped);
    }

    [Fact]
    public void ABlipOfLife_RestartsTheStandstillCount()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(0);

        Run(monitor, clock, Config(), hw, ticks: 3, seconds: 1);
        hw.Values["tp"] = 2500;
        Run(monitor, clock, Config(), hw, ticks: 1, seconds: 1);
        hw.Values["tp"] = 0;
        Run(monitor, clock, Config(), hw, ticks: 3, seconds: 1);

        Assert.False(monitor.Stopped);
    }

    [Fact]
    public void AFanThatIsNotMarkedAsPump_NeverTripsAtZeroRpm()
    {
        // The unused header of the test box: 0 RPM all the time, and nothing to protect.
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);

        Run(monitor, clock, Config(pump: false), Hw(0), ticks: 60, seconds: 1);

        Assert.False(monitor.Stopped);
        Assert.Empty(monitor.Unwatched);
    }

    [Fact]
    public void APumpWithoutAVerifiedSpeedSensor_IsNotWatchedAndSaysSo()
    {
        // The backend's own pairing may name a case fan's tachometer: watching it would never see the pump stand.
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(0);

        Run(monitor, clock, Config(rpmSource: null), hw, ticks: 60, seconds: 1);

        Assert.False(monitor.Stopped);
        Assert.Equal(new[] { "p" }, monitor.Unwatched);
        Assert.Contains("p", monitor.PumpIds);
    }

    [Fact]
    public void ACalibrationsTachometer_CountsAsVerified()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        var config = new AppConfig
        {
            Fans = new[]
            {
                new FanConfig { FanId = "p", IsPump = true, Calibration = new FanCalibration { Tachometer = "tp" } },
            },
        };

        Run(monitor, clock, config, Hw(0), ticks: 6, seconds: 1);

        Assert.True(monitor.Stopped);
        Assert.Empty(monitor.Unwatched);
    }

    [Fact]
    public void TheVerdictHolds_UntilThePumpHasTurnedLongEnough()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(0);
        Run(monitor, clock, Config(), hw, ticks: 6, seconds: 1);
        Assert.True(monitor.Stopped);

        hw.Values["tp"] = 2500;
        Run(monitor, clock, Config(), hw, ticks: 9, seconds: 1); // 5+ ticks, but under 10 s
        Assert.True(monitor.Stopped);

        Run(monitor, clock, Config(), hw, ticks: 3, seconds: 1);
        Assert.False(monitor.Stopped);
        Assert.Null(monitor.Reason);
    }

    [Fact]
    public void AFlickeringPump_DoesNotReleaseTheVerdictEarly()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(0);
        Run(monitor, clock, Config(), hw, ticks: 6, seconds: 1);

        for (int i = 0; i < 6; i++) // turns for four ticks, stands for one, again and again
        {
            hw.Values["tp"] = 2500;
            Run(monitor, clock, Config(), hw, ticks: 4, seconds: 1);
            hw.Values["tp"] = 0;
            Run(monitor, clock, Config(), hw, ticks: 1, seconds: 1);
        }

        Assert.True(monitor.Stopped);
    }

    [Fact]
    public void Reset_GivesAGraceWindow_ButKeepsAHeldVerdict()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(0);

        Run(monitor, clock, Config(), hw, ticks: 3, seconds: 1);
        monitor.Reset(); // a config change
        Run(monitor, clock, Config(), hw, ticks: 3, seconds: 1);
        Assert.False(monitor.Stopped); // the count started over

        Run(monitor, clock, Config(), hw, ticks: 4, seconds: 1);
        Assert.True(monitor.Stopped);
        monitor.Reset();
        Assert.True(monitor.Stopped);
    }

    [Fact]
    public void TheVerdictClears_WhenNothingIsWatchedAnyMore()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(0);
        Run(monitor, clock, Config(), hw, ticks: 6, seconds: 1);
        Assert.True(monitor.Stopped);

        monitor.Update(Config(pump: false), hw); // the user unmarked the channel

        Assert.False(monitor.Stopped);
    }

    [Fact]
    public void Fail_HoldsTheVerdict()
    {
        var monitor = new PumpMonitor(new FakeTimeProvider());

        monitor.Fail("kaputt");

        Assert.True(monitor.Stopped);
        Assert.Equal("kaputt", monitor.Reason);
    }

    /// <summary>Stands long enough to trip, then turns long enough to recover.</summary>
    private static void StandAndRecover(PumpMonitor monitor, FakeTimeProvider clock, AppConfig config, FakeHardware hw)
    {
        hw.Values["tp"] = 0;
        Run(monitor, clock, config, hw, ticks: 6, seconds: 1);
        Assert.True(monitor.Stopped);
        hw.Values["tp"] = 2500;
        Run(monitor, clock, config, hw, ticks: 12, seconds: 1);
        Assert.False(monitor.Stopped);
    }

    [Fact]
    public void APumpThatStood_IsLatchedOnceItTurnsAgain()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(2500);

        Run(monitor, clock, Config(), hw, ticks: 3, seconds: 1);
        Assert.Empty(monitor.Latched); // turning all along

        StandAndRecover(monitor, clock, Config(), hw);

        Assert.Equal(new[] { "p" }, monitor.Latched);
    }

    [Fact]
    public void TheLatch_IsNotSetWhileTheVerdictHolds()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(0);

        Run(monitor, clock, Config(), hw, ticks: 6, seconds: 1);

        Assert.True(monitor.Stopped);
        Assert.Empty(monitor.Latched);
    }

    [Fact]
    public void TheLatch_HoldsUntilReleased()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(2500);
        StandAndRecover(monitor, clock, Config(), hw);

        Run(monitor, clock, Config(), hw, ticks: 30, seconds: 1);
        monitor.Reset(); // a coordinator handing fans back does not release it
        monitor.ReleaseLatch("other");
        Assert.Equal(new[] { "p" }, monitor.Latched);

        monitor.ReleaseLatch("p");
        Assert.Empty(monitor.Latched);
    }

    [Fact]
    public void ALatchedPump_ThatIsUnmarked_LeavesTheLatch()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(2500);
        StandAndRecover(monitor, clock, Config(), hw);

        monitor.Update(Config(pump: false), hw);

        Assert.Empty(monitor.Latched);
    }

    [Fact]
    public void AVerdictCleared_BecauseNothingIsWatchedAnyMore_LatchesNothing()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(0);
        Run(monitor, clock, Config(), hw, ticks: 6, seconds: 1);

        monitor.Update(Config(rpmSource: null), hw); // coupling removed: the user's decision, nothing recovered

        Assert.False(monitor.Stopped);
        Assert.Empty(monitor.Latched);
    }

    [Fact]
    public void OnlyThePumpThatStood_IsLatched()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        var hw = new FakeHardware();
        hw.AddFanSensor("tp", 0);
        hw.AddFanSensor("tq", 2500);
        var config = new AppConfig
        {
            Fans = new[]
            {
                new FanConfig { FanId = "p", IsPump = true, RpmSource = "tp" },
                new FanConfig { FanId = "q", IsPump = true, RpmSource = "tq" },
            },
        };

        StandAndRecover(monitor, clock, config, hw);

        Assert.Equal(new[] { "p" }, monitor.Latched);
    }

    [Fact]
    public void AMonitorFailure_LatchesNoPump()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PumpMonitor(clock);
        FakeHardware hw = Hw(2500);

        monitor.Fail("kaputt");
        Run(monitor, clock, Config(), hw, ticks: 12, seconds: 1);

        Assert.False(monitor.Stopped);
        Assert.Empty(monitor.Latched);
    }
}
