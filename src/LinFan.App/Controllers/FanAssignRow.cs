// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;

namespace LinFan.App.Controllers;

/// <summary>
/// Zuordnung einer Kurve zu einem Lüfter (oder keine), plus Einbau-Position und Gruppe.
/// PWM-Grenzen/Kalibrierung bleiben über <c>_base</c> erhalten. Steuerbare Lüfter lassen sich von hier
/// aus kalibrieren (der Befehl läuft über den injizierten Callback an den Daemon).
/// </summary>
public partial class FanAssignRow : ObservableObject
{
    private readonly FanConfig _base;
    private readonly Func<string, Task>? _sendCalibrate;
    private readonly Func<string, Task>? _sendIdentify;
    private readonly Func<string, Task>? _sendTachMapping;   // StartTachMapping(fanId)
    private readonly Func<Task>? _cancelTachMapping;         // CancelTachMapping()
    private readonly Func<string, string?, Task>? _sendSetTach; // SetFanTachometer(fanId, sensorId|null)
    private readonly Func<Task>? _cancelCalibration;            // CancelCalibration()
    private readonly TimeSpan _calibrationHold;
    private readonly DelayedAction _hold = new(); // hält die finale Done/Error-Meldung; abgebrochen bei neuem Lauf
    // Eigenes Halten für die Identify-Meldung - unabhängig vom Kalibrier-Halten (kein gegenseitiges Überschreiben).
    private readonly DelayedAction _identifyHold = new();
    // Eigenes Halten für die Kopplungs-Meldung - unabhängig von Kalibrier-/Identify-Halten.
    private readonly DelayedAction _tachHold = new();
    // Zuletzt vom Daemon gespiegelte Tacho-Zuordnung; verhindert, dass ein Snapshot mit unverändertem
    // Wert eine gerade getätigte (noch nicht bestätigte) Nutzer-Auswahl in der Tacho-Auswahl zurücksetzt.
    private string? _lastDaemonRpmSource;
    private bool _applyingRpmSource; // true, während die Tacho-Auswahl programmatisch aus dem Snapshot gesetzt wird
    private string? _rpmSourceOwnName; // the config's own name for _lastDaemonRpmSource (shown while it is not detected)
    // New daemon ticks a speed sensor picked here may take to show up as the daemon's value - see RevertRefusedTachPick.
    private const int TachPickGraceTicks = 5;
    private int _tachPickTicks;
    // Zuletzt vom Daemon gemeldeter Anlaufpunkt (MinPwm) - gleiches Muster wie _lastDaemonRpmSource: nur eine
    // echte Änderung dort (Kalibrier-Ergebnis) zieht den Wert nach, ein unveränderter Snapshot lässt eine
    // gerade getippte, noch nicht gespeicherte Eingabe in Ruhe.
    private int _lastDaemonMinPwm;
    // Whether the last live reading had a speed at all (null = no tach signal) - for the tach status.
    private bool _hasRpm = true;

    public string FanId => _base.FanId;

    /// <summary>Hardware-Name (read-only, als Hinweis neben dem editierbaren Namen).</summary>
    public string HardwareName => _base.FanId;

    /// <summary>
    /// „Lüfter N" (<see cref="DefaultFanNames"/>) - the placeholder of an empty name field and what saving writes for it,
    /// as in the setup assistant. Set by the controller, which knows the other fans' names.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName), nameof(SelectName), nameof(ControlName), nameof(StopAtZeroName))]
    private string _defaultName = "";

    /// <summary>The limit the daemon checks a name against (<see cref="ConfigLimits.MaxTextLength"/>).</summary>
    public int MaxNameLength => ConfigLimits.MaxTextLength;

    /// <summary>Ob der Lüfter steuerbar ist (nur dann ist Kalibrierung möglich). Laufzeit-Info aus dem Snapshot.</summary>
    public bool CanControl { get; }

    private readonly FanReadOnlyReason? _readOnlyReason;

    /// <summary>The note under a read-only fan, with the reason the daemon reported where it is known.</summary>
    public string ReadOnlyNote => ReadOnlyReasonText.Note(Localizer.Instance["FanAssignRow.ReadOnlyNote"], _readOnlyReason);

    /// <summary>Temporäre Manuell-Steuerung (Slider in der Erweitert-Sektion) - erleichtert die Zuordnung;
    /// beim Einklappen der Sektion automatisch zurück auf Kurve/Hardware-Auto.</summary>
    public ManualControl Manual { get; }

    /// <summary>Verfügbare Kurven (gemeinsame Liste des Controllers) für den ComboBox.</summary>
    public ObservableCollection<CurveEditRow> AvailableCurves { get; }

    /// <summary>The speed sensors to choose from (list shared by the controller; the automatic entry first).</summary>
    public ObservableCollection<TachSensorOption> AvailableTachSensors { get; }

    /// <summary>Auswählbare Einbau-Positionen.</summary>
    public IReadOnlyList<FanLocationOption> Locations => FanLocationOption.All;

    /// <summary>Gruppenschlüssel für die Auto-Gruppierung in der Kurven-Zuordnung (Position › „Ungruppiert") - wie in der Übersicht.</summary>
    public string GroupKey => Location.Value != FanLocation.Unspecified
        ? FanLocationOption.GroupNameFor(Location.Value)
        : GroupLabels.Ungrouped;

    /// <summary>
    /// The name to show: the own one, else what an empty field is saved as, else the raw id. <see cref="Name"/> stays empty
    /// while the fan has no own name (<see cref="DefaultName"/> is the field's placeholder) - a list bound to it directly
    /// would show an empty line.
    /// </summary>
    public string DisplayName =>
        !string.IsNullOrWhiteSpace(Name) ? Name
        : !string.IsNullOrWhiteSpace(DefaultName) ? DefaultName
        : HardwareName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName), nameof(SelectName), nameof(ControlName), nameof(StopAtZeroName))]
    private string _name;

    [ObservableProperty] private CurveEditRow? _selected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LocationLabel), nameof(PositionChipName))]
    private FanLocationOption _location;

    /// <summary>
    /// The inverse of <see cref="FanConfig.Hidden"/>. For a controllable fan it says whether LinFan controls it - off, its
    /// curve skips it and hardware auto runs it (hardware auto); for a read-only fan whether it is shown outside the
    /// settings' fan list.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnmanaged), nameof(IsControlled), nameof(InAirflow), nameof(HasAdvanced),
        nameof(HasStateChip), nameof(StateChipText), nameof(ControlTooltip), nameof(FindingsInRow), nameof(FindingsInAdvanced))]
    private bool _visible;

    /// <summary>
    /// A controllable fan LinFan leaves to hardware auto (<see cref="Visible"/> off) - never a pump, as
    /// <see cref="FanControlScope.IsLeftAlone"/> decides for the daemon.
    /// </summary>
    public bool IsUnmanaged => CanControl && !Visible && !IsPump;

    /// <summary>A curve drives the fan: it is controllable and LinFan controls it.</summary>
    public bool IsControlled => CanControl && !IsUnmanaged;

    /// <summary>
    /// The fan moves air the airflow page counts: every shown fan, and a controllable one on hardware auto. A hidden
    /// read-only fan (typically a dead interface) stays out, and so does an output marked as not connected.
    /// </summary>
    public bool InAirflow => (Visible || CanControl) && !AirflowTuneService.IsNotConnected(Location.Value);

    /// <summary>
    /// The fan read a speed above 0 since its position last changed - latched, so a fan near its stop threshold does not
    /// make the notice come and go.
    /// </summary>
    [ObservableProperty] private bool _hasTurned;

    /// <summary>A fan turns on an output marked as not connected: the airflow page says so instead of changing the position.</summary>
    public bool TurnsOnEmptyMark => HasTurned && AirflowTuneService.IsNotConnected(Location.Value);

    partial void OnLocationChanged(FanLocationOption value) => HasTurned = false;

    /// <summary>
    /// The fan read a speed above 0 since the row exists - it is plugged in, so its position menu leaves out „Nicht
    /// angeschlossen". Unlike <see cref="HasTurned"/> a position change keeps it, and a fan parked at 0 (calibration,
    /// silent stop) does not make the choice come and go.
    /// </summary>
    [ObservableProperty] private bool _speedSeen;

    /// <summary>„Erweitert" is offered: power range, manual control and calibration belong to a fan LinFan runs.</summary>
    public bool HasAdvanced => !IsUnmanaged;

    /// <summary>The row says why it sits in „Nicht gesteuert": „Hardware-Auto" or „ausgeblendet".</summary>
    public bool HasStateChip => !Visible;

    public string StateChipText => Localizer.Instance[CanControl ? "FanSections.ChipHardwareAuto" : "FanSections.ChipHidden"];

    /// <summary>
    /// The „Von LinFan steuern" switch can change - not for a pump, which LinFan always controls, and not while this fan
    /// is calibrated, identified or coupled: switching it off would fold „Erweitert" away, and with it the progress and
    /// the cancel button.
    /// </summary>
    public bool CanToggleControl => !IsPump && !OwnDeviceActionRuns;

    /// <summary>What the switch does - or why it stays as it is.</summary>
    public string ControlTooltip => Localizer.Instance[
        IsPump ? "FanSections.ControlPumpTooltip"
        : OwnDeviceActionRuns ? "FanSections.BlockedBusy"
        : Visible ? "FanSections.ControlOnTooltip"
        : "FanSections.ControlOffTooltip"];

    private bool OwnDeviceActionRuns => IsCalibrating || IsIdentifying || IsTachMapping;

    /// <summary>Accessible name of the switch („Von LinFan steuern: Front oben").</summary>
    public string ControlName => Localizer.Instance.Format("FanSections.ControlName", DisplayName);

    /// <summary>The position as the row's chip shows it: the full name, or „nicht gesetzt".</summary>
    public string LocationLabel => Location.Value == FanLocation.Unspecified
        ? Localizer.Instance["FanSections.PositionNotSet"]
        : Location.Display;

    /// <summary>
    /// Ticked in the settings list for a bulk action. View state only: never part of <see cref="ToConfig"/>, the
    /// history or the unsaved-changes check.
    /// </summary>
    [ObservableProperty] private bool _isSelected;

    /// <summary>The row is part of a running drag (shown dimmed). View state only, like <see cref="IsSelected"/>.</summary>
    [ObservableProperty] private bool _isDragged;

    /// <summary>The entries of the row's „Position ▾" menu - built by the controller, which records the pick as an edit.</summary>
    [ObservableProperty] private IReadOnlyList<MenuChoice> _positionMenu = Array.Empty<MenuChoice>();

    /// <summary>
    /// The service is offline, runs dry, or runs a calibration, identification or tach coupling (of any fan) - it would
    /// refuse another one without a word, so calibrate, identify, couple and manual control must not pretend they work.
    /// Fed by the controller through <see cref="BlockDeviceActions"/> (see <see cref="DeviceActionBlock"/>).
    /// </summary>
    public bool DeviceActionsBlocked => _deviceActionsBlockedReason.Length > 0;

    private string _deviceActionsBlockedReason = "";

    /// <summary>Tooltip of the calibrate button: what it does - or, while it is locked, why.</summary>
    public string CalibrateTooltip =>
        DeviceActionsBlocked ? _deviceActionsBlockedReason
        : _lacksSpeedSensor ? Localizer.Instance["FanSections.BlockedNoTach"]
        : Localizer.Instance[IsPump ? "MainWindow.CalibrateTooltipPump" : "MainWindow.CalibrateTooltip"];

    // No speed sensor to measure with (DeviceActionBlock.LacksSpeedSensor): locks calibrate only - identify works, and
    // coupling is how the fan gets one.
    private bool _lacksSpeedSensor;

    /// <summary>No speed sensor to measure with: a calibration of this fan is refused (see <see cref="DeviceActionBlock.LacksSpeedSensor"/>).</summary>
    internal bool LacksSpeedSensor => _lacksSpeedSensor;

    /// <summary>Tooltip of the identify chip: what it does - or, while it is locked, why.</summary>
    public string IdentifyTooltip => DeviceActionsBlocked ? _deviceActionsBlockedReason : Localizer.Instance["MainWindow.IdentifyTooltip"];

    /// <summary>Tooltip of the couple button: what it does - or, while it is locked, why.</summary>
    public string CoupleSensorTooltip => DeviceActionsBlocked ? _deviceActionsBlockedReason
        : Localizer.Instance[IsPump ? "MainWindow.CoupleSensorTooltipPump" : "MainWindow.CoupleSensorTooltip"];

    /// <summary>Accessible name of the row's selection check („Front oben auswählen").</summary>
    public string SelectName => Localizer.Instance.Format("FanSections.SelectFan", DisplayName);

    /// <summary>Accessible name of the position chip, which shows the value only as text inside („Position: Netzteil").</summary>
    public string PositionChipName => Localizer.Instance.Format("FanSections.PositionChipName", LocationLabel);

    // Wahrheit bleibt der rohe PWM-Wert (0-255, so wird gespeichert); MinPercent/MaxPercent sind nur die
    // Anzeige in Prozent (konsistent mit dem Übersicht-Slider & der Kalibrierung). Beide Felder benachrichtigen die
    // jeweilige Prozent-Property, damit das nachgezogene Min/Max in der UI sofort mitläuft.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MinPercent), nameof(MinPwmText), nameof(BelowStart), nameof(HasStartHint), nameof(MaxFloorPercent))]
    private int _minPwm;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaxPercent), nameof(MaxPwmText))]
    private int _maxPwm;

    /// <summary>
    /// The channel drives a water pump (<see cref="FanConfig.IsPump"/>): the daemon never writes it below 30 % and never
    /// hands it to firmware auto, so Min is held at that floor here as well - the GUI shows what the daemon uses.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MinFloorPercent), nameof(CanToggleControl), nameof(ControlTooltip))]
    [NotifyPropertyChangedFor(nameof(IsUnmanaged), nameof(IsControlled), nameof(HasAdvanced))]
    [NotifyPropertyChangedFor(nameof(PumpMarkingUnsaved), nameof(DeviceIndex), nameof(DeviceDesc), nameof(PowerRangeDesc))]
    [NotifyPropertyChangedFor(nameof(ManualHint), nameof(ManualTooltip), nameof(MinTooltip), nameof(CalibrationDesc))]
    [NotifyPropertyChangedFor(nameof(FindingsInRow), nameof(FindingsInAdvanced))]
    [NotifyPropertyChangedFor(nameof(MaxTooltip), nameof(CalibrateTooltip), nameof(CoupleSensorTooltip))]
    private bool _isPump;

    /// <summary>What the channel drives, as the "Connected" choice binds it: 0 = fan, 1 = water pump (<see cref="IsPump"/>).</summary>
    public int DeviceIndex
    {
        get => IsPump ? 1 : 0;
        set
        {
            // Only a real pick counts: a list that loses its selection (-1) must not un-mark a pump.
            if (value is 0 or 1)
                IsPump = value == 1;
        }
    }

    /// <summary>The "Connected" block's line: what a pump marking does, or what it would do.</summary>
    public string DeviceDesc => Localizer.Instance[IsPump ? "FanAssignRow.DevicePumpDesc" : "FanAssignRow.DeviceFanDesc"];

    /// <summary>The power range's line; a pump's names its 30 % floor.</summary>
    public string PowerRangeDesc => Localizer.Instance[IsPump ? "FanAssignRow.PowerRangePumpDesc" : "FanAssignRow.PowerRangeDesc"];

    /// <summary>Tooltip of Min: a fan's floor is its start point, a pump's at least 30 %.</summary>
    public string MinTooltip => Localizer.Instance[IsPump ? "MainWindow.MinPumpTooltip" : "MainWindow.MinTooltip"];

    /// <summary>Tooltip of the Max field: what it caps - a pump's own words.</summary>
    public string MaxTooltip => Localizer.Instance[IsPump ? "MainWindow.MaxPumpTooltip" : "MainWindow.MaxTooltip"];

    /// <summary>The "Calibration &amp; tach" block's line, about the pump where it is one.</summary>
    public string CalibrationDesc => Localizer.Instance[IsPump ? "FanAssignRow.CalibrationPumpDesc" : "FanAssignRow.CalibrationDesc"];

    // The marking the service reported last (its config); the draft's IsPump may differ until a save comes back.
    private bool _daemonIsPump;

    /// <summary>
    /// Marked as a pump here, but the service does not run it as one yet (not saved, or not taken over): it does not
    /// protect it, so device actions and manual control are held back meanwhile. Un-marking locks nothing - until the save
    /// arrives the service still protects the fan.
    /// </summary>
    public bool PumpMarkingUnsaved => IsPump && !_daemonIsPump;

    /// <summary>
    /// Takes the marking the service reported (<see cref="FanConfig.IsPump"/> of its config). A row whose switch the user
    /// left alone follows a change made elsewhere (the file edited, a reload, another GUI) - otherwise the next save would
    /// send the old value back and un-mark the pump. Returns whether the row took it over, so the controller can rebase.
    /// </summary>
    internal bool ApplyDaemonIsPump(bool isPump)
    {
        if (isPump == _daemonIsPump)
            return false;
        bool untouched = IsPump == _daemonIsPump;
        _daemonIsPump = isPump;
        RefreshStop(); // a pump at the service never stops, whatever the draft says
        if (!untouched)
        {
            // The echo of the user's own marking, or an edit that still waits to be saved.
            OnPropertyChanged(nameof(PumpMarkingUnsaved));
            return false;
        }
        // Follows in one step (the setter raises PumpMarkingUnsaved): never a moment where the row looks unsaved.
        IsPump = isPump;
        _minBeforePump = null; // the service's marking is no switch of the user's to take back
        return true;
    }

    /// <summary>The lowest Min the stepper and the slider's lower thumb offer: 30 % for a pump, else 0.</summary>
    public int MinFloorPercent => IsPump ? PwmScale.ToPercent(PumpProtection.MinPwm) : 0;

    // The Min the switch raised to the floor, given back when it is switched off again - null when marking did not raise
    // it, the row was loaded as a pump, or Min changed while marked (the user's value then stays).
    private int? _minBeforePump;

    // Why the water-pump switch is locked as the editor sees it (offline, a device action on any fan); empty when not.
    private string _pumpSwitchBlockedReason = "";

    /// <summary>
    /// The water-pump switch can change: not while the service is offline, nor while a calibration, identification or
    /// coupling runs - the daemon cancels those when the pump set changes under them. A dry run does not lock it: the
    /// marking is a setting, no device action.
    /// </summary>
    public bool CanTogglePump => _pumpSwitchBlockedReason.Length == 0 && !OwnDeviceActionRuns;

    /// <summary>Why the water-pump switch is locked (its tooltip); <c>null</c> while it is not.</summary>
    public string? PumpSwitchTooltip =>
        _pumpSwitchBlockedReason.Length > 0 ? _pumpSwitchBlockedReason
        : OwnDeviceActionRuns ? Localizer.Instance["FanSections.BlockedBusy"]
        : null;

    /// <summary>Locks the water-pump switch with <paramref name="reason"/> as its tooltip, or unlocks it (empty).</summary>
    internal void BlockPumpSwitch(string reason)
    {
        if (reason == _pumpSwitchBlockedReason)
            return;
        _pumpSwitchBlockedReason = reason;
        OnPropertyChanged(nameof(CanTogglePump));
        OnPropertyChanged(nameof(PumpSwitchTooltip));
    }

    /// <summary>
    /// A pump nothing watches: no own coupling and no calibration that measured with a sensor. The backend's pairing does
    /// not count (see <see cref="PumpProtection.WatchedSensor"/>) - the daemon then only holds the floor.
    /// </summary>
    public bool PumpUnwatched =>
        CanControl && IsPump && !HasOwnTach && !TachMissing && string.IsNullOrWhiteSpace(_calibration?.Tachometer);

    /// <summary>
    /// The hardware's paired speed sensor can be pinned as the pump's own: it is paired, this list offers it and no other
    /// fan holds it explicitly. The user sees the live speed on the button and confirms with the click.
    /// </summary>
    public bool CanPinPumpTach =>
        PumpUnwatched && AutoTachId is { } id && AvailableTachSensors.Any(o => o.Id == id)
        && (TachOwner?.Invoke(this, id) ?? "").Length == 0;

    /// <summary>„Pin „Fan 1" (1200 RPM) as speed sensor" - the paired sensor and the speed the user is about to confirm.</summary>
    public string PumpPinLabel => AutoTachId is { } id
        ? Localizer.Instance.Format("FanAssignRow.PumpPinTach", AvailableTachSensors.FirstOrDefault(o => o.Id == id)?.Name ?? id, LiveRpm)
        : "";

    /// <summary>Pins the paired speed sensor as the pump's own coupling (the existing „SetFanTachometer" path).</summary>
    [RelayCommand(CanExecute = nameof(CanPinPumpTach))]
    private void PinPumpTach()
    {
        if (AutoTachId is { } id && AvailableTachSensors.FirstOrDefault(o => o.Id == id) is { } option)
            SelectedTach = option; // OnSelectedTachChanged sends it to the daemon
    }

    private void RefreshPump()
    {
        OnPropertyChanged(nameof(PumpUnwatched));
        OnPropertyChanged(nameof(CanPinPumpTach));
        OnPropertyChanged(nameof(PumpPinLabel));
        PinPumpTachCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsPumpChanged(bool value)
    {
        if (value && MinPwm < PumpProtection.MinPwm)
        {
            int before = MinPwm;
            MinPwm = PumpProtection.MinPwm;
            _minBeforePump = before;
        }
        else if (!value && _minBeforePump is { } before)
        {
            _minBeforePump = null;
            MinPwm = before;
        }
        // Manual control left on would keep sending its value, unfloored until the service has the marking.
        if (PumpMarkingUnsaved && Manual.IsActive)
            Manual.IsActive = false;
        RefreshPump();
        RefreshStop();
    }

    partial void OnLiveRpmChanged(string value) => OnPropertyChanged(nameof(PumpPinLabel));

    /// <summary>PWM-Untergrenze als Prozent (0-100). Setzen rundet auf den nächsten rohen PWM-Wert; ein
    /// unangetasteter Wert bleibt beim Speichern exakt der geladene Hardware-Wert (kein stiller Drift).</summary>
    public int MinPercent
    {
        get => PwmScale.ToPercent((byte)Math.Clamp(MinPwm, 0, 255));
        set => MinPwm = PwmScale.ToPwm(value);
    }

    /// <summary>PWM-Obergrenze als Prozent (0-100). Siehe <see cref="MinPercent"/>.</summary>
    public int MaxPercent
    {
        get => PwmScale.ToPercent((byte)Math.Clamp(MaxPwm, 0, 255));
        set => MaxPwm = PwmScale.ToPwm(value);
    }

    /// <summary>Läuft für diesen Lüfter gerade eine Kalibrierung? (Button deaktivieren, Fortschritt zeigen.)</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCalibrate), nameof(CanIdentify), nameof(CanCoupleSensor))]
    [NotifyCanExecuteChangedFor(nameof(CalibrateCommand), nameof(IdentifyCommand), nameof(CoupleSensorCommand))]
    [NotifyPropertyChangedFor(nameof(CalibrationChipText), nameof(CalibrationChipTone), nameof(HasCalibrationResult))]
    [NotifyPropertyChangedFor(nameof(HasCalibrationMismatch), nameof(ShowsCalibratedBadge))]
    [NotifyPropertyChangedFor(nameof(CanTogglePump), nameof(PumpSwitchTooltip), nameof(CanToggleControl), nameof(ControlTooltip))]
    private bool _isCalibrating;

    /// <summary>Kurzer Inline-Fortschrittstext während/nach der Kalibrierung dieses Lüfters.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCalibrationResult))]
    private string _calibrationProgress = "";

    /// <summary>Fortschritt der laufenden Kalibrierung dieses Lüfters in Prozent (0..100), aus dem PWM-Rampenwert.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CalibrationChipText), nameof(CancelCalibrationLabel))]
    private double _calibrationFanProgress;

    /// <summary>How the held outcome of the last calibration reads: done, cancelled or failed.</summary>
    [ObservableProperty] private StatusTone _calibrationResultTone;

    /// <summary>True, wenn die letzte Kalibrierung dieses Lüfters fehlschlug/abgebrochen wurde (Alert-Indikator).</summary>
    [ObservableProperty] private bool _calibrationFailed;

    /// <summary>Läuft für diesen Lüfter gerade die Identifikation? (Button deaktivieren, Fortschritt zeigen.)</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCalibrate), nameof(CanIdentify), nameof(CanCoupleSensor))]
    [NotifyCanExecuteChangedFor(nameof(CalibrateCommand), nameof(IdentifyCommand), nameof(CoupleSensorCommand))]
    [NotifyPropertyChangedFor(nameof(CanTogglePump), nameof(PumpSwitchTooltip), nameof(CanToggleControl), nameof(ControlTooltip))]
    private bool _isIdentifying;

    /// <summary>Kurzer Inline-Fortschrittstext während/nach der Identifikation dieses Lüfters.</summary>
    [ObservableProperty] private string _identifyProgress = "";

    /// <summary>Läuft für diesen Lüfter gerade die automatische Tacho-Kopplung? (Button deaktivieren, Fortschritt/Abbruch zeigen.)</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCalibrate), nameof(CanIdentify), nameof(CanCoupleSensor))]
    [NotifyCanExecuteChangedFor(nameof(CalibrateCommand), nameof(IdentifyCommand), nameof(CoupleSensorCommand))]
    [NotifyPropertyChangedFor(nameof(TachChipText), nameof(TachChipTone), nameof(HasTachMappingResult))]
    [NotifyPropertyChangedFor(nameof(CanTogglePump), nameof(PumpSwitchTooltip), nameof(CanToggleControl), nameof(ControlTooltip))]
    private bool _isTachMapping;

    /// <summary>Kurzer Inline-Fortschritts-/Ergebnistext während/nach der Tacho-Kopplung dieses Lüfters.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTachMappingResult))]
    private string _tachMappingProgress = "";

    /// <summary>How the held outcome of the last coupling reads: matched, cancelled, or not found / not clear.</summary>
    [ObservableProperty] private StatusTone _tachMappingResultTone;

    /// <summary>The coupled speed sensor, or the automatic entry. Target of the speed-sensor choice.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TachName), nameof(TachChipText), nameof(TachChipTone), nameof(CoupleLabel), nameof(SelectedTachChoice))]
    private TachSensorOption? _selectedTach;

    // Calibrate, identify and couple each need the fan free (none of the three running on it) and the service
    // reachable and free (DeviceActionsBlocked) - the daemon runs only one of them at a time. Calibrate also needs a
    // speed sensor to measure with.

    public bool CanCalibrate => !IsCalibrating && !IsIdentifying && !IsTachMapping && !DeviceActionsBlocked && !_lacksSpeedSensor;

    public bool CanIdentify => !IsCalibrating && !IsIdentifying && !IsTachMapping && !DeviceActionsBlocked;

    public bool CanCoupleSensor => !IsCalibrating && !IsIdentifying && !IsTachMapping && !DeviceActionsBlocked;

    /// <summary>
    /// Locks calibrate, identify and couple with <paramref name="reason"/> as their tooltip, or unlocks them (empty) -
    /// see <see cref="DeviceActionsBlocked"/>.
    /// </summary>
    internal void BlockDeviceActions(string reason)
    {
        if (reason == _deviceActionsBlockedReason)
            return;
        _deviceActionsBlockedReason = reason;
        SyncManualBlock();
        OnPropertyChanged(nameof(DeviceActionsBlocked));
        OnPropertyChanged(nameof(CanCalibrate));
        OnPropertyChanged(nameof(CanIdentify));
        OnPropertyChanged(nameof(CanCoupleSensor));
        OnPropertyChanged(nameof(CalibrateTooltip));
        OnPropertyChanged(nameof(RecalibrateTooltip));
        OnPropertyChanged(nameof(IdentifyTooltip));
        OnPropertyChanged(nameof(CoupleSensorTooltip));
        CalibrateCommand.NotifyCanExecuteChanged();
        IdentifyCommand.NotifyCanExecuteChanged();
        CoupleSensorCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Locks calibrate while the fan has no speed sensor to measure with (see <see cref="DeviceActionBlock.LacksSpeedSensor"/>).</summary>
    internal void ApplyLacksSpeedSensor(bool lacks)
    {
        if (lacks == _lacksSpeedSensor)
            return;
        _lacksSpeedSensor = lacks;
        OnPropertyChanged(nameof(CanCalibrate));
        OnPropertyChanged(nameof(CalibrateTooltip));
        OnPropertyChanged(nameof(RecalibrateTooltip));
        CalibrateCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Formatierte Live-Drehzahl für Einstellungen › Lüfter (reine Anzeige, fließt nicht in die Config).</summary>
    [ObservableProperty] private string _liveRpm = "-";

    /// <summary>Whether the row's „Advanced" section (limits, manual control, calibration) is open - view state per row.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FindingsInRow), nameof(FindingsInAdvanced))]
    private bool _showAdvanced;

    /// <summary>True, sobald für diesen Lüfter eine Kalibrierung vorliegt (aus der Config geladen oder in dieser
    /// Sitzung erfolgreich gelaufen).</summary>
    public bool IsCalibrated => StartPwm is not null;

    /// <summary>
    /// The „calibrated" badge in the row's head - a calibration the fan no longer fits gets the warning instead, and while
    /// a device action holds that warning back neither shows: the finding is still true.
    /// </summary>
    public bool ShowsCalibratedBadge => IsCalibrated && !HasCalibrationMismatch && !MismatchHeldBack;

    /// <summary>Tooltip des Kalibrier-Badges - Anlaufpunkt in % (bzw. Hinweis, falls keiner gefunden wurde).</summary>
    public string CalibrationBadgeHint => StartPwm is { } s ? CalibrationBadge.Hint(s) : "";

    /// <summary>
    /// The calibrated start point (raw PWM): the lowest power at which the fan starts reliably. <c>null</c> = not
    /// calibrated; 255 = the calibration found no safe start point.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCalibrated), nameof(ShowsCalibratedBadge), nameof(CalibrationBadgeHint),
        nameof(StartPercent), nameof(HasSafeStart), nameof(StartMarker), nameof(StartMarkerLabel),
        nameof(StartText), nameof(CalibrationChipText), nameof(CalibrationChipTone), nameof(CalibrateLabel),
        nameof(BelowStart), nameof(HasStartHint), nameof(StartHintText), nameof(StartHintAction), nameof(MaxFloorPercent))]
    [NotifyCanExecuteChangedFor(nameof(RaiseToStartCommand))]
    private byte? _startPwm;

    /// <summary>The calibrated maximum speed (the airflow balance weighs case fans by it); <c>null</c> = not calibrated.</summary>
    [ObservableProperty] private int? _maxRpm;

    // The calibration as last stored by the daemon - written back unchanged by ToConfig, so a save after an in-session
    // calibration does not resend the one the row was built with.
    private FanCalibration? _calibration;

    /// <summary>Whether „assign by hand" is open (view state; the choices are built only then).</summary>
    [ObservableProperty] private bool _showTachChoices;

    /// <summary>The entries of „assign by hand": every speed sensor and who holds it. Empty while closed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedTachChoice))]
    private IReadOnlyList<TachChoice> _tachChoices = Array.Empty<TachChoice>();

    /// <summary>
    /// Who else holds a speed sensor explicitly: (this row, sensor id) → that fan's name, or empty. Set by the
    /// controller, which knows all rows.
    /// </summary>
    internal Func<FanAssignRow, string, string>? TachOwner { get; init; }

    /// <summary>
    /// Which other fan the hardware reads from a speed sensor while it has no coupling of its own: (this row, sensor
    /// id) → that fan's name, or empty. Set by the controller, which knows all rows.
    /// </summary>
    internal Func<FanAssignRow, string, string>? TachAutoOwner { get; init; }

    /// <summary>The speed sensor the daemon reads this fan from (<see cref="FanReading.Tachometer"/>), <c>null</c> = none or unknown.</summary>
    private string? _daemonTach;

    // The hardware's pairing (FanReading.PairedTachometer) and the fan coupled to it instead, while that is why the daemon
    // reads this fan from no sensor; both null otherwise.
    private string? _takenTach;
    private string? _takenTachHolder;

    // --- Power range -----------------------------------------------------------------------------

    public string MinPwmText => Localizer.Instance.Format("FanAssignRow.PwmValue", MinPwm);

    public string MaxPwmText => Localizer.Instance.Format("FanAssignRow.PwmValue", MaxPwm);

    public int StartPercent => StartPwm is { } s ? PwmScale.ToPercent(s) : 0;

    /// <summary>A start point exists and is not the „none found" value.</summary>
    public bool HasSafeStart => StartPwm is { } s && CalibrationBadge.HasSafeStart(s);

    /// <summary>The start point on the range slider (percent), or <c>null</c> for no marker.</summary>
    public double? StartMarker => HasSafeStart ? StartPercent : null;

    public string StartMarkerLabel => Localizer.Instance.Format("FanAssignRow.StartMark", StartPercent);

    /// <summary>
    /// Min lies between off and the start point: the curve may ask for a power at which the fan stalls. Min 0 is a
    /// deliberate „may stop" and does not count, and neither does a fan whose silent stop applies - the daemon never drives
    /// it below its start point (<see cref="SilentStop.Floor"/>, <see cref="HasStopFloorNote"/>).
    /// </summary>
    public bool BelowStart => CanControl && HasSafeStart && MinPwm > 0 && MinPwm < StartPwm
        && !(HasStopEvidence && _calibration?.StartPwm == StartPwm); // a fresh run's start point shows before it is stored

    /// <summary>Min lies below the start point - the hint under the range says so and offers to raise it.</summary>
    public bool HasStartHint => BelowStart;

    public string StartHintText => Localizer.Instance.Format(
        CanAllowStop ? "FanAssignRow.BelowStartMayStop" : "FanAssignRow.BelowStart", StartPercent);

    /// <summary>The start-point hint also offers the silent stop: the fan could stop, and the switch is off.</summary>
    public bool CanAllowStop => StopEligible && !StopAtZero;

    public string StartHintAction => Localizer.Instance.Format("FanAssignRow.SetMinToStart", StartPercent);

    /// <summary>
    /// The lowest Max: the start point, and never below 1 %. Below it every curve value would hold the fan still while
    /// the overview shows it on its curve - the daemon raises such a Max as well (ConfigSanitizer), so the GUI keeps to
    /// (at least) the same bound instead of showing a value the daemon does not use.
    /// </summary>
    private int MaxFloorPwm => Math.Max(HasSafeStart ? StartPwm!.Value : 0, PwmScale.ToPwm(1));

    /// <summary>The Max stepper's minimum: the floor, or Min above it.</summary>
    public int MaxFloorPercent => Math.Max(MinPercent, PwmScale.ToPercent((byte)MaxFloorPwm));

    // --- Silent stop -----------------------------------------------------------------------------

    /// <summary>
    /// The silent stop's switch (<c>SilentStop.Label</c>, <see cref="FanConfig.StopAtZero"/>): a curve at 0 % stops the fan instead of holding it at
    /// its minimum - where the daemon allows it (<see cref="SilentStop.IsEligible"/>); otherwise the flag is kept and has no
    /// effect.
    /// </summary>
    [ObservableProperty] private bool _stopAtZero;

    // The value the service reported last (its config) - the base ApplyDaemonStopAtZero compares the draft with.
    private bool _daemonStopAtZero;

    // The user moved the switch in this session (the row's switch, the header's, the start-point hint, an applied proposal)
    // - from then on the airflow proposal leaves it alone. Taking the service's value or restoring a state is no move.
    private bool _stopMoved;
    private bool _stopFromOutside;

    // The draft as the daemon would judge it, with the switch on: the one place the row asks SilentStop.
    private FanConfig WithStop => ToConfig() with { StopAtZero = true };

    /// <summary>
    /// The fan could stop now: the daemon's own check with the switch on - its stored calibration saw it stand, it is no
    /// pump (here or at the service), and it is read from the sensor its calibration measured with.
    /// </summary>
    public bool StopEligible => CanControl && SilentStop.IsEligible(WithStop, _daemonTach, runsAsPump: _daemonIsPump);

    // The calibration allows the stop, whatever the sensor says now - the daemon floors the fan at its start point then.
    private bool HasStopEvidence => StopAtZero && SilentStop.HasStopEvidence(ToConfig() with { IsPump = IsPump || _daemonIsPump });

    /// <summary>The switch can be moved: on where the fan could stop; off always - an ineligible fan may keep the flag.</summary>
    public bool CanToggleStopAtZero => CanControl && (StopAtZero || StopEligible);

    /// <summary>Why the switch is locked, or why the stop is not active right now although it is on; empty when it works.</summary>
    public string StopAtZeroNote => !CanControl || StopEligible
        ? ""
        : SilentStopReason.Note(ToConfig(), IsPump || _daemonIsPump, _daemonTach, StopAtZero, _serviceRevision);

    public bool HasStopAtZeroNote => StopAtZeroNote.Length > 0;

    public string StopAtZeroName => Localizer.Instance.Format("SilentStop.SwitchName", DisplayName);

    /// <summary>
    /// The switch is on and applies: a curve above 0 % drives the fan at its start point at least - the line under the
    /// range says so where that lies above Min (<see cref="SilentStop.Floor"/>).
    /// </summary>
    public bool HasStopFloorNote => CanControl && HasStopEvidence && StopFloorPwm > MinPwm;

    private byte StopFloorPwm => SilentStop.Floor(ToConfig());

    // The floor applies with the evidence alone; that the fan stops at 0 % only while it is eligible as well.
    public string StopFloorText => Localizer.Instance.Format(
        StopEligible ? "SilentStop.FloorNote" : "SilentStop.FloorOnlyNote", PwmScale.ToPercent(StopFloorPwm));

    /// <summary>The start-point hint's second way out: let the fan stop at 0 % instead.</summary>
    [RelayCommand(CanExecute = nameof(CanAllowStop))]
    private void AllowStop() => StopAtZero = true;

    /// <summary>
    /// The fan asks for a recalibration (<see cref="SilentStopReason.IsOutdated(MonitorSnapshot, FanReading, FanConfig?)"/>,
    /// the overview's selection) - set from the live tick.
    /// </summary>
    [ObservableProperty] private bool _calibrationOutdated;

    // The revision the service measures with (MonitorSnapshot.CalibrationRevision of the last connected tick).
    private int? _serviceRevision;

    /// <summary>Takes the service's calibration revision - what „outdated" is judged against.</summary>
    internal void ApplyServiceRevision(int? revision)
    {
        if (revision == _serviceRevision)
            return;
        _serviceRevision = revision;
        RefreshStop();
    }

    /// <summary>
    /// The „Neu kalibrieren" chip's tooltip: what recalibrating does here, or - while calibrating cannot start - why not
    /// (<see cref="CalibrateTooltip"/>).
    /// </summary>
    public string RecalibrateTooltip => DeviceActionsBlocked || _lacksSpeedSensor
        ? CalibrateTooltip
        : Localizer.Instance["SilentStop.OutdatedChipTooltip"];

    /// <summary>
    /// Takes the value the service reported (<see cref="FanConfig.StopAtZero"/> of its config), as
    /// <see cref="ApplyDaemonIsPump"/> does: a row whose switch the user left alone follows a change made elsewhere, else
    /// the next save would send the old value back.
    /// </summary>
    /// <returns>
    /// Whether the service reported a new value - not whether the row took it over (like <see cref="ApplyDaemonMinPwm"/>):
    /// the controller rebases the baseline on a new value only. A snapshot still carrying the old value (the service takes
    /// a save at its next tick) is no news and must not undo the baseline the save has just set.
    /// </returns>
    internal bool ApplyDaemonStopAtZero(bool stopAtZero)
    {
        if (stopAtZero == _daemonStopAtZero)
            return false;
        bool untouched = StopAtZero == _daemonStopAtZero;
        _daemonStopAtZero = stopAtZero;
        if (untouched)
            SetStopFromOutside(stopAtZero);
        return true;
    }

    private void SetStopFromOutside(bool on)
    {
        _stopFromOutside = true;
        StopAtZero = on;
        _stopFromOutside = false;
    }

    partial void OnStopAtZeroChanged(bool value)
    {
        if (!_stopFromOutside)
            _stopMoved = true;
        RefreshStop();
    }

    /// <summary>
    /// The airflow proposal may switch the silent stop on: the suggestion says so (<see cref="AirflowTuneService.SuggestsSilentStop"/>),
    /// the switch is off, and nobody moved it since the service's value - a switch moved in this session is the user's.
    /// </summary>
    internal bool OffersSilentStop(CaseType caseType) =>
        !StopAtZero && !_stopMoved
        && AirflowTuneService.SuggestsSilentStop(ToConfig(), caseType, _daemonTach, runsAsPump: _daemonIsPump);

    private static readonly string[] StopTexts =
    [
        nameof(CanToggleStopAtZero), nameof(StopAtZeroNote), nameof(HasStopAtZeroNote),
        nameof(HasStopFloorNote), nameof(StopFloorText), nameof(CanAllowStop), nameof(BelowStart), nameof(HasStartHint),
        nameof(StartHintText),
    ];

    // Everything the switch, its note and the floor depend on: the switch, Min, the calibration, the sensor, the pump.
    private void RefreshStop()
    {
        foreach (string name in StopTexts)
            OnPropertyChanged(name);
        // Only a real change: the airflow page and the section headers rebuild on it.
        bool eligible = StopEligible;
        if (eligible != _stopEligibleSeen)
        {
            _stopEligibleSeen = eligible;
            OnPropertyChanged(nameof(StopEligible));
        }
        AllowStopCommand.NotifyCanExecuteChanged();
    }

    private bool _stopEligibleSeen;

    // --- Calibration -----------------------------------------------------------------------------

    /// <summary>The start point as the status grid shows it: „18 % · pwm 46", „none found" or a dash.</summary>
    public string StartText => StartPwm is not { } s ? "-"
        : !HasSafeStart ? Localizer.Instance["FanAssignRow.StartNone"]
        : Localizer.Instance.Format("FanAssignRow.StartValue", StartPercent, s);

    public string CalibrationChipText =>
        IsCalibrating ? Localizer.Instance.Format("FanAssignRow.ChipCalibrating", (int)Math.Round(CalibrationFanProgress))
        : HasCalibrationMismatch || MismatchHeldBack ? Localizer.Instance["FanAssignRow.ChipCalibrationMismatch"]
        : StartPwm is null ? Localizer.Instance["FanAssignRow.ChipNotCalibrated"]
        : !HasSafeStart ? Localizer.Instance["FanAssignRow.ChipNoSafeStart"]
        : Localizer.Instance["FanAssignRow.ChipCalibrated"];

    public StatusTone CalibrationChipTone =>
        IsCalibrating ? StatusTone.Busy
        : HasCalibrationMismatch ? StatusTone.Warn
        : MismatchHeldBack || StartPwm is null ? StatusTone.Muted
        : !HasSafeStart ? StatusTone.Warn
        : StatusTone.Ok;

    public string CalibrateLabel => Localizer.Instance[StartPwm is null ? "MainWindow.Calibrate" : "FanAssignRow.Recalibrate"];

    /// <summary>„Abbrechen · 40 %" - the cancel button carries the progress.</summary>
    public string CancelCalibrationLabel =>
        Localizer.Instance.Format("FanAssignRow.CancelCalibration", (int)Math.Round(CalibrationFanProgress));

    /// <summary>The held outcome of the last calibration is shown (not while one runs).</summary>
    public bool HasCalibrationResult => !IsCalibrating && CalibrationProgress.Length > 0;

    /// <summary>What the daemon's calibration check finds for this fan (<see cref="FanReading.CalibrationMismatch"/>).</summary>
    private CalibrationMismatch? _calibrationMismatch;

    /// <summary>
    /// The daemon finds the fan off its calibration - a warning in place of the „calibrated" badge and on the calibration
    /// chip; the finding is normally in <see cref="Findings"/> too (a stall latched below where the check judges, only
    /// here). Not while a calibration runs (it replaces the one the
    /// finding is about), not while another device action drives the fan (<see cref="MismatchHeldBack"/>) and not for a
    /// fan that cannot be calibrated, which the overview leaves out as well.
    /// </summary>
    public bool HasCalibrationMismatch => CanControl && !IsCalibrating && !_mismatchHeldBack && _calibrationMismatch is not null;

    /// <summary>
    /// A device action drives the fan, so the warning waits like the overview's notice (<see cref="OverviewHints.DrivenByDeviceAction"/>);
    /// the chip still says the calibration no longer fits, muted, and the „calibrated" badge stays away.
    /// </summary>
    private bool MismatchHeldBack => CanControl && !IsCalibrating && _mismatchHeldBack && _calibrationMismatch is not null;

    private bool _mismatchHeldBack;

    /// <summary>The warning's tooltip: what the overview says about it (<see cref="OverviewHints.CalibrationNotice"/>).</summary>
    public string CalibrationMismatchText => _calibrationMismatch is null ? "" : _calibrationNotice;

    private string _calibrationNotice = "";

    /// <summary>
    /// What the overview reports about this fan (failed, standstill, calibration - <see cref="OverviewHints.FanFindings"/>),
    /// so a fan driven by hand here says what the overview says.
    /// </summary>
    public ObservableCollection<OverviewHint> Findings { get; } = [];

    public bool HasFindings => Findings.Count > 0;

    /// <summary>The findings stand in the row while „Advanced" is closed (or the fan has none).</summary>
    public bool FindingsInRow => HasFindings && !(ShowAdvanced && HasAdvanced);

    /// <summary>Open, they stand at the top of „Advanced", above the power range where a fan driven by hand is watched.</summary>
    public bool FindingsInAdvanced => HasFindings && ShowAdvanced && HasAdvanced;

    /// <summary>Follows the overview's findings for this fan; empty while the daemon is not reachable.</summary>
    internal void ApplyFindings(IReadOnlyList<OverviewHint> findings)
    {
        if (!OverviewHints.Sync(Findings, findings))
            return;
        OnPropertyChanged(nameof(HasFindings));
        OnPropertyChanged(nameof(FindingsInRow));
        OnPropertyChanged(nameof(FindingsInAdvanced));
    }

    // --- Speed sensor ----------------------------------------------------------------------------

    private bool HasOwnTach => SelectedTach?.Id is not null;

    /// <summary>
    /// The daemon couples the fan to a speed sensor this list does not offer (any more - e.g. a swapped card). The
    /// coupling still holds there, so the row must not read „automatic".
    /// </summary>
    private bool TachMissing => SelectedTach is null && !string.IsNullOrWhiteSpace(_lastDaemonRpmSource);

    /// <summary>
    /// The sensor the hardware's pairing reads this fan from while it has no coupling of its own - <c>null</c> without
    /// one, with an own coupling, or from a daemon that does not report it.
    /// </summary>
    internal string? AutoTachId => HasOwnTach || TachMissing ? null : _daemonTach;

    /// <summary>
    /// The coupled speed sensor, a coupled sensor that is not there, „Automatisch: Fan 1" (the hardware's pairing),
    /// „Keiner - Fan 1 ist Front zugeordnet" (the pairing is another fan's coupling), or „Automatisch (Hardware)" while
    /// the daemon names none.
    /// </summary>
    public string TachName =>
        SelectedTach is { Id: not null } t ? t.Name
        : TachMissing ? Localizer.Instance.Format("FanAssignRow.TachMissing",
            string.IsNullOrWhiteSpace(_rpmSourceOwnName) ? _lastDaemonRpmSource! : _rpmSourceOwnName)
        : AutoTachId is { } auto ? Localizer.Instance.Format("FanAssignRow.TachAutoNamed", TachSensorName(auto))
        : _takenTach is { } taken ? Localizer.Instance.Format("FanAssignRow.TachAutoTaken", TachSensorName(taken), _takenTachHolder)
        : Localizer.Instance["FanAssignRow.TachAuto"];

    private string TachSensorName(string id) => AvailableTachSensors.FirstOrDefault(o => o.Id == id)?.Name ?? id;

    private bool TachShared => SelectedTach?.Id is { } id && (TachOwner?.Invoke(this, id) ?? "").Length > 0;

    public string TachChipText =>
        IsTachMapping ? Localizer.Instance["FanAssignRow.ChipCoupling"]
        : TachMissing ? Localizer.Instance["FanAssignRow.ChipTachMissing"]
        : TachShared ? Localizer.Instance["FanAssignRow.ChipTachShared"]
        : !_hasRpm ? Localizer.Instance["FanAssignRow.ChipNoSignal"]
        : HasOwnTach ? Localizer.Instance["FanAssignRow.ChipCoupled"]
        : Localizer.Instance["FanAssignRow.ChipTachAuto"];

    public StatusTone TachChipTone =>
        IsTachMapping ? StatusTone.Busy
        : TachMissing || TachShared || !_hasRpm ? StatusTone.Warn
        : StatusTone.Ok;

    public string CoupleLabel => Localizer.Instance[HasOwnTach ? "FanAssignRow.Recouple" : "FanAssignRow.Couple"];

    /// <summary>The held outcome of the last coupling is shown (not while one runs).</summary>
    public bool HasTachMappingResult => !IsTachMapping && TachMappingProgress.Length > 0;

    /// <summary>
    /// List selection of „assign by hand": the entry of the current sensor. Picking a sensor another fan holds is
    /// refused - the list shows such entries disabled anyway.
    /// </summary>
    public TachChoice? SelectedTachChoice
    {
        // A missing sensor is no entry of the list - not even the automatic one.
        get => SelectedTach is null ? null : TachChoices.FirstOrDefault(c => c.Option.Id == SelectedTach.Id);
        set
        {
            if (value is { IsEnabled: true } && !ReferenceEquals(value.Option, SelectedTach))
                SelectedTach = value.Option;
            else
                OnPropertyChanged();
        }
    }

    /// <param name="calibrationHold">Wie lange die finale Done/Error-Meldung sichtbar bleibt (Default 4 s;
    /// injizierbar, damit Tests eine kurze Dauer setzen können).</param>
    public FanAssignRow(FanConfig baseFan, CurveEditRow? selected, ObservableCollection<CurveEditRow> availableCurves,
                        bool canControl = false, Func<string, Task>? sendCalibrate = null,
                        TimeSpan? calibrationHold = null,
                        Func<string, Task>? sendIdentify = null,
                        Func<string, byte, Task>? sendManual = null, Func<string, Task>? sendAuto = null,
                        Func<string, Task>? sendTachMapping = null, Func<Task>? cancelTachMapping = null,
                        Func<string, string?, Task>? sendSetTach = null,
                        ObservableCollection<TachSensorOption>? availableTachSensors = null,
                        Func<Task>? cancelCalibration = null,
                        FanReadOnlyReason? readOnlyReason = null)
    {
        _base = baseFan;
        _name = baseFan.Name;
        _selected = selected;
        AvailableCurves = availableCurves;
        AvailableTachSensors = availableTachSensors ?? new();
        CanControl = canControl;
        _readOnlyReason = readOnlyReason;
        _sendCalibrate = sendCalibrate;
        _sendIdentify = sendIdentify;
        _sendTachMapping = sendTachMapping;
        _cancelTachMapping = cancelTachMapping;
        _sendSetTach = sendSetTach;
        _cancelCalibration = cancelCalibration;
        Manual = new ManualControl(baseFan.FanId, canControl, sendManual, sendAuto);
        Manual.PropertyChanged += OnManualChanged; // the row owns it: no handler outlives the pair
        _calibrationHold = calibrationHold ?? TimeSpan.FromSeconds(4);
        _location = FanLocationOption.For(baseFan.Location);
        _visible = !baseFan.Hidden;
        _minPwm = baseFan.MinPwm;
        _maxPwm = baseFan.MaxPwm;
        _lastDaemonMinPwm = baseFan.MinPwm;
        _isPump = baseFan.IsPump;
        _daemonIsPump = baseFan.IsPump;
        _stopAtZero = baseFan.StopAtZero;
        _daemonStopAtZero = baseFan.StopAtZero;

        // Mirror the config's speed-sensor coupling (a field write, so no SetFanTachometer command).
        _lastDaemonRpmSource = baseFan.RpmSource;
        _selectedTach = AvailableTachSensors.FirstOrDefault(o => o.Id == baseFan.RpmSource);

        if (baseFan.Calibration is { } cal)
        {
            _startPwm = cal.StartPwm;
            _maxRpm = cal.MaxRpm;
            _calibration = cal;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCalibrate))]
    private Task Calibrate() => StartDeviceAction(_sendCalibrate);

    [RelayCommand(CanExecute = nameof(CanIdentify))]
    private Task Identify() => StartDeviceAction(_sendIdentify);

    /// <summary>Startet die automatische Tacho-Kopplung (nur für steuerbare Lüfter - sonst kann nichts angetrieben werden).</summary>
    [RelayCommand(CanExecute = nameof(CanCoupleSensor))]
    private Task CoupleSensor() => StartDeviceAction(_sendTachMapping);

    // The daemon keeps a manual override through an identification or coupling (a calibration ends it itself), so a
    // manual value left running (the action can start from another page, e.g. the airflow hint) would take the fan over
    // again afterwards - let go of it first.
    private Task StartDeviceAction(Func<string, Task>? send)
    {
        if (!CanControl)
            return Task.CompletedTask;
        Manual.Revert();
        return send?.Invoke(FanId) ?? Task.CompletedTask;
    }

    /// <summary>Bricht die laufende automatische Tacho-Kopplung ab (bzw. quittiert deren Abschluss-Status).</summary>
    [RelayCommand]
    private Task CancelCoupleSensor() => _cancelTachMapping?.Invoke() ?? Task.CompletedTask;

    // Manual control may not start while the service is offline, dry or busy with a device action, nor while one runs
    // on this fan (see ManualControl.EngageBlocked); letting go stays possible.
    private void SyncManualBlock()
    {
        Manual.EngageBlocked = DeviceActionsBlocked || OwnDeviceActionRuns;
        OnPropertyChanged(nameof(ManualTooltip));
    }

    /// <summary>
    /// Tooltip of the „Control manually" switch: what it does - or, while it cannot be switched on, why. A switch that is
    /// on can always be switched off, so it keeps saying what it does.
    /// </summary>
    public string ManualTooltip =>
        Manual.CanToggle ? Localizer.Instance[IsPump ? "FanAssignRow.ManualTooltipPump" : "FanAssignRow.ManualTooltip"]
        : DeviceActionsBlocked ? _deviceActionsBlockedReason
        : Localizer.Instance["FanSections.BlockedBusy"];

    /// <summary>The line under the track while the fan runs by hand; a pump's names its floor, which the thumb keeps.</summary>
    public string ManualHint => IsPump
        ? Localizer.Instance.Format("FanAssignRow.ManualHintPump", MinFloorPercent)
        : Localizer.Instance["FanAssignRow.ManualHint"];

    /// <summary>
    /// Accessible name of the power slider: the power range, or - while it is one thumb for the fan driven by hand - the
    /// manual power.
    /// </summary>
    public string PowerSliderName =>
        Localizer.Instance[Manual.IsActive ? "FanAssignRow.ManualPower" : "FanAssignRow.PowerRangeTitle"];

    /// <summary>
    /// Why the silent-stop switch and the start-point hint's buttons hold still: the fan runs by hand, and the range they
    /// change is read-only meanwhile. <c>null</c> otherwise.
    /// </summary>
    public string? ManualLockTooltip => Manual.IsActive ? Localizer.Instance["FanAssignRow.ManualLocksRange"] : null;

    /// <summary>Tooltip of the silent-stop switch: what it does, or that manual control holds it.</summary>
    public string StopSwitchTooltip => ManualLockTooltip ?? Localizer.Instance["SilentStop.Tooltip"];

    private void OnManualChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ManualControl.IsActive):
                OnPropertyChanged(nameof(PowerSliderName));
                OnPropertyChanged(nameof(ManualLockTooltip));
                OnPropertyChanged(nameof(StopSwitchTooltip));
                break;
            case nameof(ManualControl.CanToggle):
                OnPropertyChanged(nameof(ManualTooltip));
                break;
        }
    }

    partial void OnIsCalibratingChanged(bool value) => SyncManualBlock();

    partial void OnIsIdentifyingChanged(bool value) => SyncManualBlock();

    partial void OnIsTachMappingChanged(bool value) => SyncManualBlock();

    /// <summary>Cancels the calibration running on this fan (the daemon runs one at a time).</summary>
    [RelayCommand]
    private Task CancelCalibration() => _cancelCalibration?.Invoke() ?? Task.CompletedTask;

    /// <summary>Raises Min, which the start-point hint names, to the calibrated start point.</summary>
    [RelayCommand(CanExecute = nameof(HasSafeStart))]
    private void RaiseToStart()
    {
        if (StartPwm is { } s)
            MinPwm = s;
    }

    /// <summary>The eye of a read-only fan in Settings › Lüfter: shows or hides it outside that list.</summary>
    [RelayCommand]
    private void ToggleVisible() => Visible = !Visible;

    // „Erweitert" goes away with control: close it like a collapse, which also ends manual control.
    partial void OnVisibleChanged(bool value)
    {
        if (!value && CanControl)
            ShowAdvanced = false;
    }

    /// <summary>
    /// Takes the live speed (no tach / unreadable / NaN → „n/a") and power - for the row, the tach status and manual
    /// control, which starts from the power the fan runs at.
    /// </summary>
    /// <param name="manualOverride">Whether the daemon holds a manual override for the fan; <c>null</c> = not known.</param>
    /// <param name="connection">The connection the values came over (<see cref="MonitorSnapshot.Connection"/>).</param>
    public void SetLive(double? rpm, byte? pwm, bool? manualOverride = null, int connection = 0)
    {
        bool hasRpm = RpmText.IsKnown(rpm);
        LiveRpm = RpmText.Of(rpm);
        if (rpm > 0)
        {
            HasTurned = true;
            SpeedSeen = true;
        }
        Manual.SetLiveRpm(rpm);
        Manual.SetLivePwm(pwm);
        if (manualOverride is { } held)
            Manual.ApplyDaemonOverride(held, connection);
        if (hasRpm != _hasRpm)
        {
            _hasRpm = hasRpm;
            OnPropertyChanged(nameof(TachChipText));
            OnPropertyChanged(nameof(TachChipTone));
        }
    }

    /// <summary>
    /// Follows the daemon's calibration check for this fan; <c>null</c> = it fits (or an older daemon).
    /// <paramref name="notice"/> is the warning's text; <paramref name="heldBack"/>: a device action drives the fan
    /// (the overview's rule, <see cref="OverviewHints.DrivenByDeviceAction"/>).
    /// </summary>
    internal void ApplyCalibrationMismatch(CalibrationMismatch? mismatch, string notice, bool heldBack = false)
    {
        if (mismatch == _calibrationMismatch && notice == _calibrationNotice && heldBack == _mismatchHeldBack)
            return;
        _calibrationMismatch = mismatch;
        _calibrationNotice = notice;
        _mismatchHeldBack = heldBack;
        foreach (string property in new[]
                 {
                     nameof(HasCalibrationMismatch), nameof(CalibrationMismatchText), nameof(ShowsCalibratedBadge),
                     nameof(CalibrationChipText), nameof(CalibrationChipTone),
                 })
            OnPropertyChanged(property);
    }

    /// <summary>
    /// The calibration the daemon has stored for this fan (it changes there when a run finishes). <c>null</c> leaves
    /// the row alone: a snapshot from before the daemon stored a fresh result must not take it back. Returns whether
    /// the row took a new one - the editor then carries it into its baseline, since <see cref="ToConfig"/> writes it.
    /// </summary>
    public bool ApplyStoredCalibration(FanCalibration? calibration)
    {
        if (calibration is null || SameCalibration(_calibration, calibration))
            return false;
        _calibration = calibration;
        StartPwm = calibration.StartPwm;
        MaxRpm = calibration.MaxRpm;
        RefreshPump(); // the calibration's speed sensor watches a pump
        RefreshStop(); // its stop evidence, revision and sensor decide the silent stop
        return true;
    }

    // By value: a recalibration with the same start and speeds still brings new stop evidence, revision, sensor or series -
    // record equality compares the series by reference, so that by its samples and the rest by the record.
    private static bool SameCalibration(FanCalibration? a, FanCalibration b) =>
        a is not null && a with { Samples = b.Samples } == b && (a.Samples ?? []).SequenceEqual(b.Samples ?? []);

    /// <summary>A row's speed sensor changed: who holds which sensor may have changed with it.</summary>
    internal void RefreshTach()
    {
        OnPropertyChanged(nameof(TachChipText));
        OnPropertyChanged(nameof(TachChipTone));
        RefreshPump();
        foreach (TachChoice choice in TachChoices)
        {
            choice.TakenBy = OwnerOf(choice.Option);
            choice.AutoAt = AutoOwnerOf(choice.Option);
        }
    }

    /// <summary>
    /// The daemon detected new speed sensors (the shared list grew): a coupled sensor that was missing may be among them,
    /// and an open „assign by hand" list is a copy that has to take them in.
    /// </summary>
    internal void OnTachSensorsAdded()
    {
        // ApplyRpmSource only re-resolves when the daemon's value changes - the coupling stays the same here.
        if (TachMissing && AvailableTachSensors.FirstOrDefault(o => o.Id == _lastDaemonRpmSource) is { } option)
        {
            _applyingRpmSource = true; // the daemon has this coupling already: no SetFanTachometer
            SelectedTach = option;
            _applyingRpmSource = false;
        }
        if (ShowTachChoices)
            OnShowTachChoicesChanged(true);
        OnPropertyChanged(nameof(TachName)); // the hardware's pairing may now resolve to a sensor name
        RefreshPump();
    }

    partial void OnShowTachChoicesChanged(bool value) =>
        TachChoices = value
            ? AvailableTachSensors.Select(o => new TachChoice(o, OwnerOf(o), AutoOwnerOf(o))).ToList()
            : Array.Empty<TachChoice>();

    private string OwnerOf(TachSensorOption option) => option.Id is { } id ? TachOwner?.Invoke(this, id) ?? "" : "";

    private string AutoOwnerOf(TachSensorOption option) => option.Id is { } id ? TachAutoOwner?.Invoke(this, id) ?? "" : "";

    /// <summary>
    /// Follows the speed sensor the daemon reads this fan from. Returns whether it changed - then every row's list may
    /// name another fan for the hardware's pairing.
    /// </summary>
    /// <param name="takenTach">The hardware's pairing while another fan is coupled to it, so the daemon reads this fan from
    /// none; <c>null</c> otherwise or when that is not known.</param>
    /// <param name="takenTachHolder">The name of that other fan.</param>
    internal bool ApplyDaemonTachometer(string? sensorId, string? takenTach = null, string? takenTachHolder = null)
    {
        if (takenTachHolder is null)
            takenTach = null;
        if (takenTach != _takenTach || takenTachHolder != _takenTachHolder)
        {
            _takenTach = takenTach;
            _takenTachHolder = takenTachHolder;
            OnPropertyChanged(nameof(TachName));
        }
        if (sensorId == _daemonTach)
            return false;
        _daemonTach = sensorId;
        OnPropertyChanged(nameof(TachName));
        RefreshPump();
        RefreshStop(); // the stop needs the calibration's sensor
        return true;
    }

    /// <summary>Erweitert-Sektion zugeklappt → eine ggf. laufende temporäre Manuell-Steuerung beenden (zurück auf Auto/Kurve).</summary>
    partial void OnShowAdvancedChanged(bool value)
    {
        if (!value)
            Manual.Revert();
    }

    /// <summary>
    /// Spiegelt den Kalibrier-Status aus dem Snapshot in diese Zeile - aber nur, wenn er diesen Lüfter
    /// betrifft. Die finale Done/Error-Meldung wird „gelatcht" und für <see cref="_calibrationHold"/> gehalten,
    /// auch wenn zwischendurch ein Snapshot ohne Kalibrierung für diesen Lüfter kommt (sonst nur einen Tick lesbar).
    /// Ein neu startender Lauf für diesen Lüfter bricht das Halten ab und zeigt wieder Live-Fortschritt.
    /// </summary>
    public void ApplyCalibration(CalibrationStatus? status)
    {
        if (status is null || status.FanId != FanId)
        {
            if (_hold.IsPending)
                return; // finale Meldung wird gerade gehalten - nicht durch fremden/leeren Snapshot löschen

            IsCalibrating = false;
            CalibrationProgress = "";
            CalibrationFanProgress = 0;
            CalibrationFailed = false;
            return;
        }

        if (status.Running)
        {
            // Ein (neu) laufender Lauf für diesen Lüfter: ein evtl. laufendes Halten abbrechen, Live-Fortschritt zeigen.
            _hold.Cancel();
            IsCalibrating = true;
            CalibrationFailed = false;
            // The service's marking, not the draft's: it runs the ramp, and an unsaved switch must not turn the bar around.
            CalibrationFanProgress = CalibrationRamp.Percent(status.Phase, status.CurrentPwm, status.Pump);
            CalibrationProgress = status.SearchingStart
                ? IpcStatusText.SearchingStart
                : Localizer.Instance.Format("FanAssignRow.CalibrationDetail",
                    IpcStatusText.Phase(status.Phase, status.CurrentPwm), status.CurrentPwm, status.CurrentRpm);
            return;
        }

        // Done oder Error für diesen Lüfter → finale Meldung latchen und für eine Weile halten.
        IsCalibrating = false;
        if (status.FailReason is { } reason)
        {
            CalibrationProgress = reason == CalibrationFailReason.Canceled
                ? Localizer.Instance["CalibrationStatus.Canceled"] // not „Error: Aborted" - a cancel is no error
                : Localizer.Instance.Format("FanAssignRow.Error", IpcStatusText.Fail(reason, status.OverTempC, status.OverLimitC, status.Pump));
            CalibrationFailed = true;
            CalibrationResultTone = reason == CalibrationFailReason.Canceled ? StatusTone.Muted : StatusTone.Warn;
        }
        else
        {
            // From now on "already calibrated" - without waiting for the daemon's stored result.
            byte? start = status.StartPwm is { } sp ? (byte)Math.Clamp(sp, 0, 255) : null;
            if (start is not null)
                StartPwm = start;
            // A run that finds no start point (it turned only at full speed, or never stood) is done, but nothing to be pleased about.
            bool safe = start is { } st && CalibrationBadge.HasSafeStart(st);
            CalibrationProgress = start is not null && !safe
                ? Localizer.Instance["FanAssignRow.CalibDoneNoSafeStart"]
                : Localizer.Instance.Format("FanAssignRow.CalibDone" + (IsPump ? "Pump" : "") + (status.Irregular ? "Irregular" : ""),
                    start is { } s ? PwmScale.ToPercent(s) : "");
            CalibrationFanProgress = 100;
            CalibrationFailed = false;
            CalibrationResultTone = (start is not null && !safe) || status.Irregular ? StatusTone.Warn : StatusTone.Ok;
        }
        _hold.Schedule(_calibrationHold, () =>
        {
            CalibrationProgress = "";
            CalibrationFanProgress = 0;
            CalibrationFailed = false;
        });
    }

    /// <summary>
    /// Spiegelt den Identify-Status aus dem Snapshot in diese Zeile - analog zu <see cref="ApplyCalibration"/>,
    /// aber mit eigenem Halten (<see cref="_identifyHold"/>), damit Identify und Kalibrierung sich nicht
    /// gegenseitig die gehaltene Meldung wegräumen. Bei Erfolg sendet der Daemon <c>Identify=null</c> → der
    /// „fremde/leere"-Zweig leert wieder (keine Erfolgsmeldung nötig); nur ein Fehler/Abbruch wird gelatcht.
    /// </summary>
    public void ApplyIdentify(IdentifyStatus? status)
    {
        if (status is null || status.FanId != FanId)
        {
            if (_identifyHold.IsPending)
                return; // finale (Abbruch-)Meldung wird gerade gehalten - nicht durch fremden/leeren Snapshot löschen

            IsIdentifying = false;
            IdentifyProgress = "";
            return;
        }

        if (status.Running)
        {
            _identifyHold.Cancel();
            IsIdentifying = true;
            IdentifyProgress = Localizer.Instance["FanAssignRow.Identifying"];
            return;
        }

        // Abbruch/Fehler für diesen Lüfter → kurz latchen. (Erfolg kommt als Identify=null, nicht hier an.)
        IsIdentifying = false;
        if (status.FailReason is { } reason)
        {
            // „Aborted: Aborted" would say a cancel twice.
            IdentifyProgress = reason == IdentifyFailReason.Canceled
                ? Localizer.Instance["Ipc.Fail.Canceled"]
                : Localizer.Instance.Format("FanAssignRow.Aborted", IpcStatusText.Fail(reason, status.OverTempC, status.OverLimitC));
            _identifyHold.Schedule(_calibrationHold, () => IdentifyProgress = "");
        }
        else
        {
            IdentifyProgress = "";
        }
    }

    /// <summary>
    /// Spiegelt den Tacho-Kopplungs-Status aus dem Snapshot in diese Zeile - analog zu <see cref="ApplyIdentify"/>,
    /// aber mit <b>eigenem</b> Halten (<see cref="_tachHold"/>), damit sich Kopplung, Identify und Kalibrierung
    /// nicht gegenseitig die gehaltene Meldung wegräumen. Anders als bei Identify werden hier ALLE Abschluss-Phasen
    /// (Matched/NoResponse/Ambiguous/Failed) als Ergebnistext gelatcht - der Daemon hält den Status bis zur Quittung.
    /// </summary>
    public void ApplyTachMapping(TachMappingStatus? status)
    {
        if (status is null || status.FanId != FanId)
        {
            if (_tachHold.IsPending)
                return; // finale Ergebnis-Meldung wird gerade gehalten - nicht durch fremden/leeren Snapshot löschen

            IsTachMapping = false;
            TachMappingProgress = "";
            return;
        }

        if (status.Running)
        {
            _tachHold.Cancel();
            IsTachMapping = true;
            TachMappingProgress = Localizer.Instance["FanAssignRow.Coupling"];
            return;
        }

        // Abschluss (Matched/NoResponse/Ambiguous/Failed) → Ergebnistext latchen und kurz halten.
        IsTachMapping = false;
        TachMappingProgress = IpcStatusText.TachMapping(status);
        TachMappingResultTone = status.Phase switch
        {
            TachMappingPhase.Matched => StatusTone.Ok,
            TachMappingPhase.Failed when status.FailReason == TachMappingFailReason.Canceled => StatusTone.Muted,
            _ => StatusTone.Warn,
        };
        _tachHold.Schedule(_calibrationHold, () => TachMappingProgress = "");
    }

    /// <summary>
    /// Spiegelt die aktuell im Daemon zugeordnete Tacho-Quelle in die Auswahl. Ein Snapshot mit unverändertem Wert
    /// wird ignoriert, damit eine gerade getätigte (noch nicht bestätigte) Nutzer-Auswahl nicht zurückspringt.
    /// Die Zuweisung läuft mit <see cref="_applyingRpmSource"/>-Gate, damit sie kein <c>SetFanTachometer</c> auslöst.
    /// </summary>
    /// <param name="ownName">The user's own name for the sensor from the config, if any - the row names a sensor that is not
    /// detected right now by it instead of its id.</param>
    /// <param name="fresh">The snapshot is a new daemon tick, not the last one applied again.</param>
    public void ApplyRpmSource(string? rpmSource, string? ownName = null, bool fresh = false)
    {
        if (rpmSource == _lastDaemonRpmSource && ownName == _rpmSourceOwnName)
        {
            RevertRefusedTachPick(fresh);
            return;
        }
        _rpmSourceOwnName = ownName;
        if (rpmSource != _lastDaemonRpmSource)
        {
            _tachPickTicks = 0; // a value the daemon reports wins over a pick still waiting for it
            _lastDaemonRpmSource = rpmSource;
            _applyingRpmSource = true;
            SelectedTach = AvailableTachSensors.FirstOrDefault(o => o.Id == rpmSource);
            _applyingRpmSource = false;
        }
        // From one missing sensor to another leaves SelectedTach null - the texts change anyway.
        OnPropertyChanged(nameof(TachName));
        OnPropertyChanged(nameof(TachChipText));
        OnPropertyChanged(nameof(TachChipTone));
        RefreshPump();
    }

    /// <summary>
    /// The start point the daemon reported last - the base a save's MinPwm is compared with: a value still equal to it is
    /// one the user left alone, and the daemon keeps its own (a calibration may have set it meanwhile).
    /// </summary>
    public byte DaemonMinPwm => (byte)Math.Clamp(_lastDaemonMinPwm, 0, 255);

    /// <summary>
    /// Spiegelt den vom Daemon persistierten Anlaufpunkt (<see cref="FanConfig.MinPwm"/>) in die Zeile. Er ändert
    /// sich dort <b>ohne Zutun des Editors</b>, sobald eine Kalibrierung durchläuft - ohne dieses Nachziehen bliebe
    /// die Zeile auf dem alten Wert und das nächste Speichern schriebe das Kalibrier-Ergebnis stillschweigend
    /// wieder weg. Ein Snapshot mit unverändertem Wert wird ignoriert (schützt eine laufende Nutzer-Eingabe, wie
    /// bei <see cref="ApplyRpmSource"/>).
    /// </summary>
    /// <returns>
    /// Whether the daemon reported a new value - not whether the row changed: a draft that already shows the
    /// calibrated value leaves the row as it is, yet the controller still has to rebase baseline and history,
    /// which hold the old, lower start point. The controller tells a calibration from the echo of its own save.
    /// </returns>
    public bool ApplyDaemonMinPwm(int minPwm)
    {
        if (minPwm == _lastDaemonMinPwm)
            return false;
        _lastDaemonMinPwm = minPwm;

        if (minPwm != MinPwm)
            MinPwm = minPwm;
        return true;
    }

    /// <summary>
    /// A pick the daemon does not take - it refuses a sensor another fan is coupled to (only in a race: the list locks
    /// taken sensors), or the send failed - would stay selected for good, since an unchanged daemon value restores
    /// nothing. Once <see cref="TachPickGraceTicks"/> new ticks passed without the daemon reporting it, the selection goes
    /// back to the daemon's. Silently: the row then names the sensor the fan really reads from.
    /// </summary>
    private void RevertRefusedTachPick(bool fresh)
    {
        if (_tachPickTicks == 0)
            return;
        string? daemon = string.IsNullOrWhiteSpace(_lastDaemonRpmSource) ? null : _lastDaemonRpmSource;
        if (SelectedTach?.Id == daemon)
        {
            _tachPickTicks = 0; // picked back to what the daemon has
            return;
        }
        if (!fresh || --_tachPickTicks > 0)
            return;
        _applyingRpmSource = true;
        SelectedTach = AvailableTachSensors.FirstOrDefault(o => o.Id == daemon); // notifies the tacho texts itself
        _applyingRpmSource = false;
    }

    /// <summary>Nutzer-Auswahl des Tachos → dem Daemon die Zuordnung senden (Id <c>null</c> ⇒ löschen). Programmatische Änderungen (Snapshot) sind gegated.</summary>
    partial void OnSelectedTachChanged(TachSensorOption? value)
    {
        RefreshPump();
        if (_applyingRpmSource)
            return;
        _tachPickTicks = TachPickGraceTicks;
        _ = _sendSetTach?.Invoke(FanId, value?.Id);
    }

    // Min ≤ Max: the slider's thumbs and the steppers cannot cross, so this only takes on other paths (a start point
    // the daemon adopted above Max, a percent that rounds one raw step past the other bound) - and silently pulls the
    // other bound along. Max below its floor goes back to it, so the slider snaps there.
    partial void OnMaxPwmChanged(int value)
    {
        if (value < MaxFloorPwm)
        {
            MaxPwm = MaxFloorPwm;
            return;
        }
        if (value < MinPwm)
            MinPwm = value;
    }

    partial void OnMinPwmChanged(int value)
    {
        if (IsPump && value < PumpProtection.MinPwm)
        {
            MinPwm = PumpProtection.MinPwm; // the daemon never writes a pump lower
            return;
        }
        if (IsPump && value != PumpProtection.MinPwm)
            _minBeforePump = null;
        if (value > MaxPwm)
            MaxPwm = value;
        RefreshStop(); // the floor note compares the start point with Min
    }

    /// <summary>The language changed: the texts built here have to be read again (the lock reason comes from the controller).</summary>
    internal void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(LocationLabel));
        OnPropertyChanged(nameof(PositionChipName));
        OnPropertyChanged(nameof(SelectName));
        OnPropertyChanged(nameof(CalibrateTooltip));
        OnPropertyChanged(nameof(RecalibrateTooltip));
        OnPropertyChanged(nameof(IdentifyTooltip));
        OnPropertyChanged(nameof(CoupleSensorTooltip));
        OnPropertyChanged(nameof(PumpSwitchTooltip));
        OnPropertyChanged(nameof(StateChipText));
        OnPropertyChanged(nameof(ControlTooltip));
        OnPropertyChanged(nameof(ControlName));
        OnPropertyChanged(nameof(StopAtZeroName));
        RefreshStop();
        foreach (string text in new[]
                 {
                     nameof(MinPwmText), nameof(MaxPwmText), nameof(StartMarkerLabel), nameof(StartHintText),
                     nameof(StartHintAction), nameof(StartText), nameof(CalibrationChipText), nameof(CalibrateLabel),
                     nameof(CancelCalibrationLabel), nameof(TachName), nameof(TachChipText), nameof(CoupleLabel), nameof(PumpPinLabel),
                     nameof(CalibrationBadgeHint), nameof(ReadOnlyNote), nameof(CalibrationMismatchText), nameof(DeviceDesc),
                     nameof(PowerRangeDesc), nameof(MinTooltip), nameof(MaxTooltip), nameof(CalibrationDesc), nameof(ManualTooltip), nameof(ManualHint),
                     nameof(PowerSliderName),
                     nameof(ManualLockTooltip), nameof(StopSwitchTooltip),
                 })
            OnPropertyChanged(text);
        foreach (TachChoice choice in TachChoices)
            choice.NotifyLanguageChanged();
    }

    /// <summary>
    /// Setzt den editierbaren View-Zustand (Name/Position/Sichtbarkeit/PWM-Grenzen) aus der Config
    /// zurück - für „Verwerfen". <see cref="Selected"/> bleibt außen vor; die Kurven-Zuordnung stellt der
    /// Controller über das Neuladen der Kurven her. Null → die Discovery-Basis (<c>_base</c>).
    /// </summary>
    public void ApplyConfig(FanConfig? config)
    {
        FanConfig c = config ?? _base;
        Name = c.Name;
        Location = FanLocationOption.For(c.Location);
        Visible = !c.Hidden;
        IsPump = c.IsPump; // before MinPwm: the pump floor must not override the restored value
        MinPwm = c.MinPwm;
        SetStopFromOutside(c.StopAtZero); // a restored state, no move
        MaxPwm = c.MaxPwm;
        _minBeforePump = null; // a restored state is exact: no Min of an earlier switch to give back
    }

    public FanConfig ToConfig() => _base with
    {
        // An empty field is no own name here, so clearing a name is a change and switching the language is none. Saving
        // fills it with DefaultName first (CurveEditorController.FillEmptyNames) - what the placeholder showed.
        Name = string.IsNullOrWhiteSpace(Name) ? "" : Name.Trim(),
        AssignedCurveId = Selected?.Id,
        Location = Location.Value,
        Hidden = !Visible,
        IsPump = IsPump,
        StopAtZero = StopAtZero,
        MinPwm = (byte)Math.Clamp(MinPwm, 0, 255),
        MaxPwm = (byte)Math.Clamp(MaxPwm, 0, 255),
        Calibration = _calibration,
    };
}
