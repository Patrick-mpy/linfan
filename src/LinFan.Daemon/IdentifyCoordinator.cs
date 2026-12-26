// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;
using Microsoft.Extensions.Logging;

namespace LinFan.Daemon;

/// <summary>
/// Koordiniert eine GUI-getriebene Lüfter-<b>Identifikation</b>: den Ziel-Lüfter kurz auf 100 % drehen
/// und ALLE anderen steuerbaren Lüfter drosseln (PWM 0), damit klar erkennbar ist, welcher physische
/// Lüfter zu einem Kanal gehört (Hochdrehen statt Stoppen - wegen des Hardware-Drehzahl-Floors lässt
/// sich nicht herunterregeln). Spiegelt das Suspend→treiben→Resume-Muster der Kalibrierung.
/// <para>
/// Fail-Safe: Anders als ein reiner Spin-up reduziert das Drosseln der <em>anderen</em> Lüfter die
/// Kühlung - treibt also in die gefährliche Richtung. Deshalb (1) läuft während des kurzen Hold ein
/// Temperatur-Watchdog (Übertemp ODER keine lesbare Temperatur → sofortiger Abbruch), (2) ist die Dauer
/// eng begrenzt, und (3) ruft der <c>finally</c>-Pfad IMMER <see cref="IFanController.RestoreDefaults"/>
/// (alle Lüfter sofort auf Hardware-Auto) und gibt jeden Lüfter per Resume an den Loop zurück - auch bei
/// Abbruch/Shutdown/Exception. Der Haupt-Loop bleibt als zweiter Watchdog aktiv (er tickt weiter, kann
/// selbst Fail-Safe auslösen und bricht diese Aktion im Fail-Safe-Tick ab).
/// </para>
/// <para>A throttled fan gets the quiet PWM its calibration found instead of 0 (CalibrationService.QuietPwm): some fans run
/// fast at a duty of 0.</para>
/// </summary>
internal sealed class IdentifyCoordinator
{
    /// <summary>Standard-Dauer des Identifikations-Pulses.</summary>
    private static readonly TimeSpan DefaultHold = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Mindest-Abklingzeit nach dem Ende eines Laufs, bevor ein neuer starten darf. Verhindert, dass
    /// aufeinanderfolgende Identifikationen die <em>anderen</em> Lüfter dauerhaft nahe PWM 0 (weniger
    /// Kühlung) halten - die Firmware regelt in der Pause wieder normal.
    /// </summary>
    private static readonly TimeSpan DefaultCooldown = TimeSpan.FromSeconds(3);

    /// <summary>Prüf-/Watchdog-Intervall während des Hold.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly ISensorBackend _sensors;
    private readonly IFanController _fans;
    private readonly ILogger _log;
    private readonly Action<string, FanControlState> _suspend;
    private readonly Action<string> _resume;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<double>? _failSafeTempC;
    private readonly TimeSpan _hold;
    // The pump channels: identification leaves them as they are - throttling one would cut the loop's flow.
    private readonly Func<IReadOnlySet<string>>? _pumps;
    // Per fan the PWM that holds it slowest (CalibrationService.QuietPwm): a fan that runs fast at 0 would spin up with
    // the target and point at the wrong fan.
    private readonly Func<string, byte>? _quietPwm;

    private readonly RunGate _run;
    private volatile IpcIdentify? _status;

    /// <param name="delay">Wartefunktion (injizierbar für Tests, z. B. Null-Delay); Standard <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</param>
    /// <param name="failSafeTempC">Liefert die aktuelle Temp-Obergrenze für den Watchdog; <c>null</c> ⇒ Vorgabe.</param>
    /// <param name="hold">Pulsdauer; <c>null</c> ⇒ <see cref="DefaultHold"/>.</param>
    /// <param name="cooldown">Abklingzeit nach einem Lauf; <c>null</c> ⇒ <see cref="DefaultCooldown"/>.</param>
    /// <param name="now">Uhr (injizierbar für Tests); <c>null</c> ⇒ <see cref="DateTimeOffset.UtcNow"/>.</param>
    public IdentifyCoordinator(
        ISensorBackend sensors, IFanController fans, ILogger log,
        Action<string, FanControlState> suspend, Action<string> resume, CancellationToken hostToken,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<double>? failSafeTempC = null, TimeSpan? hold = null,
        TimeSpan? cooldown = null, Func<DateTimeOffset>? now = null,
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
        _run = new RunGate(hostToken, cooldown ?? DefaultCooldown, now);
        _delay = delay ?? Task.Delay;
        _failSafeTempC = failSafeTempC;
        _hold = hold ?? DefaultHold;
    }

    /// <summary>Aktueller Identifikations-Status (für den Snapshot); <c>null</c> = inaktiv.</summary>
    public IpcIdentify? Status => _status;

    /// <summary>Läuft gerade eine Identifikation? (für die Exklusivität mit der Kalibrierung).</summary>
    public bool IsRunning => _run.IsRunning;

    public void Start(FanId target)
    {
        List<FanId> controllable = ThrottledFans.Controllable(_fans);
        if (!controllable.Contains(target))
            return; // Ziel nicht steuerbar - der Aufrufer prüft das ebenfalls

        // Refused while the cooldown since the last run lasts (read under the gate's lock, consistent with the end of
        // that run), so repeated calls cannot hold the other fans near PWM 0 - the firmware regulates in the pause.
        if (!_run.TryBegin(out CancellationToken token, out TimeSpan cooldownLeft, refuseDuringCooldown: true))
        {
            if (cooldownLeft > TimeSpan.Zero)
                _log.LogDebug("Identification refused: cooldown active ({Remaining:0.0}s left).", cooldownLeft.TotalSeconds);
            return; // läuft bereits ODER Cooldown noch aktiv
        }

        _status = new IpcIdentify(target.Value, Running: true);
        _log.LogInformation("Identification: {Fan} → pulse 100 %, others throttled.", target.Value);
        _run.Attach(RunAsync(target, ThrottledFans.Affected(controllable, target, ThrottledFans.Pumps(_pumps)), token));
    }

    /// <summary>Bricht eine laufende Identifikation ab (Fail-Safe-Tick, Shutdown).</summary>
    public void Cancel() => _run.Cancel();

    /// <summary>Bricht ab und wartet auf das Ende (für den Daemon-Shutdown, vor dem finalen RestoreDefaults).</summary>
    public Task StopAsync() => _run.StopAsync();

    private async Task RunAsync(FanId target, IReadOnlyList<FanId> fans, CancellationToken ct)
    {
        foreach (FanId f in fans) // alle betroffenen Lüfter dem Tick-Loop entziehen, BEVOR wir schreiben
            _suspend(f.Value, f == target ? FanControlState.Identifying : FanControlState.IdentifyThrottled);

        try
        {
            double limit = _failSafeTempC?.Invoke() ?? CalibrationOptions.DefaultFailSafeTempC;
            int blind = Guard(limit, 0); // nicht drosseln, wenn es jetzt schon zu heiß ist

            foreach (FanId f in fans)
            {
                ct.ThrowIfCancellationRequested(); // canceled meanwhile (fail-safe, a resume): no further fan goes down
                _fans.SetPwm(f, f == target ? (byte)255 : _quietPwm?.Invoke(f.Value) ?? 0); // Ziel hoch, alle anderen runter
            }

            TimeSpan remaining = _hold;
            while (remaining > TimeSpan.Zero)
            {
                ct.ThrowIfCancellationRequested();
                blind = Guard(limit, blind);
                TimeSpan slice = remaining < PollInterval ? remaining : PollInterval;
                await _delay(slice, ct).ConfigureAwait(false);
                remaining -= slice;
            }

            _status = null; // fertig - kein Status mehr, Button wieder frei
            _log.LogInformation("Identification done: {Fan}.", target.Value);
        }
        catch (OperationCanceledException)
        {
            _status = null;
        }
        catch (OverTemperatureException ex)
        {
            _status = new IpcIdentify(target.Value, Running: false, FailReason: IdentifyFailReason.OverTemperature,
                OverTempC: ex.TemperatureC, OverLimitC: ex.LimitC);
            _log.LogWarning("Identification aborted (over-temperature): {Fan}.", target.Value);
        }
        catch (NoTemperatureReadingException ex)
        {
            _status = new IpcIdentify(target.Value, Running: false, FailReason: IdentifyFailReason.NoTemperatureReading);
            _log.LogWarning("Identification aborted (no watchdog): {Fan} - {Reason}", target.Value, ex.Message);
        }
        catch (ManualWritesBlockedException)
        {
            _status = null;
            _log.LogInformation("Identification ended by the shutdown: {Fan}.", target.Value);
        }
        catch (Exception ex)
        {
            _status = new IpcIdentify(target.Value, Running: false, FailReason: IdentifyFailReason.Unknown);
            _log.LogWarning(ex, "Identification failed: {Fan}.", target.Value);
        }
        finally
        {
            _fans.RestoreDefaults();          // sofort sicher: alle Lüfter auf Hardware-Auto (v. a. bei Übertemp)
            foreach (FanId f in fans)
                _resume(f.Value);             // an den Loop zurückgeben → Kurve/Manuell greift wieder
            _run.End(); // Cooldown-Fenster ab dem Lauf-Ende
        }
    }

    /// <summary>The pulse's temperature watchdog (<see cref="TemperatureGuard"/>); returns the updated blind counter.</summary>
    private int Guard(double limitC, int blindGuards) => TemperatureGuard.Check(_sensors, limitC, blindGuards,
        "No readable temperature during the identification - aborted (no watchdog).");
}
