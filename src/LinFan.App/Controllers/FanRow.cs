// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.Controllers;

/// <summary>
/// Zeilen-Controller für einen Lüfter; Drehzahl/PWM/Modus und der RPM-Verlauf aktualisieren sich live.
/// Steuerbare Lüfter lassen sich manuell setzen (Slider) - die Befehle laufen über die per
/// <see cref="BindCommands"/> injizierten Callbacks an den Daemon (IPC). Reine Presentation-Mechanik.
/// </summary>
public partial class FanRow : ObservableObject
{
    private const int MaxHistory = 60;

    public string FanId { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MoreName), nameof(ChipTooltip), nameof(NameTooltip))]
    private string _name;

    [ObservableProperty] private string _rpm = "-";

    /// <summary>The speed without its unit, for the table's number column ("n/a" without a reading).</summary>
    [ObservableProperty] private string _rpmNumber = "-";

    /// <summary>"RPM", or empty while there is no reading.</summary>
    [ObservableProperty] private string _rpmUnit = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChipTooltip))]
    private string _pwm = "-";

    /// <summary>The current output in percent of full PWM - the power bar.</summary>
    [ObservableProperty] private double _percentNum;

    [ObservableProperty] private string _percentText = "-";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOperate), nameof(IsReadOnly))]
    private bool _canControl;

    /// <summary>Why the fan is read-only, as the daemon reported it (<c>null</c> = controllable or unknown).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadOnlyNote))]
    private FanReadOnlyReason? _readOnlyReason;

    /// <summary>The note under a read-only fan, with the reason where it is known.</summary>
    public string ReadOnlyNote => ReadOnlyReasonText.Note(Localizer.Instance["Overview.ReadOnlyNote"], ReadOnlyReason);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOverrideNote), nameof(CanMoveSlider), nameof(ChipTooltip), nameof(CanOperate),
        nameof(ManualBusyTooltip))]
    private bool _isManual;

    /// <summary>
    /// The editor marks some fan as a pump the service does not run as one yet: no fan takes manual control meanwhile,
    /// as in Settings › Fans - a manual value already set on another fan stays and can be let go.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOperate), nameof(ManualBusyTooltip))]
    private bool _pumpMarkingUnsaved;

    /// <summary>
    /// The editor marks this fan as a pump the service does not run as one yet: a manual value would reach it without the
    /// pump floor. Taking manual control is not offered meanwhile, and a manual value already set lets go.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOperate), nameof(CanMoveSlider))]
    private bool _pumpPending;

    partial void OnPumpPendingChanged(bool value)
    {
        if (value)
            LetGo();
    }

    /// <summary>The ordinary let-go of a manual override, while the service is reachable: back to the curve or hardware auto.</summary>
    public void LetGo()
    {
        if (IsManual && !IsOffline)
            IsManual = false;
    }

    [ObservableProperty] private double _sliderPercent;

    /// <summary>A calibration result exists for this fan (mirrored from the config every tick).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CalibrationState))]
    private bool _isCalibrated;

    /// <summary>True, solange für diesen Lüfter gerade eine Kalibrierung läuft - zeigt einen Lauf-Indikator und
    /// sperrt den Kalibrier-Button (der Gesamtfortschritt erscheint im Kalibrier-Banner über den Tabs).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCalibrate), nameof(CalibrationState), nameof(CanOperate), nameof(CanMoveSlider),
        nameof(ManualBusyTooltip), nameof(ManualPowerTooltip))]
    private bool _isCalibrating;

    /// <summary>
    /// The daemon reports the fan as calibrated, identified or coupled, or throttled for one of those (its control state):
    /// a manual value would do nothing until that ends.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOperate), nameof(CanMoveSlider), nameof(ManualBusyTooltip), nameof(ManualPowerTooltip))]
    private bool _isDrivenByDeviceAction;

    private bool DeviceActionDrives => IsCalibrating || IsDrivenByDeviceAction;

    /// <summary>
    /// Why the switch stays as it is while a device action drives the fan, or why it cannot be switched on while a pump
    /// marking is unsaved; none otherwise.
    /// </summary>
    public string? ManualBusyTooltip =>
        DeviceActionDrives ? Localizer.Instance["MainWindow.ManualBusyTooltip"]
        : PumpMarkingUnsaved && !IsManual ? Localizer.Instance["FanSections.BlockedPumpUnsaved"]
        : null;

    /// <summary>The slider's tooltip: what it does, or why it is locked while a device action drives the fan.</summary>
    public string ManualPowerTooltip =>
        Localizer.Instance[DeviceActionDrives ? "MainWindow.ManualBusyTooltip" : "MainWindow.ManualPowerTooltip"];

    /// <summary>
    /// Offline the row shows the last state it knew, frozen: nothing can be sent, so the switch, the slider and
    /// "Back to curve" are locked.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOperate), nameof(CanMoveSlider))]
    private bool _isOffline;

    /// <summary>The fan is marked as a water pump (mirrored from the config every tick) - the table shows a badge.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SliderMinimum), nameof(CalibrateTooltip))]
    private bool _isPump;

    /// <summary>
    /// Lowest manual value the slider offers: a pump's floor exactly (its PWM, not the rounded percent) - the daemon never
    /// writes a pump lower, so a lower slider would show a value the pump does not get.
    /// </summary>
    public double SliderMinimum => IsPump ? PumpProtection.MinPwm * 100.0 / 255 : 0;

    /// <summary>
    /// The daemon holds this pump at full speed after it stood still, until the user acknowledges it: its curve does not
    /// drive it meanwhile, which its chip in the control loop says.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChipTooltip))]
    private bool _pumpHeld;

    /// <summary>The row's controls (the "…" button) are open.</summary>
    [ObservableProperty] private bool _isExpanded;

    /// <summary>Who controls the fan right now (see <see cref="FanControlResolver"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ControlLabel), nameof(ControlTooltip), nameof(ControlOpensCurve), nameof(ControlName),
        nameof(ControlIsMuted), nameof(ControlIsAccent), nameof(ControlIsWarning), nameof(ControlIsDanger))]
    private FanControl _control = new(null, "", "", ControlTone.Muted);

    /// <summary>The curve a manual override overrides (assigned and switched on), or <c>null</c>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOverrideNote), nameof(OverrideNote))]
    private string? _overriddenCurveName;

    // Calibrate waits for the service, for any calibration, identification or tach coupling to end and for a pump the
    // editor marked to reach the service, and needs a speed sensor to measure with - the same rules as in Settings › Fans
    // (DeviceActionBlock.CalibrateReason). The reason is the tooltip.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCalibrate), nameof(CalibrateTooltip))]
    private string _calibrateBlockedReason = "";

    /// <summary>Where the fan's position sorts (see <see cref="FanLocationOption.Rank"/>) - the table's order.</summary>
    public int LocationRank { get; private set; } = FanLocationOption.Rank(FanLocation.Unspecified);

    public bool CanCalibrate => !IsCalibrating && CalibrateBlockedReason.Length == 0;

    public string CalibrateTooltip => CalibrateBlockedReason.Length > 0
        ? CalibrateBlockedReason
        : Localizer.Instance[IsPump ? "MainWindow.CalibrateTooltipPump" : "MainWindow.CalibrateTooltip"];

    /// <summary>The daemon runs dry: it writes no fan, a manual value included.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOperate), nameof(CanMoveSlider))]
    private bool _isDryRun;

    /// <summary>
    /// Switch and slider are usable: a controllable fan while the daemon is reachable and writes - and, while a pump
    /// marking is unsaved or a device action drives the fan, only to let go (as in Settings › Fans).
    /// </summary>
    public bool CanOperate => CanControl && !IsOffline && !IsDryRun
                              && (IsManual || !PumpPending && !PumpMarkingUnsaved && !DeviceActionDrives);

    /// <summary>A device action drives the fan meanwhile: a value set now would do nothing until it ends.</summary>
    public bool CanMoveSlider => CanOperate && IsManual && !PumpPending && !DeviceActionDrives;

    public bool IsReadOnly => !CanControl;

    public string ControlLabel => Control.Label;
    public string ControlTooltip => Control.Tooltip;

    /// <summary>Accessible name of the "Controlled by" entry.</summary>
    public string ControlName => Localizer.Instance.Format("Overview.ControlName", Control.Label);
    public bool ControlOpensCurve => Control.OpensCurve;
    public bool ControlIsMuted => Control.Tone == ControlTone.Muted;
    public bool ControlIsAccent => Control.Tone == ControlTone.Accent;
    public bool ControlIsWarning => Control.Tone == ControlTone.Warning;
    public bool ControlIsDanger => Control.Tone == ControlTone.Danger;

    public bool ShowOverrideNote => IsManual && OverriddenCurveName is not null;

    public string OverrideNote => OverriddenCurveName is { } curve
        ? Localizer.Instance.Format("Overview.OverrideNote", curve)
        : "";

    /// <summary>State line next to "Calibrate": running, calibrated with its start-up point, or not yet.</summary>
    public string CalibrationState => IsCalibrating
        ? Localizer.Instance["MainWindow.CalibrationRunning"]
        : _calibration is { } cal
            ? !CalibrationBadge.HasSafeStart(cal.StartPwm)
                ? Localizer.Instance["Overview.CalibratedNoSafeStart"]
                : Localizer.Instance.Format("Overview.CalibratedStartAt", PwmScale.ToPercent(cal.StartPwm))
            : Localizer.Instance["Overview.NotCalibrated"];

    /// <summary>Tooltip of the calibration line: the start-up point in % (or that none was found).</summary>
    public string CalibrationBadgeHint => _calibration is { } cal ? CalibrationBadge.Hint(cal.StartPwm) : "";

    /// <summary>The position in the UI language; empty without one.</summary>
    public string Location => FanLocationOption.DisplayFor(_placement);

    /// <summary>Tooltip of the name in the fan table: the whole name (a long one is trimmed there) and the hardware id.</summary>
    public string NameTooltip => $"{Name} · {FanId}";

    /// <summary>
    /// Tooltip of the fan's chip in a control loop: name, PWM and whether the curve does not drive it - a pump held after a
    /// standstill (which beats a manual value too), or a manual value that overrides the curve.
    /// </summary>
    public string ChipTooltip =>
        PumpHeld ? $"{Name} · {Pwm} · {Localizer.Instance["Overview.ChipPumpLatched"]}"
        : IsManual ? $"{Name} · {Pwm} · {Localizer.Instance["Overview.ManualOverridden"]}"
        : $"{Name} · {Pwm}";

    /// <summary>Accessible name of the "…" button.</summary>
    public string MoreName => Localizer.Instance.Format("Overview.MoreName", Name);

    /// <summary>Rollender Drehzahl-Verlauf für die Sparkline.</summary>
    public ObservableCollection<double> RpmHistory { get; } = new();

    private readonly ManualPwmPump _pump;
    private Func<string, Task>? _sendAuto;
    private Func<string, Task>? _sendCalibrate;
    private Action<string>? _openCurve;
    private bool _applyingSnapshot; // unterdrückt das Command-Senden, wenn ein Snapshot den Wert setzt
    private bool _confirmedManual;  // the mode the daemon reported last
    private FanCalibration? _calibration; // kept as data, so its texts follow a language switch
    private FanLocation _placement = FanLocation.Unspecified;

    /// <summary>Mindestabstand zwischen zwei Manual-Sends während eines Zugs. Test-Naht: in Tests auf <c>Zero</c>.</summary>
    internal TimeSpan ManualThrottle { get => _pump.Throttle; set => _pump.Throttle = value; }

    /// <summary>Läuft, solange die Manual-Pumpe noch sendet - Test-Naht zum deterministischen Abwarten.</summary>
    internal Task ManualPumpCompletion => _pump.Completion;

    // Optimistisches Umschalten: nach einem Nutzer-Toggle hält die UI den gewählten Modus, bis ein
    // Snapshot ihn bestätigt. Sonst spränge der Schalter zurück, sobald ein noch unterwegs befindlicher
    // Snapshot die alte ManualOverride-Bestätigung trägt. Bleibt die Bestätigung aus (Befehl abgelehnt,
    // z. B. Hardware-Fehler), wird nach MaxPendingStaleTicks die Snapshot-Wahrheit akzeptiert - der
    // Fehlschlag wird sichtbar statt versteckt.
    private bool? _pendingManual;
    private int _pendingStaleTicks;
    private const int MaxPendingStaleTicks = 3;

    public FanRow(string fanId, string name)
    {
        FanId = fanId;
        _name = name;
        _pump = new ManualPwmPump(fanId);
    }

    /// <summary>Verdrahtet die IPC-Steuerbefehle (vom Controller gesetzt). Ohne Bindung bleibt der Lüfter read-only.</summary>
    /// <param name="openCurve">Opens a curve in the editor - the "Controlled by" chip.</param>
    public void BindCommands(
        Func<string, byte, Task>? sendManual, Func<string, Task>? sendAuto, Func<string, Task>? sendCalibrate,
        Action<string>? openCurve = null)
    {
        _pump.Send = sendManual;
        _sendAuto = sendAuto;
        _sendCalibrate = sendCalibrate;
        _openCurve = openCurve;
    }

    [RelayCommand]
    private Task Calibrate() => CanCalibrate ? _sendCalibrate?.Invoke(FanId) ?? Task.CompletedTask : Task.CompletedTask;

    [RelayCommand]
    private void ToggleExpanded() => IsExpanded = !IsExpanded;

    /// <summary>Ends the manual override: the curve (or hardware auto without one) takes over again.</summary>
    [RelayCommand(CanExecute = nameof(CanBackToCurve))]
    private void BackToCurve() => IsManual = false;

    private bool CanBackToCurve() => !IsOffline;

    [RelayCommand]
    private void OpenControlCurve()
    {
        if (Control.CurveId is { } curveId)
            _openCurve?.Invoke(curveId);
    }

    /// <param name="fresh">
    /// The reading comes from a new daemon snapshot - the GUI applies the last one every second, also while the daemon
    /// ticks slower, and only a new one may count against a pending switch.
    /// </param>
    /// <param name="connection">The connection the reading came over (<see cref="MonitorSnapshot.Connection"/>).</param>
    public void Update(FanReading f, bool fresh = true, int connection = 0)
    {
        Name = f.Name; // Custom-Name kann sich nach dem Speichern ändern → live übernehmen
        bool hasRpm = f.Rpm is { } r && !double.IsNaN(r);
        Rpm = hasRpm ? $"{f.Rpm:0} RPM" : "n/a";
        RpmNumber = hasRpm ? $"{f.Rpm:0}" : "n/a";
        RpmUnit = hasRpm ? "RPM" : "";
        int percent = PwmScale.ToPercent(f.Pwm);
        Pwm = $"pwm {f.Pwm} · {percent}%";
        PercentNum = percent;
        PercentText = $"{percent} %";
        CanControl = f.CanControl;
        ReadOnlyReason = f.ReadOnlyReason;
        IsDrivenByDeviceAction = f.ControlState is FanControlState.Calibrating or FanControlState.Identifying
            or FanControlState.IdentifyThrottled or FanControlState.Coupling or FanControlState.CouplingThrottled;

        bool applyMode = true;
        if (_pendingManual is { } expected)
        {
            if (f.ManualOverride == expected)
            {
                _pendingManual = null; // Daemon hat den Umschaltbefehl bestätigt
                _pendingStaleTicks = 0;
            }
            else if (!fresh || ++_pendingStaleTicks <= MaxPendingStaleTicks)
            {
                applyMode = false; // veralteter Snapshot - optimistischen Modus halten, nicht zurückspringen
            }
            else
            {
                _pendingManual = null; // Bestätigung blieb aus → Realität akzeptieren statt sie zu verstecken
                _pendingStaleTicks = 0;
            }
        }

        _confirmedManual = f.ManualOverride;
        _applyingSnapshot = true;
        if (applyMode)
        {
            // Switched to manual from elsewhere (settings, another window): the slider starts at the PWM being held
            // instead of at a stale value - the next drag would otherwise jump the fan there.
            bool becameManual = f.ManualOverride && !IsManual;
            IsManual = f.ManualOverride;
            if (!f.ManualOverride || becameManual)
                SliderPercent = f.Pwm * 100.0 / 255; // im Auto-Modus folgt der Slider dem Live-Wert (nur Anzeige)
        }
        // A value lost with its connection: the slider shows what the daemon holds. Not while the fail-safe or a device
        // action drives the fan - its PWM is not the manual value then.
        if (fresh && _pump.MayHaveLostValue(connection) && IsManual && f.ManualOverride
            && f.ControlState is FanControlState.Manual)
        {
            SliderPercent = f.Pwm * 100.0 / 255;
            _pump.Stop();
        }
        _applyingSnapshot = false;

        if (hasRpm)
        {
            RpmHistory.Add(f.Rpm!.Value);
            while (RpmHistory.Count > MaxHistory)
                RpmHistory.RemoveAt(0);
        }
    }

    /// <summary>Mirrors the saved calibration result (null = not calibrated).</summary>
    public void SetCalibration(FanCalibration? calibration)
    {
        bool changed = !Equals(_calibration, calibration);
        _calibration = calibration;
        IsCalibrated = calibration is not null;
        if (changed)
        {
            OnPropertyChanged(nameof(CalibrationState));
            OnPropertyChanged(nameof(CalibrationBadgeHint));
        }
    }

    /// <summary>Takes the position from the config (display and the table's order).</summary>
    public void SetPlacement(FanLocation location)
    {
        if (_placement == location)
            return;
        _placement = location;
        LocationRank = FanLocationOption.Rank(location);
        OnPropertyChanged(nameof(Location));
    }

    /// <summary>Re-reads the texts built from the UI language (called every tick, so a language switch reaches them).</summary>
    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(OverrideNote));
        OnPropertyChanged(nameof(MoreName));
        OnPropertyChanged(nameof(CalibrateTooltip));
        OnPropertyChanged(nameof(ManualBusyTooltip));
        OnPropertyChanged(nameof(ManualPowerTooltip));
        OnPropertyChanged(nameof(ChipTooltip));
        OnPropertyChanged(nameof(CalibrationState));
        OnPropertyChanged(nameof(CalibrationBadgeHint));
        OnPropertyChanged(nameof(Location));
        OnPropertyChanged(nameof(ControlName));
        OnPropertyChanged(nameof(ReadOnlyNote));
    }

    partial void OnIsManualChanged(bool value)
    {
        if (_applyingSnapshot || IsOffline)
            return;
        _pendingManual = value; // erwarteter Zustand, bis ein Snapshot ihn bestätigt
        _pendingStaleTicks = 0;
        if (value)
            _pump.Set(PwmScale.ToPwm(SliderPercent));
        else
        {
            _pump.Stop();
            _ = _sendAuto?.Invoke(FanId);
        }
    }

    partial void OnSliderPercentChanged(double value)
    {
        if (_applyingSnapshot || IsOffline || !IsManual)
            return;
        _pump.Set(PwmScale.ToPwm(value)); // nur den Zielwert merken - die Pumpe sendet gedrosselt
    }

    partial void OnIsOfflineChanged(bool value)
    {
        if (value)
        {
            // A toggle or drag that was still on its way can no longer arrive: drop it and show the mode the daemon
            // confirmed last instead of an optimistic one.
            _pendingManual = null;
            _pendingStaleTicks = 0;
            _pump.Stop();
            _applyingSnapshot = true;
            IsManual = _confirmedManual;
            _applyingSnapshot = false;
        }
        BackToCurveCommand.NotifyCanExecuteChanged();
    }
}
