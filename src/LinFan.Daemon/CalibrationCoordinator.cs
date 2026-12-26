// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;
using Microsoft.Extensions.Logging;

namespace LinFan.Daemon;

/// <summary>
/// Koordiniert eine GUI-getriebene Kalibrierung (immer nur eine gleichzeitig). Entzieht den Lüfter
/// dem <see cref="ControlLoop"/> (Suspend), lässt den <see cref="CalibrationService"/> rampen, meldet
/// Fortschritt für den Snapshot und übergibt das Ergebnis an den Daemon (Persistenz im Tick-Loop).
/// <para>
/// Fail-Safe: Das Kalibrier-Token ist an das Daemon-Shutdown-Token gekoppelt; <see cref="StopAsync"/>
/// bricht ab und wartet, bevor der Daemon sein abschließendes RestoreDefaults ausführt - so kann die
/// Rampe nach dem RestoreDefaults nicht weiterlaufen. Suspend/Resume sind symmetrisch im
/// <c>RunAsync</c>-finally, sodass kein Lüfter suspendiert hängen bleibt.
/// </para>
/// </summary>
internal sealed class CalibrationCoordinator
{
    private readonly ISensorBackend _sensors;
    private readonly IFanController _fans;
    private readonly ILogger _log;
    private readonly Action<string, FanControlState> _suspend;
    private readonly Action<string> _resume;
    private readonly Action<string, FanCalibration> _onResult;
    private readonly Func<ISensorBackend, IFanController, CalibrationService> _calibrationFactory;
    private readonly Func<double>? _failSafeTempC;
    private readonly Func<IReadOnlyList<FanConfig>>? _couplings;

    private readonly RunGate _run;
    private volatile IpcCalibration? _status;
    private volatile string? _runningFanId;

    /// <param name="calibrationFactory">
    /// Erzeugt den <see cref="CalibrationService"/> (injizierbar für Tests, z. B. mit Null-Delay);
    /// Standard ist <c>new CalibrationService(sensors, fans)</c> mit echtem <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.
    /// </param>
    /// <param name="failSafeTempC">
    /// Liefert die aktuell konfigurierte Temperatur-Obergrenze für den Kalibrier-Watchdog (wird bei jedem
    /// Start ausgewertet, damit Config-Änderungen greifen). <c>null</c> ⇒ Vorgabe
    /// (<see cref="CalibrationOptions.DefaultFailSafeTempC"/>).
    /// </param>
    /// <param name="couplings">
    /// The configured fans with their speed-sensor couplings (<see cref="CalibrationOptions.Couplings"/>), evaluated at
    /// every start - a coupling may have changed since the last run. <c>null</c> ⇒ none, the backend's pairing counts.
    /// </param>
    public CalibrationCoordinator(
        ISensorBackend sensors, IFanController fans, ILogger log,
        Action<string, FanControlState> suspend, Action<string> resume, Action<string, FanCalibration> onResult,
        CancellationToken hostToken,
        Func<ISensorBackend, IFanController, CalibrationService>? calibrationFactory = null,
        Func<double>? failSafeTempC = null,
        Func<IReadOnlyList<FanConfig>>? couplings = null)
    {
        _sensors = sensors;
        _fans = fans;
        _log = log;
        _suspend = suspend;
        _resume = resume;
        _onResult = onResult;
        _run = new RunGate(hostToken);
        _calibrationFactory = calibrationFactory ?? ((s, f) => new CalibrationService(s, f));
        _failSafeTempC = failSafeTempC;
        _couplings = couplings;
    }

    /// <summary>Aktueller Kalibrier-Status (für den Snapshot); <c>null</c> = inaktiv/quittiert.</summary>
    public IpcCalibration? Status => _status;

    /// <summary>
    /// Läuft gerade eine Kalibrierung? Liest den echten Lauf-Zustand (nicht das Snapshot-Feld
    /// <see cref="Status"/>, das schon <c>Running: false</c> meldet, während der Lüfter im <c>finally</c>
    /// noch resumed wird). Für die Exklusivität mit der Identifikation maßgeblich.
    /// </summary>
    public bool IsRunning => _run.IsRunning;

    /// <summary>
    /// The fan the current run measures, from its start until just before it ends; <c>null</c> otherwise. Not
    /// <see cref="Status"/>: once a run has reported its end, a refused start reports Busy there under another fan.
    /// </summary>
    public string? RunningFanId => _runningFanId;

    public void Start(FanId fanId)
    {
        if (!_run.TryBegin(out CancellationToken token))
        {
            ReportBusy(fanId); // answered only while the previous run winds down (see there)
            return;
        }

        _runningFanId = fanId.Value;
        _status = new IpcCalibration(
            fanId.Value, CalibrationPhase.Starting, 0, 0, Running: true, Done: false, StartPwm: null, FailReason: null);
        _log.LogInformation("Calibration started: {Fan}", fanId.Value);
        _run.Attach(RunAsync(fanId, token));
    }

    /// <summary>
    /// Reports a refused start as a terminal status because a device action still runs or winds down. A calibration
    /// that still reports itself running keeps its status: the single slot belongs to that run, and the GUIs lock their
    /// actions on it, so a second start then stays unanswered. One that already reported its end (winding down, or idle)
    /// gives way - a result no GUI has read yet is lost to the others then; the daemon stores it all the same.
    /// </summary>
    public void ReportBusy(FanId fanId)
    {
        if (_status is not { Running: true })
            _status = Fail(fanId, CalibrationFailReason.Busy);
    }

    /// <summary>Bricht eine laufende Kalibrierung ab - oder quittiert (löscht) einen Abschluss-Status.</summary>
    public void Cancel() => _run.Cancel(whenIdle: () => _status = null);

    /// <summary>Bricht eine laufende Kalibrierung ab und wartet auf ihr Ende (für den Daemon-Shutdown).</summary>
    public Task StopAsync() => _run.StopAsync();

    /// <summary>
    /// One line per step, so a start point or a speed that differs from a hand measurement can be traced later in the log
    /// file: how each run-out ended, every probe and every ramp step. A measurement problem is a warning.
    /// </summary>
    private void LogStep(FanId fanId, CalibrationProgress p)
    {
        // Unsettled is a measurement problem either way: a step whose speed kept changing, or a run-out that neither stood
        // nor turned steadily - after the ramp's start that also leaves the start search out.
        LogLevel level = p.Settled ? LogLevel.Information : LogLevel.Warning;
        if (p.Stage == CalibrationStage.RunOut)
            _log.Log(level, "Calibration {Fan}: {RunOut}.", fanId.Value, CalibrationStepText.RunOut(p));
        else if (p.Stage == CalibrationStage.StartSearchBegins)
            _log.Log(level, "Calibration {Fan}: {Search}.", fanId.Value, CalibrationStepText.StartSearchBegins(p));
        else if (p.Settled)
            _log.Log(level, "Calibration {Fan}: {Stage} pwm={Pwm} → {Rpm} RPM.",
                fanId.Value, CalibrationStepText.Stage(p.Stage), p.Pwm, p.Rpm);
        else
            _log.Log(level, "Calibration {Fan}: {Stage} pwm={Pwm} not settled, last value {Rpm} RPM.",
                fanId.Value, CalibrationStepText.Stage(p.Stage), p.Pwm, p.Rpm);
    }

    /// <summary>
    /// The lowest PWM the series saw start the fan: its first turning sample after a standing one. The stored start point
    /// may lie above it (the start search's margin) or be the slowest step of a fan that never stood.
    /// </summary>
    private static int MeasuredStart(FanCalibration result)
    {
        IReadOnlyList<CalibrationSample> driven = CalibrationService.DrivenSamples(result.Samples);
        return driven.Any(s => s.Rpm < CalibrationService.SpinThresholdRpm)
            && driven.FirstOrDefault(s => s.Rpm >= CalibrationService.SpinThresholdRpm) is { Rpm: > 0 } first
            ? Math.Min(first.Pwm, result.StartPwm)
            : result.StartPwm;
    }

    /// <summary>
    /// The speed the run measured at its stored start point - the pair a finished status reports, not the maximum (a pump
    /// read "pwm 77 · 5488 RPM" for its 2885 at 77). Falls back to MinRpm, the lowest turning speed, when no sample sits on
    /// the start point.
    /// </summary>
    private static int RpmAtStart(FanCalibration result) =>
        CalibrationService.DrivenSamples(result.Samples)
            .LastOrDefault(s => s.Pwm == result.StartPwm && s.Rpm >= CalibrationService.SpinThresholdRpm) is { Rpm: > 0 } atStart
            ? atStart.Rpm
            : result.MinRpm;

    private sealed class StepLog(Action<CalibrationProgress> report) : IProgress<CalibrationProgress>
    {
        public void Report(CalibrationProgress value) => report(value);
    }

    private async Task RunAsync(FanId fanId, CancellationToken ct)
    {
        // Reported on the calibration's own thread, so the log lines keep the order of the measurement.
        var progress = new StepLog(p =>
        {
            // Only the probes and the ramp, both rising: the GUI reads CurrentPwm as the run's progress, and the start
            // search goes back below the step that started the fan. While it runs, the GUI names it instead of the
            // ramp step it left behind - the fan runs out and starts again meanwhile.
            IpcCalibration? s = _status;
            if (s is { Running: true } && p.Stage is CalibrationStage.QuietProbe or CalibrationStage.Ramp)
                _status = s with
                {
                    Phase = CalibrationPhase.Measuring,
                    CurrentPwm = p.Pwm,
                    CurrentRpm = p.Rpm,
                    SearchingStart = false,
                };
            else if (s is { Running: true } && p.Stage == CalibrationStage.StartSearchBegins)
                _status = s with { SearchingStart = true };
            LogStep(fanId, p);
        });

        try
        {
            // Takes the fan off the tick loop before the ramp writes - inside the try, so the finally hands it back and ends
            // the run whatever the suspend does (resuming a fan that was never suspended changes nothing).
            _suspend(fanId.Value, FanControlState.Calibrating);
            // The watchdog limit from the live config (not a fixed 90 °C) and the couplings, both read at every start.
            var options = new CalibrationOptions
            {
                FailSafeTempC = _failSafeTempC?.Invoke() ?? CalibrationOptions.DefaultFailSafeTempC,
                Couplings = _couplings?.Invoke() ?? [],
            };
            FanCalibration result = await _calibrationFactory(_sensors, _fans)
                .CalibrateAsync(fanId, options, ct, progress)
                .ConfigureAwait(false);

            // Marked or unmarked as a pump while it ran: measured as the other kind (the pump guard floors a pump's
            // writes at 30 %), so the result says nothing about the fan as it is now configured.
            bool pumpAtStart = PumpProtection.IsPump(options.Couplings, fanId.Value);
            if (PumpProtection.IsPump(_couplings?.Invoke() ?? [], fanId.Value) != pumpAtStart)
            {
                _status = Fail(fanId, CalibrationFailReason.Canceled);
                _log.LogWarning("Calibration discarded: {Fan} was {Change} during the measurement.",
                    fanId.Value, pumpAtStart ? "unmarked as a pump" : "marked as a pump");
                return;
            }

            IReadOnlyList<CalibrationDrop> drops = CalibrationQuality.FindDrops(result.Samples);
            // Only a drop from the start point on asks the user to check: below it the calibration has already set the
            // start above a fan that ran fast at a low duty.
            bool irregular = drops.Any(d => d.Previous.Pwm >= MeasuredStart(result));
            // Canceled after its last measurement (the system slept, a stop): the series cannot be trusted.
            bool published = _run.TryPublish(() =>
            {
                _status = new IpcCalibration(fanId.Value, CalibrationPhase.Done, result.StartPwm, RpmAtStart(result),
                    Running: false, Done: true, result.StartPwm, FailReason: null, Irregular: irregular);
                _onResult(fanId.Value, result);
            });
            if (!published)
                throw new OperationCanceledException(ct);
            foreach (CalibrationDrop drop in drops)
                _log.LogWarning(
                    "Calibration {Fan}: at pwm={Pwm} only {Rpm} RPM, at pwm={PrevPwm} it was {PrevRpm} - check the measurement.",
                    fanId.Value, drop.Sample.Pwm, drop.Sample.Rpm, drop.Previous.Pwm, drop.Previous.Rpm);
            if (CalibrationService.StartNotMeasurable(result))
                _log.LogWarning(
                    "Calibration {Fan}: the start point cannot be checked from standstill - the fan stood at no value "
                    + "(not even at pwm={Quiet}). The minimum PWM stays as it was.",
                    fanId.Value, result.Samples[0].Pwm);
            _log.LogInformation("Calibration done: {Fan} · starts at pwm={Pwm} · {Min}-{Max} RPM",
                fanId.Value, result.StartPwm, result.MinRpm, result.MaxRpm);
        }
        catch (OperationCanceledException)
        {
            _status = Fail(fanId, CalibrationFailReason.Canceled);
            _log.LogInformation("Calibration canceled: {Fan}", fanId.Value);
        }
        catch (OverTemperatureException ex)
        {
            _status = Fail(fanId, CalibrationFailReason.OverTemperature, ex.TemperatureC, ex.LimitC);
            _log.LogWarning("Calibration aborted (over-temperature): {Fan}", fanId.Value);
        }
        catch (FanNotControllableException ex)
        {
            // "Not controllable" is a normal state (read-only, or no rights), not an error → a plain info line instead of
            // a warning with a stack trace.
            _status = Fail(fanId, CalibrationFailReason.NotControllable);
            _log.LogInformation("Calibration not possible: {Fan} - {Reason}", fanId.Value, ex.Message);
        }
        catch (NoTachometerException ex)
        {
            // "No tach" is a normal state (no speed feedback), not an error → a plain info line instead of a warning with
            // a stack trace.
            _status = Fail(fanId, CalibrationFailReason.NoTacho);
            _log.LogInformation("Calibration not possible: {Fan} - {Reason}", fanId.Value, ex.Message);
        }
        catch (NoSpeedResponseException ex)
        {
            _status = Fail(fanId, CalibrationFailReason.NoSpeedResponse);
            _log.LogWarning("Calibration discarded: {Fan} - {Reason}", fanId.Value, ex.Message);
        }
        catch (FanNeverTurnedException ex)
        {
            _status = Fail(fanId, CalibrationFailReason.NeverTurned);
            _log.LogWarning("Calibration discarded: {Fan} - {Reason}", fanId.Value, ex.Message);
        }
        catch (NoTemperatureReadingException ex)
        {
            // Fail-safe abort (no watchdog possible) - a known cause, so a warning without a trace.
            _status = Fail(fanId, CalibrationFailReason.NoTemperatureReading);
            _log.LogWarning("Calibration aborted (no watchdog): {Fan} - {Reason}", fanId.Value, ex.Message);
        }
        catch (ManualWritesBlockedException)
        {
            _status = Fail(fanId, CalibrationFailReason.Canceled);
            _log.LogInformation("Calibration ended by the shutdown: {Fan}", fanId.Value);
        }
        catch (Exception ex)
        {
            _status = Fail(fanId, CalibrationFailReason.Unknown);
            _log.LogWarning(ex, "Calibration failed: {Fan}", fanId.Value);
        }
        finally
        {
            _resume(fanId.Value); // Lüfter IMMER wieder an den Tick-Loop zurückgeben
            _runningFanId = null;
            _run.End();
        }
    }

    // A reason appended after Unknown goes as Unknown in FailReason: a GUI up to 0.5.0 could not read the snapshot.
    private static IpcCalibration Fail(
        FanId fanId, CalibrationFailReason reason, double? overTempC = null, double? overLimitC = null) =>
        new(fanId.Value, CalibrationPhase.Failed, 0, 0, Running: false, Done: false,
            StartPwm: null, FailReason: reason > CalibrationFailReason.Unknown ? CalibrationFailReason.Unknown : reason,
            OverTempC: overTempC, OverLimitC: overLimitC, FailReasonName: reason.ToString());
}
