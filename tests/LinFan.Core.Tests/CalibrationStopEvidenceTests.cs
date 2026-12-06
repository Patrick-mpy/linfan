// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary>
/// <see cref="FanCalibration.StopPwm"/> is recorded only where the calibration saw the fan stand for the whole standstill
/// time at the ramp's first PWM - never derived from the quiet PWM or a standing sample - and every new calibration
/// carries the current <see cref="CalibrationService.CurrentRevision"/>.
/// </summary>
public class CalibrationStopEvidenceTests
{
    private static Task NoDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    private static Task<FanCalibration> Calibrate(Func<byte, int> rpmForPwm)
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 40);
        hw.AddFanSensor("hwmon7/fan1", 0);
        hw.AddFan("hwmon7/pwm1", tachId: "hwmon7/fan1");
        hw.TachId = "hwmon7/fan1";
        hw.RpmForPwm = rpmForPwm;
        return new CalibrationService(hw, hw, NoDelay)
            .CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 });
    }

    [Fact]
    public async Task AFanThatStoodAtZero_RecordsZero_AndTheCurrentRevision()
    {
        FanCalibration result = await Calibrate(pwm => pwm < 96 ? 0 : 300 + pwm * 4);

        Assert.Equal((byte?)0, result.StopPwm);
        Assert.Equal((byte)96, result.StartPwm);
        Assert.Equal(CalibrationService.CurrentRevision, result.Revision);
    }

    [Fact]
    public async Task AFanThatRunsAtZero_AndAProbeStoppedIt_RecordsTheProbe()
    {
        // Runs fast at a duty of 0 (as if the signal were missing) and stands just above it.
        FanCalibration result = await Calibrate(pwm => pwm == 0 ? 1500 : pwm < 64 ? 0 : 300 + pwm * 4);

        Assert.Equal((byte?)3, result.StopPwm);
        Assert.Equal((byte)64, result.StartPwm);
    }

    [Fact]
    public async Task AHardwareFloor_ThatNeverStands_RecordsNoStop()
    {
        FanCalibration result = await Calibrate(pwm => 300 + pwm * 5);

        Assert.Null(result.StopPwm);
        Assert.Equal(CalibrationService.CurrentRevision, result.Revision);
    }

    [Fact]
    public async Task TheSlowestProbe_ThatDidNotStopTheFan_IsNoStopEvidence()
    {
        // No probe stops it; 8 runs it clearly slowest and becomes the quiet PWM - where it keeps turning.
        FanCalibration result = await Calibrate(pwm => pwm switch
        {
            0 => 1500,
            3 => 1400,
            5 => 1300,
            8 => 800,
            13 => 900,
            _ => 600 + pwm * 4,
        });

        Assert.Equal((byte)8, CalibrationService.QuietPwm(result));
        Assert.Null(result.StopPwm);
    }

    /// <summary>Reads the fan's speed from a script of the PWM it has and the number of the read.</summary>
    private sealed class ScriptedTach(FakeHardware hw, Func<byte, int, double> script) : ISensorBackend
    {
        private int _reads;

        public IReadOnlyList<SensorDescriptor> DiscoverSensors() => hw.DiscoverSensors();

        public double ReadValue(SensorId id) => id.Value == "hwmon7/fan1"
            ? script(hw.Pwm.GetValueOrDefault("hwmon7/pwm1"), _reads++)
            : hw.ReadValue(id);

        public void Dispose() { }
    }

    [Fact]
    public async Task AStandingFirstSample_WithoutAStandstillSeen_IsNoStopEvidence()
    {
        // The tach flickers at 0: the run-out never sees the fan stand for the standstill time, and later a turning read
        // every 30 reads still breaks every standstill wait. The ramp's first sample reads standing all the same - that
        // proves nothing.
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 40);
        hw.AddFanSensor("hwmon7/fan1", 0);
        hw.AddFan("hwmon7/pwm1", tachId: "hwmon7/fan1");
        var tach = new ScriptedTach(hw, (pwm, read) => pwm switch
        {
            0 => (read < 130 ? read % 2 : read % 30) == 0 ? 150 : 0,
            < 64 => 0,
            _ => 300 + pwm * 4,
        });

        FanCalibration result = await new CalibrationService(tach, hw, NoDelay)
            .CalibrateAsync(new FanId("hwmon7/pwm1"), new CalibrationOptions { StepSize = 32 });

        Assert.Equal(0, result.Samples[0].Rpm);                     // it does read standing there
        Assert.Null(result.StopPwm);
    }

    [Fact]
    public async Task APump_IsNeverStopped_SoRecordsNoStop_ButTheRevision()
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 40);
        hw.AddFanSensor("tp", 0);
        hw.AddFan("p", true, tachId: "tp");
        hw.TachId = "tp";
        hw.RpmForPwm = pwm => pwm < 100 ? 0 : 500 + pwm * 10;   // stalls below 100 on the way down
        var options = new CalibrationOptions
        {
            StepSize = 32,
            Couplings = new[] { new FanConfig { FanId = "p", IsPump = true, RpmSource = "tp" } },
        };

        FanCalibration result = await new CalibrationService(hw, hw, NoDelay).CalibrateAsync(new FanId("p"), options);

        Assert.Null(result.StopPwm);
        Assert.Equal(CalibrationService.CurrentRevision, result.Revision);
    }
}
