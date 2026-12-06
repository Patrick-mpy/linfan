// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary>
/// A fan only counts as stopped once it read standing for <see cref="CalibrationOptions.StandstillTime"/>: a tach reads
/// 0 below its lowest measurable speed while the rotor still coasts (seen live on a Nuvoton chip), and a ramp step taken
/// then catches the coasting fan at a PWM that would not start it.
/// </summary>
public class CalibrationRunOutTests
{
    private const string Tach = "hwmon7/fan1";
    private static readonly FanId Fan = new("hwmon7/pwm1");

    /// <summary>
    /// A fan in time. <paramref name="holds"/> is the speed a PWM keeps a turning fan at (0 = it does not), but from a
    /// standstill only <paramref name="starts"/> spin it up; a rotor still turning at <see cref="CatchRpm"/> or more is
    /// caught by any PWM that holds it. Without drive it coasts fast down to the tach's floor and slowly below it, where
    /// the tach reads 0.
    /// </summary>
    private sealed class SimulatedFan(Func<byte, int> holds, Func<byte, bool> starts, int rotor = 0)
    {
        public const int TachFloorRpm = 300;
        public const int CatchRpm = 100;
        private const int FastDecayPerSecond = 400;
        private const int SlowDecayPerSecond = 30;   // 300 RPM to 0 in 10 s, all of it reading 0
        private const int SpinUpPerSecond = 300;

        private byte _pwm;
        private double _rotor = rotor;

        public int OnPwm(byte pwm)
        {
            _pwm = pwm;
            return Tach();
        }

        public int Elapse(TimeSpan span)
        {
            for (double left = span.TotalSeconds; left > 0; left -= 0.05)
                Step(Math.Min(0.05, left));
            return Tach();
        }

        private void Step(double seconds)
        {
            int held = holds(_pwm);
            bool turns = held > 0 && (starts(_pwm) || _rotor >= CatchRpm);
            double goal = turns ? held : 0;
            if (_rotor < goal)
                _rotor = Math.Min(goal, _rotor + SpinUpPerSecond * seconds);
            else
                _rotor = Math.Max(goal, _rotor - (_rotor > TachFloorRpm ? FastDecayPerSecond : SlowDecayPerSecond) * seconds);
        }

        private int Tach() => _rotor < TachFloorRpm ? 0 : (int)Math.Round(_rotor);
    }

    private static (FakeHardware Hw, CalibrationService Svc) Rig(SimulatedFan fan, Action<TimeSpan>? onDelay = null)
    {
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 40);
        hw.AddFanSensor(Tach, 0);
        hw.AddFan(Fan.Value, tachId: Tach);
        hw.TachId = Tach;
        hw.RpmForPwm = fan.OnPwm;
        hw.Values[Tach] = fan.Elapse(TimeSpan.Zero);
        Task Elapse(TimeSpan span, CancellationToken ct)
        {
            onDelay?.Invoke(span);
            ct.ThrowIfCancellationRequested();
            hw.Values[Tach] = fan.Elapse(span);
            return Task.CompletedTask;
        }
        return (hw, new CalibrationService(hw, hw, Elapse));
    }

    /// <summary>Holds a turning fan from PWM 32 on, starts it from a standstill only at 96.</summary>
    private static int HeldFrom32(byte pwm) => pwm >= 32 ? 300 + pwm * 4 : 0;

    [Fact]
    public async Task RunOut_WaitsUntilTheFanStood_NotJustUntilTheTachReadsZero()
    {
        // From its auto speed the tach reads 0 after about 2 s, the rotor stops 10 s later. Leaving at the first 0, the
        // step at 32 caught it and 32 became the start point.
        var fan = new SimulatedFan(HeldFrom32, pwm => pwm >= 96, rotor: 1200);
        var (hw, svc) = Rig(fan);

        var result = await svc.CalibrateAsync(Fan, new CalibrationOptions());

        Assert.Equal((byte)96, result.StartPwm);
        Assert.Equal(new CalibrationSample(0, 0), result.Samples[0]);
        Assert.Equal(new CalibrationSample(32, 0), result.Samples[1]);
        Assert.True(hw.RestoreCount >= 1);
    }

    [Fact]
    public async Task RunOut_AFanThatStandsAndThenSpinsUpAtZero_GoesToTheProbes()
    {
        // Seen live: standing at a low PWM before the calibration, it spins up a second after PWM 0 - the run-out left at
        // the first 0 and the ramp began at 0 with 1536 RPM. Here 3 stops it.
        var fan = new SimulatedFan(pwm => pwm == 0 ? 1500 : pwm >= 51 ? 400 + pwm * 4 : 0, pwm => pwm == 0 || pwm >= 51);
        var (_, svc) = Rig(fan);

        var result = await svc.CalibrateAsync(Fan, new CalibrationOptions());

        Assert.Equal(new CalibrationSample(3, 0), result.Samples[0]);
        Assert.Equal((byte)3, CalibrationService.QuietPwm(result));
        Assert.Contains(result.Samples, s => s.Pwm == 56 && s.Rpm >= 100);   // starts at 51: the gap probed from 3
        Assert.Equal((byte)64, result.StartPwm);                    // 56 plus the margin, capped at the ramp step
    }

    [Fact]
    public async Task AProbeThatStopsTheFan_HoldsItUntilItStood_BeforeTheRamp()
    {
        // Fast at 0, stopped by 3 - but the tach reads 0 while the rotor still coasts, and 32 holds a turning fan.
        var fan = new SimulatedFan(pwm => pwm == 0 ? 1500 : HeldFrom32(pwm), pwm => pwm == 0 || pwm >= 96);
        var (_, svc) = Rig(fan);

        var result = await svc.CalibrateAsync(Fan, new CalibrationOptions());

        Assert.Equal(new CalibrationSample(3, 0), result.Samples[0]);
        Assert.Equal((byte)96, result.StartPwm);
    }

    [Fact]
    public async Task ARampStepThatStopsTheFan_HoldsItUntilItStood_BeforeTheNextStep()
    {
        // The live series (0,1536) (32,0) (64,376): no run-out (the fan stood), it spins up at 0 during the first step,
        // stops at 32 - and 64, which holds a turning fan, caught it still coasting. It starts from a standstill at 96.
        var fan = new SimulatedFan(pwm => pwm == 0 ? 1500 : HeldFrom32(pwm) is var h && pwm >= 51 ? h : 0,
            pwm => pwm == 0 || pwm >= 96);
        var (_, svc) = Rig(fan);

        var result = await svc.CalibrateAsync(Fan, new CalibrationOptions { RunOutTime = TimeSpan.Zero, StandstillTime = TimeSpan.FromSeconds(10) });

        Assert.Equal(new CalibrationSample(0, 1500), result.Samples[0]);
        Assert.Equal(new CalibrationSample(32, 0), result.Samples[1]);
        Assert.Equal(new CalibrationSample(64, 0), result.Samples[2]);
        Assert.Equal((byte)96, result.StartPwm);
    }

    [Fact]
    public async Task AFanThatTurnsAgainWhileHeldStill_KeepsItsSettledSpeed_AndIsOnlyReadAgainNextTime()
    {
        // At 64 and 96 the tach reads 0 for the first 5 s after the write (a stall-edge stutter), then the fan turns.
        // 64 follows a turning step: it is held, turns again, and its settled speed counts - not the 0 and not a single
        // read. 96 is not held again (no standstill wait: the tach reads 0 there while the fan turns), but read once more
        // within the bounded read, so the dropout does not go into the series.
        var hw = new FakeHardware();
        hw.AddTempSensor("t", 40);
        hw.AddFanSensor(Tach, 0);
        hw.AddFan(Fan.Value, tachId: Tach);
        hw.TachId = Tach;
        byte pwm = 0;
        double sinceWrite = 0;
        double Speed() => pwm == 0 ? 0 : (pwm is 64 or 96) && sinceWrite < 5 ? 0 : 300 + pwm * 4;
        hw.RpmForPwm = value =>
        {
            pwm = value;
            sinceWrite = 0;
            return (int)Speed();
        };
        Task Elapse(TimeSpan span, CancellationToken _)
        {
            sinceWrite += span.TotalSeconds;
            hw.Values[Tach] = Speed();
            return Task.CompletedTask;
        }
        var svc = new CalibrationService(hw, hw, Elapse);

        var result = await svc.CalibrateAsync(Fan, new CalibrationOptions { RunOutTime = TimeSpan.Zero });

        Assert.Equal(new CalibrationSample(32, 300 + 32 * 4), result.Samples[1]);
        Assert.Equal(new CalibrationSample(64, 300 + 64 * 4), result.Samples[2]);
        Assert.Equal(new CalibrationSample(96, 300 + 96 * 4), result.Samples[3]);
        Assert.Equal((byte)32, result.StartPwm);
    }

    [Fact]
    public async Task OverTemperatureWhileTheFanMustStandStill_Aborts_AndRestores()
    {
        var fan = new SimulatedFan(HeldFrom32, pwm => pwm >= 96);   // stands from the start: the run-out holds it still
        FakeHardware? rig = null;
        int slices = 0;
        var (hw, svc) = Rig(fan, _ =>
        {
            if (++slices == 5)
                rig!.Values["t"] = 95;
        });
        rig = hw;

        await Assert.ThrowsAsync<OverTemperatureException>(() =>
            svc.CalibrateAsync(Fan, new CalibrationOptions { FailSafeTempC = 90 }));

        Assert.Equal(5, slices);                                    // caught at the next slice, not after 10 s
        Assert.Equal(new[] { (Fan.Value, (byte)0) }, hw.Writes);   // still held still: no step of the ramp began
        Assert.True(hw.RestoreCount >= 1);
    }

    [Fact]
    public async Task CanceledWhileTheFanMustStandStill_Restores()
    {
        var fan = new SimulatedFan(HeldFrom32, pwm => pwm >= 96);
        using var cts = new CancellationTokenSource();
        int slices = 0;
        var (hw, svc) = Rig(fan, _ =>
        {
            if (++slices == 3)
                cts.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.CalibrateAsync(Fan, new CalibrationOptions(), cts.Token));

        Assert.Equal(3, slices);
        Assert.True(hw.RestoreCount >= 1);
        Assert.Equal(new[] { (Fan.Value, (byte)0) }, hw.Writes);   // no step of the ramp began
    }
}
