// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

public class PumpConfigAndCalibrationTests
{
    private static Task NoDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    // --- Sanitizer ------------------------------------------------------------------------------

    [Fact]
    public void Sanitize_RaisesAPumpsMinPwmToTheFloor_AndKeepsMaxAboveIt()
    {
        var config = new AppConfig
        {
            Fans = new[] { new FanConfig { FanId = "p", IsPump = true, MinPwm = 0, MaxPwm = 30 } },
        };

        FanConfig fan = Assert.Single(ConfigSanitizer.Sanitize(config, out var warnings).Fans);

        Assert.Equal(PumpProtection.MinPwm, fan.MinPwm);
        Assert.Equal(PumpProtection.MinPwm, fan.MaxPwm);
        Assert.Contains(warnings, x => x.Contains("pump floor"));
    }

    [Fact]
    public void Sanitize_APumpMarkedAsNotControlled_IsControlledAgain()
    {
        // Firmware auto may stand a pump still: LinFan always controls one.
        var config = new AppConfig
        {
            Fans = new[] { new FanConfig { FanId = "p", IsPump = true, MinPwm = 77, Hidden = true } },
        };

        FanConfig fan = Assert.Single(ConfigSanitizer.Sanitize(config, out var warnings).Fans);

        Assert.False(fan.Hidden);
        Assert.Contains(warnings, x => x.Contains("LinFan always controls a pump"));
    }

    [Fact]
    public void Sanitize_ADuplicateMarkedAsPump_IsControlledToo()
    {
        var config = new AppConfig
        {
            Fans = new[]
            {
                new FanConfig { FanId = "p", Name = "first", Hidden = true },
                new FanConfig { FanId = "p", Name = "second", IsPump = true },
            },
        };

        FanConfig fan = Assert.Single(ConfigSanitizer.Sanitize(config, out _).Fans);

        Assert.True(fan.IsPump);
        Assert.False(fan.Hidden);
    }

    [Fact]
    public void Sanitize_LeavesAFanNotControlledByLinFanAsItIs()
    {
        var config = new AppConfig { Fans = new[] { new FanConfig { FanId = "f", Hidden = true } } };

        FanConfig fan = Assert.Single(ConfigSanitizer.Sanitize(config, out var warnings).Fans);

        Assert.True(fan.Hidden);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Sanitize_LeavesAnOrdinaryFanAlone()
    {
        var config = new AppConfig { Fans = new[] { new FanConfig { FanId = "f", MinPwm = 0 } } };

        FanConfig fan = Assert.Single(ConfigSanitizer.Sanitize(config, out _).Fans);

        Assert.Equal((byte)0, fan.MinPwm);
        Assert.False(fan.IsPump);
    }

    [Fact]
    public void Sanitize_ADuplicateMarkedAsPump_KeepsTheProtectionOnTheSurvivingEntry()
    {
        var config = new AppConfig
        {
            Fans = new[]
            {
                new FanConfig { FanId = "p", Name = "first" },
                new FanConfig { FanId = "p", Name = "second", IsPump = true },
            },
        };

        FanConfig fan = Assert.Single(ConfigSanitizer.Sanitize(config, out _).Fans);

        Assert.Equal("first", fan.Name);
        Assert.True(fan.IsPump);
        Assert.True(fan.MinPwm >= PumpProtection.MinPwm);
    }

    [Fact]
    public void Sanitize_AnAlreadyCleanPumpConfig_IsReturnedUnchanged()
    {
        var config = new AppConfig
        {
            Fans = new[] { new FanConfig { FanId = "p", IsPump = true, MinPwm = 100, MaxPwm = 255 } },
        };

        Assert.Same(config, ConfigSanitizer.Sanitize(config, out var warnings));
        Assert.Empty(warnings);
    }

    [Fact]
    public void PumpIds_CountAnyMarkedEntryOfAnId()
    {
        var config = new AppConfig
        {
            Fans = new[]
            {
                new FanConfig { FanId = "a" },
                new FanConfig { FanId = "a", IsPump = true },
                new FanConfig { FanId = "b" },
            },
        };

        Assert.Equal(new[] { "a" }, PumpProtection.PumpIds(config).ToArray());
    }

    /// <summary>
    /// A recalibration only raises a pump's minimum to the new start point: one the user set higher stays, one below
    /// is raised, and none ends below the pump floor.
    /// </summary>
    [Theory]
    [InlineData(153, 96, 153)] // the user's 60 % stays above a start point of 38 %
    [InlineData(96, 96, 96)]
    [InlineData(80, 110, 110)] // below the new start point: raised to it
    [InlineData(0, 77, 77)]
    [InlineData(0, 40, 77)]    // never below the floor, whatever the result says
    [InlineData(255, 96, 255)]
    public void MinAfterCalibration_OnlyRaisesAPumpsMinimum(byte current, byte start, byte expected) =>
        Assert.Equal(expected, PumpProtection.MinAfterCalibration(current, start));

    // --- Calibration ----------------------------------------------------------------------------

    private static (FakeHardware Hw, CalibrationOptions Options) PumpRig(Func<byte, int> rpmForPwm)
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 40);
        hw.AddFanSensor("tp", 0);
        hw.AddFan("p", true, tachId: "tp");
        hw.TachId = "tp";
        hw.RpmForPwm = rpmForPwm;
        var options = new CalibrationOptions
        {
            StepSize = 32,
            Couplings = new[] { new FanConfig { FanId = "p", IsPump = true, RpmSource = "tp" } },
        };
        return (hw, options);
    }

    [Fact]
    public async Task CalibratePump_RampsDown_NeverBelowTheFloor_AndNeverStopsIt()
    {
        var (hw, options) = PumpRig(pwm => 500 + pwm * 10); // turns at every speed
        var svc = new CalibrationService(hw, hw, NoDelay);

        FanCalibration result = await svc.CalibrateAsync(new FanId("p"), options);

        Assert.All(hw.Writes, w => Assert.True(w.Pwm >= PumpProtection.MinPwm));
        Assert.Equal(byte.MaxValue, hw.Writes.First().Pwm); // starts at full speed, not at 0
        Assert.Equal(PumpProtection.MinPwm, result.StartPwm); // never stalled: the lowest PWM probed
        Assert.True(hw.RestoreCount >= 1);
        // Stored in ramp order like any calibration: ascending PWM.
        Assert.Equal(result.Samples.OrderBy(s => s.Pwm).ToList(), result.Samples);
    }

    [Fact]
    public async Task CalibratePump_ThatStandsAtFullSpeed_IsRefusedAsNeverTurned_AndLeftAtFullSpeed()
    {
        var (hw, options) = PumpRig(_ => 0); // unplugged or dead
        var svc = new CalibrationService(hw, hw, NoDelay);

        await Assert.ThrowsAsync<FanNeverTurnedException>(() => svc.CalibrateAsync(new FanId("p"), options));

        Assert.All(hw.Writes, w => Assert.Equal(byte.MaxValue, w.Pwm)); // the ramp ended at its first level
        Assert.True(hw.RestoreCount >= 1);
    }

    [Fact]
    public async Task CalibratePump_ThatStallsOnTheWayDown_GoesBackToFullSpeedAtOnce()
    {
        var (hw, options) = PumpRig(pwm => pwm < 100 ? 0 : 500 + pwm * 10); // stalls below 100
        var svc = new CalibrationService(hw, hw, NoDelay);

        FanCalibration result = await svc.CalibrateAsync(new FanId("p"), options);

        // Probed 255, 223, 191, 159, 127, 95 (stalled); the pump is back on 255 before the restore.
        Assert.Equal(byte.MaxValue, hw.Writes.Last().Pwm);
        Assert.Equal(95, result.Samples.Min(s => s.Pwm));
        // The lowest PWM that still turned was 127; one step of margin keeps the pump off its stall edge.
        Assert.Equal((byte)(127 + 32), result.StartPwm);
    }

    /// <summary>
    /// A pump that stalled may not start again at once: the calibration keeps it on full speed until it reads turning,
    /// so the loop never sets its new start point while it still stands.
    /// </summary>
    [Fact]
    public async Task CalibratePump_AfterAStall_HoldsFullSpeedUntilItTurnsAgain()
    {
        bool stalled = false;
        var (hw, options) = PumpRig(pwm =>
        {
            if (pwm < 100)
                stalled = true;
            return stalled ? 0 : 500 + pwm * 10; // once stalled, it stands at full speed too until it restarts
        });
        int waitsAfterStall = 0;
        int restoresWhileHeld = 0;
        var svc = new CalibrationService(hw, hw, (_, _) =>
        {
            if (stalled && hw.Writes.Last().Pwm == byte.MaxValue) // the hold, not the settle at the stalled level
            {
                restoresWhileHeld += hw.RestoreCount;
                if (++waitsAfterStall == 3)
                    hw.Values["tp"] = 3000; // turns again during its third wait
            }
            return Task.CompletedTask;
        });

        FanCalibration result = await svc.CalibrateAsync(new FanId("p"), options);

        Assert.Equal(3, waitsAfterStall); // held until the first read that turned, not longer
        Assert.Equal(0, restoresWhileHeld); // not handed back meanwhile
        Assert.Equal(byte.MaxValue, hw.Writes.Last().Pwm);
        Assert.Equal((byte)(127 + 32), result.StartPwm);
    }

    /// <summary>A stalled pump that does not turn again ends the hold after a bounded wait - the loop's fail-safe takes it.</summary>
    [Fact]
    public async Task CalibratePump_AfterAStall_ThatNeverTurnsAgain_EndsTheHoldInBoundedTime()
    {
        bool stalled = false;
        var (hw, options) = PumpRig(pwm =>
        {
            if (pwm < 100)
                stalled = true;
            return stalled ? 0 : 500 + pwm * 10;
        });
        int waitsAfterStall = 0;
        var svc = new CalibrationService(hw, hw, (_, _) =>
        {
            if (stalled && hw.Writes.Last().Pwm == byte.MaxValue)
                waitsAfterStall++;
            return Task.CompletedTask;
        });

        await svc.CalibrateAsync(new FanId("p"), options);

        Assert.Equal(CalibrationService.PumpRestartChecks, waitsAfterStall);
        Assert.Equal(byte.MaxValue, hw.Writes.Last().Pwm);
        Assert.True(hw.RestoreCount >= 1);
    }

    [Fact]
    public async Task CalibratePump_ATachGlitch_EndsTheRampLikeAStall_AndIsNotStored()
    {
        // At its stall edge the pump's tach reads a nearly empty pulse count: 36,000 RPM below 100, not a speed.
        var (hw, options) = PumpRig(pwm => pwm < 100 ? 36000 : 500 + pwm * 10);
        var svc = new CalibrationService(hw, hw, NoDelay);

        FanCalibration result = await svc.CalibrateAsync(new FanId("p"), options);

        Assert.Equal(byte.MaxValue, hw.Writes.Last().Pwm);              // back on full speed at once
        Assert.DoesNotContain(result.Samples, s => s.Rpm > TachGlitch.AboveRpm);
        Assert.Equal((byte)(127 + 32), result.StartPwm);                // as for a stall at 95
    }

    [Fact]
    public async Task CalibrateOrdinaryFan_StillRunsTheStopTest()
    {
        var (hw, _) = PumpRig(pwm => pwm < 96 ? 0 : 300 + pwm * 4);
        var options = new CalibrationOptions
        {
            StepSize = 32,
            Couplings = new[] { new FanConfig { FanId = "p", RpmSource = "tp" } }, // not a pump
        };

        await new CalibrationService(hw, hw, NoDelay).CalibrateAsync(new FanId("p"), options);

        Assert.Equal((byte)0, hw.Writes.First().Pwm);
    }
}
