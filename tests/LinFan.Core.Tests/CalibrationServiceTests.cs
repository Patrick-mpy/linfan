// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

public class CalibrationServiceTests
{
    private static Task NoDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    private static FakeHardware FanRig(double temp, Func<byte, int> rpmForPwm, bool canControl = true)
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", temp);
        hw.AddFanSensor("hwmon7/fan1", 0);
        hw.AddFan("hwmon7/pwm1", canControl, tachId: "hwmon7/fan1");
        hw.TachId = "hwmon7/fan1";
        hw.RpmForPwm = rpmForPwm;
        return hw;
    }

    [Fact]
    public async Task Calibrate_DetectsStartPwm_AndRpmRange_AndRestores()
    {
        var hw = FanRig(40, pwm => pwm < 96 ? 0 : 300 + pwm * 4);   // läuft ab pwm=96 an
        var svc = new CalibrationService(hw, hw, NoDelay);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 });

        Assert.Equal((byte)96, result.StartPwm);
        Assert.True(result.MaxRpm > result.MinRpm);
        Assert.True(result.MinRpm >= 100);                          // Schwellwert
        Assert.True(hw.RestoreCount >= 1);                          // Fail-Safe nach der Rampe
    }

    /// <summary>RPM per ramp step: the first entries are the run-out from the auto speed, then <paramref name="driven"/>.</summary>
    private static Func<byte, int> RunningOut(int[] runOut, Func<byte, int> driven)
    {
        int step = 0;
        return pwm => step < runOut.Length ? runOut[step++] : driven(pwm);
    }

    [Fact]
    public async Task Calibrate_FanRunningOutAtTheRampStart_IsNotAStartAtZero()
    {
        // Still spinning down from its auto speed for the first two steps, then standing until its real start at 96.
        var hw = FanRig(40, RunningOut([1500, 600], pwm => pwm < 96 ? 0 : 300 + pwm * 4));
        var svc = new CalibrationService(hw, hw, NoDelay);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 16 });

        Assert.Equal((byte)96, result.StartPwm);
        Assert.Equal(300 + 96 * 4, result.MinRpm);                 // not the 600 of the run-out
        Assert.Equal(300 + 255 * 4, result.MaxRpm);                // not the 1500 of the run-out
        Assert.Equal(18, result.Samples.Count);                    // the raw series stays complete, 88 probed for the start
    }

    [Fact]
    public async Task Calibrate_FanThatOnlyRanOut_IsRefusedAsNeverTurned_AfterTheRestore()
    {
        // Spins down and never starts again (no tach response to the PWM): stored, the empty series would replace the
        // fan's calibration and leave the plausibility check nothing to report its stall against.
        var hw = FanRig(40, RunningOut([1500, 600], _ => 0));
        var svc = new CalibrationService(hw, hw, NoDelay);

        await Assert.ThrowsAsync<FanNeverTurnedException>(() =>
            svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 16 }));

        Assert.True(hw.RestoreCount >= 1);
    }

    [Fact]
    public async Task Calibrate_AnUnpluggedFan_IsRefusedAsNeverTurned_AfterTheWholeRamp()
    {
        // Seen live (diag5): an unplugged header reads 0 at every step, 255 included.
        var hw = FanRig(40, _ => 0);
        var svc = new CalibrationService(hw, hw, NoDelay);

        await Assert.ThrowsAsync<FanNeverTurnedException>(() =>
            svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 }));

        Assert.Contains(hw.Writes, w => w.Pwm == byte.MaxValue);   // full speed was tried before giving up
        Assert.True(hw.RestoreCount >= 1);
    }

    [Fact]
    public async Task Calibrate_FanThatNeverStands_StartsAtZero()
    {
        // A hardware floor: the fan spins at every PWM, PWM 0 included - its start point is 0.
        var hw = FanRig(40, pwm => 500 + pwm * 4);
        var svc = new CalibrationService(hw, hw, NoDelay);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 });

        Assert.Equal((byte)0, result.StartPwm);
        Assert.Equal(500, result.MinRpm);
    }

    [Fact]
    public async Task Calibrate_FanThatNeverStands_KeepsTheRampAndItsQuietPwmAtZero()
    {
        // A floor turns at every probe as fast as at 0: nothing is quieter than 0.
        var hw = FanRig(40, pwm => 500 + pwm * 4);
        var svc = new CalibrationService(hw, hw, NoDelay);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 });

        Assert.Equal((byte)0, result.Samples[0].Pwm);
        Assert.Equal((byte)0, CalibrationService.QuietPwm(result));
    }

    [Fact]
    public async Task Calibrate_FanThatRunsFastAtZeroButStandsAboveIt_StartsTheRampWhereItStands()
    {
        // Seen on a Nuvoton header: 0-1 % runs the fan fast, 2 % stops it, 20 % starts it.
        var hw = FanRig(40, pwm => pwm <= 3 ? 1500 : pwm < 51 ? 0 : 400 + pwm * 4);
        var svc = new CalibrationService(hw, hw, NoDelay);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 });

        Assert.Equal(new CalibrationSample(5, 0), result.Samples[0]);   // probed 3 (still fast), then 5 stood
        // Not 0; the gap below 64 probed from 5 found 56, one search step of margin is capped at the ramp step.
        Assert.Contains(new CalibrationSample(56, 400 + 56 * 4), result.Samples);
        Assert.Equal((byte)64, result.StartPwm);
        Assert.Equal(400 + 56 * 4, result.MinRpm);
        Assert.Equal((byte)5, CalibrationService.QuietPwm(result));
        Assert.Empty(CalibrationQuality.FindDrops(result.Samples));
        Assert.True(hw.RestoreCount >= 1);
    }

    [Fact]
    public async Task Calibrate_AProbeThatRunsTheFanClearlySlower_StartsTheRamp_ButIsNoStartPoint()
    {
        // Fast at 0 and 3, a floor of 600 from 5 on - it never stands, but 5 is the quietest it gets.
        var hw = FanRig(40, pwm => pwm <= 3 ? 1500 : pwm < 64 ? 600 : 400 + pwm * 4);
        var svc = new CalibrationService(hw, hw, NoDelay);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 });

        Assert.Equal(new CalibrationSample(5, 600), result.Samples[0]);
        Assert.Equal((byte)5, CalibrationService.QuietPwm(result));
        // It held 5 through the run-out there and never stood: no PWM was seen to start it from standstill.
        Assert.Equal(FanCalibration.NoSafeStart, result.StartPwm);
        Assert.Equal(0, result.MinRpm);
        Assert.True(CalibrationService.StartNotMeasurable(result));
    }

    [Fact]
    public async Task Calibrate_OverTemperatureWhileProbing_Aborts_AndRestores()
    {
        var hw = FanRig(40, pwm => pwm <= 3 ? 1500 : 0);
        Task HeatOnceProbing(TimeSpan _, CancellationToken __)
        {
            if (hw.Writes.Any(w => w.Pwm == 3))
                hw.Values["t"] = 95;
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, HeatOnceProbing);

        await Assert.ThrowsAsync<OverTemperatureException>(() =>
            svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { FailSafeTempC = 90 }));

        Assert.True(hw.RestoreCount >= 1);
        Assert.DoesNotContain(hw.Writes, w => w.Pwm > 3);                // aborted at the first probe
    }

    [Fact]
    public async Task Calibrate_CanceledWhileProbing_Restores()
    {
        var hw = FanRig(40, pwm => pwm <= 3 ? 1500 : 0);
        using var cts = new CancellationTokenSource();
        Task CancelOnceProbing(TimeSpan _, CancellationToken ct)
        {
            if (hw.Writes.Any(w => w.Pwm == 3))
                cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, CancelOnceProbing);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions(), cts.Token));

        Assert.True(hw.RestoreCount >= 1);
        Assert.DoesNotContain(hw.Writes, w => w.Pwm > 3);
    }

    [Fact]
    public async Task Calibrate_AWriteThatFailsWhileProbing_Restores()
    {
        var hw = FanRig(40, pwm => pwm <= 3 ? 1500 : 0);
        Task FailTheNextWrite(TimeSpan _, CancellationToken __)
        {
            hw.ThrowOnSetPwm = true;                                   // the run-out's write went through
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, FailTheNextWrite);

        await Assert.ThrowsAsync<IOException>(() =>
            svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions()));

        Assert.True(hw.RestoreCount >= 1);
    }

    [Fact]
    public async Task Calibrate_NeverStoodButFasterAtTheStartThanFurtherUp_StartsAtTheSlowestStep()
    {
        // Fast at every probe (no probe stops it) and slowing down to 64 - the series seen live (1517, 1382, 734, 949 …).
        // Without a standing step the start would read as 0, below where it really starts.
        var hw = FanRig(40, pwm => pwm <= 13 ? 1517 : pwm < 64 ? 1382 : pwm == 64 ? 734 : 500 + pwm * 3);
        var svc = new CalibrationService(hw, hw, NoDelay);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 });

        Assert.Equal((byte)0, result.Samples[0].Pwm);
        Assert.Equal((byte)64, result.StartPwm);
        Assert.Equal(734, result.MinRpm);
    }

    [Fact]
    public async Task Calibrate_ASpeedThatDoesNotFollowThePwm_IsRefused_AfterTheRestore()
    {
        // Another fan's sensor, steady around 500 whatever this channel is given.
        var hw = FanRig(40, pwm => 494 + pwm % 17);
        var svc = new CalibrationService(hw, hw, NoDelay);

        await Assert.ThrowsAsync<NoSpeedResponseException>(() =>
            svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions()));

        Assert.True(hw.RestoreCount >= 1);
    }

    [Fact]
    public void FollowsThePwm_OnlyASeriesThatTurnsWithoutMoving_DoesNot()
    {
        Assert.False(CalibrationService.FollowsThePwm([new(0, 503), new(32, 510), new(64, 498), new(224, 494)]));
        Assert.True(CalibrationService.FollowsThePwm([new(0, 0), new(32, 0), new(224, 0)]));      // never turned: no start point
        Assert.True(CalibrationService.FollowsThePwm([new(0, 0), new(192, 0), new(224, 300)]));   // starts on the last step
        Assert.True(CalibrationService.FollowsThePwm([new(0, 0), new(96, 440), new(224, 450)]));  // standing to turning
        Assert.True(CalibrationService.FollowsThePwm([new(0, 0), new(160, 400), new(192, 450), new(224, 500)]));  // late start
        Assert.True(CalibrationService.FollowsThePwm([new(0, 647), new(96, 792), new(224, 1865)]));
        Assert.True(CalibrationService.FollowsThePwm([new(0, 1500), new(32, 600), new(64, 0), new(96, 800), new(128, 1200)]));
    }

    [Fact]
    public void FollowsThePwm_ATachDropoutInAFlatSeries_DoesNotPassItOff()
    {
        // Another fan's sensor, with one reading of 0 in between: the 0 is no start, and the rest never moved.
        Assert.False(CalibrationService.FollowsThePwm(
            [new(0, 500), new(32, 505), new(64, 0), new(96, 498), new(128, 503), new(160, 501), new(192, 499)]));
    }

    [Fact]
    public async Task Calibrate_ATachGlitch_IsNoSpeed_SoItCannotLowerTheStart()
    {
        // Stuttering below its start at 64, the tach reads a nearly empty pulse count: 36,000 RPM is no turn.
        var hw = FanRig(40, pwm => pwm < 32 ? 0 : pwm < 64 ? 36000 : 300 + pwm * 4);
        var svc = new CalibrationService(hw, hw, NoDelay);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 });

        Assert.Equal((byte)64, result.StartPwm);
        Assert.Equal(300 + 255 * 4, result.MaxRpm);
        Assert.DoesNotContain(result.Samples, s => s.Rpm > TachGlitch.AboveRpm);
    }

    [Theory]
    [InlineData(0, 32, new byte[] { 0, 32, 64, 96, 128, 160, 192, 224, 255 })]
    [InlineData(13, 32, new byte[] { 13, 32, 64, 96, 128, 160, 192, 224, 255 })]
    [InlineData(0, 51, new byte[] { 0, 51, 102, 153, 204, 255 })]      // a step that lands on 255: measured once
    public void TheRamp_EndsAtFullSpeed(byte quiet, int step, byte[] expected) =>
        Assert.Equal(expected, CalibrationService.RampValues(quiet, step));

    /// <summary>
    /// Standing through 224 and turning only at full speed: no start point - with or without a probe that starts it at
    /// 248 (whose margin would land on 255). The series reads as never started, so no minimum PWM is set from it.
    /// </summary>
    [Theory]
    [InlineData(255)]
    [InlineData(248)]
    public async Task Calibrate_AFanThatStartsOnlyAtFullSpeed_HasNoSafeStart(int startsAt)
    {
        var hw = FanRig(40, pwm => pwm < startsAt ? 0 : 1200);
        var svc = new CalibrationService(hw, hw, NoDelay);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 });

        Assert.Equal(FanCalibration.NoSafeStart, result.StartPwm);
        Assert.Equal(0, result.MinRpm);
        Assert.Equal(1200, result.MaxRpm);
    }

    [Fact]
    public async Task Calibrate_MeasuresFullSpeed_EvenWhereTheStepsEndBelowIt()
    {
        var hw = FanRig(40, pwm => pwm < 64 ? 0 : 300 + pwm * 4);
        var svc = new CalibrationService(hw, hw, NoDelay);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 });

        Assert.Equal(new CalibrationSample(255, 300 + 255 * 4), result.Samples[^1]);
        Assert.Equal(300 + 255 * 4, result.MaxRpm);
    }

    [Fact]
    public async Task Calibrate_AFanTooUnsteadyAtZeroToProbe_RampsFromZero()
    {
        // Turning at 0 but never two reads alike: probing would compare noise - the ramp starts at 0, as before.
        int reads = 0;
        var hw = FanRig(40, pwm => pwm == 0 ? 1000 : 300 + pwm * 4);
        Task Wobble(TimeSpan _, CancellationToken __)
        {
            if (hw.Pwm.GetValueOrDefault("hwmon7/pwm1") == 0)
                hw.Values["hwmon7/fan1"] = 1000 + (++reads % 2 == 0 ? 300 : 0);
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Wobble);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 64 });

        Assert.DoesNotContain(hw.Writes, w => w.Pwm is > 0 and < 64);    // no probe written
        Assert.Equal((byte)0, result.Samples[0].Pwm);
    }

    [Fact]
    public void QuietPwm_IsWhereTheSeriesStarts_OnlyWithinTheProbes()
    {
        Assert.Equal((byte)0, CalibrationService.QuietPwm(null));
        Assert.Equal((byte)0, CalibrationService.QuietPwm(new FanCalibration()));
        Assert.Equal((byte)0, CalibrationService.QuietPwm(new FanCalibration { Samples = [new(0, 0), new(32, 400)] }));
        Assert.Equal((byte)8, CalibrationService.QuietPwm(new FanCalibration { Samples = [new(8, 0), new(32, 400)] }));
        // A pump is measured from the top, its series starts at the floor.
        Assert.Equal((byte)0, CalibrationService.QuietPwm(new FanCalibration { Samples = [new(77, 900), new(109, 1400)] }));
    }

    [Fact]
    public async Task Calibrate_TachDropoutAboveTheStart_KeepsTheFirstStart()
    {
        // Starts at 64; one reading at 128 drops to 0 (a tach glitch) - the start point stays the first one.
        var hw = FanRig(40, pwm => pwm < 64 || pwm == 128 ? 0 : 300 + pwm * 4);
        var svc = new CalibrationService(hw, hw, NoDelay);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 });

        Assert.Equal((byte)64, result.StartPwm);
        Assert.Equal(300 + 64 * 4, result.MinRpm);
    }

    [Fact]
    public async Task Calibrate_OverTemperature_Aborts_AndRestores()
    {
        var hw = FanRig(95, _ => 1000);                             // Temperatur schon über Limit
        var svc = new CalibrationService(hw, hw, NoDelay);

        await Assert.ThrowsAsync<OverTemperatureException>(() =>
            svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { FailSafeTempC = 90 }));

        Assert.True(hw.RestoreCount >= 1);
    }

    private sealed class SyncProgress : IProgress<CalibrationProgress>
    {
        public List<CalibrationProgress> Reports { get; } = new();
        public void Report(CalibrationProgress value) => Reports.Add(value);
    }

    [Fact]
    public async Task Calibrate_ReportsProgress_PerStep()
    {
        var hw = FanRig(40, pwm => pwm < 96 ? 0 : 300 + pwm * 4);
        var svc = new CalibrationService(hw, hw, NoDelay);
        var progress = new SyncProgress();

        await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 },
            progress: progress);

        Assert.NotEmpty(progress.Reports);                       // pro Stufe eine Meldung
        Assert.All(progress.Reports, r => Assert.InRange(r.Pwm, 0, 255));
    }

    [Fact]
    public async Task Calibrate_NoReadableTemperature_Aborts_AndRestores()
    {
        var hw = FanRig(double.NaN, _ => 1000);                    // Temp-Sensor liefert durchgängig NaN
        var svc = new CalibrationService(hw, hw, NoDelay);

        await Assert.ThrowsAsync<NoTemperatureReadingException>(() =>
            svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 }));

        Assert.True(hw.RestoreCount >= 1);                          // keine Rampe ohne Watchdog
    }

    [Fact]
    public async Task Calibrate_NotControllable_Throws()
    {
        var hw = FanRig(40, _ => 0, canControl: false);
        var svc = new CalibrationService(hw, hw, NoDelay);

        await Assert.ThrowsAsync<FanNotControllableException>(() =>
            svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions()));
    }

    [Fact]
    public async Task Calibrate_AnOwnCoupling_MeasuresRpm_WhenBackendHasNoTach()
    {
        // A fan without a backend tach, but a separate speed sensor it is coupled to (by hand or measured).
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 40);
        hw.AddFanSensor("hwmon7/fan9", 0);
        hw.AddFan("hwmon7/pwm1", canControl: true, tachId: null);
        hw.TachId = "hwmon7/fan9";
        hw.RpmForPwm = pwm => pwm < 96 ? 0 : 300 + pwm * 4;
        var svc = new CalibrationService(hw, hw, NoDelay);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"),
            new CalibrationOptions
            {
                StepSize = 32,
                Couplings = [new FanConfig { FanId = "hwmon7/pwm1", RpmSource = "hwmon7/fan9" }],
            });

        Assert.Equal((byte)96, result.StartPwm);                    // the coupled sensor gives the speed
        Assert.True(result.MaxRpm > 0);
        Assert.Equal("hwmon7/fan9", result.Tachometer);
    }

    [Fact]
    public async Task Calibrate_RecordsTheSensorItMeasuredWith()
    {
        var hw = FanRig(40, pwm => pwm < 96 ? 0 : 300 + pwm * 4);
        var svc = new CalibrationService(hw, hw, NoDelay);

        FanCalibration result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        Assert.Equal("hwmon7/fan1", result.Tachometer);
    }

    [Fact]
    public async Task Calibrate_WithTheDefaultOptions_StaysWithinTheConfigLimit()
    {
        // The result is saved without a limit check (daemon and CLI): the default ramp must stay within it, the run-out
        // phase included - it waits, but takes no samples.
        var hw = FanRig(40, RunningOut([1500, 600], pwm => pwm < 96 ? 0 : 300 + pwm * 4));
        var svc = new CalibrationService(hw, hw, NoDelay);

        FanCalibration result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        // The ramp (its steps, 0 and 255) plus the start search between 64 and 96 (72, 80, 88).
        Assert.Equal(255 / new CalibrationOptions().StepSize + 2 + 3, result.Samples.Count);
        Assert.InRange(result.Samples.Count, 1, ConfigLimits.MaxCalibrationSamples);
    }

    [Fact]
    public void DrivenSamples_LeaveOutTheRunOutBeforeTheFirstStandingSample()
    {
        CalibrationSample[] samples = [new(0, 1500), new(32, 600), new(64, 0), new(96, 99), new(128, 800), new(160, 0)];

        Assert.Equal([new(64, 0), new(96, 99), new(128, 800), new(160, 0)], CalibrationService.DrivenSamples(samples));
    }

    [Fact]
    public void DrivenSamples_OfASeriesThatStartsStanding_OrNeverStands_AreTheWholeSeries()
    {
        CalibrationSample[] standing = [new(0, 99), new(32, 0), new(64, 800)];
        CalibrationSample[] floor = [new(0, 500), new(32, 600), new(64, 800)];

        Assert.Same(standing, CalibrationService.DrivenSamples(standing));
        Assert.Same(floor, CalibrationService.DrivenSamples(floor));        // a hardware floor answers from the start
        Assert.Empty(CalibrationService.DrivenSamples([]));
    }

    [Fact]
    public async Task Calibrate_NoBackendTach_NoCoupling_ThrowsNoTach()
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 40);
        hw.AddFan("hwmon7/pwm1", canControl: true, tachId: null);   // kein Tacho, kein Override
        var svc = new CalibrationService(hw, hw, NoDelay);

        await Assert.ThrowsAsync<NoTachometerException>(() =>
            svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions()));
    }

    [Fact]
    public async Task Calibrate_APairingAnotherFanIsCoupledTo_ThrowsNoTach_WithoutAWrite()
    {
        // fan1 follows pwm1's PWM in the rig, but another fan is coupled to it: one sensor, one fan.
        var hw = FanRig(40, pwm => pwm < 96 ? 0 : 300 + pwm * 4);
        var svc = new CalibrationService(hw, hw, NoDelay);

        var ex = await Assert.ThrowsAsync<NoTachometerException>(() => svc.CalibrateAsync(new FanId("hwmon7/pwm1"),
            new CalibrationOptions { Couplings = [new FanConfig { FanId = "hwmon7/pwm2", RpmSource = "hwmon7/fan1" }] }));

        Assert.Contains("hwmon7/fan1", ex.Message);
        Assert.Empty(hw.Writes);
        Assert.Empty(hw.ModeWrites);
    }

    [Fact]
    public async Task Calibrate_ACoupledSensorThatIsNotDetected_ThrowsNoTach_InsteadOfThePairing()
    {
        var hw = FanRig(40, pwm => pwm < 96 ? 0 : 300 + pwm * 4);
        var svc = new CalibrationService(hw, hw, NoDelay);

        await Assert.ThrowsAsync<NoTachometerException>(() => svc.CalibrateAsync(new FanId("hwmon7/pwm1"),
            new CalibrationOptions { Couplings = [new FanConfig { FanId = "hwmon7/pwm1", RpmSource = "amdgpu/fan1" }] }));

        Assert.Empty(hw.Writes);
    }

    /// <summary>
    /// A fan that runs out from its auto speed over time, keeps turning at <paramref name="holdPwm"/> once turning, but
    /// starts from standstill only at <paramref name="startPwm"/>.
    /// </summary>
    private sealed class CoastingFan(int rpm, int decayPerSecond, byte holdPwm, byte startPwm)
    {
        private byte _pwm;

        public int OnPwm(byte pwm)
        {
            _pwm = pwm;
            return Update(0);
        }

        public int Elapse(TimeSpan span) => Update(span.TotalSeconds);

        private int Update(double seconds)
        {
            bool driven = _pwm >= startPwm || (_pwm >= holdPwm && rpm >= 100);
            rpm = driven ? 300 + _pwm * 4 : Math.Max(0, rpm - (int)(decayPerSecond * seconds));
            return rpm;
        }
    }

    [Fact]
    public async Task Calibrate_LetsTheFanRunOutFirst_SoAPwmItOnlyHoldsIsNoStart()
    {
        // With the default ramp (32 steps, 2 s) a fan coasting down from 2000 RPM is still turning when PWM 64 holds it;
        // without the run-out it never stands and reads as starting at 0. It needs 5 s to stop and starts at 96.
        var fan = new CoastingFan(rpm: 2000, decayPerSecond: 400, holdPwm: 64, startPwm: 96);
        var hw = FanRig(40, fan.OnPwm);
        hw.Values["hwmon7/fan1"] = 2000;
        Task Elapse(TimeSpan span, CancellationToken _)
        {
            hw.Values["hwmon7/fan1"] = fan.Elapse(span);
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Elapse);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        Assert.Equal((byte)96, result.StartPwm);
        Assert.Equal(0, result.Samples[0].Rpm);                    // the first sample comes after the run-out
    }

    /// <summary>
    /// A fan that stands below <paramref name="startPwm"/> and, started from standstill, turns at half its speed for
    /// <paramref name="fullAfterSeconds"/> - a slow spin-up whose reads agree halfway, as seen on a Nuvoton chip. For the
    /// first <paramref name="creepSeconds"/> it creeps below the tach's turning threshold.
    /// </summary>
    private sealed class SpinningUpFan(byte startPwm, double fullAfterSeconds, double creepSeconds = 0)
    {
        private byte _pwm;
        private double _turning = -1;   // seconds since it started; -1 = stands

        public int OnPwm(byte pwm)
        {
            _pwm = pwm;
            if (pwm < startPwm)
                _turning = -1;
            else if (_turning < 0)
                _turning = 0;
            return Rpm();
        }

        public int Elapse(TimeSpan span)
        {
            if (_turning >= 0)
                _turning += span.TotalSeconds;
            return Rpm();
        }

        private int Rpm() => _turning < 0 ? 0
            : _turning < creepSeconds ? 50
            : _turning < fullAfterSeconds ? (300 + _pwm * 4) / 2
            : 300 + _pwm * 4;
    }

    [Theory]
    [InlineData(6.0)]   // past the settle time: two reads 3 s after the write agree halfway
    [InlineData(9.5)]   // past the spin-up time: two reads at 8 and 9 s agree, the third does not
    public async Task Calibrate_AFanStartedFromStandstill_IsReadOnceItSpunUp(double fullAfterSeconds)
    {
        var fan = new SpinningUpFan(startPwm: 96, fullAfterSeconds);
        var hw = FanRig(40, fan.OnPwm);
        Task Elapse(TimeSpan span, CancellationToken _)
        {
            hw.Values["hwmon7/fan1"] = fan.Elapse(span);
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Elapse);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        Assert.Equal((byte)96, result.StartPwm);
        Assert.Equal(300 + 96 * 4, result.Samples.Single(s => s.Pwm == 96).Rpm);
        Assert.Equal(300 + 96 * 4, result.MinRpm);
    }

    [Fact]
    public async Task Calibrate_AFanStillStandingAtTheSettleTime_IsGivenItsSpinUpFromItsFirstTurn()
    {
        // Seen live: a probe from standstill read below 100 RPM at the settle time and 219 two reads later, where it
        // agreed - stored as the start's speed, while the fan runs at about 480 there.
        var fan = new SpinningUpFan(startPwm: 96, fullAfterSeconds: 7.5, creepSeconds: 2.5);
        var hw = FanRig(40, fan.OnPwm);
        Task Elapse(TimeSpan span, CancellationToken _)
        {
            hw.Values["hwmon7/fan1"] = fan.Elapse(span);
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Elapse);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        Assert.Equal((byte)96, result.StartPwm);
        Assert.Equal(300 + 96 * 4, result.Samples.Single(s => s.Pwm == 96).Rpm);
        Assert.Equal(300 + 96 * 4, result.MinRpm);
    }

    [Fact]
    public async Task Calibrate_AFanThatStartsLateInTheRead_GetsTheWholeBoundedReadAfterItsSpinUp()
    {
        // At 96 from standstill: unsteady below the turning threshold for 7 s, then turning, unsteady until 17 s, steady
        // after. Its spin-up begins at the first turning read (about 7 s); the bounded read starts over after it and
        // reaches the steady speed. Counted on from before the start, the bound would run out at about 15 s.
        double sinceStart = -1;
        int reads = 0;
        var hw = FanRig(40, pwm =>
        {
            if (pwm < 96)
                sinceStart = -1;
            else if (sinceStart < 0)
                sinceStart = 0;
            return 0;
        });
        Task Elapse(TimeSpan span, CancellationToken _)
        {
            byte pwm = hw.Pwm.GetValueOrDefault("hwmon7/pwm1");
            if (sinceStart >= 0)
                sinceStart += span.TotalSeconds;
            bool odd = ++reads % 2 == 1;
            hw.Values["hwmon7/fan1"] = sinceStart < 0 ? 0
                : pwm > 96 ? 300 + pwm * 4
                : sinceStart < 7 ? (odd ? 60 : 0)
                : sinceStart < 17 ? (odd ? 300 : 400)
                : 300 + 96 * 4;
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Elapse);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        Assert.Equal(300 + 96 * 4, result.Samples.Last(s => s.Pwm == 96).Rpm);
    }

    [Fact]
    public async Task Calibrate_AProbeThatDoesNotStartTheFan_WaitsNoSpinUpTime()
    {
        // Starts at 96: the ramp's 96 and nothing below it spins up; the probes at 72, 80 and 88 stand.
        var fan = new SpinningUpFan(startPwm: 96, fullAfterSeconds: 0);
        var hw = FanRig(40, fan.OnPwm);
        var waits = new List<TimeSpan>();
        Task Elapse(TimeSpan span, CancellationToken _)
        {
            waits.Add(span);
            hw.Values["hwmon7/fan1"] = fan.Elapse(span);
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Elapse);
        var options = new CalibrationOptions();

        await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), options);

        // The spin-up's extra wait comes once for the ramp's 96 and once for 96 written back after the search.
        Assert.Equal(1, waits.Count(w => w == options.SpinUpTime - options.SettleTime));
        Assert.Equal(1, waits.Count(w => w == options.SpinUpTime));
    }

    /// <summary>
    /// A fan that turns from <paramref name="startPwm"/> on and stands below it, but whose speed, once the PWM drops below
    /// that, reads only 7.5 RPM/s lower for the first 2 s and then falls fast - a coast that reads steady right after the
    /// write, as seen live (860, then 845 RPM 2 s later).
    /// </summary>
    private sealed class LaggingCoastFan(byte startPwm)
    {
        private int _rpm;
        private int _from;
        private double _coasting = -1;  // seconds since it lost its drive; -1 = driven or standing

        public int OnPwm(byte pwm)
        {
            if (pwm >= startPwm)
            {
                _rpm = 300 + pwm * 4;
                _coasting = -1;
            }
            else if (_rpm > 0 && _coasting < 0)
            {
                _from = _rpm;
                _coasting = 0;
            }
            return _rpm;
        }

        public int Elapse(TimeSpan span)
        {
            if (_coasting < 0)
                return _rpm;
            _coasting += span.TotalSeconds;
            _rpm = _coasting <= 2 ? _from - (int)(7.5 * _coasting) : Math.Max(0, _from - 15 - (int)(300 * (_coasting - 2)));
            if (_rpm == 0)
                _coasting = -1;
            return _rpm;
        }
    }

    [Fact]
    public async Task Calibrate_AFanThatReadsSteadyOnlyRightAfterTheWrite_IsLetRunOut()
    {
        // The ramp starts it at 64; stopped again at 0, its first reads agree although it coasts. Taken as a fan held at
        // 0, the search ended there and stored 64.
        var fan = new LaggingCoastFan(startPwm: 48);
        var hw = FanRig(40, fan.OnPwm);
        Task Elapse(TimeSpan span, CancellationToken _)
        {
            hw.Values["hwmon7/fan1"] = fan.Elapse(span);
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Elapse);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        Assert.Equal((byte)56, result.StartPwm);
    }

    [Theory]
    [InlineData(0.0)]   // every read 2 s apart, even the first and the third, is within the tolerance - but each is lower
    [InlineData(4.0)]   // a tach value cached for 4 s: 600, 576, 576 - one flat pair hides the fall read by read
    public async Task Calibrate_ARunOutThatKeepsFalling_IsNoHeldSpeed(double refreshSeconds)
    {
        // 6 RPM/s, never reaching a stand within the run-out.
        double rpm = 600;
        double elapsed = 0;
        double refreshedAt = 0;
        var hw = FanRig(40, _ => (int)rpm);
        hw.Values["hwmon7/fan1"] = rpm;
        Task Elapse(TimeSpan span, CancellationToken _)
        {
            elapsed += span.TotalSeconds;
            rpm = Math.Max(0, rpm - 6 * span.TotalSeconds);
            if (elapsed - refreshedAt >= refreshSeconds - 1e-9)
            {
                refreshedAt = elapsed;
                hw.Values["hwmon7/fan1"] = (int)rpm;
            }
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Elapse);
        var progress = new SyncProgress();

        try
        {
            await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions(), progress: progress);
        }
        catch (Exception ex) when (ex is NoSpeedResponseException or FanNeverTurnedException)
        {
            // a speed that only falls answers no PWM - the run-out is what this test is about
        }

        CalibrationProgress runOut = progress.Reports.First(r => r.Stage == CalibrationStage.RunOut);
        Assert.False(runOut.Settled);   // ran out of time, not "turns steadily"
    }

    /// <summary>
    /// A fan that runs at full speed up to PWM 5 (as if the signal were missing), starts from standstill at
    /// <paramref name="startPwm"/>, and in between, once turning, drops to 250 RPM and slows by 10 RPM/s to a stall.
    /// </summary>
    private sealed class StallingAtTheQuietPwmFan(byte startPwm)
    {
        private byte _pwm;
        private double _rpm;

        public int OnPwm(byte pwm)
        {
            _pwm = pwm;
            _rpm = pwm <= 5 ? 1700 : pwm >= startPwm ? 300 + pwm * 4 : Math.Min(_rpm, 250);
            return (int)_rpm;
        }

        public int Elapse(TimeSpan span)
        {
            if (_pwm > 5 && _pwm < startPwm && _rpm > 0)
                _rpm = _rpm - 10 * span.TotalSeconds < 100 ? 0 : _rpm - 10 * span.TotalSeconds;
            return (int)_rpm;
        }
    }

    [Fact]
    public async Task Calibrate_AQuietPwmTheFanOnlySlowsDownAt_IsNoStartPoint()
    {
        // The probes find 8 clearly slower than full speed but none stops the fan; ramped from it still turning, 8 read as
        // the start point. Let run out there, it stands, and the ramp finds the real start from standstill.
        var fan = new StallingAtTheQuietPwmFan(startPwm: 40);
        var hw = FanRig(40, fan.OnPwm);
        hw.Values["hwmon7/fan1"] = 1700;
        Task Elapse(TimeSpan span, CancellationToken _)
        {
            hw.Values["hwmon7/fan1"] = fan.Elapse(span);
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Elapse);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        Assert.Equal((byte)8, result.Samples[0].Pwm);   // the quiet PWM still starts the ramp
        Assert.Equal(0, result.Samples[0].Rpm);
        Assert.Equal((byte)48, result.StartPwm);
    }

    [Fact]
    public async Task Calibrate_AFanThatDoesNotStandInTheRunOutAtTheQuietPwm_GetsNoStartPoint()
    {
        // The probes slow it to 400 RPM at 8; from there it loses only 4 RPM/s - still turning when the run-out at 8 gives
        // up after 30 s, and still on the ramp's 32. Ramped from it turning, 8 was stored as its start.
        double rpm = 1700;
        byte pwm = 0;
        var hw = FanRig(40, p =>
        {
            pwm = p;
            rpm = p <= 5 ? 1700 : p >= 64 ? 300 + p * 4 : Math.Min(rpm, 400);
            return (int)rpm;
        });
        hw.Values["hwmon7/fan1"] = 1700;
        Task Elapse(TimeSpan span, CancellationToken _)
        {
            if (pwm is > 5 and < 64)
                rpm = Math.Max(0, rpm - 4 * span.TotalSeconds);
            hw.Values["hwmon7/fan1"] = (int)rpm;
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Elapse);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        Assert.Equal((byte)8, CalibrationService.QuietPwm(result));
        Assert.All(result.Samples, s => Assert.True(s.Rpm >= CalibrationService.SpinThresholdRpm));
        Assert.Equal(FanCalibration.NoSafeStart, result.StartPwm);
        Assert.True(CalibrationService.StartNotMeasurable(result));
    }

    [Fact]
    public async Task Calibrate_FindsTheStartBetweenTwoRampSteps_FromStandstill()
    {
        // Seen live: the fan starts at 15 % (38) from standstill but keeps turning down to 13 once it turns. The ramp
        // first sees it start at 64; stopped again at 0, the gap is probed from below and 40 starts it.
        var fan = new CoastingFan(rpm: 0, decayPerSecond: 400, holdPwm: 13, startPwm: 38);
        var hw = FanRig(40, fan.OnPwm);
        Task Elapse(TimeSpan span, CancellationToken _)
        {
            hw.Values["hwmon7/fan1"] = fan.Elapse(span);
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Elapse);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        Assert.Equal((byte)48, result.StartPwm);                       // found at 40, plus one search step of margin
        Assert.Equal(300 + 40 * 4, result.MinRpm);
        Assert.Equal([0, 32, 40, 64, 96], result.Samples.Take(5).Select(s => (int)s.Pwm));   // ascending, probe before 64
        byte[] writes = hw.Writes.Select(w => w.Pwm).ToArray();
        int afterStart = Array.IndexOf(writes, (byte)64);
        Assert.Equal([0, 40, 0, 40], writes.Skip(afterStart + 1).Take(4).Select(w => (int)w));   // stopped, started twice
    }

    [Fact]
    public async Task Calibrate_AStartSeenOnlyOnce_IsNoStartPoint()
    {
        // At 40 the fan starts only every second time from standstill (right on its edge); 48 always starts it. The
        // confirming second start at 40 fails, so 40 is stored as standing and 48 is the start point.
        int startsAt40 = 0;
        var hw = FanRig(40, pwm => pwm >= 48 || (pwm == 40 && ++startsAt40 % 2 == 1) ? 300 + pwm * 4 : 0);
        var svc = new CalibrationService(hw, hw, NoDelay);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        Assert.Equal((byte)56, result.StartPwm);                       // 48 plus the margin
        Assert.Contains(new CalibrationSample(40, 0), result.Samples);
        Assert.Contains(new CalibrationSample(48, 300 + 48 * 4), result.Samples);
        Assert.Equal(2, hw.Writes.Count(w => w.Pwm == 48));              // started, stopped, started again
    }

    [Fact]
    public async Task Calibrate_AProbeThatCatchesACoastingRotor_IsNoStartPoint()
    {
        // The rotor still coasts unseen after the stop: the first probe at 40 catches it and reads turning, but the fan
        // starts from standstill only at 56. The confirming start fails, 48 stands, 56 starts twice.
        bool coasting = false;
        byte last = 0;
        var hw = FanRig(40, pwm =>
        {
            bool turns = pwm >= 56 || (pwm >= 13 && coasting);
            if (pwm == 0 && last == 64)
                coasting = true;                                        // the first stop after the ramp's start
            else if (pwm != 0)
                coasting = false;
            last = pwm;
            return turns ? 300 + pwm * 4 : 0;
        });
        var svc = new CalibrationService(hw, hw, NoDelay);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        Assert.Contains(new CalibrationSample(40, 0), result.Samples);
        Assert.Contains(new CalibrationSample(56, 300 + 56 * 4), result.Samples);
        Assert.Equal((byte)64, result.StartPwm);                       // 56 plus the margin, capped at the ramp step
    }

    [Fact]
    public async Task Calibrate_TheMargin_IsCappedAtTheRampStep()
    {
        // Fast up to 8, stopped by 13, starts at 25: the ramp runs 13, 32; the search probes 21 and 29 from 13. 29 plus
        // a search step would be 37, above the ramp step that started it.
        var hw = FanRig(40, pwm => pwm <= 8 ? 1500 : pwm < 25 ? 0 : 300 + pwm * 4);
        var svc = new CalibrationService(hw, hw, NoDelay);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        Assert.Equal([13, 21, 29, 32], result.Samples.Take(4).Select(s => (int)s.Pwm));
        Assert.Equal(new CalibrationSample(29, 300 + 29 * 4), result.Samples[2]);
        Assert.Equal((byte)32, result.StartPwm);
    }

    [Fact]
    public async Task Calibrate_AStartThatNeverSettles_IsNoStartPoint()
    {
        // At 40 the fan stutters on its edge (never two reads alike), 48 runs it steadily: 40 is stored as standing and
        // the fan is stopped again before 48 is tried.
        int reads = 0;
        var hw = FanRig(40, pwm => pwm < 40 ? 0 : 300 + pwm * 4);
        Task Stutter(TimeSpan _, CancellationToken __)
        {
            if (hw.Pwm.GetValueOrDefault("hwmon7/pwm1") == 40)
                hw.Values["hwmon7/fan1"] = ++reads % 2 == 0 ? 150 : 400;
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Stutter);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        Assert.Contains(new CalibrationSample(40, 0), result.Samples);
        Assert.Equal((byte)56, result.StartPwm);                       // 48 plus the margin
        byte[] writes = hw.Writes.Select(w => w.Pwm).ToArray();
        Assert.Equal(0, writes[Array.IndexOf(writes, (byte)48) - 1]);   // from standstill, not from the stutter at 40
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Calibrate_CanceledWhileSearchingTheStart_Restores(bool whileProbing)
    {
        // Starts at 96: the search stops it at 0 (after the ramp's 96), then probes 72.
        var hw = FanRig(40, pwm => pwm < 96 ? 0 : 300 + pwm * 4);
        using var cts = new CancellationTokenSource();
        Task CancelInTheSearch(TimeSpan _, CancellationToken ct)
        {
            int searchFrom = hw.Writes.FindIndex(w => w.Pwm == 96);
            if (searchFrom >= 0 && hw.Writes.Count > searchFrom + 1
                && hw.Writes[^1].Pwm == (whileProbing ? 72 : 0))
                cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, CancelInTheSearch);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions(), cts.Token));

        Assert.True(hw.RestoreCount >= 1);
        Assert.Equal(whileProbing ? 72 : 0, hw.Writes[^1].Pwm);       // nothing written after the cancel
    }

    private sealed class ThrowOn(CalibrationStage stage) : IProgress<CalibrationProgress>
    {
        public void Report(CalibrationProgress value)
        {
            if (value.Stage == stage)
                throw new InvalidOperationException("progress failed");
        }
    }

    [Fact]
    public async Task Calibrate_AProgressReportThatThrows_EndsTheRun_AndRestores()
    {
        // The daemon reports on the calibration's own thread: a report that fails must not leave the fan manual.
        var hw = FanRig(40, pwm => pwm < 96 ? 0 : 300 + pwm * 4);
        var svc = new CalibrationService(hw, hw, NoDelay);

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.CalibrateAsync(
            new FanId("hwmon7/pwm1"), new CalibrationOptions(), progress: new ThrowOn(CalibrationStage.StartSearch)));

        Assert.True(hw.RestoreCount >= 1);
        Assert.Equal(72, hw.Writes[^1].Pwm);                             // the first probe, nothing after it
    }

    [Fact]
    public async Task Calibrate_AFanThatDoesNotStopAgain_KeepsTheRampStart()
    {
        // Once turning it holds even at 0: stopping it for the start search fails, so nothing is probed below 64.
        var fan = new CoastingFan(rpm: 0, decayPerSecond: 400, holdPwm: 0, startPwm: 38);
        var hw = FanRig(40, fan.OnPwm);
        Task Elapse(TimeSpan span, CancellationToken _)
        {
            hw.Values["hwmon7/fan1"] = fan.Elapse(span);
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Elapse);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        Assert.Equal((byte)64, result.StartPwm);
        Assert.DoesNotContain(hw.Writes, w => w.Pwm is > 32 and < 64);
    }

    [Fact]
    public async Task Calibrate_OverTemperatureWhileSearchingTheStart_Aborts_AndRestores()
    {
        var hw = FanRig(40, pwm => pwm < 96 ? 0 : 300 + pwm * 4);
        Task HeatOnceSearching(TimeSpan _, CancellationToken __)
        {
            if (hw.Writes.Any(w => w.Pwm == 72))
                hw.Values["t"] = 95;
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, HeatOnceSearching);

        await Assert.ThrowsAsync<OverTemperatureException>(() =>
            svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { FailSafeTempC = 90 }));

        Assert.True(hw.RestoreCount >= 1);
        Assert.DoesNotContain(hw.Writes, w => w.Pwm == 80);            // aborted at the first probe
    }

    [Fact]
    public async Task Calibrate_OverTemperatureWhileTheFanRunsOut_Aborts_AndRestores()
    {
        var hw = FanRig(40, _ => 1500);                             // keeps turning: the run-out waits its full time
        hw.Values["hwmon7/fan1"] = 1500;
        int slices = 0;
        Task Heat(TimeSpan _, CancellationToken __)
        {
            if (++slices == 3)
                hw.Values["t"] = 95;
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Heat);

        await Assert.ThrowsAsync<OverTemperatureException>(() =>
            svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { FailSafeTempC = 90 }));

        Assert.True(hw.RestoreCount >= 1);
        Assert.Equal(3, slices);                                    // caught at the next slice, not at the end
    }

    [Fact]
    public async Task Calibrate_CanceledWhileTheFanRunsOut_Restores()
    {
        var hw = FanRig(40, _ => 1500);                             // keeps turning: the run-out would wait its full time
        hw.Values["hwmon7/fan1"] = 1500;
        using var cts = new CancellationTokenSource();
        int slices = 0;
        Task CancelOnSecondSlice(TimeSpan _, CancellationToken ct)
        {
            if (++slices == 2)
                cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, CancelOnSecondSlice);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions(), cts.Token));

        Assert.True(hw.RestoreCount >= 1);
        Assert.Equal(2, slices);                                    // no step of the ramp began
        Assert.Equal(new[] { ("hwmon7/pwm1", (byte)0) }, hw.Writes);
    }

    /// <summary>
    /// A fan that overshoots on every new PWM (start boost) and then slows by <paramref name="decayPerSecond"/> down to
    /// <paramref name="steady"/>; PWM 0 stands.
    /// </summary>
    private sealed class BoostingFan(int boost, int steady, int decayPerSecond)
    {
        private int _rpm;

        public int OnPwm(byte pwm) => _rpm = pwm == 0 ? 0 : boost;

        public int Elapse(TimeSpan span) => _rpm = _rpm == 0 ? 0 : Math.Max(steady, _rpm - (int)(decayPerSecond * span.TotalSeconds));
    }

    [Fact]
    public async Task Calibrate_WaitsUntilTheSpeedIsSteady_NotJustTheSettleTime()
    {
        // 2000 at the new PWM, 200 RPM/s down to 900: after the 2 s settle it still reads 1600.
        var fan = new BoostingFan(boost: 2000, steady: 900, decayPerSecond: 200);
        var hw = FanRig(40, fan.OnPwm);
        Task Elapse(TimeSpan span, CancellationToken _)
        {
            hw.Values["hwmon7/fan1"] = fan.Elapse(span);
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Elapse);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

        Assert.All(result.Samples.Where(s => s.Pwm > 0), s => Assert.Equal(900, s.Rpm));
    }

    /// <summary>
    /// A fan that approaches each new speed slowly, on a chip that refreshes the speed only every 2 s - as measured on an
    /// NCT6776: 559 to 726 RPM in about 20 s, by less than the tolerance from one value to the next.
    /// </summary>
    [Theory]
    [InlineData(4.0, true)]
    [InlineData(0.0, false)] // negative control: two reads in a row agree while the fan still speeds up
    public async Task Calibrate_ASlowFan_IsReadOnceItsSpeedStoppedChanging(double steadySeconds, bool measuresItsSpeed)
    {
        static double Steady(byte pwm) => pwm < 16 ? 0 : 400 + pwm * 6;
        double rpm = 0;
        double target = 0;
        double clock = 0;
        var hw = FanRig(40, _ => 0);
        hw.RpmForPwm = pwm =>
        {
            target = Steady(pwm);
            return (int)hw.Values["hwmon7/fan1"]; // the write itself changes no speed
        };
        Task Elapse(TimeSpan span, CancellationToken _)
        {
            double refreshes = Math.Floor(clock / 2);
            clock += span.TotalSeconds;
            rpm = target + (rpm - target) * Math.Exp(-span.TotalSeconds / 6);
            if (Math.Floor(clock / 2) > refreshes)
                hw.Values["hwmon7/fan1"] = Math.Round(rpm);
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Elapse);
        var options = new CalibrationOptions { SteadyTime = TimeSpan.FromSeconds(steadySeconds) };

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), options);

        Assert.Equal(measuresItsSpeed, result.Samples.Where(s => s.Pwm >= 16)
            .All(s => Math.Abs(s.Rpm - Steady(s.Pwm)) <= 0.05 * Steady(s.Pwm)));
    }

    /// <summary>
    /// Runs fast at duty 0 and starts at 70 from standstill, but holds any PWM while it turns; its tach jitters. Whatever
    /// the jitter hides, no PWM that does not start the fan may become its start point.
    /// </summary>
    [Theory]
    [InlineData(0.01)]
    [InlineData(0.02)]
    [InlineData(0.03)]
    [InlineData(0.05)]
    public async Task Calibrate_AJitteringTach_NeverGetsAStartPointThatDoesNotStartTheFan(double jitter)
    {
        for (int seed = 0; seed < 200; seed++)
        {
            var random = new Random(seed);
            double speed = 1500;
            var hw = FanRig(40, _ => 0);
            int Read() => speed <= 0 ? 0 : (int)(speed * (1 + jitter * (random.NextDouble() + random.NextDouble()
                + random.NextDouble() + random.NextDouble() - 2) * Math.Sqrt(3)));
            hw.RpmForPwm = pwm =>
            {
                speed = pwm == 0 ? 1500 : speed > 0 || pwm >= 70 ? 300 + pwm * 4 : 0;
                return Read();
            };
            hw.Values["hwmon7/fan1"] = 1500;
            Task Elapse(TimeSpan _, CancellationToken __)
            {
                hw.Values["hwmon7/fan1"] = Read();
                return Task.CompletedTask;
            }

            var result = await new CalibrationService(hw, hw, Elapse)
                .CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions());

            Assert.True(result.StartPwm >= 70, $"seed {seed}: start point {result.StartPwm}");
        }
    }

    [Fact]
    public async Task Calibrate_ATachThatJittersByTwoPercent_StillSettlesOnEveryStep()
    {
        var random = new Random(1);
        int steady = 0;
        var hw = FanRig(40, pwm => steady = pwm == 0 ? 0 : 300 + pwm * 4);
        Task Jitter(TimeSpan _, CancellationToken __)
        {
            hw.Values["hwmon7/fan1"] = (int)(steady * (0.98 + random.NextDouble() * 0.04));
            return Task.CompletedTask;
        }
        var progress = new Collect();

        await new CalibrationService(hw, hw, Jitter)
            .CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions(), progress: progress);

        Assert.All(progress.Steps, s => Assert.True(s.Settled));
    }

    [Theory]
    [InlineData(4.0, true)]
    [InlineData(0.0, false)] // negative control: two reads of one cached value pass for a steady speed
    public async Task Calibrate_ADriverThatCachesTheSpeed_IsNotTakenAsSteadyFromOneValueReadTwice(
        double steadySeconds, bool measuresTheSteadySpeed)
    {
        // As it87/nct6775: the speed file changes only every 1.5 s, so reads 1 s apart may return the same old value.
        var fan = new BoostingFan(boost: 2000, steady: 900, decayPerSecond: 200);
        var hw = FanRig(40, fan.OnPwm);
        TimeSpan clock = TimeSpan.Zero;
        TimeSpan cacheRefresh = TimeSpan.FromSeconds(1.5);
        int rpm = 0;
        Task Elapse(TimeSpan span, CancellationToken _)
        {
            long before = clock.Ticks / cacheRefresh.Ticks;
            clock += span;
            rpm = fan.Elapse(span);
            if (clock.Ticks / cacheRefresh.Ticks != before)
                hw.Values["hwmon7/fan1"] = rpm;
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Elapse);
        var options = new CalibrationOptions { SteadyTime = TimeSpan.FromSeconds(steadySeconds) };

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), options);

        Assert.Equal(measuresTheSteadySpeed, result.Samples.Where(s => s.Pwm > 0).All(s => s.Rpm == 900));
    }

    [Fact]
    public async Task Calibrate_ATachDropoutAfterAWaitTheFanDidNotStandThrough_IsReadAgain()
    {
        // Starts at 64. At 160 and 224 the tach reads 0 for the first three reads after the write. The first dropout is
        // caught by the standstill wait; the second must not go into the series as a standing step either.
        const string tach = "hwmon7/fan1";
        static int Speed(byte pwm) => pwm < 64 ? 0 : 300 + pwm * 4;
        byte written = 0;
        int dropoutFrom = -1;
        var hw = FanRig(40, _ => 0);
        hw.RpmForPwm = pwm =>
        {
            written = pwm;
            if (pwm is 160 or 224)
            {
                dropoutFrom = hw.ReadCounts.GetValueOrDefault(tach);
                return 0;
            }
            dropoutFrom = -1;
            return Speed(pwm);
        };
        Task Recover(TimeSpan _, CancellationToken __)
        {
            if (dropoutFrom >= 0 && hw.ReadCounts.GetValueOrDefault(tach) - dropoutFrom >= 3)
                hw.Values[tach] = Speed(written);
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Recover);

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 });

        Assert.Equal((byte)64, result.StartPwm);
        Assert.Equal(Speed(160), result.Samples.Single(s => s.Pwm == 160).Rpm);
        Assert.Equal(Speed(224), result.Samples.Single(s => s.Pwm == 224).Rpm);
    }

    private sealed class Collect : IProgress<CalibrationProgress>
    {
        public List<CalibrationProgress> Steps { get; } = [];

        public void Report(CalibrationProgress value) => Steps.Add(value);
    }

    [Fact]
    public async Task Calibrate_NamesTheStageOfEveryReport()
    {
        // Fast at 0 and 3, stopped by 5, starts at 51: run-out, quiet probes, ramp, start search (stops, probes twice).
        var hw = FanRig(40, pwm => pwm <= 3 ? 1500 : pwm < 51 ? 0 : 400 + pwm * 4);
        var progress = new Collect();
        var svc = new CalibrationService(hw, hw, NoDelay);

        await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions(), progress: progress);

        Assert.Equal(new CalibrationProgress(0, 1500, true, CalibrationStage.RunOut), progress.Steps[0]);   // turns steadily
        Assert.Equal(new CalibrationProgress(3, 1500, true, CalibrationStage.QuietProbe), progress.Steps[1]);
        Assert.Equal(new CalibrationProgress(5, 0, true, CalibrationStage.QuietProbe), progress.Steps[2]);
        Assert.Equal(
            [(5, CalibrationStage.Ramp), (32, CalibrationStage.Ramp), (64, CalibrationStage.Ramp),
             (5, CalibrationStage.StartSearchBegins), (5, CalibrationStage.RunOut), (40, CalibrationStage.StartSearch),
             (48, CalibrationStage.StartSearch), (56, CalibrationStage.StartSearch), (5, CalibrationStage.RunOut),
             (56, CalibrationStage.StartSearch), (96, CalibrationStage.Ramp)],
            progress.Steps.Skip(3).Take(11).Select(p => (p.Pwm, p.Stage)));
    }

    [Fact]
    public async Task Calibrate_ReportsEachStepAsSettled_WhenTheSpeedAgrees()
    {
        var hw = FanRig(40, pwm => pwm == 0 ? 0 : 1000);
        var progress = new Collect();
        var svc = new CalibrationService(hw, hw, NoDelay);

        await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions(), progress: progress);

        Assert.NotEmpty(progress.Steps);
        Assert.All(progress.Steps, s => Assert.True(s.Settled));
    }

    [Fact]
    public async Task Calibrate_ReportsAStepThatNeverSettles_AsNotSettled()
    {
        int reads = 0;
        var hw = FanRig(40, pwm => pwm == 0 ? 0 : 1000);
        Task Wobble(TimeSpan _, CancellationToken __)
        {
            hw.Values["hwmon7/fan1"] = 1000 + (++reads % 2 == 0 ? 300 : 0);
            return Task.CompletedTask;
        }
        var progress = new Collect();
        var svc = new CalibrationService(hw, hw, Wobble);

        await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 128 }, progress: progress);

        Assert.Contains(progress.Steps, s => s.Pwm > 0 && !s.Settled);
    }

    [Fact]
    public async Task Calibrate_AFanThatNeverSettles_IsReadAfterTheBoundedWait()
    {
        int reads = 0;
        var hw = FanRig(40, pwm => pwm == 0 ? 0 : 1000);
        TimeSpan waited = TimeSpan.Zero;
        Task Wobble(TimeSpan span, CancellationToken _)
        {
            waited += span;
            hw.Values["hwmon7/fan1"] = 1000 + (++reads % 2 == 0 ? 300 : 0);   // never two alike
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Wobble);
        // PWM 0, 128 and 255: 3 steps; no run-out, so only the steps' own waits count.
        var options = new CalibrationOptions { StepSize = 128, RunOutTime = TimeSpan.Zero, StandstillTime = TimeSpan.Zero };

        var result = await svc.CalibrateAsync(new FanId("hwmon7/pwm1"), options);

        Assert.Equal(3, result.Samples.Count);
        // Per step: the settle time (the spin-up time for 128, started from standstill) plus at most MaxStabilizeTime -
        // never an endless wait.
        Assert.True(waited <= 2 * options.SettleTime + options.SpinUpTime + 3 * options.MaxStabilizeTime);
    }

    /// <summary>
    /// Stands below 40; from standstill 40-63 start it only every other time, so each start search probe starts it once,
    /// is halted and then fails - the search's longest path. 64 and up always start it.
    /// </summary>
    private sealed class EveryOtherStartFan
    {
        private int _rpm;
        private int _attempts;

        public int OnPwm(byte pwm)
        {
            if (pwm < 40)
                _rpm = 0;
            else if (_rpm == 0)
                _rpm = pwm >= 64 || ++_attempts % 2 == 1 ? 300 + pwm * 4 : 0;
            return _rpm;
        }
    }

    [Fact]
    public async Task LongestRun_BoundsTheLongestPaths()
    {
        var options = new CalibrationOptions();
        TimeSpan bound = CalibrationService.LongestRun(options);

        // The start search at its longest.
        var edge = new EveryOtherStartFan();
        var hw = FanRig(40, edge.OnPwm);
        TimeSpan waited = TimeSpan.Zero;
        Task Count(TimeSpan span, CancellationToken _)
        {
            waited += span;
            return Task.CompletedTask;
        }
        await new CalibrationService(hw, hw, Count).CalibrateAsync(new FanId("hwmon7/pwm1"), options);
        Assert.InRange(waited, TimeSpan.FromSeconds(1), bound);

        // A fan turning at 0 whose reads never agree: every bounded wait runs out.
        int reads = 0;
        var wobbling = FanRig(40, pwm => 1000);
        wobbling.Values["hwmon7/fan1"] = 1000;
        TimeSpan wobbled = TimeSpan.Zero;
        Task Wobble(TimeSpan span, CancellationToken _)
        {
            wobbled += span;
            wobbling.Values["hwmon7/fan1"] = 1000 + (++reads % 2 == 0 ? 300 : 0);
            return Task.CompletedTask;
        }
        await new CalibrationService(wobbling, wobbling, Wobble).CalibrateAsync(new FanId("hwmon7/pwm1"), options);
        Assert.InRange(wobbled, TimeSpan.FromSeconds(1), bound);

        // The setup assistant waits that long before it gives up on a fan (plus a minute for reads and ticks).
        Assert.True(bound > TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task Calibrate_OverTemperatureWhileWaitingForASteadySpeed_Aborts_AndRestores()
    {
        var hw = FanRig(40, pwm => pwm == 0 ? 0 : 1000);
        int waits = 0;
        Task Heat(TimeSpan _, CancellationToken __)
        {
            hw.Values["hwmon7/fan1"] = 1000 + (++waits * 200);              // never steady
            if (waits == 4)
                hw.Values["t"] = 95;
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Heat);

        await Assert.ThrowsAsync<OverTemperatureException>(() =>
            svc.CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { FailSafeTempC = 90 }));

        Assert.True(hw.RestoreCount >= 1);
    }

    [Theory]
    [InlineData(FanOutputMode.Dc, false)]
    [InlineData(FanOutputMode.Pwm, true)]
    [InlineData(null, false)]
    public async Task TheOutputMode_ItWasMeasuredIn_IsRecorded(FanOutputMode? mode, bool pump)
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 40);
        hw.AddFanSensor("tach", 0);
        hw.AddFan("f", tachId: "tach");
        hw.TachId = "tach";
        hw.RpmForPwm = pwm => 300 + pwm * 5;
        if (mode is { } known)
            hw.OutputModes["f"] = known;

        FanCalibration result = await new CalibrationService(hw, hw, (_, _) => Task.CompletedTask).CalibrateAsync(
            new FanId("f"), new CalibrationOptions { Couplings = [new FanConfig { FanId = "f", IsPump = pump }] });

        Assert.Equal(mode, result.OutputMode);
    }
}
