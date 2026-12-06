// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary>
/// The coupling's readings over time: it waits for a coasting baseline, ignores unreadable sensors instead of
/// counting them as 0, never matches a sensor that was already climbing, and keeps its near-zero-airflow window bounded.
/// </summary>
public class TachometerMappingSettleTests
{
    private static readonly TachMappingOptions Plain = new();

    [Fact]
    public async Task ACoastingBaseline_IsWaitedOutInsteadOfShrinkingTheRise()
    {
        // Falls 150 RPM/s from 1000: still 100 after the 6 s baseline wait, 0 a second later.
        // The drive (PWM 20 = 200 RPM) then rises by 200 from the real baseline, by only 100 from the stale one.
        var hw = new TimedHardware();
        hw.AddFan("pwm1", "fan1", initialRpm: 1000, decayPerSecond: 150);
        var options = new TachMappingOptions { DrivePwm = 20 };

        TachMappingResult result = await new TachometerMappingService(hw, hw, hw.Delay)
            .MapAsync(new FanId("pwm1"), options);

        Assert.Equal(TachMappingOutcome.Matched, result.Outcome);
        Assert.Equal(200, result.RiseRpm);
    }

    [Fact]
    public async Task WithoutTheExtraWait_TheCoastingBaselineReadsTooHigh()
    {
        // The same fan with the wait switched off: documents what the extra reads fix.
        var hw = new TimedHardware();
        hw.AddFan("pwm1", "fan1", initialRpm: 1000, decayPerSecond: 150);
        var options = new TachMappingOptions { DrivePwm = 20, MaxBaselineExtraTime = TimeSpan.Zero };

        TachMappingResult result = await new TachometerMappingService(hw, hw, hw.Delay)
            .MapAsync(new FanId("pwm1"), options);

        Assert.Equal(TachMappingOutcome.NoResponse, result.Outcome);
    }

    [Fact]
    public async Task ASensorUnreadableAtFirst_IsNotCountedAsZero()
    {
        // A fan the run cannot throttle turns at 1500 RPM; its sensor is unreadable in the first baseline reading.
        // As "0" it would show its whole speed as a rise and win against the target.
        var hw = new TimedHardware();
        hw.AddFan("pwm1", "fan1");
        hw.AddSensor("other", t => t < 6.5 ? double.NaN : 1500);

        TachMappingResult result = await new TachometerMappingService(hw, hw, hw.Delay)
            .MapAsync(new FanId("pwm1"), Plain);

        Assert.Equal(TachMappingOutcome.Matched, result.Outcome);
        Assert.Equal(new SensorId("fan1"), result.Tachometer);
    }

    [Fact]
    public async Task ASensorReadableInOnlyOnePhase_NeverEndsInAMatch()
    {
        // The target's own sensor reads nothing while the fan stands; a neighbour shows crosstalk (200 RPM).
        // Leaving the unreadable one out would match the neighbour - and persist it.
        var hw = new TimedHardware { NoReadWhileStanding = true };
        hw.AddFan("pwm1", "fan1");
        hw.AddSensor("neighbour", t => t < 9 ? 0 : 200);

        TachMappingResult result = await new TachometerMappingService(hw, hw, hw.Delay)
            .MapAsync(new FanId("pwm1"), Plain);

        Assert.NotEqual(TachMappingOutcome.Matched, result.Outcome);
        Assert.Null(result.Tachometer);
    }

    [Fact]
    public async Task AnUnthrottledFanSpeedingUpAfterTheDrive_IsAmbiguousNotAMatch()
    {
        // The target has no speed sensor; another fan starts to climb when the drive begins (firmware, heat) and is
        // still climbing when the waits end. It looks like a slow tach - a match would be persisted.
        var hw = new TimedHardware();
        hw.AddFan("pump", tachId: null);
        hw.AddSensor("firmware", t => t < 9.5 ? 0 : 100 * (t - 9.5));

        TachMappingResult result = await new TachometerMappingService(hw, hw, hw.Delay)
            .MapAsync(new FanId("pump"), Plain);

        Assert.Equal(TachMappingOutcome.Ambiguous, result.Outcome);
        Assert.False(result.Settled);
    }

    [Fact]
    public async Task AWinnerThatClimbedInTheBaselineThenSteadied_IsAmbiguousNotAMatch()
    {
        // Isolates the baseline-drift rule: the sensor is climbing at the baseline reads (600, 700), then jumps and
        // stays flat, so it is settled at the end - only its earlier climb marks it.
        var hw = new TimedHardware();
        hw.AddFan("pump", tachId: null);
        hw.AddSensor("firmware", t => t <= 7 ? 100 * t : 1100);

        TachMappingResult result = await new TachometerMappingService(hw, hw, hw.Delay)
            .MapAsync(new FanId("pump"), Plain);

        Assert.True(result.Settled);
        Assert.Equal(TachMappingOutcome.Ambiguous, result.Outcome);
    }

    [Fact]
    public async Task ATachThatReadsNothingWhileStanding_WithNoOtherSensor_IsNoResponseNotAMatch()
    {
        // Known cost of leaving unreadable sensors out: such a chip cannot be coupled automatically (manual assignment).
        var hw = new TimedHardware { NoReadWhileStanding = true };
        hw.AddFan("pwm1", "fan1");

        TachMappingResult result = await new TachometerMappingService(hw, hw, hw.Delay)
            .MapAsync(new FanId("pwm1"), Plain);

        Assert.Equal(TachMappingOutcome.NoResponse, result.Outcome);
    }

    [Fact]
    public async Task ASensorThatNeverReads_IsLeftOut()
    {
        var hw = new TimedHardware();
        hw.AddFan("pwm1", "fan1");
        hw.AddSensor("dead", _ => double.NaN);

        TachMappingResult result = await new TachometerMappingService(hw, hw, hw.Delay)
            .MapAsync(new FanId("pwm1"), Plain);

        Assert.Equal(TachMappingOutcome.Matched, result.Outcome);
        Assert.DoesNotContain(result.Rises!, r => r.Sensor == new SensorId("dead"));
    }

    [Fact]
    public async Task ASensorThatThrows_DoesNotEndTheRun()
    {
        var hw = new TimedHardware();
        hw.AddFan("pwm1", "fan1");
        hw.ThrowingSensors.Add("broken");
        hw.AddSensor("broken", _ => 0);

        TachMappingResult result = await new TachometerMappingService(hw, hw, hw.Delay)
            .MapAsync(new FanId("pwm1"), Plain);

        Assert.Equal(TachMappingOutcome.Matched, result.Outcome);
        Assert.True(hw.RestoreCount >= 1);
    }

    [Fact]
    public async Task NoReadableSpeedSensorAtAll_IsNoResponse()
    {
        var hw = new TimedHardware();
        hw.AddFan("pwm1", tachId: null);
        hw.AddSensor("dead", _ => double.NaN);

        TachMappingResult result = await new TachometerMappingService(hw, hw, hw.Delay)
            .MapAsync(new FanId("pwm1"), Plain);

        Assert.Equal(TachMappingOutcome.NoResponse, result.Outcome);
        Assert.Null(result.Tachometer);
    }

    [Fact]
    public async Task AWinnerThatWasAlreadyClimbing_IsAmbiguousNotAMatch()
    {
        // The target has no speed sensor; a firmware-driven fan speeds up on its own (100 RPM/s) while the others stand.
        // Its climb over the run is no answer to the target - and a wrong match would be persisted.
        var hw = new TimedHardware();
        hw.AddFan("pump", tachId: null);
        hw.AddSensor("firmware", t => 800 + (100 * t));

        TachMappingResult result = await new TachometerMappingService(hw, hw, hw.Delay)
            .MapAsync(new FanId("pump"), Plain);

        Assert.Equal(TachMappingOutcome.Ambiguous, result.Outcome);
        Assert.Null(result.Tachometer);
        Assert.Contains(new SensorId("firmware"), result.Drifting!);
    }

    [Fact]
    public async Task ASlowlyClimbingNeighbour_DoesNotStopTheTargetFromMatching()
    {
        // The same drift, but the target's own sensor responds far more strongly: still a clear match.
        var hw = new TimedHardware();
        hw.AddFan("pwm1", "fan1");
        hw.AddSensor("firmware", t => 800 + (100 * t));

        TachMappingResult result = await new TachometerMappingService(hw, hw, hw.Delay)
            .MapAsync(new FanId("pwm1"), Plain);

        Assert.Equal(TachMappingOutcome.Matched, result.Outcome);
        Assert.Equal(new SensorId("fan1"), result.Tachometer);
    }

    [Fact]
    public async Task ALeaderStillRisingAtTheEnd_IsUnsettledAndNotAMatch()
    {
        // Spins up slowly (300 RPM/s): still rising at every drive reading.
        var hw = new TimedHardware();
        hw.AddFan("pwm1", "fan1", riseRate: 300);

        TachMappingResult result = await new TachometerMappingService(hw, hw, hw.Delay)
            .MapAsync(new FanId("pwm1"), Plain);

        Assert.Equal(TachMappingOutcome.Ambiguous, result.Outcome);
        Assert.False(result.Settled);
    }

    [Fact]
    public async Task ASteadyLeader_IsSettled()
    {
        var hw = new TimedHardware();
        hw.AddFan("pwm1", "fan1");

        TachMappingResult result = await new TachometerMappingService(hw, hw, hw.Delay)
            .MapAsync(new FanId("pwm1"), Plain);

        Assert.True(result.Settled);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)] // clamped to 1 s: a zero interval must not turn the wait into an endless loop
    public async Task TheWindowWithEveryOtherFanThrottled_StaysWithinItsBound(int intervalSeconds)
    {
        // A fan that never stops falling and one that never stops rising keep both waits at their caps.
        var hw = new TimedHardware();
        hw.AddFan("pwm1", "fan1", riseRate: 100);
        hw.AddFan("pwm2", "fan2", initialRpm: 1_000_000, decayPerSecond: 1000);
        var options = new TachMappingOptions { StabilizeInterval = TimeSpan.FromSeconds(intervalSeconds) };

        await new TachometerMappingService(hw, hw, hw.Delay).MapAsync(new FanId("pwm1"), options);

        TimeSpan bound = options.BaselineSettleTime + options.MaxBaselineExtraTime + options.SettleTime + options.MaxDriveExtraTime;
        Assert.True(hw.Elapsed <= bound, $"{hw.Elapsed} > {bound}");
        Assert.True(hw.Elapsed >= options.BaselineSettleTime + options.SettleTime);
    }

    [Fact]
    public async Task OverTemperatureDuringAnExtraWait_Aborts_AndRestores()
    {
        // The baseline waits for a falling fan; the temperature crosses the limit at 8 s, inside that extra wait.
        var hw = new TimedHardware { TempAt = t => t < 8 ? 40 : 95 };
        hw.AddFan("pwm1", "fan1");
        hw.AddFan("pwm2", "fan2", initialRpm: 1_000_000, decayPerSecond: 1000);

        await Assert.ThrowsAsync<OverTemperatureException>(() =>
            new TachometerMappingService(hw, hw, hw.Delay).MapAsync(new FanId("pwm1"), new TachMappingOptions { FailSafeTempC = 90 }));

        Assert.True(hw.RestoreCount >= 1);
        Assert.True(hw.Elapsed < TimeSpan.FromSeconds(9));
    }

    /// <summary>
    /// A backend with a virtual clock that only the service's waits advance. A fan moves toward 10 RPM per PWM step at
    /// <c>riseRate</c> / <c>decayPerSecond</c>; a free sensor (a fan the run cannot throttle) is a function of time.
    /// </summary>
    private sealed class TimedHardware : ISensorBackend, IFanController
    {
        private sealed class Fan(string id, string? tach, double rpm, double decay, double rise)
        {
            public readonly string Id = id;
            public readonly string? Tach = tach;
            public readonly double Decay = decay;
            public readonly double Rise = rise;
            public double From = rpm;
            public double Target = rpm;
            public double Since;
        }

        private readonly List<SensorDescriptor> _sensors = [new(new SensorId("t"), "temp", SensorKind.Temperature, "°C", "t")];
        private readonly List<FanDescriptor> _descriptors = [];
        private readonly List<Fan> _fans = [];
        private readonly Dictionary<string, Func<double, double>> _free = [];
        private double _now;

        public Func<double, double> TempAt { get; init; } = _ => 40;

        /// <summary>A fan's sensor reads nothing (NaN) while the fan stands still, as some chips do.</summary>
        public bool NoReadWhileStanding { get; init; }
        public HashSet<string> ThrowingSensors { get; } = [];
        public int RestoreCount { get; private set; }
        public TimeSpan Elapsed => TimeSpan.FromSeconds(_now);

        public Task Delay(TimeSpan span, CancellationToken _)
        {
            _now += span.TotalSeconds;
            return Task.CompletedTask;
        }

        public void AddFan(string id, string? tachId = null, double initialRpm = 0, double decayPerSecond = 100_000, double riseRate = 100_000)
        {
            _fans.Add(new Fan(id, tachId, initialRpm, decayPerSecond, riseRate));
            _descriptors.Add(new FanDescriptor(new FanId(id), id, true, tachId is null ? null : new SensorId(tachId), id));
            if (tachId is not null)
                _sensors.Add(new SensorDescriptor(new SensorId(tachId), tachId, SensorKind.FanRpm, "RPM", tachId));
        }

        public void AddSensor(string id, Func<double, double> rpmAt)
        {
            _free[id] = rpmAt;
            _sensors.Add(new SensorDescriptor(new SensorId(id), id, SensorKind.FanRpm, "RPM", id));
        }

        private double RpmOf(Fan f)
        {
            double dt = _now - f.Since;
            return f.Target >= f.From
                ? Math.Min(f.Target, f.From + (f.Rise * dt))
                : Math.Max(f.Target, f.From - (f.Decay * dt));
        }

        public IReadOnlyList<SensorDescriptor> DiscoverSensors() => _sensors;

        public double ReadValue(SensorId id)
        {
            if (ThrowingSensors.Contains(id.Value))
                throw new IOException("EIO");
            if (id.Value == "t")
                return TempAt(_now);
            if (_free.TryGetValue(id.Value, out var rpmAt))
                return rpmAt(_now);
            Fan? fan = _fans.FirstOrDefault(f => f.Tach == id.Value);
            if (fan is null || (NoReadWhileStanding && RpmOf(fan) < 1))
                return double.NaN;
            return RpmOf(fan);
        }

        public IReadOnlyList<FanDescriptor> DiscoverFans() => _descriptors;
        public bool CanControl(FanId id) => true;
        public FanMode GetMode(FanId id) => FanMode.Manual;
        public void SetMode(FanId id, FanMode mode) { }
        public byte GetPwm(FanId id) => 0;

        public void SetPwm(FanId id, byte value)
        {
            Fan f = _fans.First(x => x.Id == id.Value);
            (f.From, f.Since, f.Target) = (RpmOf(f), _now, value * 10.0);
        }

        public void RestoreDefaults() => RestoreCount++;
        public void Dispose() { }
    }
}
