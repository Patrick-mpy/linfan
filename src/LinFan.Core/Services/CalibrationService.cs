// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;

namespace LinFan.Core.Services;

/// <summary>
/// Onboarding-Kalibrierung eines Lüfters: rampt den PWM-Rohwert in Schritten hoch, misst nach
/// jeder Stufe die Drehzahl und bestimmt daraus Anlaufpunkt und Drehzahlbereich.
/// <para>
/// Während der Rampe läuft ein Temperatur-Watchdog; bei Übertemperatur wird abgebrochen und der
/// Ausgangszustand wiederhergestellt (keine Rampe ohne aktiven Watchdog).
/// </para>
/// </summary>
public sealed class CalibrationService
{
    private readonly ISensorBackend _sensors;
    private readonly IFanController _fans;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <param name="delay">Wartefunktion (injizierbar für Tests); Standard ist <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</param>
    public CalibrationService(
        ISensorBackend sensors,
        IFanController fans,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _sensors = sensors;
        _fans = fans;
        _delay = delay ?? Task.Delay;
    }

    public async Task<FanCalibration> CalibrateAsync(
        FanId fanId, CalibrationOptions options, CancellationToken ct = default,
        IProgress<CalibrationProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var fan = _fans.DiscoverFans().FirstOrDefault(f => f.Id == fanId)
            ?? throw new KeyNotFoundException($"Unknown fan: {fanId}");
        if (!_fans.CanControl(fanId))
            throw new FanNotControllableException($"Fan {fanId} is not controllable (root needed).");
        SensorId tach = MeasuredWith(fan, options.Couplings);

        int step = Math.Clamp(options.StepSize, 1, 255);
        var samples = new List<CalibrationSample>();
        int blind = 0;
        bool pump = PumpProtection.IsPump(options.Couplings, fanId.Value);

        if (pump)
            return await CalibratePumpAsync(fanId, tach, step, options, ct, progress).ConfigureAwait(false);

        byte? searched = null;
        bool stoodAtQuiet = true;
        // Evidence for FanCalibration.StopPwm: the fan stood for the whole standstill time at the ramp's first PWM, right
        // before or at its first sample. Nothing weaker counts - a probe that only ran slowest, a single standing read, a
        // tach dropout.
        bool stoodAtFirst = false;

        try
        {
            ct.ThrowIfCancellationRequested();
            blind = Guard(options.FailSafeTempC, blind); // check before the first write, as before every step
            _fans.SetMode(fanId, FanMode.Manual);
            (blind, bool stoodAtZero) = await HaltFanAsync(fanId, tach, 0, options, blind, ct, progress)
                .ConfigureAwait(false);
            (byte quiet, blind, bool stoodAtQuietProbe, bool unsteadyAtZero) = await FindQuietPwmAsync(
                fanId, tach, options, blind, stoodAtZero, ct, progress).ConfigureAwait(false);
            bool turning = ReadRpm(tach) >= SpinThresholdRpm;
            stoodAtFirst = stoodAtQuietProbe && !turning;
            // Not probed, so it may only hold low PWMs while it turns: no start point unless it stands on the ramp.
            stoodAtQuiet = !unsteadyAtZero;
            if (turning && quiet > 0)
            {
                // A probe slowed the fan but none stopped it: it may hold that PWM only while it turns, and slow down to a
                // stall there. Ramped from it turning, the quiet PWM would be stored as its start point (seen live: 8,
                // where the next run found it standing). So it runs out there first, like at 0.
                (blind, stoodAtQuiet) = await HaltFanAsync(fanId, tach, quiet, options, blind, ct, progress)
                    .ConfigureAwait(false);
                turning = !stoodAtQuiet;
                stoodAtFirst = stoodAtQuiet;
            }
            bool mayHold = true;
            bool started = false;
            foreach (byte value in RampValues(quiet, step))
            {
                bool first = samples.Count == 0;
                (int rpm, blind, bool settled) = await MeasureAtAsync(fanId, tach, value, options, blind, ct,
                    fromStandstill: !turning).ConfigureAwait(false);
                if (turning && mayHold && rpm < SpinThresholdRpm)
                {
                    // It just stopped: a reading of 0 may still be a coasting rotor the next step would catch.
                    (bool stood, rpm, settled, blind) = await StandsStillAsync(tach, options, blind, ct).ConfigureAwait(false);
                    mayHold = stood;
                    if (first)
                        stoodAtFirst = stood;
                }
                else if (turning && rpm < SpinThresholdRpm)
                {
                    // Standing at a higher PWM than one it turned at, after a wait it did not stand through: most likely a
                    // tach dropout (seen live: 842, 0, 1390 RPM on three steps). Read once more instead of storing the 0.
                    (rpm, blind, settled) = await SettledRpmAsync(tach, options, blind, ct).ConfigureAwait(false);
                }
                turning = rpm >= SpinThresholdRpm;
                samples.Add(new CalibrationSample(value, rpm));
                progress?.Report(new CalibrationProgress(value, rpm, settled));

                if (!started && turning && samples.Count >= 2 && samples[^2].Rpm < SpinThresholdRpm)
                {
                    started = true;
                    (blind, searched) = await FindStartBetweenAsync(fanId, tach, quiet, samples, options, blind, ct, progress)
                        .ConfigureAwait(false);
                    turning = ReadRpm(tach) >= SpinThresholdRpm;
                }
            }
        }
        finally
        {
            _fans.RestoreDefaults(); // Fail-Safe: nie im Manual-Zustand zurücklassen
        }

        ThrowIfNeverTurned(samples, tach);
        if (!FollowsThePwm(samples))
            throw new NoSpeedResponseException(
                $"{tach.Value} reports turning but does not follow the PWM - the wrong speed sensor, or a fan " +
                "this channel does not control.");
        FanCalibration built = WithoutAFastStart(Build(fanId, samples, tach));
        // Build takes the search's start as the first turning sample: everything below it in the series stood.
        built = searched is { } start ? built with { StartPwm = start } : built;
        built = NoStartBelowFullSpeed(stoodAtQuiet ? built : WithoutAStartFromStandstill(built));
        // The first sample must still read standing: the standstill before the ramp says nothing about a fan that turned
        // at the same PWM a moment later.
        return stoodAtFirst && samples[0].Rpm < SpinThresholdRpm ? built with { StopPwm = samples[0].Pwm } : built;
    }

    /// <summary>
    /// Refuses a series in which the fan turned at no PWM (see <see cref="FanNeverTurnedException"/>). A fan that turned
    /// only at full speed did turn and keeps its result without a start point.
    /// </summary>
    private static void ThrowIfNeverTurned(IReadOnlyList<CalibrationSample> samples, SensorId tach)
    {
        if (!samples.Any(s => s.Rpm >= SpinThresholdRpm))
            throw new FanNeverTurnedException(
                $"{tach.Value} read no turning at any step - the fan is unplugged or blocked, or this is the wrong speed " +
                "sensor.");
    }

    /// <summary>
    /// A fan a quiet probe slowed but that never stood - not there, not anywhere on the ramp: no PWM was seen to start it
    /// from standstill. It may hold low PWMs only while it turns (seen live: it held 8 in one run and stood there in the
    /// next, and from standstill 32 did not start it), so any start point would be a guess. It gets none
    /// (<see cref="FanCalibration.NoSafeStart"/>): its series is stored, but its minimum PWM is not set from it. One that
    /// stood somewhere on the ramp keeps the start found there.
    /// </summary>
    private static FanCalibration WithoutAStartFromStandstill(FanCalibration built) =>
        DrivenSamples(built.Samples).Any(s => s.Rpm < SpinThresholdRpm)
            ? built
            : built with { StartPwm = FanCalibration.NoSafeStart };

    /// <summary>
    /// Whether a calibration's fan was never seen standing although a low PWM slowed it - its start point could not be
    /// measured from standstill (<see cref="WithoutAStartFromStandstill"/>), which the caller reports.
    /// </summary>
    public static bool StartNotMeasurable(FanCalibration calibration)
    {
        ArgumentNullException.ThrowIfNull(calibration);
        return calibration.StartPwm == FanCalibration.NoSafeStart
            && calibration.Samples.Count > 0
            && calibration.Samples.All(s => s.Rpm >= SpinThresholdRpm);
    }

    /// <summary>
    /// A fan that starts only at full speed has no start point to run it at: 255 is <see cref="FanCalibration.NoSafeStart"/>,
    /// and the series reads as "never started" (no <see cref="FanCalibration.MinRpm"/>, so no minimum PWM is set from it).
    /// </summary>
    private static FanCalibration NoStartBelowFullSpeed(FanCalibration built) =>
        built.StartPwm == FanCalibration.NoSafeStart ? built with { MinRpm = 0 } : built;

    /// <summary>
    /// A series that never stood but turned clearly slower further up than at its first step: the first steps are a fan
    /// running fast at a low duty (one no probe stopped, or a tach too unsteady to probe), not a floor. Where it really
    /// starts is unknown - the slowest step is the lowest PWM known to turn it at its own speed, louder than a guess below
    /// it. Any other calibration comes back as it is.
    /// </summary>
    private static FanCalibration WithoutAFastStart(FanCalibration built)
    {
        IReadOnlyList<CalibrationSample> driven = DrivenSamples(built.Samples);
        if (driven.Count < 2 || driven.Any(s => s.Rpm < SpinThresholdRpm))
            return built;
        CalibrationSample slowest = driven.MinBy(s => s.Rpm)!;
        return ClearlySlower(slowest.Rpm, than: driven[0].Rpm) ? built with { StartPwm = slowest.Pwm } : built;
    }

    /// <summary>Whether <paramref name="rpm"/> is slower than <paramref name="than"/> by more than read-out noise.</summary>
    private static bool ClearlySlower(int rpm, int than) => than - rpm > Math.Max(QuietMinRpm, QuietFraction * than);

    /// <summary>
    /// The PWMs tried, in this order, when a fan still turns at a steady speed after its run-out at PWM 0 (about 1, 2, 3
    /// and 5 %). A hardware floor turns at all of them; some fans, though, run fast at a duty of 0 (as if the signal were
    /// missing) and stand a little above it - ramped from 0, such a fan never stands and reads as starting at 0.
    /// </summary>
    private static readonly byte[] QuietProbes = [3, 5, 8, 13];

    /// <summary>A probe counts as slower than the best PWM so far by more than this many RPM (or fraction, the larger).</summary>
    private const int QuietMinRpm = 50;

    private const double QuietFraction = 0.1;

    /// <summary>
    /// The PWM that holds the fan as slow as it goes, for the device actions that throttle it: where its calibration's
    /// ramp started (see <see cref="FindQuietPwmAsync"/>), 0 without a calibration or for one from before the ramp could
    /// start above 0. A series that starts higher than any probe (a pump, measured from the top) gives 0.
    /// </summary>
    public static byte QuietPwm(FanCalibration? calibration) =>
        calibration?.Samples is [var first, ..] && first.Pwm <= QuietProbes[^1] ? first.Pwm : (byte)0;

    /// <summary>
    /// Where the ramp starts. 0 unless the fan still turns at 0 after the run-out at a steady speed (a fan still coasting
    /// down keeps 0, as before); then each of <see cref="QuietProbes"/> is tried - the first that stops the fan (it stays
    /// still for <see cref="CalibrationOptions.StandstillTime"/>) wins, else the one that runs it clearly slowest, else 0
    /// (a hardware floor, the same speed everywhere). Every wait goes through the watchdog and the cancellation. Returns
    /// the PWM, the blind counter and whether the fan stood there for the whole standstill time - at 0 only if the run-out
    /// before saw it (<paramref name="stoodAtZero"/>), at a probe only if it stopped the fan and the fan stayed still -
    /// and whether it turned at 0 without settling, so that no probe was tried.
    /// </summary>
    private async Task<(byte Pwm, int Blind, bool Stood, bool UnsteadyAtZero)> FindQuietPwmAsync(
        FanId fanId, SensorId tach, CalibrationOptions options, int blind, bool stoodAtZero, CancellationToken ct,
        IProgress<CalibrationProgress>? progress)
    {
        if (ReadRpm(tach) < SpinThresholdRpm)
            return (0, blind, stoodAtZero, false);
        (int atZero, blind, bool steady) = await SettledRpmAsync(tach, options, blind, ct).ConfigureAwait(false);
        if (!steady || atZero < SpinThresholdRpm)
            return (0, blind, false, atZero >= SpinThresholdRpm);

        (byte Pwm, int Rpm) best = (0, atZero);
        bool mayHold = true;
        foreach (byte probe in QuietProbes)
        {
            (int rpm, blind, bool settled) = await MeasureAtAsync(fanId, tach, probe, options, blind, ct).ConfigureAwait(false);
            bool stood = false;
            if (mayHold && rpm < SpinThresholdRpm)
            {
                // The ramp starts here: only a fan that stays still has stopped, not one that coasts below the tach.
                (stood, rpm, settled, blind) = await StandsStillAsync(tach, options, blind, ct).ConfigureAwait(false);
                mayHold = stood;
            }
            progress?.Report(new CalibrationProgress(probe, rpm, settled, CalibrationStage.QuietProbe));
            if (rpm < SpinThresholdRpm)
                return (probe, blind, stood, false);
            if (ClearlySlower(rpm, than: best.Rpm))
                best = (probe, rpm);
        }
        return (best.Pwm, blind, false, false);
    }

    /// <summary>
    /// The ramp: <paramref name="quiet"/> first, then every multiple of <paramref name="step"/> above it, and 255 last
    /// where no multiple lands on it - otherwise the fan's top speed is never measured (steps of 32 end at 224) and the
    /// plausibility check extrapolates the top of every curve.
    /// </summary>
    internal static IEnumerable<byte> RampValues(byte quiet, int step)
    {
        yield return quiet;
        int last = quiet;
        for (int pwm = step; pwm <= 255; pwm += step)
        {
            if (pwm > quiet)
                yield return (byte)(last = pwm);
        }
        if (last < 255)
            yield return 255;
    }

    /// <summary>
    /// An upper bound of one run's waits with <paramref name="options"/> - for a caller that gives up on a run it never
    /// hears the end of (the setup assistant). Every phase at its worst: the run-out at 0, the steady read there and the
    /// four probes each with a standstill wait it does not stand through, the run-out at the quiet PWM, every ramp step with
    /// such a wait, and the start search with every probe started, halted, started again and halted. Each measurement at
    /// its worst is the settle time, a bounded read, a late spin-up and a second bounded read. Reads come on top.
    /// </summary>
    public static TimeSpan LongestRun(CalibrationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        int step = Math.Clamp(options.StepSize, 1, 255);
        TimeSpan spinUp = options.SpinUpTime > options.SettleTime ? options.SpinUpTime - options.SettleTime : TimeSpan.Zero;
        TimeSpan measure = options.SettleTime + options.MaxStabilizeTime + spinUp + options.MaxStabilizeTime;
        TimeSpan standsStill = options.StandstillTime + options.MaxStabilizeTime;
        TimeSpan runOut = options.RunOutTime + RunOutSlice;
        int rampSteps = RampValues(QuietProbes[^1], step).Count() + 1;
        int searchProbes = Math.Max(0, (step - 1) / StartSearchStep);
        return runOut
            + options.MaxStabilizeTime + QuietProbes.Length * (measure + standsStill)
            + runOut
            + rampSteps * (measure + standsStill)
            + runOut + searchProbes * (2 * measure + 2 * runOut) + options.SpinUpTime + options.SettleTime;
    }

    /// <summary>The PWM step (about 3 %) of <see cref="FindStartBetweenAsync"/> between a standing and a turning ramp step.</summary>
    public const int StartSearchStep = 8;

    /// <summary>
    /// The ramp just started the fan at the last sample after it stood at the one before: the start lies somewhere in
    /// between, a whole ramp step (12.5 % by default) of uncertainty. The fan is stopped again at <paramref name="quiet"/>
    /// - where it stood before the ramp; at the PWM below the start it may keep turning once it turns - and the gap is
    /// probed upwards in <see cref="StartSearchStep"/>s, each from standstill, up to the first that starts it twice - stopped
    /// again in between. A probe that only turned once, or never settled, goes into the series as standing; the probes go
    /// in before the ramp step that started the fan, so <see cref="Build"/> takes the start found as the first turning
    /// sample. A fan that does not stand within a run-out ends the search there: probing it would measure where it holds,
    /// not where it starts, so the ramp's start stays. Every wait goes through the watchdog and the cancellation. Returns
    /// the blind counter and, when a probe started the fan, the start point to store: one <see cref="StartSearchStep"/>
    /// above it, at most the ramp step - two starts on the edge do not make a start the fan keeps cold, aged or on a lower
    /// supply voltage.
    /// </summary>
    private async Task<(int Blind, byte? StartPwm)> FindStartBetweenAsync(
        FanId fanId, SensorId tach, byte quiet, List<CalibrationSample> samples, CalibrationOptions options, int blind,
        CancellationToken ct, IProgress<CalibrationProgress>? progress)
    {
        int below = samples[^2].Pwm;
        int above = samples[^1].Pwm;
        if (above - below <= StartSearchStep)
            return (blind, null);

        progress?.Report(new CalibrationProgress(quiet, 0, Settled: true, CalibrationStage.StartSearchBegins));
        (blind, bool stood) = await HaltFanAsync(fanId, tach, quiet, options, blind, ct, progress).ConfigureAwait(false);
        var probes = new List<CalibrationSample>();
        byte? start = null;
        for (int pwm = below + StartSearchStep; stood && pwm < above; pwm += StartSearchStep)
        {
            (bool started, int rpm, blind) = await StartProbeAsync(fanId, tach, (byte)pwm, options, blind, ct, progress)
                .ConfigureAwait(false);
            if (started)
            {
                // Only a start seen twice counts: once may be a rotor still coasting below the tach's range that the
                // probe caught, or a start right on the edge - either would store a start point the fan does not keep.
                (blind, stood) = await HaltFanAsync(fanId, tach, quiet, options, blind, ct, progress).ConfigureAwait(false);
                if (!stood)
                    break;
                (started, rpm, blind) = await StartProbeAsync(fanId, tach, (byte)pwm, options, blind, ct, progress)
                    .ConfigureAwait(false);
            }
            probes.Add(new CalibrationSample((byte)pwm, started ? rpm : 0));
            if (started)
            {
                start = (byte)Math.Min(above, pwm + StartSearchStep);
                break;
            }
            if (rpm >= SpinThresholdRpm)
            {
                // It turns without a start that counts: the next probe must start it from standstill again.
                (blind, stood) = await HaltFanAsync(fanId, tach, quiet, options, blind, ct, progress).ConfigureAwait(false);
            }
        }
        samples.InsertRange(samples.Count - 1, probes);

        // Back where the ramp left it, so its next step comes from a fan turning at the step below, as without the search
        // - one that stands now spins up first, or the next step would be read from a fan still speeding up.
        ct.ThrowIfCancellationRequested();
        blind = Guard(options.FailSafeTempC, blind);
        bool standing = ReadRpm(tach) < SpinThresholdRpm;
        _fans.SetPwm(fanId, (byte)above);
        TimeSpan back = standing && options.SpinUpTime > options.SettleTime ? options.SpinUpTime : options.SettleTime;
        await _delay(back, ct).ConfigureAwait(false);
        return (Guard(options.FailSafeTempC, blind), start);
    }

    /// <summary>Writes <paramref name="pwm"/> and waits for the fan to stand (<see cref="RunOutAsync"/>).</summary>
    private async Task<(int Blind, bool Stood)> HaltFanAsync(
        FanId fanId, SensorId tach, byte pwm, CalibrationOptions options, int blind, CancellationToken ct,
        IProgress<CalibrationProgress>? progress)
    {
        ct.ThrowIfCancellationRequested();
        blind = Guard(options.FailSafeTempC, blind);
        _fans.SetPwm(fanId, pwm);
        return await RunOutAsync(tach, pwm, options, blind, ct, progress).ConfigureAwait(false);
    }

    /// <summary>
    /// One PWM of the start search from standstill. It started the fan only with a turning speed that settled: a fan
    /// stuttering on its start edge, or a single stray read, is no start - counting it could only move the start point down.
    /// </summary>
    private async Task<(bool Started, int Rpm, int Blind)> StartProbeAsync(
        FanId fanId, SensorId tach, byte pwm, CalibrationOptions options, int blind, CancellationToken ct,
        IProgress<CalibrationProgress>? progress)
    {
        (int rpm, blind, bool settled) = await MeasureAtAsync(fanId, tach, pwm, options, blind, ct, fromStandstill: true)
            .ConfigureAwait(false);
        progress?.Report(new CalibrationProgress(pwm, rpm, settled, CalibrationStage.StartSearch));
        return (settled && rpm >= SpinThresholdRpm, rpm, blind);
    }

    /// <summary>
    /// Writes <paramref name="pwm"/>, waits the settle time and reads the speed until it settles
    /// (<see cref="SettledRpmAsync"/>), with the watchdog before the write and after every wait. A fan the write started
    /// <paramref name="fromStandstill"/> is given its spin-up there - a probe that does not start the fan costs no extra wait.
    /// </summary>
    private async Task<(int Rpm, int Blind, bool Settled)> MeasureAtAsync(
        FanId fanId, SensorId tach, byte pwm, CalibrationOptions options, int blind, CancellationToken ct,
        bool fromStandstill = false)
    {
        ct.ThrowIfCancellationRequested();
        blind = Guard(options.FailSafeTempC, blind);
        _fans.SetPwm(fanId, pwm);
        await _delay(options.SettleTime, ct).ConfigureAwait(false);
        blind = Guard(options.FailSafeTempC, blind);
        return await SettledRpmAsync(tach, options, blind, ct, fromStandstill).ConfigureAwait(false);
    }

    /// <summary>Less than this between the slowest and the fastest turning sample is no answer to the ramp.</summary>
    private const int MinResponseRpm = 150;

    /// <summary>
    /// Whether the speed answered the ramp. A fan that turned at fewer than two steps keeps its result (no start point, or
    /// one on the last steps), and so does one that stood first and then started - standing only before its first turn.
    /// Otherwise its turning samples must span <see cref="MinResponseRpm"/>: a standing reading between turning ones is a
    /// tach dropout and says nothing about the PWM, and a sensor that reads the same speed throughout belongs to another
    /// fan or to a channel that does not drive this one.
    /// </summary>
    public static bool FollowsThePwm(IReadOnlyList<CalibrationSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var turning = samples.Where(s => s.Rpm >= SpinThresholdRpm).ToList();
        if (turning.Count < 2)
            return true;
        int firstTurn = samples.ToList().FindIndex(s => s.Rpm >= SpinThresholdRpm);
        if (firstTurn > 0 && samples.Skip(firstTurn).All(s => s.Rpm >= SpinThresholdRpm))
            return true;
        return turning.Max(s => s.Rpm) - turning.Min(s => s.Rpm) >= MinResponseRpm;
    }

    /// <summary>
    /// Reads the speed after the fixed settle time and keeps reading until it is steady over
    /// <see cref="CalibrationOptions.SteadyTime"/> (<see cref="HasSettled"/>; or <see cref="CalibrationOptions.MaxStabilizeTime"/> is spent). A fan coming from standstill overshoots with a start
    /// boost, and a slow one speeds up by less than the tolerance from read to read - taken too early, that would be
    /// stored as the speed of the PWM. A fan started <paramref name="fromStandstill"/> is first given the rest of
    /// <see cref="CalibrationOptions.SpinUpTime"/> from its first turning read on, also when it still read standing at the
    /// settle time. Every wait goes through the watchdog and the cancellation. Returns the last read, the blind counter
    /// and whether the speed was steady.
    /// </summary>
    private async Task<(int Rpm, int Blind, bool Settled)> SettledRpmAsync(
        SensorId tach, CalibrationOptions options, int blind, CancellationToken ct, bool fromStandstill = false)
    {
        // A zero interval would turn the bounded wait into a busy loop of hardware reads.
        TimeSpan interval = options.StabilizeInterval > TimeSpan.Zero ? options.StabilizeInterval : TimeSpan.FromSeconds(1);
        // The reads that count: the steady time's, capped at those the bounded wait has, and never one alone.
        TimeSpan steadyTime = options.SteadyTime < options.MaxStabilizeTime ? options.SteadyTime : options.MaxStabilizeTime;
        int needed = 1 + (int)Math.Max(1, Math.Ceiling(steadyTime / interval));
        var reads = new List<int> { ReadRpm(tach) };
        if (fromStandstill && reads[0] >= SpinThresholdRpm)
            await SpinUpAsync().ConfigureAwait(false);
        for (TimeSpan waited = TimeSpan.Zero; waited < options.MaxStabilizeTime; waited += interval)
        {
            ct.ThrowIfCancellationRequested();
            await _delay(interval, ct).ConfigureAwait(false);
            blind = Guard(options.FailSafeTempC, blind);
            int rpm = ReadRpm(tach);
            if (fromStandstill && rpm >= SpinThresholdRpm)
            {
                // It started only now: its spin-up begins here, and the bounded wait with it.
                await SpinUpAsync().ConfigureAwait(false);
                waited = -interval;
                continue;
            }
            reads.Add(rpm);
            if (reads.Count >= needed && HasSettled(reads.GetRange(reads.Count - needed, needed)))
                return (rpm, blind, true);
        }
        return (reads[^1], blind, options.MaxStabilizeTime <= TimeSpan.Zero); // no wait asked for: nothing to be unsettled

        // The spin-up time's part after the settle time, from the read that first saw the fan turn. The reads start over.
        async Task SpinUpAsync()
        {
            fromStandstill = false;
            if (options.SpinUpTime > options.SettleTime)
            {
                await _delay(options.SpinUpTime - options.SettleTime, ct).ConfigureAwait(false);
                blind = Guard(options.FailSafeTempC, blind);
            }
            reads.Clear();
            reads.Add(ReadRpm(tach));
        }
    }

    /// <summary>Two reads this close (or within <see cref="SteadyFraction"/>, whichever is larger) count as settled.</summary>
    private const int SteadyMinRpm = 25;

    private const double SteadyFraction = 0.03;

    private static bool Steady(int rpm, int last) => Math.Abs(rpm - last) <= Tolerance(Math.Max(rpm, last));

    /// <summary>
    /// Whether the reads show a speed that stopped changing: the last two agree, and the average of the first half is that
    /// of the last half within three quarters of the tolerance. Not every read against every other: a tach jittering by
    /// 2-3 % would then hardly ever settle, and a fan that does not settle is measured worse, not better.
    /// </summary>
    private static bool HasSettled(List<int> reads)
    {
        int half = reads.Count / 2;
        return Steady(reads[^1], reads[^2])
            && Math.Abs(reads.Take(half).Average() - reads.TakeLast(half).Average()) <= 0.75 * Tolerance(reads.Max());
    }

    private static double Tolerance(int rpm) => Math.Max(SteadyMinRpm, SteadyFraction * rpm);

    /// <summary>
    /// Measures a pump from full speed <i>down</i> to <see cref="PumpProtection.MinPwm"/>: it is never stopped to see when
    /// it starts - a pump that stands heats the loop. If it stalls on the way down, it goes straight back to full speed,
    /// stays there until it turns again (<see cref="HoldPumpUntilTurningAsync"/>), and the ramp ends there. The series is
    /// stored in ramp order (ascending PWM) like any other; with a stall seen, the start point is the lowest PWM that still
    /// turned plus one step, because a pump sitting exactly on its stall edge stalls on the smallest disturbance. Without
    /// a stall it is the lowest PWM probed.
    /// </summary>
    private async Task<FanCalibration> CalibratePumpAsync(
        FanId fanId, SensorId tach, int step, CalibrationOptions options, CancellationToken ct,
        IProgress<CalibrationProgress>? progress)
    {
        var probed = new List<CalibrationSample>();
        int blind = 0;
        bool stalled = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            blind = Guard(options.FailSafeTempC, blind);
            _fans.SetMode(fanId, FanMode.Manual);

            var levels = new List<int>();
            for (int pwm = 255; pwm > PumpProtection.MinPwm; pwm -= step)
                levels.Add(pwm);
            levels.Add(PumpProtection.MinPwm);

            foreach (int level in levels)
            {
                ct.ThrowIfCancellationRequested();
                blind = Guard(options.FailSafeTempC, blind);

                byte value = (byte)level;
                _fans.SetPwm(fanId, value);
                await _delay(options.SettleTime, ct).ConfigureAwait(false);

                blind = Guard(options.FailSafeTempC, blind);
                int rpm = ReadRpm(tach);
                progress?.Report(new CalibrationProgress(value, rpm));
                probed.Add(new CalibrationSample(value, rpm));
                if (rpm < SpinThresholdRpm)
                {
                    stalled = true;
                    _fans.SetPwm(fanId, byte.MaxValue); // never stay on a stalled pump
                    blind = await HoldPumpUntilTurningAsync(tach, options, blind, ct).ConfigureAwait(false);
                    break;
                }
            }
        }
        finally
        {
            _fans.RestoreDefaults(); // a pump goes back to full speed, not to firmware auto (see PumpGuardFanController)
        }

        ThrowIfNeverTurned(probed, tach);
        probed.Reverse(); // ascending, as the ramp of any other fan
        FanCalibration built = Build(fanId, probed, tach);
        if (!stalled || built.StartPwm == FanCalibration.NoSafeStart)
            return built;
        return built with { StartPwm = (byte)Math.Min(255, built.StartPwm + step) };
    }

    /// <summary>Most checks, one <see cref="PumpRestartPoll"/> apart, for a stalled pump to turn again at full speed.</summary>
    public const int PumpRestartChecks = 10;

    private static readonly TimeSpan PumpRestartPoll = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Keeps a pump that stalled during its calibration on full speed (written by the caller) until it reads turning
    /// again, at most <see cref="PumpRestartChecks"/> polls. Handed back at once, the loop's next tick would set the new
    /// start point while it still stands - a pump may need more than that to start from standstill - and only the
    /// standstill fail-safe brought it back to full speed seconds later.
    /// <para>
    /// The daemon's pump monitor reads the pump meanwhile: one that keeps standing trips its standstill fail-safe during
    /// the hold (every fan and the pump at full speed, latched until the user confirms), which cancels the calibration -
    /// the measurement is discarded, and the pump is checked and calibrated again. Without a monitor (no speed sensor of
    /// its own) the hold ends after the last poll and the loop drives the pump on its curve again, never below 30 %.
    /// </para>
    /// </summary>
    private async Task<int> HoldPumpUntilTurningAsync(SensorId tach, CalibrationOptions options, int blind, CancellationToken ct)
    {
        for (int check = 0; check < PumpRestartChecks; check++)
        {
            await _delay(PumpRestartPoll, ct).ConfigureAwait(false);
            blind = Guard(options.FailSafeTempC, blind);
            if (ReadRpm(tach) >= SpinThresholdRpm)
                break;
        }
        return blind;
    }

    /// <summary>
    /// The speed sensor to measure with (<see cref="FanTachometers"/>), detected right now - one sensor, one fan: a
    /// pairing another fan is coupled to would measure that fan, and a sensor that is gone would only read 0.
    /// </summary>
    private SensorId MeasuredWith(FanDescriptor fan, IReadOnlyList<FanConfig> couplings)
    {
        if (new FanTachometers(couplings).Of(fan) is not { } tach)
            throw new NoTachometerException(fan.Tachometer is { } paired
                ? $"Fan {fan.Id}: {paired.Value} is assigned to another fan - no tach signal of its own, calibration not possible."
                : $"Fan {fan.Id} has no tach signal - calibration not possible.");
        if (!_sensors.DiscoverSensors().Any(s => s.Kind == SensorKind.FanRpm && s.Id == tach))
            throw new NoTachometerException(
                $"Speed sensor {tach.Value} of fan {fan.Id} is not detected - calibration not possible.");
        return tach;
    }

    /// <summary>Watchdog and cancellation interval while the fan runs out (like the tach coupling's settle windows).</summary>
    private static readonly TimeSpan RunOutSlice = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// The spacing of the reads that tell a held speed from a fan coasting down, and the time after the write before the
    /// first of them: right after the write a rotor coasting from a mid speed still reads within the tolerance of it two
    /// seconds later (seen live: 860, then 845 RPM, on a fan that does not hold that PWM).
    /// </summary>
    private static readonly TimeSpan RunOutSteadyWindow = TimeSpan.FromSeconds(2);

    /// <summary>How many turning reads, <see cref="RunOutSteadyWindow"/> apart, must agree for a held speed.</summary>
    private const int RunOutSteadyReads = 3;

    /// <summary>
    /// Lets a fan still running from its hardware-auto speed stop at PWM 0 before the first sample. Otherwise the ramp
    /// could catch it still turning at a PWM it holds but would not start from, and it would read as starting at 0. The
    /// fan has stopped once it read standing for <see cref="CalibrationOptions.StandstillTime"/> in a row - a tach reads 0
    /// while the rotor still coasts below its range, and a fan that stood at the start may spin up at a duty of 0. A fan
    /// that turns at a steady speed (<see cref="RunOutSteadyReads"/> reads <see cref="RunOutSteadyWindow"/> apart, the
    /// first that long after the write, agree with each other and do not fall read by read) is held by the hardware (a
    /// floor) or runs at a duty of 0 and goes on to <see cref="FindQuietPwmAsync"/> at once. At most
    /// <see cref="CalibrationOptions.RunOutTime"/> of waiting (reads come on top), checking the watchdog and the
    /// cancellation every slice. Reports how it ended (<see cref="CalibrationStage.RunOut"/>) and returns the blind counter
    /// and whether the fan stood for the whole standstill time.
    /// </summary>
    private async Task<(int Blind, bool Stood)> RunOutAsync(
        SensorId tach, byte pwm, CalibrationOptions options, int blind, CancellationToken ct,
        IProgress<CalibrationProgress>? progress)
    {
        TimeSpan waited = TimeSpan.Zero;
        TimeSpan? stoodSince = null;
        var marks = new List<int>(RunOutSteadyReads);
        TimeSpan lastMark = TimeSpan.Zero;
        while (true)
        {
            int rpm = ReadRpm(tach);
            if (rpm < SpinThresholdRpm)
            {
                marks.Clear();
                stoodSince ??= waited;
                if (waited - stoodSince >= options.StandstillTime)
                    return Ended(stood: true, rpm: 0, settled: true);
            }
            else
            {
                stoodSince = null;
                if (waited >= RunOutSteadyWindow && (marks.Count == 0 || waited - lastMark >= RunOutSteadyWindow))
                {
                    if (marks.Count == RunOutSteadyReads)
                        marks.RemoveAt(0);
                    marks.Add(rpm);
                    lastMark = waited;
                    if (HoldsASpeed(marks))
                        return Ended(stood: false, rpm, settled: true);
                }
            }
            if (waited >= options.RunOutTime)
                return Ended(stood: false, rpm, settled: false);
            ct.ThrowIfCancellationRequested();
            blind = Guard(options.FailSafeTempC, blind);
            await _delay(RunOutSlice, ct).ConfigureAwait(false);
            waited += RunOutSlice;
        }

        (int, bool) Ended(bool stood, int rpm, bool settled)
        {
            progress?.Report(new CalibrationProgress(pwm, rpm, settled, CalibrationStage.RunOut));
            return (blind, stood);
        }
    }

    /// <summary>
    /// Whether the run-out's reads show a held speed: as many as asked for, all within the tolerance of each other, and
    /// fallen from the first to the last by less than half of it. A slowly coasting rotor stays within the tolerance read
    /// by read, and a flat or rising pair from tach noise or a repeated cached value hides its fall from a read-by-read
    /// check (195, 195, 186) - not from the whole span.
    /// </summary>
    private static bool HoldsASpeed(List<int> marks) =>
        marks.Count == RunOutSteadyReads
        && marks.All(a => marks.All(b => Steady(a, b)))
        && marks[0] - marks[^1] < Tolerance(marks[0]) / 2;

    /// <summary>
    /// After a reading of 0, whether the fan stays still (<see cref="HoldsStillAsync"/>); if it turns again, its speed is
    /// read until it settles, like any step (<see cref="SettledRpmAsync"/>) - not the one read that ended the wait. A
    /// caller holds no more in the same phase after a wait the fan did not stand through: the tach reads 0 there while
    /// the fan turns, and another wait would only stretch the run (the ramp then only reads such a step once more).
    /// </summary>
    private async Task<(bool Stood, int Rpm, bool Settled, int Blind)> StandsStillAsync(
        SensorId tach, CalibrationOptions options, int blind, CancellationToken ct)
    {
        (bool stood, _, blind) = await HoldsStillAsync(tach, options, blind, ct).ConfigureAwait(false);
        if (stood)
            return (true, 0, true, blind);
        (int rpm, blind, bool settled) = await SettledRpmAsync(tach, options, blind, ct).ConfigureAwait(false);
        return (false, rpm, settled, blind);
    }

    /// <summary>
    /// After a reading of 0, whether the fan stays still for <see cref="CalibrationOptions.StandstillTime"/> at the PWM it
    /// has now, checking the watchdog and the cancellation every slice. A turning read ends the wait: the fan was coasting
    /// below the tach's range, or it turns again. Returns that read (0 when it stood) and the blind counter.
    /// </summary>
    private async Task<(bool Stood, int Rpm, int Blind)> HoldsStillAsync(
        SensorId tach, CalibrationOptions options, int blind, CancellationToken ct)
    {
        for (TimeSpan waited = TimeSpan.Zero; waited < options.StandstillTime; waited += RunOutSlice)
        {
            ct.ThrowIfCancellationRequested();
            blind = Guard(options.FailSafeTempC, blind);
            await _delay(RunOutSlice, ct).ConfigureAwait(false);
            int rpm = ReadRpm(tach);
            if (rpm >= SpinThresholdRpm)
                return (false, rpm, blind);
        }
        return (true, 0, blind);
    }

    /// <summary>The ramp's temperature watchdog (<see cref="TemperatureGuard"/>); returns the updated blind counter.</summary>
    private int Guard(double limitC, int blindGuards) => TemperatureGuard.Check(_sensors, limitC, blindGuards,
        "No readable temperature during the calibration - aborted (no watchdog).");

    /// <summary>
    /// The speed, with an unreadable value and a tach glitch (<see cref="TachGlitch"/>, a nearly empty pulse count from a fan
    /// stuttering at its stall edge) read as 0: as standing, which can only move a start point up, end a pump's ramp like
    /// a stall, and never enter a series as the fan's speed.
    /// </summary>
    private int ReadRpm(SensorId tach)
    {
        double v = _sensors.ReadValue(tach);
        return double.IsNaN(v) || v > TachGlitch.AboveRpm ? 0 : (int)Math.Round(v);
    }

    /// <summary>From this speed on a fan counts as turning - for the start point and wherever a series is read.</summary>
    public const int SpinThresholdRpm = 100;

    /// <summary>
    /// The revision every new calibration is stamped with (<see cref="FanCalibration.Revision"/>). Raise it when the
    /// measurement or the evidence it records changes so that older calibrations should be measured again - the GUI then
    /// suggests a recalibration. 1: the stop evidence (<see cref="FanCalibration.StopPwm"/>) is recorded.
    /// Not raised for the longer wait for a steady speed: only slow fans were stored too slow, and start points stay right.
    /// </summary>
    public const int CurrentRevision = 1;

    /// <summary>
    /// The samples that are the fan's answer to the PWM: from the first standing one on (below
    /// <see cref="SpinThresholdRpm"/>). A fan the run-out phase could not stop in time still reads as spinning at the
    /// start of the ramp; the samples before the first standing one are that run-out. A fan that never stands (a
    /// hardware floor) answers from the first sample on. Returns <paramref name="samples"/> itself when nothing is left
    /// out.
    /// </summary>
    public static IReadOnlyList<CalibrationSample> DrivenSamples(IReadOnlyList<CalibrationSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        for (int i = 0; i < samples.Count; i++)
        {
            if (samples[i].Rpm < SpinThresholdRpm)
                return i == 0 ? samples : samples.Skip(i).ToList();
        }
        return samples;
    }

    /// <summary>
    /// The start point is the first spinning sample of the <see cref="DrivenSamples"/>; the run-out before them counts
    /// for neither the start point nor the speed range. A reading of 0 counts as standing, so a tach dropout can only
    /// move the start point up - louder, never below where the fan starts.
    /// </summary>
    private FanCalibration Build(FanId fanId, List<CalibrationSample> samples, SensorId tach)
    {
        IReadOnlyList<CalibrationSample> driven = DrivenSamples(samples);
        // The ramp runs upwards, so the first spinning sample is the lowest PWM that starts the fan.
        var spinning = driven.Where(s => s.Rpm >= SpinThresholdRpm).ToList();

        return new FanCalibration
        {
            StartPwm = spinning.Count > 0 ? spinning[0].Pwm : FanCalibration.NoSafeStart,
            MinRpm = spinning.Count > 0 ? spinning.Min(s => s.Rpm) : 0,
            MaxRpm = driven.Count > 0 ? driven.Max(s => s.Rpm) : 0,
            Samples = samples,
            Tachometer = tach.Value,
            Revision = CurrentRevision,
            // The raw backend: the fan side may be wrapped (guard, synchronizer), and this is a read.
            OutputMode = (_sensors as IFanOutputModes)?.OutputModeOf(fanId),
        };
    }
}
