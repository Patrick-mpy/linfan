// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary>
/// <see cref="CalibrationPlausibility"/> reports a calibrated fan whose speed lastingly does not fit its calibration -
/// only while the curve or the user drives it at or above its start point (a speed only at a steady PWM, a standstill
/// across PWM changes), and never from a reading the calibration cannot speak to. One reading per second, like a tick.
/// </summary>
public class CalibrationPlausibilityTests
{
    private const string FanId = "hwmon7/pwm1";
    private const string Tach = "hwmon7/fan1";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    /// <summary>Stands up to 32, starts at 64, then 200 RPM more per 32 PWM; 255 is never sampled.</summary>
    private static FanCalibration Calibration(string? tachometer = Tach) => new()
    {
        StartPwm = 64,
        MinRpm = 800,
        MaxRpm = 1800,
        Tachometer = tachometer,
        Samples =
        [
            new(0, 0), new(32, 0), new(64, 800), new(96, 1000), new(128, 1200), new(160, 1400), new(192, 1600),
            new(224, 1800),
        ],
    };

    private sealed class Rig
    {
        public FakeTimeProvider Clock { get; } = new();
        public CalibrationPlausibility Check { get; }

        public Rig() => Check = new CalibrationPlausibility(Interval, time: Clock);

        /// <summary>One tick's reading of the fan, then a second passes.</summary>
        public CalibrationMismatch? Tick(
            int pwm, double? rpm, FanControlState state = FanControlState.Curve, FanCalibration? calibration = null,
            string? tachometer = Tach, bool modeKnown = true, bool dryRun = false, bool failSafe = false,
            bool uncalibrated = false, FanOutputMode? outputMode = null)
        {
            var fan = new FanObservation(
                FanId, state, pwm, modeKnown, rpm, tachometer, uncalibrated ? null : calibration ?? Calibration(),
                outputMode);
            IReadOnlyDictionary<string, CalibrationMismatch> found = Check.Check([fan], dryRun, failSafe);
            Clock.Advance(Interval);
            return found.TryGetValue(FanId, out CalibrationMismatch m) ? m : null;
        }

        /// <summary>Ticks <paramref name="seconds"/> times and returns every result in order.</summary>
        public List<CalibrationMismatch?> Run(
            int seconds, int pwm, double? rpm, FanControlState state = FanControlState.Curve,
            FanCalibration? calibration = null, string? tachometer = Tach) =>
            Enumerable.Range(0, seconds).Select(_ => Tick(pwm, rpm, state, calibration, tachometer)).ToList();
    }

    // --- Steady state and the minute ------------------------------------------------------------------------------

    [Fact]
    public void ASteadySlowFan_IsReported_AfterSettlingAndAMinuteOfMismatch()
    {
        var rig = new Rig();

        // PWM 128 should turn at 1200; the readings at 0..9 s settle, 10..69 s mismatch.
        List<CalibrationMismatch?> results = rig.Run(70, pwm: 128, rpm: 600);

        Assert.All(results.Take(70), r => Assert.Null(r));
        Assert.Equal(CalibrationMismatch.Slower, rig.Tick(128, 600));
    }

    [Fact]
    public void AChangingPwm_IsNeverSteady_SoNeverReported()
    {
        var rig = new Rig();

        for (int i = 0; i < 300; i++)
            Assert.Null(rig.Tick(i % 2 == 0 ? 128 : 132, 600));
    }

    [Fact]
    public void APwmWithinThreeOfWhereItSettled_StaysSteady()
    {
        var rig = new Rig();

        for (int i = 0; i < 70; i++)
            Assert.Null(rig.Tick(i % 2 == 0 ? 160 : 163, 600));

        Assert.Equal(CalibrationMismatch.Slower, rig.Tick(157, 600));
    }

    [Fact]
    public void OnePlausibleSteadyReading_StartsTheMinuteOver()
    {
        var rig = new Rig();
        rig.Run(50, pwm: 128, rpm: 600);   // 0..49 s: settled at 10 s, mismatching since
        Assert.Null(rig.Tick(128, 1200));  // 50 s: one plausible reading

        List<CalibrationMismatch?> results = rig.Run(61, pwm: 128, rpm: 600); // 51..111 s

        Assert.All(results.Take(60), r => Assert.Null(r));
        Assert.Equal(CalibrationMismatch.Slower, results[^1]); // 111 s: a minute after the mismatch came back
    }

    [Fact]
    public void AGapOfMoreThanTwoIntervals_StartsTheRunOver()
    {
        var rig = new Rig();
        rig.Run(60, pwm: 128, rpm: 600);   // 0..59 s
        rig.Clock.Advance(TimeSpan.FromSeconds(1.5)); // the next reading comes 2.5 s after the last

        List<CalibrationMismatch?> results = rig.Run(70, pwm: 128, rpm: 600);

        Assert.All(results, r => Assert.Null(r)); // settling again, then a fresh minute
        Assert.Equal(CalibrationMismatch.Slower, rig.Tick(128, 600));
    }

    [Fact]
    public void AGapOfTwoIntervals_KeepsTheRun()
    {
        var rig = new Rig();
        rig.Run(60, pwm: 128, rpm: 600);   // 0..59 s
        rig.Clock.Advance(Interval);        // one tick without a reading

        List<CalibrationMismatch?> results = rig.Run(10, pwm: 128, rpm: 600); // 61..70 s

        Assert.Equal(CalibrationMismatch.Slower, results[^1]);
    }

    [Fact]
    public void ReadingsThatDoNotCount_PauseTheRun_AndALongPauseStartsItOver()
    {
        var rig = new Rig();
        rig.Run(40, pwm: 128, rpm: 600);
        for (int i = 0; i < 5; i++)
            Assert.Null(rig.Tick(128, 600, dryRun: true));

        List<CalibrationMismatch?> results = rig.Run(70, pwm: 128, rpm: 600);

        Assert.All(results, r => Assert.Null(r));
        Assert.Equal(CalibrationMismatch.Slower, rig.Tick(128, 600));
    }

    // --- What is not judged -------------------------------------------------------------------------------------------

    public static TheoryData<string> NotJudged() =>
    [
        "dryRun", "failSafe", "modeUnknown", "timedOut", "noRpm", "nanRpm", "infiniteRpm", "negativeRpm", "noCalibration",
        "emptySeries", "oneTurningSample", "seriesOutOfOrder", "duplicatePwm",
    ];

    [Theory]
    [MemberData(nameof(NotJudged))]
    public void AReadingTheCalibrationCannotSpeakTo_IsNeverJudged(string reading)
    {
        var rig = new Rig();
        FanCalibration oneTurning = Calibration() with { Samples = [new(0, 0), new(32, 0), new(64, 800)] };
        FanCalibration outOfOrder = Calibration() with { Samples = [new(0, 0), new(128, 1200), new(96, 1000)] };
        // Two speeds at one PWM; read at 128, past them, the last segment would have no width.
        FanCalibration duplicatePwm = Calibration() with { Samples = [new(0, 0), new(32, 0), new(64, 800), new(96, 1000), new(96, 1100)] };

        for (int i = 0; i < 200; i++)
        {
            CalibrationMismatch? result = reading switch
            {
                "dryRun" => rig.Tick(128, 600, dryRun: true),
                "failSafe" => rig.Tick(128, 600, failSafe: true),
                "modeUnknown" => rig.Tick(128, 600, modeKnown: false),
                "timedOut" => rig.Tick(0, 0, modeKnown: false), // the snapshot's PWM 0 after a gate timeout
                "noRpm" => rig.Tick(128, null),
                "nanRpm" => rig.Tick(128, double.NaN),
                "infiniteRpm" => rig.Tick(128, double.PositiveInfinity),
                "negativeRpm" => rig.Tick(128, -1),
                "noCalibration" => rig.Tick(128, 600, uncalibrated: true),
                "emptySeries" => rig.Tick(128, 600, calibration: Calibration() with { Samples = [] }),
                "oneTurningSample" => rig.Tick(128, 0, calibration: oneTurning),
                "seriesOutOfOrder" => rig.Tick(128, 600, calibration: outOfOrder),
                "duplicatePwm" => rig.Tick(128, 1100, calibration: duplicatePwm),
                _ => throw new ArgumentOutOfRangeException(nameof(reading)),
            };
            Assert.Null(result);
        }
    }

    [Theory]
    [InlineData(FanControlState.HardwareAuto)]
    [InlineData(FanControlState.Calibrating)]
    [InlineData(FanControlState.Identifying)]
    [InlineData(FanControlState.IdentifyThrottled)]
    [InlineData(FanControlState.Coupling)]
    [InlineData(FanControlState.CouplingThrottled)]
    [InlineData(FanControlState.FailSafe)]
    [InlineData(FanControlState.Failed)]
    [InlineData(FanControlState.NotControllable)]
    public void AFanNeitherTheCurveNorTheUserDrives_IsNeverJudged(FanControlState state)
    {
        var rig = new Rig();

        Assert.All(rig.Run(200, pwm: 128, rpm: 600, state: state), r => Assert.Null(r));
    }

    [Theory]
    [InlineData(FanControlState.Curve)]
    [InlineData(FanControlState.CurveHolding)]
    [InlineData(FanControlState.Manual)]
    public void AFanTheCurveOrTheUserDrives_IsJudged(FanControlState state)
    {
        var rig = new Rig();

        Assert.Equal(CalibrationMismatch.Slower, rig.Run(71, pwm: 128, rpm: 600, state: state)[^1]);
    }

    [Theory]
    [InlineData(61)]
    [InlineData(32)]
    [InlineData(0)]
    public void BelowTheStartPoint_AStandingFanIsNoFinding(int pwm)
    {
        // Between the last standing and the first turning sample a fan stands or turns depending on where it came from;
        // 62 and 63 are still the start point read back a little low.
        var rig = new Rig();

        Assert.All(rig.Run(200, pwm, rpm: 0), r => Assert.Null(r));
    }

    /// <summary>The Test-Box fan of 2026-11-28: turns from 80 on, starts reliably from 88.</summary>
    private static FanCalibration StartsAt88() => new()
    {
        StartPwm = 88,
        MinRpm = 398,
        MaxRpm = 1014,
        Tachometer = Tach,
        Samples =
        [
            new(0, 0), new(32, 0), new(64, 0), new(72, 0), new(80, 398), new(96, 489), new(128, 623), new(160, 731),
            new(192, 842), new(224, 957), new(255, 1014),
        ],
    };

    [Theory]
    [InlineData(85)]   // turned there on the ramp, but need not start there from standstill
    [InlineData(80)]
    [InlineData(5)]    // a stop value
    [InlineData(0)]
    public void BelowTheStoredStartPoint_AStandingFanIsNoFinding(int pwm)
    {
        var rig = new Rig();

        Assert.All(rig.Run(200, pwm, rpm: 0, calibration: StartsAt88()), r => Assert.Null(r));
    }

    [Theory]
    [InlineData(88)]
    [InlineData(87)]   // a percentage driver reading the start point back low
    [InlineData(86)]
    public void AtTheStoredStartPoint_AFanThatStands_Stalls(int pwm)
    {
        var rig = new Rig();

        List<CalibrationMismatch?> results = rig.Run(71, pwm, rpm: 0, calibration: StartsAt88());

        Assert.All(results.Take(70), r => Assert.Null(r));
        Assert.Equal(CalibrationMismatch.Stalls, results[^1]);
    }

    [Fact]
    public void WithoutASafeStart_TheFirstTurningSampleIsTheStartPoint()
    {
        var rig = new Rig();
        FanCalibration noSafeStart = Calibration() with { StartPwm = FanCalibration.NoSafeStart };

        Assert.Equal(CalibrationMismatch.Stalls, rig.Run(71, pwm: 64, rpm: 0, calibration: noSafeStart)[^1]);
        Assert.All(new Rig().Run(200, pwm: 61, rpm: 0, calibration: noSafeStart), r => Assert.Null(r));
    }

    [Theory]
    [InlineData(8, 9, FanCalibration.NoSafeStart)]  // never seen standing: the series starts at its stop value
    [InlineData(8, 9, 10)]                          // a start point stored right above the stop value
    public void AtTheStopValue_AStandingFanIsNoFinding(byte stopValue, byte firstTurning, byte startPwm)
    {
        var calibration = Calibration() with
        {
            StartPwm = startPwm,
            Samples = [new(stopValue, 400), new(firstTurning, 450), new(64, 800), new(96, 1000), new(128, 1200)],
        };
        var rig = new Rig();

        Assert.All(rig.Run(200, stopValue, rpm: 0, calibration: calibration), r => Assert.Null(r));
    }

    [Fact]
    public void AFanThatTurnsAtZero_Stalls_WhenItStandsThere()
    {
        // The Test-Box's first fan: a hardware floor keeps it turning at PWM 0, so 0 is its start point, not a stop value.
        var calibration = Calibration() with
        {
            StartPwm = 0,
            Samples = [new(0, 614), new(32, 622), new(64, 617), new(96, 777), new(128, 1067)],
        };
        var rig = new Rig();

        List<CalibrationMismatch?> results = rig.Run(71, pwm: 0, rpm: 0, calibration: calibration);

        Assert.All(results.Take(70), r => Assert.Null(r));
        Assert.Equal(CalibrationMismatch.Stalls, results[^1]);
    }

    [Fact]
    public void JudgedFrom_IsWhereTheCheckJudges_OrNullWithoutASeries()
    {
        Assert.Null(CalibrationPlausibility.JudgedFrom(null));
        Assert.Null(CalibrationPlausibility.JudgedFrom(Calibration() with { Samples = [] }));
        Assert.Null(CalibrationPlausibility.JudgedFrom(Calibration() with { Samples = null! })); // a hand-edited file
        Assert.Null(CalibrationPlausibility.JudgedFrom(Calibration() with { Samples = [new(0, 0), new(128, 1200), new(96, 1000)] }));
        Assert.Equal(62, CalibrationPlausibility.JudgedFrom(Calibration()));
        Assert.Equal(62, CalibrationPlausibility.JudgedFrom(Calibration() with { StartPwm = FanCalibration.NoSafeStart }));
        Assert.Equal(86, CalibrationPlausibility.JudgedFrom(StartsAt88()));
        Assert.Equal(9, CalibrationPlausibility.JudgedFrom(Calibration() with
        {
            StartPwm = 10,
            Samples = [new(8, 400), new(9, 450), new(64, 800), new(96, 1000)],
        }));
        Assert.Equal(-2, CalibrationPlausibility.JudgedFrom(Calibration() with
        {
            StartPwm = 0,
            Samples = [new(0, 614), new(32, 622), new(64, 617), new(96, 777)],
        }));
    }

    [Theory]
    [InlineData(85, null)]
    [InlineData(86, CalibrationMismatch.Stalls)]
    public void JudgedFrom_IsTheLineTheStallCheckUses(int pwm, CalibrationMismatch? expected)
    {
        Assert.Equal(86, CalibrationPlausibility.JudgedFrom(StartsAt88()));

        Assert.Equal(expected, new Rig().Run(71, pwm, rpm: 0, calibration: StartsAt88())[^1]);
    }

    // --- A standing fan across PWM changes ----------------------------------------------------------------------------

    [Fact]
    public void AStandingFan_IsCountedAcrossPwmChanges_AtOrAboveTheStartPoint()
    {
        // A curve or a user moving the PWM every few seconds used to start the minute over each time.
        var rig = new Rig();
        int[] settings = [64, 128, 200, 96];

        List<CalibrationMismatch?> results = Enumerable.Range(0, 71)
            .Select(i => rig.Tick(settings[i / 5 % settings.Length], rpm: 0))
            .ToList();

        Assert.All(results.Take(70), r => Assert.Null(r));
        Assert.Equal(CalibrationMismatch.Stalls, results[^1]);
    }

    [Fact]
    public void TheUnpluggedFanOfTheTestBox_IsReported_AMinuteAfterSettling()
    {
        // 2026-11-28: held at its start point (88, read back as 89) by the curve, then moved by hand again and again;
        // it used to be reported only after three and a half minutes.
        var rig = new Rig();
        FanCalibration calibration = StartsAt88();
        IEnumerable<int> run = Enumerable.Repeat(89, 56)   // the curve, after the config was saved
            .Concat([105, 222, 235, 235, 89])               // by hand
            .Concat(Enumerable.Repeat(89, 30))              // back on the curve
            .Concat([94, 173, 176, 163, 168]);              // by hand again

        List<CalibrationMismatch?> results = run.Select(pwm => rig.Tick(pwm, rpm: 0, calibration: calibration)).ToList();

        Assert.All(results.Take(70), r => Assert.Null(r));
        Assert.Equal(CalibrationMismatch.Stalls, results[70]);
    }

    [Fact]
    public void ASettingBelowTheStartPoint_EndsTheStall_AndTheFanGetsTimeToSpinUp()
    {
        var rig = new Rig();
        rig.Run(50, pwm: 64, rpm: 0);       // standing for 40 s past the settle time
        Assert.Null(rig.Tick(0, 0));        // one tick at the stop value: standing there is wanted

        List<CalibrationMismatch?> results = rig.Run(71, pwm: 64, rpm: 0);

        Assert.All(results.Take(70), r => Assert.Null(r)); // spin-up time again, then a fresh minute
        Assert.Equal(CalibrationMismatch.Stalls, results[^1]);
    }

    [Fact]
    public void ATurningReading_EndsTheStall_EvenRightAfterAPwmChange()
    {
        var rig = new Rig();
        rig.Run(50, pwm: 64, rpm: 0);
        Assert.Null(rig.Tick(200, 1600)); // moved up: it turns

        List<CalibrationMismatch?> results = rig.Run(61, pwm: 200, rpm: 0);

        Assert.All(results.Take(60), r => Assert.Null(r));
        Assert.Equal(CalibrationMismatch.Stalls, results[^1]);
    }

    [Fact]
    public void AGlitchRightAfterAPwmChange_DoesNotCoverAStall()
    {
        var rig = new Rig();
        rig.Run(40, pwm: 64, rpm: 0);
        Assert.Null(rig.Tick(160, 36000)); // moved, and the stalling tach glitches

        List<CalibrationMismatch?> results = rig.Run(30, pwm: 160, rpm: 0);

        Assert.Equal(CalibrationMismatch.Stalls, results[29]); // 70 s after the run began, a minute after the first stall
    }

    [Fact]
    public void NoSpeedForMoreThanTwoIntervals_StartsTheStallOver()
    {
        var rig = new Rig();
        rig.Run(50, pwm: 64, rpm: 0);
        rig.Tick(64, null);
        rig.Tick(64, null);

        List<CalibrationMismatch?> results = rig.Run(71, pwm: 64, rpm: 0);

        Assert.All(results.Take(70), r => Assert.Null(r)); // spin-up time again, then a fresh minute
        Assert.Equal(CalibrationMismatch.Stalls, results[^1]);
    }

    [Fact]
    public void Readings_CarryAStall_ReadBackJustBelowTheStartPoint()
    {
        var rig = new Rig { Check = { RecordReadings = true } };
        rig.Run(15, pwm: 64, rpm: 0);

        rig.Tick(62, 0);

        PlausibilityReading r = Assert.Single(rig.Check.Readings);
        Assert.Equal((62, 0d, 800d), (r.Pwm, r.Rpm, r.ExpectedRpm)); // the first turning sample's speed
        Assert.Equal(CalibrationMismatch.Stalls, r.Verdict);
        Assert.Null(r.Reported);
    }

    [Fact]
    public void AStandingReading_StartsAPendingSlowerOver()
    {
        var rig = new Rig();
        rig.Run(50, pwm: 128, rpm: 600);  // slower for 40 s
        rig.Run(5, pwm: 128, rpm: 0);     // standing: counts toward a stall, not toward slower

        List<CalibrationMismatch?> results = rig.Run(61, pwm: 128, rpm: 600);

        Assert.All(results.Take(60), r => Assert.Null(r));
        Assert.Equal(CalibrationMismatch.Slower, results[^1]);
    }

    [Fact]
    public void AtTheStartPoint_AFanThatStands_Stalls()
    {
        // A replaced fan held at the old fan's start point does not start there.
        var rig = new Rig();

        List<CalibrationMismatch?> results = rig.Run(71, pwm: 64, rpm: 0);

        Assert.All(results.Take(70), r => Assert.Null(r));
        Assert.Equal(CalibrationMismatch.Stalls, results[^1]);
    }

    [Fact]
    public void ATachGlitch_IsNoSpeed_AndDoesNotCoverAStall()
    {
        // Calibrated up to 1800: 36,000 RPM is a nearly empty pulse count, seen on a fan stuttering at its start point.
        var rig = new Rig();

        Assert.All(rig.Run(200, pwm: 160, rpm: 36000), r => Assert.Null(r));   // no "faster"
        Assert.All(rig.Run(60, pwm: 160, rpm: 5000), r => Assert.Null(r));     // within 3 × 1800: a speed, for a minute
        Assert.Equal(CalibrationMismatch.Faster, rig.Tick(160, 5000));

        // Standing, with a glitch every few ticks: the stall still becomes lasting after its minute.
        var stalling = new Rig();
        List<CalibrationMismatch?> results = Enumerable.Range(0, 80)
            .Select(i => stalling.Tick(64, i % 5 == 4 ? 36000 : 0))
            .ToList();
        Assert.Equal(CalibrationMismatch.Stalls, results[^1]);
    }

    [Fact]
    public void Stalls_NeedsNoMinimumDifference()
    {
        // The calibration saw only 200 RPM at the start: standing is 150 RPM off, below the 300 RPM floor of Slower.
        FanCalibration slowStart = Calibration() with
        {
            Samples = [new(0, 0), new(32, 0), new(64, 200), new(96, 500), new(128, 800)],
        };
        var rig = new Rig();

        Assert.Equal(CalibrationMismatch.Stalls, rig.Run(71, pwm: 64, rpm: 50, calibration: slowStart)[^1]);
    }

    // --- Expected speed and tolerances --------------------------------------------------------------------------------

    [Theory]
    [InlineData(128, 841, null)]                          // 1200 expected: ratio 0.701
    [InlineData(128, 839, CalibrationMismatch.Slower)]    // ratio 0.699
    [InlineData(128, 1559, null)]                         // ratio 1.299
    [InlineData(128, 1561, CalibrationMismatch.Faster)]   // ratio 1.301
    [InlineData(144, 1300, null)]                         // between two samples: 1300 expected
    [InlineData(144, 1300 * 0.69, CalibrationMismatch.Slower)]
    [InlineData(64, 550, null)]                           // 800 expected: ratio 0.69, but only 250 RPM off
    [InlineData(64, 490, null)]                           // 310 RPM off, but in the start region: not judged
    [InlineData(64, 1110, null)]                          // likewise
    [InlineData(64, 1559, null)]                          // the region ends at 128 (1200): faster up to 1.3 × that is no finding
    [InlineData(64, 1561, CalibrationMismatch.Faster)]    // above it no start boost explains it
    [InlineData(96, 400, null)]                           // the second turning sample is still the start region
    [InlineData(160, 979, CalibrationMismatch.Slower)]    // 1400 expected: ratio 0.699
    [InlineData(160, 981, null)]                          // ratio 0.701
    public void ASteadyReading_IsJudgedAgainstTheInterpolatedSpeed(int pwm, double rpm, CalibrationMismatch? expected)
    {
        var rig = new Rig();

        Assert.Equal(expected, rig.Run(71, pwm, rpm)[^1]);
    }

    // Measured on a Test-Box (NCT6796D-R, rc7 run): after a sleep "Seite" ran ~1020-1075 RPM at its curve's pwm 89 - its
    // full speed - and no PWM moved it. "Hinten" at pwm 64-69 runs twice its calibration from standstill, and is healthy.
    [Fact]
    public void AFanStuckAtFullSpeedInItsStartRegion_IsReported_AHealthyFastStarterIsNot()
    {
        var seite = new FanCalibration
        {
            StartPwm = 88,
            MinRpm = 400,
            MaxRpm = 1002,
            Tachometer = Tach,
            Samples =
            [
                new(0, 0), new(32, 0), new(64, 0), new(72, 0), new(80, 400), new(96, 495), new(128, 613), new(160, 736),
                new(192, 855), new(224, 950), new(255, 1002),
            ],
        };
        var hinten = new FanCalibration
        {
            StartPwm = 64,
            MinRpm = 314,
            MaxRpm = 1517,
            Tachometer = Tach,
            Samples =
            [
                new(5, 0), new(32, 0), new(40, 0), new(48, 0), new(56, 0), new(64, 314), new(96, 611), new(128, 825),
                new(160, 825), new(192, 0), new(224, 1365), new(255, 1517),
            ],
        };

        Assert.Equal(CalibrationMismatch.Faster, new Rig().Run(71, pwm: 89, rpm: 1019, calibration: seite)[^1]);
        Assert.Null(new Rig().Run(71, pwm: 89, rpm: 950, calibration: seite)[^1]); // below 1.3 × 736 at 160
        Assert.Null(new Rig().Run(71, pwm: 69, rpm: 707, calibration: hinten)[^1]);
        // Right below the region's end the 300 RPM floor counts as above it: 157 expects ~725, so 1000 is no finding.
        Assert.Null(new Rig().Run(71, pwm: 157, rpm: 1000, calibration: seite)[^1]);
        Assert.Equal(CalibrationMismatch.Faster, new Rig().Run(71, pwm: 157, rpm: 1030, calibration: seite)[^1]);
    }

    [Theory]
    // Two turning samples: the region ends at the second (128), the ceiling is 1.3 × 1000.
    [InlineData(new[] { 0, 0, 32, 0, 64, 800, 128, 1000 }, 96, 1299, null)]
    [InlineData(new[] { 0, 0, 32, 0, 64, 800, 128, 1000 }, 96, 1301, CalibrationMismatch.Faster)]
    // The fastest sample up to the region's end (96: 900) sets the ceiling, not the end sample (128: 700).
    [InlineData(new[] { 0, 0, 64, 500, 96, 900, 128, 700, 160, 800 }, 70, 1100, null)]
    [InlineData(new[] { 0, 0, 64, 500, 96, 900, 128, 700, 160, 800 }, 70, 1200, CalibrationMismatch.Faster)]
    public void TheStartRegionsCeiling_IsTheFastestSampleUpToItsEnd(
        int[] pwmRpm, int pwm, double rpm, CalibrationMismatch? expected)
    {
        FanCalibration calibration = Calibration() with
        {
            Samples = [.. pwmRpm.Chunk(2).Select(p => new CalibrationSample((byte)p[0], p[1]))],
        };

        Assert.Equal(expected, new Rig().Run(71, pwm, rpm, calibration: calibration)[^1]);
    }

    [Fact]
    public void AStartSearchProbeBelowTheStartPoint_DoesNotNarrowTheStartRegion()
    {
        // Found at 48 by the start search, stored with a margin as 56: the region still ends at the third turning sample
        // from 56 on (128), not at 96. 96 at 400 RPM (1000 expected) is only a start-region difference.
        var calibration = Calibration() with
        {
            StartPwm = 56,
            Samples =
            [
                new(0, 0), new(32, 0), new(40, 0), new(48, 650), new(64, 800), new(96, 1000), new(128, 1200),
                new(160, 1400), new(192, 1600), new(224, 1800),
            ],
        };
        var rig = new Rig();

        Assert.Null(rig.Run(71, pwm: 96, rpm: 400, calibration: calibration)[^1]);
        Assert.Equal(CalibrationMismatch.Slower, new Rig().Run(71, pwm: 128, rpm: 600, calibration: calibration)[^1]);
    }

    [Fact]
    public void AboveTheLastSample_TheLastSegmentGoesOn()
    {
        // 255 lies past the last sample (224: 1800, 200 RPM per 32 PWM): about 1994 RPM expected. 1270 is within 0.7 of
        // the last sample's 1800 but not of that.
        var rig = new Rig();

        Assert.Equal(CalibrationMismatch.Slower, rig.Run(71, pwm: 255, rpm: 1270)[^1]);
        Assert.Null(new Rig().Run(71, pwm: 255, rpm: 1990)[^1]);
    }

    [Fact]
    public void AboveTheLastSample_TheSpeedIsAtLeastTheLastSamples()
    {
        // A falling last segment (1900 → 1800) would give about 1703 at 255; the last sample's 1800 is the floor.
        FanCalibration falling = Calibration() with
        {
            Samples = [new(0, 0), new(32, 0), new(64, 800), new(192, 1900), new(224, 1800)],
        };
        var rig = new Rig();

        Assert.Equal(CalibrationMismatch.Slower, rig.Run(71, pwm: 255, rpm: 1250, calibration: falling)[^1]);
    }

    [Fact]
    public void RunOutSamples_AreNotPartOfTheCurve()
    {
        // Still coasting at 0 and 32 from the auto speed, standing at 64, starting at 96.
        FanCalibration coasting = Calibration() with
        {
            Samples = [new(0, 1500), new(32, 900), new(64, 0), new(96, 1000), new(128, 1200)],
        };
        var rig = new Rig();

        Assert.All(rig.Run(200, pwm: 40, rpm: 0, calibration: coasting), r => Assert.Null(r));
    }

    [Fact]
    public void ATachDropoutAboveTheStart_IsNotPartOfTheCurve()
    {
        // The reading at 128 dropped to 0 during the calibration; between 96 and 160 the fan turns at about 1200.
        FanCalibration dropout = Calibration() with
        {
            Samples = [new(0, 0), new(32, 0), new(64, 800), new(96, 1000), new(128, 0), new(160, 1400)],
        };
        var rig = new Rig();

        Assert.All(rig.Run(200, pwm: 128, rpm: 1200, calibration: dropout), r => Assert.Null(r));
    }

    // --- Another speed sensor -----------------------------------------------------------------------------------------

    [Fact]
    public void ACalibrationMeasuredWithAnotherSensor_IsReportedAtOnce()
    {
        var rig = new Rig();

        Assert.Equal(CalibrationMismatch.OtherSensor, rig.Tick(128, 1200, tachometer: "hwmon7/fan3"));
        // It needs no reading: whoever drives the fan, it holds.
        Assert.Equal(CalibrationMismatch.OtherSensor, rig.Tick(128, null, FanControlState.HardwareAuto, tachometer: "hwmon7/fan3", dryRun: true));
    }

    [Fact]
    public void ACalibrationThatRecordedNoSensor_IsComparedAnyway()
    {
        var rig = new Rig();

        Assert.Equal(CalibrationMismatch.Slower,
            rig.Run(71, pwm: 128, rpm: 600, calibration: Calibration(tachometer: null), tachometer: "hwmon7/fan3")[^1]);
    }

    [Fact]
    public void AFanWithoutASensorNow_IsNoOtherSensorFinding()
    {
        var rig = new Rig();

        Assert.All(rig.Run(200, pwm: 128, rpm: null, tachometer: null), r => Assert.Null(r));
    }

    // --- Another output mode ------------------------------------------------------------------------------------------

    private static FanCalibration MeasuredIn(FanOutputMode? mode) => Calibration() with { OutputMode = mode };

    [Theory]
    [InlineData(FanOutputMode.Pwm, FanOutputMode.Dc)]
    [InlineData(FanOutputMode.Dc, FanOutputMode.Pwm)]
    public void AnotherOutputMode_IsReportedAtOnce_WhoeverDrivesTheFan_AndOnlyWhileItLasts(FanOutputMode measured, FanOutputMode now)
    {
        var rig = new Rig();
        FanCalibration cal = MeasuredIn(measured);

        Assert.Equal(CalibrationMismatch.OutputMode, rig.Tick(128, 1200, calibration: cal, outputMode: now));
        Assert.Equal(CalibrationMismatch.OutputMode,
            rig.Tick(128, null, FanControlState.HardwareAuto, calibration: cal, dryRun: true, outputMode: now));
        Assert.Null(rig.Tick(128, 1200, calibration: cal, outputMode: measured));
    }

    [Theory]
    [InlineData(null, FanOutputMode.Dc)]  // calibrated before it was recorded
    [InlineData(FanOutputMode.Pwm, null)] // the platform does not tell
    [InlineData(null, null)]
    public void AnOutputModeThatIsNotKnown_IsNotCompared(FanOutputMode? measured, FanOutputMode? now)
    {
        var rig = new Rig();

        Assert.Null(rig.Tick(128, 1200, calibration: MeasuredIn(measured), outputMode: now));
    }

    [Fact]
    public void ASlowFanInAnotherOutputMode_IsReportedAsThat_AndForgottenOnceTheModeIsBack()
    {
        var rig = new Rig();
        FanCalibration cal = MeasuredIn(FanOutputMode.Pwm);

        for (int i = 0; i < 100; i++)
            Assert.Equal(CalibrationMismatch.OutputMode, rig.Tick(128, 600, calibration: cal, outputMode: FanOutputMode.Dc));

        // Its slowness was measured in DC: it is no finding about the fan in PWM.
        Assert.Null(rig.Tick(128, 1200, calibration: cal, outputMode: FanOutputMode.Pwm));
    }

    [Fact]
    public void AFanThatStandsInAnotherOutputMode_IsStillReportedAsStanding()
    {
        var rig = new Rig();
        FanCalibration cal = MeasuredIn(FanOutputMode.Pwm);
        CalibrationMismatch? last = null;

        for (int i = 0; i < 100; i++)
            last = rig.Tick(128, 0, calibration: cal, outputMode: FanOutputMode.Dc);

        Assert.Equal(CalibrationMismatch.Stalls, last);
    }

    [Fact]
    public void AModeThatCannotBeReadForAMoment_KeepsTheRunningCheck()
    {
        var rig = new Rig();
        FanCalibration cal = MeasuredIn(FanOutputMode.Pwm);
        CalibrationMismatch? last = null;

        for (int i = 0; i < 80; i++)
            last = rig.Tick(128, 600, calibration: cal, outputMode: i % 5 == 0 ? null : FanOutputMode.Pwm);

        Assert.Equal(CalibrationMismatch.Slower, last);
    }

    // --- The latch ----------------------------------------------------------------------------------------------------

    private static Rig Reported()
    {
        var rig = new Rig();
        Assert.Equal(CalibrationMismatch.Slower, rig.Run(71, pwm: 128, rpm: 600)[^1]);
        return rig;
    }

    [Fact]
    public void AReportedMismatch_Stays_ThroughPlausibleReadingsAndOtherStates()
    {
        Rig rig = Reported();

        Assert.All(rig.Run(100, pwm: 128, rpm: 1200), r => Assert.Equal(CalibrationMismatch.Slower, r));
        Assert.All(rig.Run(10, pwm: 200, rpm: 600, state: FanControlState.HardwareAuto),
            r => Assert.Equal(CalibrationMismatch.Slower, r));
        Assert.Equal(CalibrationMismatch.Slower, rig.Tick(128, 1200, failSafe: true));
    }

    [Fact]
    public void AnEqualCalibrationFromAReload_KeepsTheFinding()
    {
        Rig rig = Reported();
        FanCalibration reloaded = Calibration() with { Samples = Calibration().Samples.ToArray() };

        Assert.Equal(CalibrationMismatch.Slower, rig.Tick(128, 1200, calibration: reloaded));
    }

    [Fact]
    public void AChangedCalibration_ClearsTheFinding_AndStartsOver()
    {
        Rig rig = Reported();
        FanCalibration recalibrated = Calibration() with
        {
            Samples = [new(0, 0), new(32, 0), new(64, 800), new(96, 1000), new(128, 1250), new(160, 1400)],
        };

        List<CalibrationMismatch?> results = rig.Run(71, pwm: 128, rpm: 600, calibration: recalibrated);

        Assert.All(results.Take(70), r => Assert.Null(r));
        Assert.Equal(CalibrationMismatch.Slower, results[^1]);
    }

    [Fact]
    public void AnotherSpeedSensor_ClearsTheFinding()
    {
        var rig = new Rig();
        FanCalibration unrecorded = Calibration(tachometer: null);
        Assert.Equal(CalibrationMismatch.Slower, rig.Run(71, pwm: 128, rpm: 600, calibration: unrecorded)[^1]);

        Assert.Null(rig.Tick(128, 1200, calibration: unrecorded, tachometer: "hwmon7/fan3"));
    }

    [Fact]
    public void TheFindingsAreKeptPerFan()
    {
        var clock = new FakeTimeProvider();
        var check = new CalibrationPlausibility(Interval, time: clock);
        IReadOnlyDictionary<string, CalibrationMismatch> found = new Dictionary<string, CalibrationMismatch>();
        for (int i = 0; i < 71; i++)
        {
            found = check.Check(
            [
                new FanObservation("a", FanControlState.Curve, 128, true, 600, Tach, Calibration()),
                new FanObservation("b", FanControlState.Curve, 128, true, 1200, "hwmon7/fan2", Calibration("hwmon7/fan2")),
            ], dryRun: false, failSafe: false);
            clock.Advance(Interval);
        }

        Assert.Equal(CalibrationMismatch.Slower, Assert.Single(found, f => f.Key == "a").Value);
        Assert.DoesNotContain("b", found.Keys);
    }

    [Fact]
    public void ThePollInterval_MustBePositive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CalibrationPlausibility(TimeSpan.Zero));
    }

    // --- Readings (tuning diagnostic) -------------------------------------------------------------------------------

    [Fact]
    public void Readings_AreEmpty_UnlessRecorded()
    {
        var rig = new Rig();

        rig.Run(15, pwm: 128, rpm: 600);

        Assert.Empty(rig.Check.Readings);
    }

    [Fact]
    public void Readings_CarryWhatTheSteadyReadingSaid_BeforeAnythingIsReported()
    {
        var rig = new Rig { Check = { RecordReadings = true } };

        rig.Run(11, pwm: 128, rpm: 600); // settled from the 11th reading on; the mismatch has not held for a minute

        PlausibilityReading r = Assert.Single(rig.Check.Readings);
        Assert.Equal((FanId, 128, 600d, 1200d), (r.FanId, r.Pwm, r.Rpm, r.ExpectedRpm));
        Assert.Equal(0.5, r.Ratio);
        Assert.False(r.InStartRegion);
        Assert.Equal(CalibrationMismatch.Slower, r.Verdict);
        Assert.Null(r.Reported);
    }

    [Fact]
    public void Readings_NameTheFinding_ThatTheMinuteMadeLasting()
    {
        var rig = new Rig { Check = { RecordReadings = true } };

        rig.Run(71, pwm: 128, rpm: 600);

        Assert.Equal(CalibrationMismatch.Slower, Assert.Single(rig.Check.Readings).Reported);
    }

    [Fact]
    public void Readings_AreEmpty_ForAFanThatIsNotCompared()
    {
        var rig = new Rig { Check = { RecordReadings = true } };

        rig.Run(15, pwm: 128, rpm: 600, state: FanControlState.HardwareAuto);

        Assert.Empty(rig.Check.Readings);
    }
}
