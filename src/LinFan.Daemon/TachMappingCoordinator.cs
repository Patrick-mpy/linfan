// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;
using Microsoft.Extensions.Logging;

namespace LinFan.Daemon;

/// <summary>
/// Koordiniert eine GUI-getriebene <b>automatische Sensor-Kopplung</b>: bestimmt empirisch, welcher
/// Drehzahl-Sensor zum Ziel-Lüfter gehört, indem der <see cref="TachometerMappingService"/> den Ziel-Lüfter
/// hochtreibt (alle anderen steuerbaren drosseln) und die Reaktion misst. Ein eindeutiger Treffer wird als
/// <see cref="FanConfig.RpmSource"/>-Override persistiert.
/// <para>
/// Fail-Safe: identisch zur Identifikation - das Drosseln der anderen Lüfter reduziert die Kühlung, daher
/// läuft im Service ein Temperatur-Watchdog (Übertemp / keine lesbare Temperatur → Abbruch), und der
/// <c>finally</c>-Pfad ruft IMMER <see cref="IFanController.RestoreDefaults"/> und gibt jeden Lüfter per
/// Resume an den Loop zurück - auch bei Abbruch/Shutdown/Exception. Der Haupt-Loop bleibt zweiter Watchdog
/// (bricht diese Aktion im Fail-Safe-Tick ab). Exklusiv mit Kalibrierung und Identifikation.
/// </para>
/// </summary>
internal sealed class TachMappingCoordinator
{
    /// <summary>
    /// Mindest-Abklingzeit nach einem Lauf, bevor ein neuer starten darf - verhindert, dass wiederholte
    /// Kopplungen die anderen Lüfter dauerhaft nahe PWM 0 (weniger Kühlung) halten.
    /// </summary>
    private static readonly TimeSpan DefaultCooldown = TimeSpan.FromSeconds(3);

    private readonly ISensorBackend _sensors;
    private readonly IFanController _fans;
    private readonly ILogger _log;
    private readonly Action<string, FanControlState> _suspend;
    private readonly Action<string> _resume;
    private readonly Action<string, string> _onMatched; // (fanId, tachId) → Persistenz des Overrides
    private readonly Func<ISensorBackend, IFanController, TachometerMappingService> _mappingFactory;
    private readonly Func<double>? _failSafeTempC;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    private readonly RunGate _run;
    private volatile IpcTachMapping? _status;

    /// <param name="onMatched">Persistiert ein eindeutiges Kopplungs-Ergebnis (fanId, tachId) als RpmSource-Override.</param>
    /// <param name="mappingFactory">Erzeugt den <see cref="TachometerMappingService"/> (injizierbar für Tests, z. B. Null-Delay).</param>
    /// <param name="failSafeTempC">Liefert die aktuelle Temp-Obergrenze für den Watchdog; <c>null</c> ⇒ Vorgabe.</param>
    /// <param name="cooldown">Abklingzeit nach einem Lauf; <c>null</c> ⇒ <see cref="DefaultCooldown"/>.</param>
    /// <param name="now">Uhr (injizierbar für Tests); <c>null</c> ⇒ <see cref="DateTimeOffset.UtcNow"/>.</param>
    /// <param name="delay">Wartefunktion für den Cooldown (injizierbar für Tests); <c>null</c> ⇒ <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</param>
    // The pump channels: the measurement leaves them as they are - throttled for the whole run, a pump may stand.
    private readonly Func<IReadOnlySet<string>>? _pumps;
    // Per fan the PWM that holds it slowest (CalibrationService.QuietPwm); 0 for every fan without it.
    private readonly Func<string, byte>? _quietPwm;

    public TachMappingCoordinator(
        ISensorBackend sensors, IFanController fans, ILogger log,
        Action<string, FanControlState> suspend, Action<string> resume, Action<string, string> onMatched,
        CancellationToken hostToken,
        Func<ISensorBackend, IFanController, TachometerMappingService>? mappingFactory = null,
        Func<double>? failSafeTempC = null, TimeSpan? cooldown = null, Func<DateTimeOffset>? now = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<IReadOnlySet<string>>? pumps = null,
        Func<string, byte>? quietPwm = null)
    {
        _pumps = pumps;
        _quietPwm = quietPwm;
        _sensors = sensors;
        _fans = fans;
        _log = log;
        _suspend = suspend;
        _resume = resume;
        _onMatched = onMatched;
        _run = new RunGate(hostToken, cooldown ?? DefaultCooldown, now);
        _mappingFactory = mappingFactory ?? ((s, f) => new TachometerMappingService(s, f));
        _failSafeTempC = failSafeTempC;
        _delay = delay ?? Task.Delay;
    }

    /// <summary>Aktueller Kopplungs-Status (für den Snapshot); <c>null</c> = inaktiv/quittiert.</summary>
    public IpcTachMapping? Status => _status;

    /// <summary>Läuft gerade eine Kopplung? (für die Exklusivität mit Kalibrierung/Identifikation).</summary>
    public bool IsRunning => _run.IsRunning;

    public void Start(FanId target)
    {
        IReadOnlySet<string> pumps = ThrottledFans.Pumps(_pumps);
        List<FanId> controllable = ThrottledFans.Controllable(_fans);
        if (!controllable.Contains(target))
            return; // Ziel nicht steuerbar - der Aufrufer prüft das ebenfalls

        // The cooldown must NOT drop the request: the GUI cannot see a silent drop and waits out its 60 s
        // timeout, writing the fan off as failed and skipping its calibration too. Wait out the remainder
        // inside the run instead - read under the RunGate lock so it stays consistent with the run end.
        if (!_run.TryBegin(out CancellationToken token, out TimeSpan cooldownWait))
        {
            ReportBusy(target); // answered only while the previous run winds down (see there)
            _log.LogWarning("Tach coupling refused: one is already running ({Fan}).", target.Value);
            return;
        }

        _status = new IpcTachMapping(target.Value, TachMappingPhase.Running, Running: true);
        _log.LogInformation("Tach coupling: {Fan} → drive it, look for the responding tach{Wait}.", target.Value,
            cooldownWait > TimeSpan.Zero ? $" (after {cooldownWait.TotalSeconds:0.0}s cooldown)" : "");
        _run.Attach(RunAsync(target, ThrottledFans.Affected(controllable, target, pumps), pumps, cooldownWait, token));
    }

    /// <summary>
    /// Reports a refused start as <see cref="TachMappingFailReason.Busy"/> because a device action still runs or winds
    /// down. A coupling that still reports itself running keeps its status: the single slot belongs to that run, and the
    /// GUIs lock their actions on it, so a second start then stays unanswered. One that already reported its end
    /// (winding down, or idle) gives way - a result no GUI has read yet is lost to the others then.
    /// </summary>
    public void ReportBusy(FanId target)
    {
        if (_status is not { Running: true })
            _status = Fail(target, TachMappingFailReason.Busy);
    }

    /// <summary>Bricht eine laufende Kopplung ab - oder quittiert (löscht) einen Abschluss-Status.</summary>
    public void Cancel() => _run.Cancel(whenIdle: () => _status = null);

    /// <summary>Bricht ab und wartet auf das Ende (für den Daemon-Shutdown, vor dem finalen RestoreDefaults).</summary>
    public Task StopAsync() => _run.StopAsync();

    private async Task RunAsync(FanId target, IReadOnlyList<FanId> fans, IReadOnlySet<string> pumps, TimeSpan cooldownWait,
                                CancellationToken ct)
    {
        try
        {
            // Wait out the cooldown BEFORE throttling: no hardware has been touched yet and the control loop
            // keeps regulating. Waiting after the suspend would stretch the window with reduced cooling
            // (fail-safe). Deliberately OUTSIDE DriveAsync: everything that touches hardware sits behind an
            // unconditional finally in there - out here there is nothing to restore yet.
            if (cooldownWait > TimeSpan.Zero)
                await _delay(cooldownWait, ct).ConfigureAwait(false);

            TachMappingResult result = await DriveAsync(target, fans, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested(); // canceled after its last measurement: the comparison cannot be trusted

            // A pump marked or unmarked while it ran: the pump guard floored other writes than the run assumed.
            if (!ThrottledFans.Pumps(_pumps).SetEquals(pumps))
            {
                _status = Fail(target, TachMappingFailReason.Canceled);
                _log.LogWarning("Tach coupling discarded: {Fan} - the pump marking changed during the measurement.",
                    target.Value);
                return;
            }

            switch (result.Outcome)
            {
                case TachMappingOutcome.Matched when result.Tachometer is { } tach:
                    bool published = _run.TryPublish(() =>
                    {
                        _status = new IpcTachMapping(target.Value, TachMappingPhase.Matched, Running: false,
                            MatchedTachId: tach.Value, RiseRpm: result.RiseRpm);
                        _onMatched(target.Value, tach.Value);
                    });
                    if (!published)
                        throw new OperationCanceledException(ct);
                    _log.LogInformation("Tach coupling: {Fan} → {Tach} (+{Rise} RPM).",
                        target.Value, tach.Value, result.RiseRpm);
                    break;
                case TachMappingOutcome.NoResponse:
                    _status = new IpcTachMapping(target.Value, TachMappingPhase.NoResponse, Running: false,
                        RiseRpm: result.RiseRpm);
                    // Log the measured rises as well (like the ambiguous branch): without them there is no
                    // telling whether the fan really has no tachometer or had merely not coasted down far
                    // enough when measured (inert fan → baseline too high → rise ≈ 0).
                    _log.LogInformation(
                        "Tach coupling: {Fan} - no responding tach (no speed signal); measured: {Rises}.",
                        target.Value, DescribeContenders(result, top: 3));
                    break;
                default: // Ambiguous (Matched without a sensor cannot occur)
                    _status = new IpcTachMapping(target.Value, TachMappingPhase.Ambiguous, Running: false,
                        RiseRpm: result.RiseRpm);
                    _log.LogInformation(
                        "Tach coupling: {Fan} - ambiguous ({Contenders}){Drifting}{Unsettled}, please assign manually.",
                        target.Value, DescribeContenders(result),
                        result.Drifting is { Count: > 0 } drift
                            ? "; already rising before the drive: " + string.Join(", ", drift.Select(d => d.Value))
                            : "",
                        result.Settled ? "" : "; the speed was still rising at the last read");
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            _status = Fail(target, TachMappingFailReason.Canceled);
            _log.LogInformation("Tach coupling canceled: {Fan}.", target.Value);
        }
        catch (OverTemperatureException ex)
        {
            _status = Fail(target, TachMappingFailReason.OverTemperature, ex.TemperatureC, ex.LimitC);
            _log.LogWarning("Tach coupling aborted (over-temperature): {Fan}.", target.Value);
        }
        catch (NoTemperatureReadingException ex)
        {
            _status = Fail(target, TachMappingFailReason.NoTemperatureReading);
            _log.LogWarning("Tach coupling aborted (no watchdog): {Fan} - {Reason}", target.Value, ex.Message);
        }
        catch (FanNotControllableException ex)
        {
            // "Not controllable" is a normal state → a plain information without an exception trace.
            _status = Fail(target, TachMappingFailReason.NotControllable);
            _log.LogInformation("Tach coupling not possible: {Fan} - {Reason}", target.Value, ex.Message);
        }
        catch (ManualWritesBlockedException)
        {
            _status = Fail(target, TachMappingFailReason.Canceled);
            _log.LogInformation("Tach coupling ended by the shutdown: {Fan}.", target.Value);
        }
        catch (Exception ex)
        {
            _status = Fail(target, TachMappingFailReason.Unknown);
            _log.LogWarning(ex, "Tach coupling failed: {Fan}.", target.Value);
        }
        finally
        {
            _run.End(); // Cooldown-Fenster ab dem Lauf-Ende
        }
    }

    /// <summary>
    /// Everything that touches hardware, behind an <b>unconditional</b> finally: throttle the other fans,
    /// drive the target, then always hand every fan back to the loop on firmware auto - cancellation,
    /// over-temperature and shutdown included. Kept separate from the cooldown wait on purpose, so the
    /// restore can never end up behind a condition again.
    /// </summary>
    private async Task<TachMappingResult> DriveAsync(FanId target, IReadOnlyList<FanId> fans, CancellationToken ct)
    {
        foreach (FanId f in fans) // take every controllable fan off the tick loop BEFORE the service writes
            _suspend(f.Value, f == target ? FanControlState.Coupling : FanControlState.CouplingThrottled);

        try
        {
            var options = new TachMappingOptions
            {
                FailSafeTempC = _failSafeTempC?.Invoke() ?? CalibrationOptions.DefaultFailSafeTempC,
                QuietPwm = _quietPwm is { } quiet ? id => quiet(id.Value) : _ => 0,
            };
            // Pass the suspended set as the throttle set → throttled and suspended fans are the same set.
            return await _mappingFactory(_sensors, _fans)
                .MapAsync(target, options, ct, fans)
                .ConfigureAwait(false);
        }
        finally
        {
            _fans.RestoreDefaults();   // immediately safe: every fan back on firmware auto (over-temp above all)
            foreach (FanId f in fans)
                _resume(f.Value);      // hand back to the loop → curve/manual control applies again
        }
    }

    /// <summary>Names the strongest responding sensors for the log diagnosis (ambiguous / no signal).</summary>
    private static string DescribeContenders(TachMappingResult result, int top = 2) =>
        result.Rises is { Count: > 0 } rises
            ? string.Join(" ≈ ", rises.Take(top).Select(x => $"{x.Sensor.Value} {x.Rise:+0;-0;0} RPM"))
            : $"{result.RiseRpm:+0;-0;0} RPM";

    private static IpcTachMapping Fail(
        FanId target, TachMappingFailReason reason, double? overTempC = null, double? overLimitC = null) =>
        new(target.Value, TachMappingPhase.Failed, Running: false, FailReason: reason,
            OverTempC: overTempC, OverLimitC: overLimitC);
}
