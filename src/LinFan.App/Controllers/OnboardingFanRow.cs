// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Localization;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.Controllers;

/// <summary>
/// A fan of the assistant's fans step: its name, position, whether LinFan controls it, where its calibration stands
/// and its live speed. Everything here is a draft until „Fertigstellen"; only identification and the pump marking (saved at
/// once, so no calibration runs a pump out) act right away.
/// </summary>
public partial class OnboardingFanRow : ObservableObject, ICalibrationFan
{
    private readonly Func<string, Task>? _sendIdentify;

    public string FanId { get; }

    /// <summary>The fan's own name - empty while it has none; then <see cref="DefaultName"/> is what Finish saves.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName), nameof(ControlName), nameof(StopAtZeroName), nameof(PumpName))]
    private string _name;

    /// <summary>„Lüfter N" (<see cref="DefaultFanNames"/>), set by the controller: placeholder of the name field.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName), nameof(ControlName), nameof(StopAtZeroName), nameof(PumpName))]
    private string _defaultName = "";

    /// <summary>The name every step shows: the own one, or the one Finish saves for an empty field.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? DefaultName : Name.Trim();

    /// <summary>The limit the daemon checks a name against - it rejects the whole config over a longer one.</summary>
    public int MaxNameLength => ConfigLimits.MaxTextLength;

    /// <summary>The backend can drive it (only then can it be calibrated, identified or left to hardware auto).</summary>
    public bool CanControl { get; }

    /// <summary>
    /// A water pump: LinFan always controls it (the control switch stays on), never below 30 % and never stops it. The
    /// assistant's pump switch; the controller saves every change of the user's right away.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PumpMarkingUnsaved), nameof(CanToggleManaged), nameof(ShowsStopAtZero), nameof(ShowsOutdatedNote),
        nameof(ControlTooltip))]
    private bool _isPump;

    /// <summary>
    /// Fresh ticks a move of the switch waits for the service to report it. The daemon takes a save over in its next tick, so
    /// after these no save of the row's is on its way any more: a report the service did not change confirms the move only
    /// then, and a marking still missing counts as not saved.
    /// </summary>
    internal const int EchoTicks = 5;

    // The marking the service reported last (its config).
    private bool _serviceIsPump;

    // The user's last move of the switch until the service reports that value - set by the move itself, never judged from
    // a difference to the service: a report from before the move (the same snapshot is applied every second, a save takes
    // up to a tick) may carry the very value the user switched back to.
    private bool? _userPending;
    private int _pendingTicks; // fresh ticks since the move
    // Earlier moves of either value that went out and were not confirmed when the user moved again. Saves land in order
    // (the daemon may skip one, never swap two), so a change to the wished value is only the wish's own echo when no
    // earlier move of that value is still out - otherwise it may be that one's, with the moves in between still to land.
    private bool _markingOut;
    private bool _unmarkingOut;
    private bool _pendingSendFailed;

    /// <summary>Counts the user's moves of the switch: tells a send's failure whether a newer move superseded it.</summary>
    internal int PumpMoves { get; private set; }

    /// <summary>
    /// Marked as a pump here, but the service does not surely run it as one: it does not protect it, so every device action
    /// of the assistant waits. Also while the service reports the marking but the user's move back to it is not confirmed
    /// yet - an un-marking sent before may still land. Un-marking alone locks nothing: until it arrives the service still
    /// protects the fan.
    /// </summary>
    public bool PumpMarkingUnsaved => _userPending == true || (IsPump && !_serviceIsPump);

    /// <summary>
    /// A move of the switch is on its way and the service has not reported it yet: the switch stays locked, so the row
    /// never has more than one save in flight - an echo of an earlier move (the daemon keeps only the newest pending save
    /// and may take two in turn) could otherwise confirm a later one and let the row follow a value the user left. Free
    /// again once the move did not go out or its echo is overdue: nothing of it is on its way, and switching off and on
    /// again is how to retry.
    /// </summary>
    internal bool PumpMoveUnconfirmed => _userPending is not null && !_pendingSendFailed && _pendingTicks < EchoTicks;

    /// <summary>The marking did not go out, or the service did not report it within <see cref="EchoTicks"/> fresh ticks.</summary>
    internal bool PumpSaveOverdue => _userPending == true && (_pendingSendFailed || _pendingTicks >= EchoTicks);

    /// <summary>The change of <see cref="IsPump"/> under way follows the service - nothing to save.</summary>
    internal bool FollowingService { get; private set; }

    /// <summary>
    /// Takes the marking the service reported (<see cref="FanConfig.IsPump"/> of its config). A move of the user's stays
    /// until the service reports that value - as a change (not while an earlier move to that value may still echo), or
    /// after <see cref="EchoTicks"/> fresh ticks; an un-marking the
    /// service does not take by then, or across a reconnect, gives way to the service's marking (the safe side) - one that
    /// did not go out at all stays for Skip and Finish to carry. A row
    /// without a move of the user's follows a change made elsewhere (the settings, the file), so neither Skip nor Finish
    /// sends the old value back.
    /// </summary>
    /// <param name="fresh">A new daemon tick, not the last snapshot applied again.</param>
    /// <param name="reconnected">The first snapshot after the connection was lost - a save may have been lost with it.</param>
    internal void ApplyServiceIsPump(bool isPump, bool fresh, bool reconnected = false)
    {
        bool changed = isPump != _serviceIsPump;
        _serviceIsPump = isPump;
        if (_userPending is { } wish)
        {
            if (fresh)
                _pendingTicks++;
            if (isPump == wish && ((changed && !(wish ? _markingOut : _unmarkingOut)) || _pendingTicks >= EchoTicks))
                Settle();
            else if (!wish && !_pendingSendFailed && (reconnected || _pendingTicks >= EchoTicks))
                GiveWayToService();
            OnPropertyChanged(nameof(PumpMarkingUnsaved));
            return;
        }
        if (changed)
            OnPropertyChanged(nameof(PumpMarkingUnsaved));
        Follow(isPump);
    }

    /// <summary>
    /// The save of move <paramref name="move"/> did not go out; the move stays the user's. A marking keeps its lock (and
    /// says so); an un-marking frees the switch - the service still protects the fan, and Skip or Finish carry the
    /// un-marking. Never switched back from here: this may run inside the switch's own write, whose binding would not show
    /// it. Nothing if the user moved the switch again since.
    /// </summary>
    internal void PumpSaveFailed(int move)
    {
        if (move == PumpMoves && _userPending is not null)
            _pendingSendFailed = true;
    }

    private void Settle()
    {
        _userPending = null;
        _markingOut = _unmarkingOut = false;
    }

    private void GiveWayToService()
    {
        Settle();
        OnPropertyChanged(nameof(PumpMarkingUnsaved));
        Follow(_serviceIsPump);
    }

    private void Follow(bool isPump)
    {
        if (IsPump == isPump)
            return;
        FollowingService = true;
        try
        {
            IsPump = isPump;
        }
        finally
        {
            FollowingService = false;
        }
    }

    // A pump is never left to hardware auto (its firmware curve may stop it): LinFan takes it over before the marking shows,
    // so the controller's handling of IsManaged (the automatic „Nicht angeschlossen" goes) runs first.
    partial void OnIsPumpChanging(bool value)
    {
        if (value)
            IsManaged = true;
    }

    partial void OnIsPumpChanged(bool value)
    {
        // Before PropertyChanged: the controller locks in its handler and judges the lock on this.
        if (!FollowingService)
        {
            if (_userPending is { } earlier && !_pendingSendFailed)
            {
                if (earlier)
                    _markingOut = true;
                else
                    _unmarkingOut = true;
            }
            _userPending = value;
            _pendingTicks = 0;
            _pendingSendFailed = false;
            PumpMoves++;
        }
        if (value)
        {
            SetStop(false); // a pump never stops - also not by a preset or an earlier move of the user's
            StopPresetOn = false;
        }
        // A pump is measured differently (from full power down to 30 %, never stopped): a result from before says nothing.
        if (CalibrationState is not (OnboardingCalibrationState.Coupling or OnboardingCalibrationState.Running))
            CalibrationState = OnboardingCalibrationState.Pending;
    }

    /// <summary>
    /// Why the pump switch cannot change right now (offline, a calibration, identification or coupling running, an
    /// un-marking of this row on its way); empty when it can. A dry run does not lock it: the marking is a setting, no device
    /// action. Set by the controller.
    /// </summary>
    public string PumpSwitchBlockedReason
    {
        get => _pumpSwitchBlockedReason;
        set
        {
            if (!SetProperty(ref _pumpSwitchBlockedReason, value))
                return;
            OnPropertyChanged(nameof(CanTogglePump));
            OnPropertyChanged(nameof(PumpTooltip));
        }
    }

    private string _pumpSwitchBlockedReason = "";

    /// <summary>The pump switch can change: at every fan LinFan can drive, in every build and case type.</summary>
    public bool CanTogglePump => CanControl && PumpSwitchBlockedReason.Length == 0;

    /// <summary>What the switch does - or, while it is locked, why.</summary>
    public string PumpTooltip => PumpSwitchBlockedReason.Length > 0 ? PumpSwitchBlockedReason : Localizer.Instance["Onboarding.PumpTooltip"];

    /// <summary>Accessible name of the switch („Fan 2 is a water pump“).</summary>
    public string PumpName => Localizer.Instance.Format("Onboarding.PumpName", DisplayName);

    /// <summary>Live speed and power - the schema and the list show them. Never driven from here.</summary>
    public ManualControl Live { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanFlip), nameof(DirectionIndex), nameof(StatusText))]
    private FanLocationOption _location;

    /// <summary>
    /// The fan read a speed above 0 since its position last changed (latched, see <see cref="FanAssignRow.HasTurned"/>).
    /// </summary>
    public bool HasTurned { get; private set; }

    /// <summary>A fan turns on an output marked as not connected: the airflow step says so instead of changing the position.</summary>
    public bool TurnsOnEmptyMark => HasTurned && AirflowTuneService.IsNotConnected(Location.Value);

    /// <summary>
    /// The assistant set „Nicht angeschlossen" itself (see <c>OnboardingController.AutoMark</c>) - the row says what LinFan
    /// measured („Kein Lüfter erkannt") and how to take it back, instead of claiming the header is empty.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private bool _isAutoMarked;

    /// <summary>What the automatic mark means and the way back - naming the control switch by its own label.</summary>
    public string AutoMarkedNote => Localizer.Instance.Format("Onboarding.AutoMarkedNote", Localizer.Instance["Onboarding.ControlLabel"]);

    partial void OnLocationChanged(FanLocationOption value) => HasTurned = false;

    /// <summary>The fan read a speed above 0 since the row exists (see <see cref="FanAssignRow.SpeedSeen"/>).</summary>
    [ObservableProperty] private bool _speedSeen;

    /// <summary>
    /// LinFan controls the fan (the „Von LinFan steuern" switch); off = hardware auto, saved as
    /// <see cref="FanConfig.Hidden"/>. Only meaningful for a fan that can be controlled.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLeftAlone), nameof(Status), nameof(StatusText), nameof(ControlTooltip), nameof(ShowsStopAtZero),
        nameof(ShowsOutdatedNote))]
    [NotifyCanExecuteChangedFor(nameof(IdentifyCommand))]
    private bool _isManaged;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status), nameof(StatusText))]
    private OnboardingCalibrationState _calibrationState;

    /// <summary>The controller's calibration runs (for the waiting fans' text).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private bool _sequenceRuns;

    string ICalibrationFan.LiveRpmText => Live.LiveRpm;

    /// <summary>A controllable fan LinFan leaves to hardware auto.</summary>
    public bool IsLeftAlone => CanControl && !IsManaged;

    // ── Silent stop ──

    /// <summary>The silent stop's switch (<c>SilentStop.Label</c>, <see cref="FanConfig.StopAtZero"/>), as Finish saves it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggleStopAtZero), nameof(StopAtZeroNote), nameof(HasStopAtZeroNote), nameof(ShowsStopAtZero),
        nameof(ShowsOutdatedNote))]
    private bool _stopAtZero;

    /// <summary>The user moved the switch in this run: from then on no preset touches it.</summary>
    internal bool StopTouched { get; private set; }

    /// <summary>The switch holds a value of this run (the user's or a preset's) - Finish saves it; otherwise the service's.</summary>
    internal bool StopFromRun { get; private set; }

    /// <summary>The switch is on because a preset put it there (it may take that back; never a value of the config's).</summary>
    internal bool StopPresetOn { get; private set; }

    private bool _presetting; // the change comes from the controller (config, preset), not from the user

    partial void OnStopAtZeroChanged(bool value)
    {
        if (_presetting)
            return;
        StopTouched = true;
        StopFromRun = true;
        StopPresetOn = false;
    }

    /// <summary>The config's value when the row is built - no move of the user's, nothing Finish has to save.</summary>
    internal void InitStopAtZero(bool on) => SetStop(on);

    /// <summary>The suggestion after a calibration in this run: switches on, or takes back an on it set itself.</summary>
    internal void PresetStopAtZero(bool on)
    {
        if (on == StopAtZero || (!on && !StopPresetOn))
            return;
        SetStop(on);
        StopFromRun = true;
        StopPresetOn = on;
    }

    private void SetStop(bool on)
    {
        _presetting = true;
        StopAtZero = on;
        _presetting = false;
    }

    /// <summary>The fan could stop now (<see cref="SilentStop.IsEligible"/>, judged by the controller from the service's state).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggleStopAtZero), nameof(StopAtZeroNote), nameof(HasStopAtZeroNote), nameof(ShowsStopAtZero),
        nameof(ShowsOutdatedNote))]
    private bool _stopEligible;

    // What the note names when the fan could not stop: the service's config of the fan (with the draft's pump marking) and
    // the sensor it is read from now.
    private FanConfig? _stopConfig;
    private string? _stopTachometer;
    private int? _serviceRevision;

    /// <summary>The stored calibration predates what the silent stop needs - the row and the detail ask for a new one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(ShowsOutdatedNote))]
    private bool _calibrationOutdated;

    /// <summary>
    /// Why the row says „Neu kalibrieren", where the silent-stop block (whose note would say it) is hidden.
    /// </summary>
    public bool ShowsOutdatedNote => CalibrationOutdated && !ShowsStopAtZero;

    /// <summary>
    /// The switch shows only where it means something: a fan LinFan drives that could stop, or one switched on already (to
    /// switch it off). Never for a pump. The settings show the locked switch with its reason instead.
    /// </summary>
    public bool ShowsStopAtZero => CanControl && IsManaged && !IsPump && (StopEligible || StopAtZero);

    /// <summary>On where the fan could stop; off always.</summary>
    public bool CanToggleStopAtZero => CanControl && (StopAtZero || StopEligible);

    public string StopAtZeroNote => !CanControl || StopEligible || _stopConfig is not { } config
        ? ""
        : SilentStopReason.Note(config, config.IsPump, _stopTachometer, StopAtZero, _serviceRevision);

    public bool HasStopAtZeroNote => StopAtZeroNote.Length > 0;

    public string StopAtZeroName => Localizer.Instance.Format("SilentStop.SwitchName", DisplayName);

    /// <summary>Takes the service's state of the fan - its config and the sensor it is read from now; notifies only on a change.</summary>
    /// <param name="serviceRevision">The revision the service measures with - what „outdated" is judged against.</param>
    /// <param name="outdated">The fan asks for a recalibration (<see cref="SilentStopReason.IsOutdated(MonitorSnapshot, FanReading, FanConfig?)"/>).</param>
    internal void ApplyStopState(bool eligible, FanConfig config, string? tachometer, int? serviceRevision, bool outdated)
    {
        CalibrationOutdated = outdated;
        bool same = eligible == StopEligible && tachometer == _stopTachometer && config == _stopConfig
            && serviceRevision == _serviceRevision;
        _stopConfig = config;
        _stopTachometer = tachometer;
        _serviceRevision = serviceRevision;
        if (same)
            return;
        StopEligible = eligible;
        OnPropertyChanged(nameof(StopAtZeroNote));
        OnPropertyChanged(nameof(HasStopAtZeroNote));
    }

    /// <summary>The switch can change - never for a pump.</summary>
    public bool CanToggleManaged => CanControl && !IsPump;

    public string ControlTooltip => Localizer.Instance[
        IsPump ? "FanSections.ControlPumpTooltip"
        : IsManaged ? "FanSections.ControlOnTooltip"
        : "FanSections.ControlOffTooltip"];

    /// <summary>Accessible name of the switch („Von LinFan steuern: Front oben").</summary>
    public string ControlName => Localizer.Instance.Format("FanSections.ControlName", DisplayName);

    /// <summary>What the list's icon and the detail line show.</summary>
    public OnboardingFanStatus Status =>
        !CanControl ? OnboardingFanStatus.ReadOnly
        : !IsManaged ? OnboardingFanStatus.LeftAlone
        : CalibrationState switch
        {
            OnboardingCalibrationState.Coupling => OnboardingFanStatus.Coupling,
            OnboardingCalibrationState.Running => OnboardingFanStatus.Running,
            OnboardingCalibrationState.Done => OnboardingFanStatus.Done,
            OnboardingCalibrationState.NoTacho => OnboardingFanStatus.NoTacho,
            OnboardingCalibrationState.Ambiguous => OnboardingFanStatus.Ambiguous,
            OnboardingCalibrationState.Failed => OnboardingFanStatus.Failed,
            _ => OnboardingFanStatus.Uncalibrated,
        };

    /// <summary>„kalibriert", „Anlauf messen", „Hardware-Auto" … - stays after the sequence, so a skipped fan shows why.</summary>
    public string StatusText => Status switch
    {
        OnboardingFanStatus.ReadOnly => Localizer.Instance["OnboardingFanRow.ReadOnly"],
        OnboardingFanStatus.LeftAlone => Localizer.Instance[
            IsAutoMarked ? "OnboardingFanRow.NoFanFound"
            : AirflowTuneService.IsNotConnected(Location.Value) ? "FanLocationOption.NotConnected"
            : "FanSections.ChipHardwareAuto"],
        OnboardingFanStatus.Coupling => Localizer.Instance["OnboardingFanRow.Coupling"],
        OnboardingFanStatus.Running => Localizer.Instance["OnboardingFanRow.Calibrating"],
        OnboardingFanStatus.Done => Localizer.Instance["OnboardingFanRow.Done"],
        OnboardingFanStatus.NoTacho => Localizer.Instance["OnboardingFanRow.NoTacho"],
        OnboardingFanStatus.Ambiguous => Localizer.Instance["OnboardingFanRow.Ambiguous"],
        OnboardingFanStatus.Failed => Localizer.Instance["OnboardingFanRow.Failed"],
        // A calibration from an older version: the row says what to do about it (ShowsOutdatedNote or the stop note says why).
        _ => Localizer.Instance[SequenceRuns ? "OnboardingFanRow.Waiting"
            : CalibrationOutdated ? "SilentStop.OutdatedChip" : "OnboardingFanRow.Uncalibrated"],
    };

    /// <summary>The position is a case edge - the „Einlass | Auslass" switch (the controller hides it outside the schema).</summary>
    public bool CanFlip => CaseSchema.CanFlip(Location.Value);

    /// <summary>„Einlass | Auslass": 0 = intake, 1 = exhaust. Writing flips the direction.</summary>
    public int DirectionIndex
    {
        get => FanLocationOption.DirectionOf(Location.Value) == AirflowDirection.Exhaust ? 1 : 0;
        set
        {
            if (CanFlip && value is 0 or 1 && value != DirectionIndex)
                Location = FanLocationOption.For(CaseSchema.Flip(Location.Value));
        }
    }

    /// <param name="name">The fan's own name from the config; empty if it has none.</param>
    /// <param name="isManaged">LinFan controls it (the config's <see cref="FanConfig.Hidden"/> inverted); a pump always.</param>
    public OnboardingFanRow(string fanId, string name, FanLocation location = FanLocation.Unspecified,
                            bool canControl = false, Func<string, Task>? sendIdentify = null, bool isPump = false,
                            bool isManaged = true)
    {
        FanId = fanId;
        _name = name;
        CanControl = canControl;
        _isPump = isPump;
        _serviceIsPump = isPump;
        _isManaged = isManaged || isPump;
        _sendIdentify = sendIdentify;
        Live = new ManualControl(fanId, canControl, sendManual: null, sendAuto: null);
        _location = FanLocationOption.For(location);
    }

    /// <summary>Mirrors live speed and power (every tick).</summary>
    public void SetLive(double? rpm, byte? pwm)
    {
        Live.SetLiveRpm(rpm);
        Live.SetLivePwm(pwm);
        if (rpm > 0)
        {
            HasTurned = true;
            SpeedSeen = true;
        }
    }

    /// <summary>
    /// Why the fan cannot be identified right now: the daemon would refuse it (see <see cref="DeviceActionBlock"/>), or the
    /// assistant holds it back while a pump marking is not with the service yet (the daemon would run it and throttle the
    /// pump); empty when it can. Set by the controller every tick and at once when a marking changes.
    /// </summary>
    public string DeviceActionsBlockedReason
    {
        get => _deviceActionsBlockedReason;
        set
        {
            if (!SetProperty(ref _deviceActionsBlockedReason, value))
                return;
            OnPropertyChanged(nameof(IdentifyTooltip));
            IdentifyCommand.NotifyCanExecuteChanged();
        }
    }

    private string _deviceActionsBlockedReason = "";

    public string IdentifyTooltip => DeviceActionsBlockedReason.Length > 0
        ? DeviceActionsBlockedReason
        : Localizer.Instance["Onboarding.IdentifyTooltip"];

    [RelayCommand(CanExecute = nameof(CanIdentify))]
    private Task Identify() => CanIdentify() ? _sendIdentify?.Invoke(FanId) ?? Task.CompletedTask : Task.CompletedTask;

    // A fan on hardware auto is LinFan's no longer - it is not spun up from here.
    private bool CanIdentify() => CanControl && IsManaged && DeviceActionsBlockedReason.Length == 0;

    /// <summary>The language changed: the texts built here have to be read again.</summary>
    internal void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(IdentifyTooltip));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ControlTooltip));
        OnPropertyChanged(nameof(ControlName));
        OnPropertyChanged(nameof(StopAtZeroNote));
        OnPropertyChanged(nameof(StopAtZeroName));
        OnPropertyChanged(nameof(AutoMarkedNote));
        OnPropertyChanged(nameof(PumpTooltip));
        OnPropertyChanged(nameof(PumpName));
    }
}
