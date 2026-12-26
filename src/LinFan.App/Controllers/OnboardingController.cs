// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;

namespace LinFan.App.Controllers;

/// <summary>
/// Controller of the setup assistant: welcome → fans (calibrate and place them in one step) → airflow &amp; profile → done.
/// Everything but calibration, identification, the pump marking (saved at once, see <see cref="SendPumpMarkingAsync"/>) and
/// the theme (an app setting, applied right away) is a draft that
/// „Fertigstellen" saves. Testable through delegates -
/// no IpcLiveMonitor type.
/// </summary>
public partial class OnboardingController : ObservableObject
{
    // The fan-by-fan calibration (coupling first when wired) - the settings run the same one.
    private readonly CalibrationSequence _sequence;
    private readonly Func<AppConfig, Task<bool>> _sendConfig;
    private readonly Action _onClose;
    private readonly Func<string, Task>? _sendIdentify;

    // Latch: keeps Skip from sending again what a finish or skip already sent.
    private bool _closeSent;

    // The assistant's own last save and the fresh connected ticks since: until the service has had time to take it over
    // (the next tick, a calibration result first), a snapshot may still show the config from before it - a save built on
    // that would send the older config back over it (an un-done finish, OnboardingCompleted lost).
    private AppConfig? _ownSave;
    private int _ticksSinceOwnSave;

    // Done is reachable once „Fertigstellen" saved - going back from it to change something stays possible.
    private bool _finished;

    // Wird beim ersten Apply befüllt und danach nur noch für Live-Updates genutzt
    private bool _populated;
    // The detected fans and sensors the lists were built from, and whether the user went past the welcome page: until
    // then the lists hold no draft, so hardware that appears (a sensor driver loaded from the welcome page) rebuilds them.
    private string _populatedHardware = "";
    private bool _leftWelcome;
    private MonitorSnapshot? _cachedSnapshot;

    // The selection follows the fan being measured until the user takes it over - picks another fan or types a name.
    // Moving it under a name being typed would send the next keystrokes into another fan's name.
    private bool _selectionFollowsSequence;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStepper))]
    private OnboardingStep _currentStep = OnboardingStep.Welcome;

    /// <summary>The step indicator - not on the welcome page, which is not one of the three steps.</summary>
    public bool ShowStepper => CurrentStep != OnboardingStep.Welcome;

    /// <summary>
    /// Where the daemon moved an unusable configuration, which is why this assistant opened - the welcome page says
    /// so. Kept for the assistant's lifetime: the daemon drops the report with the first saved change, which may come
    /// from this very assistant (a calibration).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfigSetAsideNote), nameof(HasConfigSetAsideNote))]
    private string? _configSetAsidePath;

    public string? ConfigSetAsideNote => ConfigSetAsidePath is { } path
        ? Localizer.Instance.Format("Onboarding.ConfigSetAside", path)
        : null;

    public bool HasConfigSetAsideNote => ConfigSetAsidePath is not null;

    /// <summary>The daemon runs dry (without the rights to write fans) - the fans step says so.</summary>
    [ObservableProperty] private bool _isDryRun;

    /// <summary>
    /// Why calibration, coupling and identification cannot start right now: the daemon would refuse them (offline, dry run,
    /// a device action running - see <see cref="DeviceActionBlock"/>; the sequence would otherwise wait 60 s per fan for
    /// results that never come), or the assistant holds them back while a pump marking is not with the service yet (the
    /// daemon would run them and stop or throttle the pump). Empty when they can.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CalibrateAllCommand), nameof(CalibrateSelectedCommand))]
    [NotifyPropertyChangedFor(nameof(CalibrateTooltip), nameof(CalibrateSelectedTooltip), nameof(ShowCalibrationDuration))]
    private string _deviceActionsBlockedReason = "";

    /// <summary>
    /// The lock's reason while it is the pump marking's (<see cref="DeviceActionsBlockedReason"/>), shown in the calibration
    /// card in the pump hint's place; empty otherwise.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPumpLockNote), nameof(ShowsPumpLockPending), nameof(ShowCalibrationDuration),
        nameof(ShowsPumpNoteSlot))]
    private string _pumpLockNote = "";

    public bool HasPumpLockNote => PumpLockNote.Length > 0;

    /// <summary>The pump marking's lock holds because a marking did not go out or did not come back in time.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsPumpLockPending), nameof(ShowsPumpNoteSlot))]
    private bool _pumpLockFailed;

    public bool ShowsPumpLockPending => HasPumpLockNote && !PumpLockFailed;

    /// <summary>
    /// The calibration card's slot for the pump notes. Before the first run it keeps its height while they come and go with
    /// the pump switch - the switch must not move under the pointer. After a run only the marking's lock can show a note
    /// there: the slot is gone until it does, instead of an empty band under the result. Marking a pump then moves the
    /// switches down while the lock holds, which puts "Controlled by LinFan" under the pointer - locked for a pump.
    /// </summary>
    public bool ShowsPumpNoteSlot => HasControllableFans
        && (CalibrationEnd == OnboardingCalibrationCard.Idle || HasPumpLockNote || PumpLockFailed);

    // The airflow notices offer „Kalibrieren" only while it can start.
    partial void OnDeviceActionsBlockedReasonChanged(string value)
    {
        if (CurrentStep == OnboardingStep.Airflow)
            RefreshAirflow();
    }

    /// <summary>
    /// No fan is controllable because the driver locks fan control (ThinkPad without <c>fan_control=1</c>) - the
    /// fans step names the fix instead of only "no controllable fans".
    /// </summary>
    [ObservableProperty] private bool _driverLocked;

    /// <summary>The step indicator, which is also the navigation; updated by <see cref="RebuildSteps"/>.</summary>
    public ObservableCollection<OnboardingStepItem> Steps { get; } = new();

    private static readonly (OnboardingStep Step, string LabelKey)[] StepLabels =
    [
        (OnboardingStep.Fans, "OnboardingCtrl.StepFans"),
        (OnboardingStep.Airflow, "OnboardingCtrl.StepAirflow"),
        (OnboardingStep.Done, "OnboardingCtrl.StepDone"),
    ];

    // ── Calibration ─────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CalibrationTitle), nameof(CalibrationText), nameof(CanStartCalibration),
        nameof(CanRecalibrate), nameof(CalibrationCard), nameof(CalibrationQuestion), nameof(ShowCalibrationDuration),
        nameof(ShowCalibrationPumpHint))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(BackCommand), nameof(GoToStepCommand), nameof(StopCalibrationCommand),
        nameof(CalibrateSelectedCommand))]
    private bool _isCalibrating;

    // How the last sequence ended: ran through, or stopped with „Abbrechen".
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CalibrationTitle), nameof(CalibrationText), nameof(CanStartCalibration), nameof(CanRecalibrate),
        nameof(CalibrationCard), nameof(ShowCalibrationDuration), nameof(ShowCalibrationPumpHint), nameof(ShowsPumpNoteSlot))]
    private OnboardingCalibrationCard _calibrationEnd;

    /// <summary>The running phase ("Measuring at 47 % power, 830 RPM") or the last event of the sequence.</summary>
    public string CalibrationProgress => _sequence.Progress;

    [ObservableProperty] private string _statusMessage = "";

    /// <summary>Position of the fan being calibrated in the sequence (1-based; 0 = none yet).</summary>
    public int CalibrationFanIndex => _sequence.FanIndex;

    /// <summary>The number of fans of the running sequence.</summary>
    public int CalibrationFanCount => _sequence.FanCount;

    /// <summary>Overall progress of the sequence in percent (0..100): the fans done plus the share of the current one.</summary>
    public double CalibrationOverallProgress => _sequence.OverallProgress;

    /// <summary>The card's state (its icon): running, or how the last run ended.</summary>
    public OnboardingCalibrationCard CalibrationCard => IsCalibrating ? OnboardingCalibrationCard.Running
        : CalibrationEnd == OnboardingCalibrationCard.Finished && !AnyMeasured ? OnboardingCalibrationCard.NothingMeasured
        : CalibrationEnd;

    /// <summary>„Kalibrieren" - before a run and after one was stopped.</summary>
    public bool CanStartCalibration => !IsCalibrating && CalibrationEnd != OnboardingCalibrationCard.Finished;

    /// <summary>„Neu kalibrieren" - after a run went through.</summary>
    public bool CanRecalibrate => !IsCalibrating && CalibrationEnd == OnboardingCalibrationCard.Finished;

    /// <summary>
    /// "This takes a few minutes": before the first run while it can start, and while one runs - not beside a button that
    /// is locked (offline, dry run, no fan LinFan drives). Through the pump marking's lock it stays: that lock comes and
    /// goes with the pump switch, and the line going with it would move the switch under the pointer.
    /// </summary>
    public bool ShowCalibrationDuration =>
        IsCalibrating || (CalibrationEnd == OnboardingCalibrationCard.Idle && (CanCalibrateAll() || HasPumpLockNote));

    public string CalibrateTooltip => DeviceActionsBlockedReason.Length > 0
        ? DeviceActionsBlockedReason
        : Localizer.Instance["Onboarding.CalibrateTooltip"];

    /// <summary>The card's headline: „Kalibrierung (empfohlen)", „Lüfter 2 von 5", „fertig: 4 von 5", „abgebrochen".</summary>
    public string CalibrationTitle =>
        IsCalibrating ? CalibrationWording.RunningTitle(_sequence)
        : CalibrationEnd switch
        {
            OnboardingCalibrationCard.Finished => FinishedTitle(),
            OnboardingCalibrationCard.Stopped => Localizer.Instance["OnboardingCtrl.CalibrationStoppedTitle"],
            _ => Localizer.Instance["OnboardingCtrl.CalibrationIdleTitle"],
        };

    /// <summary>The card's text below the headline (not while it runs - then <see cref="CalibrationQuestion"/>).</summary>
    public string CalibrationText => CalibrationEnd switch
    {
        OnboardingCalibrationCard.Finished => FinishedText(),
        OnboardingCalibrationCard.Stopped => StoppedText(),
        // One fan has nothing to tell apart; a laptop has no schema to place them in.
        _ => Localizer.Instance[ManagedFans.Count == 1 ? "OnboardingCtrl.CalibrationIdleTextSingle"
            : IsLaptop ? "OnboardingCtrl.CalibrationIdleTextLaptop"
            : "OnboardingCtrl.CalibrationIdleText"],
    };

    /// <summary>
    /// „Wasserkühlung? Pumpe zuerst markieren" as a line of its own: before the first run, while no pump is marked - a
    /// calibration would run an unmarked pump out like a fan. Not in a laptop, which has no water cooling to speak of.
    /// </summary>
    public bool ShowCalibrationPumpHint => !IsCalibrating && CalibrationEnd == OnboardingCalibrationCard.Idle && !IsLaptop
        && ControllableFans.Count > 0 && !ControllableFans.Any(f => f.IsPump);

    /// <summary>While it runs: the fan being measured, and where the schema puts it („Wo sitzt er?").</summary>
    public string CalibrationQuestion
    {
        get
        {
            if (!IsCalibrating || _sequence.CurrentFan is not OnboardingFanRow fan)
                return "";
            // A click in the schema places the selected fan: no "click its place" while that is another one. A pump's run
            // starts at full power and slows down, it never stops: its own texts (no run starts before the service has the
            // row's marking).
            string pump = fan.IsPump ? "Pump" : "";
            return IsLaptop
                ? Localizer.Instance.Format("OnboardingCtrl.CalibrationMeasuring" + pump, fan.DisplayName)
                : !ReferenceEquals(SelectedFan, fan)
                ? Localizer.Instance.Format("OnboardingCtrl.CalibrationPickToPlace" + pump, fan.DisplayName)
                : fan.Location.Value == FanLocation.Unspecified
                ? Localizer.Instance.Format("OnboardingCtrl.CalibrationWhere" + pump, fan.DisplayName)
                : Localizer.Instance.Format("OnboardingCtrl.CalibrationHere" + pump, fan.DisplayName, CaseSchema.FullName(fan.Location.Value, CaseType));
        }
    }

    private int CalibratedCount => ManagedFans.Count(IsMeasured);

    private static bool IsMeasured(OnboardingFanRow fan) => fan.CalibrationState == OnboardingCalibrationState.Done;

    // Of the last run - also a fan LinFan no longer drives: it was measured all the same.
    private bool AnyMeasured => _sequence.Fans.OfType<OnboardingFanRow>().Any(IsMeasured);

    // The fans of the last run LinFan still drives: its result is about them, not about fans it never touched.
    private List<OnboardingFanRow> RunFans => _sequence.Fans.OfType<OnboardingFanRow>().Where(f => f.IsManaged).ToList();

    private string FinishedTitle()
    {
        List<OnboardingFanRow> run = RunFans;
        return !AnyMeasured ? Localizer.Instance["OnboardingCtrl.CalibrationNoneTitle"]
            : run.Count <= 1 ? Localizer.Instance["OnboardingCtrl.CalibrationFinishedTitleOne"]
            : Localizer.Instance.Format("OnboardingCtrl.CalibrationFinishedTitle" + CalibrationWording.Mix(run.Count, run.Count(f => f.IsPump)),
                run.Count(IsMeasured), run.Count);
    }

    // Fans, pumps or both - a marked pump is not counted as a fan (see CalibrationWording).
    private string ManagedMix()
    {
        List<OnboardingFanRow> managed = ManagedFans;
        return CalibrationWording.Mix(managed.Count, managed.Count(f => f.IsPump));
    }

    private string StoppedText()
    {
        List<OnboardingFanRow> managed = ManagedFans;
        if (managed.Count != 1)
            return Localizer.Instance.Format("OnboardingCtrl.CalibrationStoppedText" + ManagedMix(), CalibratedCount, managed.Count);
        // One device: named, no „0 of 1 fans".
        return managed[0].CalibrationState == OnboardingCalibrationState.Done
            ? Localizer.Instance["OnboardingCtrl.CalibrationFinishedText"]
            : Localizer.Instance.Format("OnboardingCtrl.CalibrationStoppedTextOne", managed[0].DisplayName);
    }

    private string FinishedText()
    {
        List<OnboardingFanRow> run = RunFans;
        string unclear = Names(OnboardingCalibrationState.Ambiguous, OnboardingCalibrationState.NoTacho);
        string failed = Names(OnboardingCalibrationState.Failed);
        var lines = new List<string>();
        if (unclear.Length > 0)
            lines.Add(Localizer.Instance.Format("OnboardingCtrl.CalibrationUnclearText", unclear));
        if (failed.Length > 0)
            lines.Add(Localizer.Instance.Format("OnboardingCtrl.CalibrationFailedText", failed));
        return lines.Count > 0 ? string.Join(" ", lines)
            : Localizer.Instance[AnyMeasured ? "OnboardingCtrl.CalibrationFinishedText" : "OnboardingCtrl.CalibrationNoneText"];

        string Names(params OnboardingCalibrationState[] states) => string.Join(", ", run
            .Where(f => states.Contains(f.CalibrationState))
            .Select(f => Localizer.Instance.Format("Onboarding.Quoted", f.DisplayName)));
    }

    /// <summary>Steuerbare Lüfter - Grundlage der Kalibrierung. Teilmenge von <see cref="Fans"/> (gleiche Instanzen).</summary>
    public ObservableCollection<OnboardingFanRow> ControllableFans { get; } = new();

    /// <summary>Alle erkannten Lüfter (ausgeblendete Nur-Lese-Lüfter nicht).</summary>
    public ObservableCollection<OnboardingFanRow> Fans { get; } = new();

    // The fans LinFan will drive: controllable and not left to hardware auto.
    private List<OnboardingFanRow> ManagedFans => ControllableFans.Where(f => f.IsManaged).ToList();

    // ── Fans step: schema, list, the selected fan ───────────────────────────────

    /// <summary>
    /// The fan the schema places and the detail area shows; follows the fan being calibrated until the user picks another
    /// one or renames it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedFan), nameof(SchemaName), nameof(CalibrateSelectedLabel),
        nameof(CalibrateSelectedTooltip))]
    [NotifyCanExecuteChangedFor(nameof(CalibrateSelectedCommand))]
    private OnboardingFanRow? _selectedFan;

    public bool HasSelectedFan => SelectedFan is not null;

    /// <summary>
    /// The selected fan sits at a case edge of the type - „Einlass | Auslass" applies. Not in a laptop: its step asks only
    /// what a fan cools.
    /// </summary>
    public bool SelectedCanFlip =>
        !IsLaptop && SelectedFan is { } fan && fan.CanFlip && CaseSchema.IsInSchema(fan.Location.Value, CaseType);

    /// <summary>The selected fan's position in the case type („Gehäuse vorn · Einlass", „Ohne Position").</summary>
    public string SelectedLocationLabel => SelectedFan is { } fan ? CaseSchema.FullName(fan.Location.Value, CaseType) : "";

    /// <summary>The schema's accessible name („Einbau-Position von „CPU"").</summary>
    public string SchemaName => Localizer.Instance.Format("Onboarding.SchemaName", SelectedFan?.DisplayName ?? "");

    /// <summary>
    /// The case type the positions are picked in - from the config, chosen on the welcome page; Finish keeps it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CaseTypeLabel), nameof(CaseCaption), nameof(IsLaptop), nameof(SelectedCaseTypeOption),
        nameof(WelcomeStepsText), nameof(AirflowTitle), nameof(AirflowIntro), nameof(CalibrationText), nameof(CalibrationQuestion),
        nameof(ShowCalibrationPumpHint))]
    private CaseType _caseType;

    public string CaseTypeLabel => CaseTypeText.Name(CaseType);

    public string CaseCaption => CaseTypeText.Caption(CaseType);

    /// <summary>The welcome page's „Was für ein Gerät?" switch.</summary>
    public IReadOnlyList<CaseTypeOption> CaseTypeOptions { get; } = CaseTypeOption.Build();

    public CaseTypeOption SelectedCaseTypeOption
    {
        get => CaseTypeOptions.First(o => o.Value == CaseType);
        set
        {
            if (value is null || value.Value == CaseType)
                return;
            _caseTypeChosen = true;
            CaseType = value.Value;
        }
    }

    // The user picked a type on the welcome page - the first snapshot (it may come later) must not replace it.
    private bool _caseTypeChosen;

    // The case type is the user's pick, a saved run's or the firmware's - only then the assistant presets the silent stop.
    private bool _caseTypeKnown;

    /// <summary>
    /// A laptop needs no schema and no balance: its fans blow straight out. The fans step asks only what each one cools,
    /// the airflow step is the profile alone.
    /// </summary>
    public bool IsLaptop => CaseType == CaseType.Laptop;

    public string WelcomeStepsText => Localizer.Instance[IsLaptop ? "Onboarding.WelcomeStepsLaptop" : "Onboarding.WelcomeSteps"];

    public string AirflowTitle => Localizer.Instance[IsLaptop ? "Onboarding.ProfileStepTitle" : "Onboarding.AirflowTitle"];

    /// <summary>
    /// The selected fan's „Kühlt: CPU | GPU | Beides" in a laptop. Any position but the CPU and GPU fans reads as both
    /// and is saved as „Sonstige" (<see cref="DraftLocation"/>; its curve follows the hotter of the two); a pick writes
    /// the CPU or GPU fan, or „Sonstige" for both.
    /// </summary>
    public int SelectedCoolsIndex
    {
        get => SelectedFan?.Location.Value switch
        {
            FanLocation.CpuCooler => 0,
            FanLocation.GpuCooler => 1,
            _ => 2,
        };
        set
        {
            if (SelectedFan is not { } fan || value == SelectedCoolsIndex)
                return;
            SetSelectedLocation(value switch
            {
                0 => FanLocation.CpuCooler,
                1 => FanLocation.GpuCooler,
                _ => FanLocation.Other,
            });
        }
    }

    /// <summary>The schema of the fans step: the zones are the choice for the selected fan.</summary>
    [ObservableProperty] private IReadOnlyList<CaseZone> _schemaZones = [];

    [ObservableProperty] private IReadOnlyList<CaseZone> _schemaTray = [];

    /// <summary>The position menu of the selected fan (the way by keyboard).</summary>
    [ObservableProperty] private IReadOnlyList<MenuChoice> _positionMenu = [];

    // ── Airflow & profile step ──────────────────────────────────────────────────

    /// <summary>
    /// Temperature sensors - the primary sensor's choices and the analysis' sources. Their visibility is the config's,
    /// or for a new one: shown while it has a reading.
    /// </summary>
    public ObservableCollection<SensorOption> TemperatureSensors { get; } = new();

    /// <summary>
    /// Choices for the primary sensor: visible sensors only, plus the current selection while it is hidden (kept
    /// selectable, mirroring the curve source lists).
    /// </summary>
    public IReadOnlyList<SensorOption> PrimarySensorChoices =>
        TemperatureSensors.Where(s => s.Visible || ReferenceEquals(s, SelectedPrimarySensor)).ToList();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanFinish), nameof(PrimarySensorChipName))]
    private SensorOption? _selectedPrimarySensor;

    /// <summary>Accessible name of the primary-sensor chip, which shows the value only as text inside.</summary>
    public string PrimarySensorChipName => Localizer.Instance.Format("Onboarding.PrimarySensorChipName",
        SelectedPrimarySensor?.Name ?? Localizer.Instance["Onboarding.PrimarySensorNone"]);

    /// <summary>
    /// The primary-sensor chip's menu, rebuilt as it opens (<see cref="RefreshPrimarySensorMenu"/>). One collection
    /// filled in place: the open flyout keeps the items source it was created with.
    /// </summary>
    public ObservableCollection<MenuChoice> PrimarySensorMenu { get; } = new();

    /// <summary>
    /// Builds the primary-sensor menu: the <see cref="PrimarySensorChoices"/> under the headings of their sensor groups,
    /// each with its live temperature. Built as the menu opens, so the values are current.
    /// </summary>
    public void RefreshPrimarySensorMenu()
    {
        IReadOnlyList<SensorOption> choices = PrimarySensorChoices;
        ObservableCollection<MenuChoice> menu = PrimarySensorMenu;
        menu.Clear();
        var listed = new HashSet<SensorOption>();
        foreach (OnboardingSensorGroup group in TemperatureSensorGroups)
            AddSection(group.Name, group.Sensors.Where(choices.Contains).ToList());
        AddSection(GroupLabels.Ungrouped, choices.Where(s => !listed.Contains(s)).ToList());

        void AddSection(string heading, IReadOnlyList<SensorOption> sensors)
        {
            if (sensors.Count == 0)
                return;
            menu.Add(MenuChoice.Heading(heading));
            foreach (SensorOption sensor in sensors)
            {
                listed.Add(sensor);
                menu.Add(MenuChoice.Value(sensor.Name, new RelayCommand(() => SelectedPrimarySensor = sensor),
                    ReferenceEquals(sensor, SelectedPrimarySensor), detail: sensor.LiveValue));
            }
        }
    }

    /// <summary>
    /// True while the profiles come from the airflow analysis (<see cref="ComputeUseAirflow"/>). False = primary-sensor
    /// fallback (<see cref="DefaultProfiles"/>).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanFinish), nameof(AirflowIntro))]
    private bool _useAirflowProfiles;

    public string AirflowIntro => Localizer.Instance[
        IsLaptop ? "Onboarding.ProfileIntroLaptop"
        : UseAirflowProfiles ? "Onboarding.AirflowIntro"
        : "Onboarding.AirflowIntroNoPositions"];

    [ObservableProperty] private AirflowBalance _airflowBalance = AirflowBalance.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAirflowHints))]
    private IReadOnlyList<AirflowHintRow> _airflowHints = [];

    public bool HasAirflowHints => AirflowHints.Count > 0;

    /// <summary>The schema of the airflow step, for display: a click on a fan leads back to the fans step.</summary>
    [ObservableProperty] private IReadOnlyList<CaseZone> _airflowZones = [];

    [ObservableProperty] private IReadOnlyList<CaseZone> _airflowTray = [];

    /// <summary>The role curves the chosen profile gets, with the fans on each.</summary>
    [ObservableProperty] private IReadOnlyList<AirflowRoleTile> _airflowRoles = [];

    /// <summary>Finish needs a selected primary sensor only in fallback mode.</summary>
    public bool CanFinish => UseAirflowProfiles || SelectedPrimarySensor is not null;

    [ObservableProperty] private string _selectedProfileId = "balanced";

    /// <summary>In der UI gewählte Profil-Option (ListBox-Bindung); hält <see cref="SelectedProfileId"/> synchron.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedProfileDescription))]
    private ProfileOption? _selectedProfile;

    public string SelectedProfileDescription => SelectedProfile?.Description ?? "";

    /// <summary>True, sobald mindestens ein steuerbarer Lüfter erkannt wurde (steuert die Leer-Anzeige).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsPumpNoteSlot))]
    private bool _hasControllableFans;

    partial void OnSelectedProfileChanged(ProfileOption? value)
    {
        if (value is null)
            return;
        SelectedProfileId = value.Id;
        OnPropertyChanged(nameof(SelectedAirflowAggregation)); // derived per profile until the user picks
        if (CurrentStep == OnboardingStep.Airflow)
            RefreshAirflowRoles();
    }

    /// <summary>The options of „Bei mehreren Sensoren zählt".</summary>
    public IReadOnlyList<AirflowAggregationOption> AirflowAggregationOptions => AirflowAggregationOption.All;

    // The user's pick in this run; without one the choice follows what the config's profile of the chosen id shows.
    private AirflowAggregation? _airflowAggregationPick;

    /// <summary>
    /// What counts with several sensors in the profiles the assistant builds: the user's pick, else what the existing
    /// profile with the chosen id shows (<see cref="AirflowTuneService.DeriveAggregation"/>; none: automatic).
    /// </summary>
    private AirflowAggregation ChosenAirflowAggregation => _airflowAggregationPick
        ?? (_cachedSnapshot?.Config.Profiles.FirstOrDefault(p => p.Id == SelectedProfileId) is { } existing
            ? AirflowTuneService.DeriveAggregation(existing)
            : AirflowAggregation.Automatic);

    /// <summary>The switch's selection; a write of the value already shown (the switch being built) is no pick.</summary>
    public AirflowAggregationOption SelectedAirflowAggregation
    {
        get => AirflowAggregationOption.For(ChosenAirflowAggregation);
        set
        {
            if (value is null || value.Value == ChosenAirflowAggregation)
                return;
            _airflowAggregationPick = value.Value;
            OnPropertyChanged();
            if (CurrentStep == OnboardingStep.Airflow)
                RefreshAirflowRoles();
        }
    }

    public IReadOnlyList<ProfileOption> ProfileOptions { get; } =
    [
        new ProfileOption("silent", "OnboardingCtrl.ProfileSilentName", "OnboardingCtrl.ProfileSilentDesc"),
        new ProfileOption("balanced", "OnboardingCtrl.ProfileBalancedName", "OnboardingCtrl.ProfileBalancedDesc"),
        new ProfileOption("performance", "OnboardingCtrl.ProfilePerformanceName", "OnboardingCtrl.ProfilePerformanceDesc"),
    ];

    // ── Done ────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The theme choice of the done page - the app's settings, owned by the <see cref="MainController"/> (never disposed
    /// here); <c>null</c> hides it (tests without them).
    /// </summary>
    public SettingsController? Appearance { get; init; }

    public bool HasAppearance => Appearance is not null;

    /// <summary>
    /// Why the mainboard's sensors are missing, with the driver load - on the welcome page, before the fans step lists the
    /// fans. Shared with Settings › Diagnostics; <c>null</c> = not shown (tests).
    /// </summary>
    public SensorDriverController? SensorDriver
    {
        get => _sensorDriver;
        init
        {
            _sensorDriver = value;
            _chipsFoundAtStart = value?.ChipsFound ?? 0; // a chip found before this run is no news on its welcome page
        }
    }

    private readonly SensorDriverController? _sensorDriver;
    private readonly int _chipsFoundAtStart;

    /// <summary>
    /// The outputs that look like empty headers this session - shared with the settings (the main controller feeds it per
    /// snapshot). A fan switched off here that is among them gets the position <see cref="FanLocation.NotConnected"/>
    /// (<see cref="AutoMark"/>).
    /// </summary>
    public EmptyFanHeaders EmptyHeaders { get; init; } = new();

    // The EmptyHeaders version the marks were last checked against; -1 = check the rows on the next tick (new rows).
    private int _emptyVersionSeen = -1;

    // Fans this run marked "Not connected" itself - switching one back on takes its mark back.
    private readonly HashSet<string> _autoMarked = new(StringComparer.Ordinal);

    // Fans whose automatic mark the user replaced by a position of their own - never marked again in this run.
    private readonly HashSet<string> _markDeclined = new(StringComparer.Ordinal);

    /// <summary>
    /// A driver loaded during this run bound the chip and its card went away - the welcome page says the fans were found,
    /// until the user leaves it (the fans step then lists them).
    /// </summary>
    [ObservableProperty] private bool _driverFound;

    /// <summary>What the run set up, as tiles: calibrated, placed, case, profile - each leads back to its step.</summary>
    [ObservableProperty] private IReadOnlyList<OnboardingDoneTile> _doneTiles = [];

    /// <summary>„LinFan regelt deine Lüfter ab jetzt mit dem Profil „Ausgewogen", eine Kurve je Rolle."</summary>
    [ObservableProperty] private string _doneLead = "";

    /// <summary>The fans left to hardware auto; empty if none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLeftAlone))]
    private string _doneLeftAloneText = "";

    public bool HasLeftAlone => DoneLeftAloneText.Length > 0;

    /// <summary>
    /// This run preset the silent stop (<c>SilentStop.Label</c>) for a fan: where it takes effect - only the silent profile's curves reach 0 %, and
    /// only while it is cool. Empty if no preset is on.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDoneSilentStop))]
    private string _doneSilentStopText = "";

    public bool HasDoneSilentStop => DoneSilentStopText.Length > 0;

    /// <summary>The outputs marked as not connected ("Not connected: “Fan 3”."); empty if none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDoneNotConnected))]
    private string _doneNotConnectedText = "";

    public bool HasDoneNotConnected => DoneNotConnectedText.Length > 0;

    // Done-page facts captured by PopulateDoneSummary; the texts are rebuilt from them on a language switch.
    private bool _doneUsedAirflow;
    private string _donePrimarySensorName = "";

    public OnboardingController(
        Func<string, Task> sendStartCalibration,
        Func<Task> sendCancelCalibration,
        Func<AppConfig, Task<bool>> sendConfig,
        Action onClose,
        Func<string, Task>? sendIdentify = null,
        Func<string, Task>? sendStartTachMapping = null,
        Func<Task>? sendCancelTachMapping = null,
        Func<int, Task<bool>>? sendFailSafeTemp = null)
    {
        _sendFailSafeTemp = sendFailSafeTemp;
        _sequence = new CalibrationSequence(sendStartCalibration, sendCancelCalibration, sendStartTachMapping, sendCancelTachMapping);
        _sequence.PropertyChanged += OnSequenceChanged;
        _sendConfig = sendConfig;
        _onClose = onClose;
        _sendIdentify = sendIdentify;

        // Default-Auswahl vorbelegen (Id bleibt "balanced").
        _selectedProfile = ProfileOptions.FirstOrDefault(p => p.Id == _selectedProfileId);
        foreach ((OnboardingStep step, _) in StepLabels)
            Steps.Add(new OnboardingStepItem(step, GoToStepCommand));
        RebuildSteps();
        RebuildSchema();

        // Named handler + unsubscribe on close (CloseWizard): a controller per run, and an anonymous subscription to the
        // app-lifetime Localizer singleton would keep every old one alive.
        Localizer.Instance.PropertyChanged += OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        foreach (ProfileOption option in ProfileOptions)
            option.Relabel();
        OnPropertyChanged(nameof(SelectedProfileDescription));
        NotifyFailSafe();
        OnPropertyChanged(nameof(CalibrateTooltip));
        OnPropertyChanged(nameof(CalibrateSelectedTooltip));
        OnPropertyChanged(nameof(CalibrateSelectedLabel));
        RebuildSteps();
        // Suggested group names are in the UI language, and a name can merge with an existing group in one
        // language but not in the other - regroup rather than rename.
        RebuildSensorGroups(_cachedSnapshot?.Config.SensorGroups ?? []);
        OnPropertyChanged(nameof(ConfigSetAsideNote));
        OnPropertyChanged(nameof(PrimarySensorChipName));
        OnPropertyChanged(nameof(AirflowIntro));
        OnPropertyChanged(nameof(CaseTypeLabel));
        OnPropertyChanged(nameof(CaseCaption));
        foreach (CaseTypeOption option in CaseTypeOptions)
            option.Relabel();
        OnPropertyChanged(nameof(WelcomeStepsText));
        OnPropertyChanged(nameof(AirflowTitle));
        OnPropertyChanged(nameof(SelectedLocationLabel));
        RefreshDefaultFanNames();
        foreach (OnboardingFanRow fan in Fans)
            fan.NotifyLanguageChanged();
        // After the rows' "Fan N": the schema and the calibration card name the fans.
        OnPropertyChanged(nameof(SchemaName));
        OnPropertyChanged(nameof(CalibrationTitle));
        OnPropertyChanged(nameof(CalibrationText));
        OnPropertyChanged(nameof(CalibrationQuestion));
        RefreshDeviceActionsBlock(); // the lock reasons are texts
        RebuildSchema();
        if (CurrentStep == OnboardingStep.Airflow)
            RefreshAirflow();
        if (_finished)
            PopulateDoneSummary(_doneUsedAirflow, _donePrimarySensorName);
    }

    /// <summary>Schließt den Assistenten: löst das Localizer-Abo und meldet an den Besitzer zurück.</summary>
    private void CloseWizard()
    {
        Localizer.Instance.PropertyChanged -= OnLanguageChanged;
        _onClose();
    }

    /// <summary>
    /// Wird vom <see cref="MainController"/> einmal pro Tick auf dem UI-Thread aufgerufen.
    /// Befüllt beim ersten Aufruf Lüfter und Sensoren; verarbeitet danach Kalibrier-Updates.
    /// </summary>
    /// <param name="fresh">A new daemon tick, not the last snapshot applied again; the first call counts as new.</param>
    public void Apply(MonitorSnapshot snapshot, bool fresh)
    {
        fresh |= _cachedSnapshot is null;
        _cachedSnapshot = snapshot;
        if (fresh && snapshot.Connected && _ticksSinceOwnSave < OnboardingFanRow.EchoTicks)
            _ticksSinceOwnSave++;
        IsDryRun = snapshot.DryRun;
        DriverLocked = snapshot.Fans.Any(f => f.ReadOnlyReason == FanReadOnlyReason.DriverLocked);
        if (snapshot.ConfigProblem is ConfigLoadProblem.SetAside)
            ConfigSetAsidePath ??= snapshot.ConfigSetAsidePath;
        ApplyFailSafe(snapshot);

        // The rows are built only before the user leaves the welcome page (afterwards they hold the draft): a pump marking
        // made on them is never lost to a rebuild.
        if (!_populated && (snapshot.Fans.Count > 0 || snapshot.Sensors.Count > 0))
        {
            _populated = true;
            Populate(snapshot);
        }
        else if (_populated && !_leftWelcome && snapshot.Connected && HardwareSignature(snapshot) != _populatedHardware)
        {
            Populate(snapshot);
        }
        // The service's pump markings first: the block below is judged on them.
        ApplyServicePumpMarkings(snapshot, fresh);
        RefreshDeviceActionsBlock();
        DriverFound = !_leftWelcome && _sensorDriver is { } driver && driver.ChipsFound > _chipsFoundAtStart;

        // Live speed and power per fan - the list and both schemas show them.
        var liveById = new Dictionary<string, FanReading>(StringComparer.Ordinal);
        foreach (FanReading reading in snapshot.Fans)
            liveById.TryAdd(reading.Id, reading);
        bool airflowStale = false;
        foreach (OnboardingFanRow fan in Fans)
        {
            FanReading? reading = liveById.GetValueOrDefault(fan.FanId);
            bool turning = fan.TurnsOnEmptyMark;
            fan.SetLive(reading?.Rpm, CurveEditorController.DrivenPwm(reading));
            // A fan plugged into an output marked as not connected: the airflow step's notice says so.
            airflowStale |= fan.TurnsOnEmptyMark != turning;
        }
        ApplySilentStop(snapshot);
        if (EmptyHeaders.Version != _emptyVersionSeen)
        {
            _emptyVersionSeen = EmptyHeaders.Version;
            foreach (OnboardingFanRow fan in Fans)
                airflowStale |= AutoMark(fan);
        }
        if (airflowStale && CurrentStep == OnboardingStep.Airflow)
            RefreshAirflow();

        // Live temperature per sensor - the primary-sensor menu names it.
        if (fresh)
        {
            var temps = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (SensorReading reading in snapshot.Sensors)
                temps.TryAdd(reading.Id, reading.Value);
            foreach (SensorOption sensor in TemperatureSensors)
                sensor.SetLive(temps.TryGetValue(sensor.Id, out double value) ? value : double.NaN);
        }

        // Coupling and calibration progress of the sequence.
        _sequence.Apply(snapshot);
    }

    // ── Step navigation ─────────────────────────────────────────────────────────

    partial void OnCurrentStepChanged(OnboardingStep oldValue, OnboardingStep newValue)
    {
        // Back from the done page the run is a draft again: done only through another „Fertigstellen", which saves it -
        // otherwise a change made now would end unsaved behind the old summary.
        if (oldValue == OnboardingStep.Done)
            _finished = false;
        if (newValue != OnboardingStep.Welcome)
        {
            _leftWelcome = true;
            DriverFound = false;
        }
        RebuildSteps();
        // The airflow step works on what the fans step set - recomputed on every visit.
        if (newValue == OnboardingStep.Airflow)
            RefreshAirflow();
    }

    private void RebuildSteps()
    {
        for (int i = 0; i < StepLabels.Length; i++)
        {
            (OnboardingStep step, string labelKey) = StepLabels[i];
            OnboardingStepItem item = Steps[i];
            string label = Localizer.Instance[step == OnboardingStep.Airflow && IsLaptop ? "OnboardingCtrl.StepProfile" : labelKey];
            bool current = step == CurrentStep;
            item.Label = $"{i + 1} · {label}";
            item.IsDone = step < CurrentStep;
            item.IsCurrent = current;
            item.IsEnabled = !current && CanGoTo(step);
            item.Tooltip = current ? ""
                : IsCalibrating ? Localizer.Instance["Onboarding.StepLockedCalibrating"]
                : !CanReach(step) ? Localizer.Instance["Onboarding.StepLockedDone"]
                : Localizer.Instance.Format("Onboarding.StepGoTo", label);
        }
    }

    // Fans and airflow at any time, done right after „Fertigstellen" saved; nothing while the calibration runs.
    private bool CanReach(OnboardingStep step) => step != OnboardingStep.Done || _finished;

    private bool CanGoTo(OnboardingStep step) => !IsCalibrating && CanReach(step);

    [RelayCommand(CanExecute = nameof(CanNavigate))]
    private void GoToStep(OnboardingStep step)
    {
        if (CanGoTo(step))
            CurrentStep = step;
    }

    private bool CanNavigate() => !IsCalibrating;

    partial void OnIsCalibratingChanged(bool value)
    {
        RebuildSteps();
        foreach (OnboardingFanRow fan in Fans)
            fan.SequenceRuns = value;
        RefreshDeviceActionsBlock(); // the pump switch is locked from the first click on, not from the next tick
    }

    [RelayCommand(CanExecute = nameof(CanNavigate))]
    private void Next()
    {
        // Done is reachable only through Finish - hence no Airflow arm here.
        CurrentStep = CurrentStep switch
        {
            OnboardingStep.Welcome => OnboardingStep.Fans,
            OnboardingStep.Fans => OnboardingStep.Airflow,
            _ => CurrentStep,
        };
    }

    [RelayCommand(CanExecute = nameof(CanNavigate))]
    private void Back()
    {
        CurrentStep = CurrentStep switch
        {
            OnboardingStep.Fans => OnboardingStep.Welcome,
            OnboardingStep.Airflow => OnboardingStep.Fans,
            OnboardingStep.Done => OnboardingStep.Airflow,
            _ => CurrentStep,
        };
    }

    /// <summary>Back to the fans step with <paramref name="fan"/> selected (a fan or a notice of the airflow step).</summary>
    private void GoToFan(OnboardingFanRow fan)
    {
        SelectedFan = fan;
        GoToStep(OnboardingStep.Fans);
    }

    // ── Fans step ───────────────────────────────────────────────────────────────

    partial void OnSelectedFanChanged(OnboardingFanRow? value)
    {
        _selectionFollowsSequence = ReferenceEquals(value, _sequence.CurrentFan);
        OnPropertyChanged(nameof(CalibrationQuestion));
        RebuildSchema();
    }

    // Positions stay as they are; those the type lacks gather in „Nicht im Schema".
    partial void OnCaseTypeChanged(CaseType value)
    {
        RebuildSchema();
        RebuildSteps(); // a laptop's airflow step is called „Profil"
        foreach (OnboardingFanRow fan in ControllableFans)
            PresetStopAtZero(fan); // a laptop or a server suggests no silent stop
    }

    // Schema, position menu and case menu of the fans step - after every change of the selection, a position, a name or
    // the case type.
    private void RebuildSchema()
    {
        // What the detail shows of the selected fan's position - after a selection, a position or a case type change.
        OnPropertyChanged(nameof(SelectedCanFlip));
        OnPropertyChanged(nameof(SelectedLocationLabel));
        OnPropertyChanged(nameof(SelectedCoolsIndex));
        if (SelectedFan is not { } selected)
        {
            IReadOnlyList<CaseZone> all = CaseSchema.Build(Fans.Select(SchemaFan).ToList(), CaseType);
            SchemaZones = all.Where(z => !z.IsTray).ToList();
            SchemaTray = all.Where(z => z.IsTray).ToList();
            PositionMenu = [];
            return;
        }
        var others = Fans.Where(f => !ReferenceEquals(f, selected)).Select(SchemaFan).ToList();
        var self = new CaseFan(selected.FanId, selected.DisplayName, selected.Location.Value, selected.Live, isSelf: true);
        // "Not connected" only for a fan that read no speed so far.
        bool offerNotConnected = !selected.SpeedSeen;
        IReadOnlyList<CaseZone> zones = CaseSchema.Build(others, CaseType, selected.Location.Value, self, PickZone,
            offerNotConnected: offerNotConnected);
        SchemaZones = zones.Where(z => !z.IsTray).ToList();
        SchemaTray = zones.Where(z => z.IsTray).ToList();
        PositionMenu = Controllers.PositionMenu.Build(selected.Location.Value, SetSelectedLocation, CaseType,
            loc => string.Join(", ", others.Where(f => f.Location == loc).Select(f => f.Name)), offerNotConnected);
    }

    private static CaseFan SchemaFan(OnboardingFanRow fan) => new(fan.FanId, fan.DisplayName, fan.Location.Value, fan.Live);

    // A click on a zone: its usual direction - a click on the zone the fan already sits in keeps a switched direction.
    private void PickZone(FanLocation usual)
    {
        if (SelectedFan is { } fan && CaseSchema.ZoneOf(fan.Location.Value) != CaseSchema.ZoneOf(usual))
            SetSelectedLocation(usual);
    }

    private void SetSelectedLocation(FanLocation location)
    {
        if (SelectedFan is { } fan)
            fan.Location = FanLocationOption.For(location);
    }

    // ── Calibration ─────────────────────────────────────────────────────────────

    private bool CanCalibrateAll() => DeviceActionsBlockedReason.Length == 0 && !_sequence.IsStopping && ControllableFans.Any(f => f.IsManaged);

    /// <summary>
    /// Calibrates every fan LinFan drives, one after the other: first its speed sensor is coupled (the others throttled),
    /// then its start point measured. The fan being measured is selected, so a click in the schema places it - until the
    /// user picks another fan or renames the selected one; picking the measured fan again resumes it. A fan
    /// switched to hardware auto meanwhile is dropped - also while it is measured.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCalibrateAll))]
    private Task CalibrateAll() => RunCalibrationAsync(ManagedFans);

    private bool CanCalibrateSelected() =>
        !IsCalibrating && DeviceActionsBlockedReason.Length == 0 && !_sequence.IsStopping && SelectedFan is { CanControl: true, IsManaged: true };

    /// <summary>The selected fan alone - after a run that was stopped, or for one whose result looks off.</summary>
    [RelayCommand(CanExecute = nameof(CanCalibrateSelected))]
    private Task CalibrateSelected() => SelectedFan is { } fan ? RunCalibrationAsync([fan]) : Task.CompletedTask;

    /// <summary>„Kalibrieren" for a fan not measured yet, „Neu kalibrieren" for one that is.</summary>
    public string CalibrateSelectedLabel => Localizer.Instance[
        SelectedFan?.CalibrationState == OnboardingCalibrationState.Done ? "Onboarding.RecalibrateFanButton" : "Onboarding.CalibrateFanButton"];

    public string CalibrateSelectedTooltip =>
        DeviceActionsBlockedReason.Length > 0 ? DeviceActionsBlockedReason
        : SelectedFan is { IsManaged: false } ? Localizer.Instance["Onboarding.CalibrateFanLeftAlone"]
        : Localizer.Instance[SelectedFan is { IsPump: true } ? "Onboarding.CalibratePumpTooltip" : "Onboarding.CalibrateFanTooltip"];

    private void RefreshCalibrateCommands()
    {
        CalibrateAllCommand.NotifyCanExecuteChanged();
        CalibrateSelectedCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowCalibrationDuration));
    }

    /// <summary>The sequence over <paramref name="fans"/>; the others keep the state they have.</summary>
    private async Task RunCalibrationAsync(List<OnboardingFanRow> fans)
    {
        // Not only the commands' CanExecute: a pump the service does not know yet would be run out at PWM 0 by its own
        // calibration, and throttled by the coupling of any other fan.
        if (!_sequence.CanStart || fans.Count == 0 || Fans.Any(f => f.PumpMarkingUnsaved))
            return;

        _selectionFollowsSequence = true;
        StatusMessage = "";
        CalibrationRunEnd end = await _sequence.RunAsync(fans);
        switch (end)
        {
            case CalibrationRunEnd.Finished:
                CalibrationEnd = OnboardingCalibrationCard.Finished;
                break;
            case CalibrationRunEnd.Interrupted:
                StatusMessage = Localizer.Instance.Format("OnboardingCtrl.CalibrationInterrupted", _sequence.InterruptedMessage);
                CalibrationEnd = OnboardingCalibrationCard.Stopped;
                break;
        }
        OnPropertyChanged(nameof(CalibrationCard));
        OnPropertyChanged(nameof(CalibrationQuestion));
        OnPropertyChanged(nameof(CalibrationTitle));
        OnPropertyChanged(nameof(CalibrationText));
    }

    // Mirrors the sequence's state into the observable properties the view binds.
    private void OnSequenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(CalibrationSequence.IsRunning):
                IsCalibrating = _sequence.IsRunning;
                break;
            case nameof(CalibrationSequence.IsStopping):
                RefreshDeviceActionsBlock();
                RefreshCalibrateCommands();
                break;
            case nameof(CalibrationSequence.Progress):
                OnPropertyChanged(nameof(CalibrationProgress));
                break;
            case nameof(CalibrationSequence.FanIndex):
                OnPropertyChanged(nameof(CalibrationFanIndex));
                OnPropertyChanged(nameof(CalibrationTitle));
                break;
            case nameof(CalibrationSequence.FanCount):
                OnPropertyChanged(nameof(CalibrationFanCount));
                OnPropertyChanged(nameof(CalibrationTitle));
                break;
            case nameof(CalibrationSequence.OverallProgress):
                OnPropertyChanged(nameof(CalibrationOverallProgress));
                break;
            case nameof(CalibrationSequence.CurrentFan):
                if (_selectionFollowsSequence && _sequence.CurrentFan is OnboardingFanRow fan)
                    SelectedFan = fan;
                OnPropertyChanged(nameof(CalibrationQuestion));
                OnPropertyChanged(nameof(CalibrationTitle));
                break;
        }
    }

    /// <summary>„Abbrechen": stops the sequence; what is calibrated stays.</summary>
    [RelayCommand(CanExecute = nameof(IsCalibrating))]
    private async Task StopCalibrationAsync()
    {
        CalibrationEnd = OnboardingCalibrationCard.Stopped;
        await _sequence.StopAsync();
    }

    // A fan switched to hardware auto while the sequence measures it: drop it (the loop sends the cancel).
    private void OnFanManagedChanged(OnboardingFanRow fan)
    {
        if (!fan.IsManaged)
            _sequence.Drop(fan.FanId);
        if (fan.IsManaged)
        {
            Unmark(fan);
            PresetStopAtZero(fan);
        }
        else
        {
            AutoMark(fan);
        }
        RefreshCalibrateCommands();
        OnPropertyChanged(nameof(CalibrateSelectedTooltip));
        // „fertig: n von m" counts the fans LinFan drives.
        OnPropertyChanged(nameof(CalibrationCard));
        OnPropertyChanged(nameof(CalibrationTitle));
        OnPropertyChanged(nameof(CalibrationText));
    }

    /// <summary>
    /// Marks <paramref name="fan"/> <see cref="FanLocation.NotConnected"/> in the draft when it looks like an empty header: switched off,
    /// LinFan drove it this session without anything turning (<see cref="EmptyFanHeaders"/>), and it has no position yet -
    /// never a pump (it is never switched off), never a position the user picked, never again after the user replaced the mark. Not in a laptop: its
    /// „Kühlt" switch has no such choice to show it. The fans step shows it (position, status), switching the fan back on
    /// takes it back, Finish saves it like any position.
    /// </summary>
    /// <returns>Whether the fan was marked.</returns>
    private bool AutoMark(OnboardingFanRow fan)
    {
        if (!fan.IsLeftAlone || IsLaptop || fan.Location.Value != FanLocation.Unspecified
            || _markDeclined.Contains(fan.FanId) || !EmptyHeaders.IsEmpty(fan.FanId))
            return false;
        // The position first: its change handler takes a change of an automatically marked fan for the user's.
        fan.Location = FanLocationOption.For(FanLocation.NotConnected);
        _autoMarked.Add(fan.FanId);
        fan.IsAutoMarked = true;
        return true;
    }

    // A fan switched back on loses the mark this run gave it - LinFan drives it, so it needs a real position.
    private void Unmark(OnboardingFanRow fan)
    {
        if (!_autoMarked.Remove(fan.FanId))
            return;
        fan.IsAutoMarked = false;
        fan.Location = FanLocationOption.For(FanLocation.Unspecified);
    }

    // ── Pump marking ────────────────────────────────────────────────────────────

    /// <summary>
    /// Why calibration, coupling and identification are locked (<see cref="DeviceActionBlock.Reason"/>, then a pump marking
    /// the service has not taken over yet), and why each row's pump switch is. Runs on every tick and at once when a
    /// marking, the calibration or its stop changes: a lock that waited for the next tick would let a click through.
    /// </summary>
    private void RefreshDeviceActionsBlock()
    {
        if (_cachedSnapshot is not { } snapshot)
            return;
        bool busy = DeviceActionBlock.Busy(snapshot);
        string reason = DeviceActionBlock.Reason(snapshot.Problem, snapshot.DryRun, busy);
        string pumpLock = "";
        // The settings' text asks to save first; here the marking saves itself and only has to arrive - or, once it did not
        // go out or did not come back in time, to be switched off and on again.
        bool lockFailed = false;
        if (reason.Length == 0 && Fans.Any(f => f.PumpMarkingUnsaved))
        {
            lockFailed = Fans.Any(f => f.PumpMarkingUnsaved && f.PumpSaveOverdue);
            reason = pumpLock = Localizer.Instance[lockFailed ? "Onboarding.PumpSaveFailed" : "Onboarding.BlockedPumpPending"];
        }
        DeviceActionsBlockedReason = reason;
        PumpLockFailed = lockFailed;
        PumpLockNote = pumpLock;
        // The daemon cancels a measurement when the pump set changes under it; a dry run does not lock - a setting only. The
        // assistant's own calibration names the way out at a fan (cancel, mark, calibrate again); a marked pump and the
        // stop have none to offer.
        bool ownRun = IsCalibrating || _sequence.IsStopping;
        string runReason = DeviceActionBlock.Reason(snapshot.Problem, dryRun: false, busy || ownRun);
        string pumpReason = snapshot.Problem == ConnectionProblem.None && IsCalibrating && !_sequence.IsStopping
            ? Localizer.Instance["Onboarding.PumpSwitchCalibrating"]
            : runReason;
        string movePending = Localizer.Instance["Onboarding.PumpSwitchSaving"];
        foreach (OnboardingFanRow fan in Fans)
        {
            // Identify stays locked for the whole run: the service's busy flag drops between its steps (coupling, then
            // each fan's measurement), the assistant's run does not.
            fan.DeviceActionsBlockedReason = reason.Length > 0 || !ownRun ? reason : runReason;
            string switchReason = fan.IsPump && pumpReason.Length > 0 ? runReason : pumpReason;
            fan.PumpSwitchBlockedReason = switchReason.Length > 0 ? switchReason : fan.PumpMoveUnconfirmed ? movePending : "";
        }
    }

    // Every row takes the service's marking; an offline snapshot carries no config of the service's. The first one after a
    // lost connection says so: a save may have been lost with it.
    private void ApplyServicePumpMarkings(MonitorSnapshot snapshot, bool fresh)
    {
        if (!snapshot.Connected)
        {
            _pumpSaveMayBeLost = true;
            return;
        }
        bool reconnected = _pumpSaveMayBeLost;
        _pumpSaveMayBeLost = false;
        var pumps = snapshot.Config.Fans.Where(f => f.IsPump).Select(f => f.FanId).ToHashSet(StringComparer.Ordinal);
        foreach (OnboardingFanRow fan in ControllableFans)
            fan.ApplyServiceIsPump(pumps.Contains(fan.FanId), fresh, reconnected);
    }

    private bool _pumpSaveMayBeLost;

    // The pump switch moved: locks at once, then saves the marking right away (the user's move; a row following the
    // service has nothing to save).
    private void OnFanPumpChanged(OnboardingFanRow fan)
    {
        RefreshDeviceActionsBlock();
        RefreshCalibrateCommands();
        OnPropertyChanged(nameof(ShowCalibrationPumpHint));
        OnPropertyChanged(nameof(CalibrateSelectedLabel));
        if (!fan.FollowingService)
            _ = SendPumpMarkingAsync(fan);
    }

    /// <summary>
    /// Saves the pump markings at once: the service's config with every controllable row's marking that differs from it -
    /// this one and any still on its way (the daemon keeps only the newest pending save, so a second marking sent without
    /// the first would drop it). Nothing else of the draft: that is saved by „Fertigstellen". A marking that did not go out
    /// keeps the lock, and the status says how to try again; an un-marking that did not frees its switch and waits for Skip
    /// or Finish (<see cref="OnboardingFanRow.PumpSaveFailed"/>) - the service still protects the fan meanwhile.
    /// </summary>
    private async Task SendPumpMarkingAsync(OnboardingFanRow fan)
    {
        if (_cachedSnapshot is not { Connected: true } snapshot)
            return; // offline the switch is locked; nothing to build the save on
        int move = fan.PumpMoves;
        bool sent = await SendOwnAsync(WithRowPumpMarkings(SaveBase(snapshot)));
        if (!sent)
            fan.PumpSaveFailed(move);
        RefreshDeviceActionsBlock();
        string failed = Localizer.Instance["Onboarding.PumpSaveFailed"];
        bool locked = Fans.Any(f => f.PumpMarkingUnsaved);
        if (!sent && locked)
            StatusMessage = failed;
        else if (StatusMessage == failed && (sent || !locked))
            StatusMessage = "";
    }

    /// <summary>
    /// The config a save of the assistant builds on: the service's - or the assistant's own last save, while a snapshot
    /// may not show it yet.
    /// </summary>
    private AppConfig SaveBase(MonitorSnapshot snapshot) =>
        _ownSave is { } own && _ticksSinceOwnSave < OnboardingFanRow.EchoTicks ? own : snapshot.Config;

    /// <summary>
    /// Sends a save of the assistant's and keeps it as <see cref="SaveBase"/> - from before the send on: a close while it
    /// is on its way builds on it too. A send that failed gives the earlier one back.
    /// </summary>
    private async Task<bool> SendOwnAsync(AppConfig config)
    {
        (AppConfig? earlier, int earlierTicks) = (_ownSave, _ticksSinceOwnSave);
        (_ownSave, _ticksSinceOwnSave) = (config, 0);
        bool sent = await _sendConfig(config);
        if (!sent && ReferenceEquals(_ownSave, config))
            (_ownSave, _ticksSinceOwnSave) = (earlier, earlierTicks);
        return sent;
    }

    /// <summary>
    /// <paramref name="config"/> with the pump marking of every controllable row where it differs: a pump is never left
    /// alone; a missing entry is created. Shared by the immediate save and Skip.
    /// </summary>
    private AppConfig WithRowPumpMarkings(AppConfig config)
    {
        var fans = config.Fans.ToList();
        bool changed = false;
        foreach (OnboardingFanRow row in ControllableFans)
        {
            int at = fans.FindIndex(f => f.FanId == row.FanId);
            FanConfig current = at >= 0 ? fans[at] : new FanConfig { FanId = row.FanId };
            if (current.IsPump == row.IsPump)
                continue;
            // A pump is never left alone and never stops (the row takes the service's StopAtZero until the run sets one).
            FanConfig marked = current with
            {
                IsPump = row.IsPump,
                Hidden = !row.IsPump && current.Hidden,
                StopAtZero = !row.IsPump && current.StopAtZero,
            };
            if (at >= 0)
                fans[at] = marked;
            else
                fans.Add(marked);
            changed = true;
        }
        return changed ? config with { Fans = fans } : config;
    }

    // ── Silent stop ─────────────────────────────────────────────────────────────

    // Per fan the service's config entry and the sensor it is read from now - the basis of eligibility and preset.
    private readonly Dictionary<string, (FanConfig Config, string? Tachometer)> _stopBasis = new(StringComparer.Ordinal);

    // Each tick: whether a fan could stop (the daemon's own check, with the switch on and the draft's pump marking), why
    // not, whether its calibration is outdated - and the preset for the fans calibrated in this run.
    private void ApplySilentStop(MonitorSnapshot snapshot)
    {
        if (!snapshot.Connected)
            return;
        var configs = new Dictionary<string, FanConfig>(StringComparer.Ordinal);
        foreach (FanConfig f in snapshot.Config.Fans)
            configs.TryAdd(f.FanId, f);
        var readings = new Dictionary<string, FanReading>(StringComparer.Ordinal);
        foreach (FanReading r in snapshot.Fans)
            readings.TryAdd(r.Id, r);
        foreach (OnboardingFanRow row in ControllableFans)
        {
            if (!readings.TryGetValue(row.FanId, out FanReading? reading))
                continue;
            FanConfig config = configs.GetValueOrDefault(row.FanId) ?? new FanConfig { FanId = row.FanId };
            config = config with { IsPump = config.IsPump || row.IsPump };
            _stopBasis[row.FanId] = (config, reading.Tachometer);
            row.ApplyStopState(SilentStop.IsEligible(config with { StopAtZero = true }, reading.Tachometer), config, reading.Tachometer,
                snapshot.CalibrationRevision,
                !row.IsPump && SilentStopReason.IsOutdated(snapshot, reading, configs.GetValueOrDefault(row.FanId)));
            // A value of the service's that this run did not set: the row follows it, Finish would save it anyway. Never on
            // for a pump - also not from a config from before the marking.
            if (!row.StopFromRun)
                row.InitStopAtZero(config.StopAtZero && !config.IsPump);
            PresetStopAtZero(row);
        }
    }

    // Fans that could already stop before this run: their switch was a real choice of the user's, so no preset touches it.
    private readonly HashSet<string> _stopChoosableBefore = new(StringComparer.Ordinal);

    /// <summary>
    /// The suggestion for a fan calibrated in this run (<see cref="AirflowTuneService.SuggestsSilentStop"/>, with the
    /// position the step shows): it switches on, and takes back only an on it set itself - after a position or case type
    /// change. Never over a switch the user moved in this run, never for a fan that could already stop before it (its
    /// stored switch was a choice), and only for a case type the user picked or the firmware named - the default tower is
    /// no knowledge.
    /// </summary>
    private void PresetStopAtZero(OnboardingFanRow row)
    {
        if (row.StopTouched || row.CalibrationState != OnboardingCalibrationState.Done || !row.IsManaged
            || _stopChoosableBefore.Contains(row.FanId) || !_stopBasis.TryGetValue(row.FanId, out var basis))
            return;
        row.PresetStopAtZero(_caseTypeKnown && AirflowTuneService.SuggestsSilentStop(
            basis.Config with { Location = DraftLocation(row) }, CaseType, basis.Tachometer, runsAsPump: basis.Config.IsPump));
    }

    // ── Airflow & profile ───────────────────────────────────────────────────────

    /// <summary>
    /// Airflow gate: at least one fan LinFan drives has a role-specific mounting position - in a laptop any fan it drives,
    /// since „Beides" (the hotter of CPU and GPU) is a choice of its own there, not a missing position.
    /// </summary>
    private bool ComputeUseAirflow() =>
        IsLaptop ? ManagedFans.Count > 0 : ManagedFans.Any(f => AirflowTuneService.HasRoleSpecificCurve(f.Location.Value));

    /// <summary>
    /// Recomputes the airflow step from the fans step's draft: gate, schema, balance, notices and the role curves of
    /// the chosen profile.
    /// </summary>
    private void RefreshAirflow()
    {
        OnPropertyChanged(nameof(SelectedAirflowAggregation)); // derived from the config until the user picks
        UseAirflowProfiles = _cachedSnapshot is not null && ComputeUseAirflow();
        if (_cachedSnapshot is null)
        {
            AirflowZones = [];
            AirflowTray = [];
            AirflowBalance = AirflowBalance.Empty;
            AirflowHints = [];
            AirflowRoles = [];
            return;
        }

        // A fan on hardware auto still moves air: it counts in the balance and the notices, but gets no curve. An output
        // marked as not connected is no fan to place at all.
        List<OnboardingFanRow> fans = Fans.Where(f => !AirflowTuneService.IsNotConnected(f.Location.Value)).ToList();
        AppConfig draft = BuildDraftConfig(_cachedSnapshot.Config);
        AirflowTuneResult result = AirflowTuneService.Analyze(draft, AirflowText.CurveNames(), SensorOption.Labels(TemperatureSensors),
            ControllableFans.Select(f => f.FanId).ToHashSet(StringComparer.Ordinal));

        IReadOnlyList<CaseZone> zones = CaseSchema.Build(fans.Select(AirflowFan).ToList(), CaseType);
        AirflowZones = zones.Where(z => !z.IsTray).ToList();
        AirflowTray = zones.Where(z => z.IsTray).ToList();
        AirflowBalance = AirflowText.Balance(result);

        // The notices name the fans in the step, and one turning on an output marked as not connected.
        var rows = Fans.Where(f => !AirflowTuneService.IsNotConnected(f.Location.Value) || f.TurnsOnEmptyMark)
            .ToDictionary(f => f.FanId, StringComparer.Ordinal);
        var hintFans = rows.Values
            .Select(f => new AirflowHintFan(f.FanId, f.DisplayName, DraftLocation(f), f.CanControl && f.IsManaged, TurnsOnEmptyMark: f.TurnsOnEmptyMark))
            .ToList();
        string back = Localizer.Instance["Onboarding.HintBackTooltip"];
        var actions = new AirflowHintActions(
            Open: fan => new RelayCommand(() => GoToFan(rows[fan.FanId])),
            ToFans: new RelayCommand(() => GoToStep(OnboardingStep.Fans)),
            PositionTooltip: back,
            DirectionTooltip: Localizer.Instance["Onboarding.HintDirectionTooltip"],
            InCaseTooltip: caseName => Localizer.Instance.Format("Onboarding.HintInCaseTooltip", caseName),
            CalibrateTooltip: Localizer.Instance["Onboarding.HintCalibrateTooltip"],
            CalibrateAll: new AsyncRelayCommand(CalibrateFromAirflow));
        AirflowHints = AirflowHintBuilder.Build(result, hintFans, CaseType, DeviceActionsBlockedReason.Length > 0, actions);

        RefreshAirflowRoles(draft);
    }

    // A laptop's switch knows CPU, GPU and „Beides": any other position (none, a vent, the PSU from a tower run) reads as
    // „Beides" there and is saved as that - otherwise the switch would show one role and the fan get another, or none.
    private FanLocation DraftLocation(OnboardingFanRow row) =>
        IsLaptop && row.Location.Value is not (FanLocation.CpuCooler or FanLocation.GpuCooler) ? FanLocation.Other : row.Location.Value;

    private CaseFan AirflowFan(OnboardingFanRow fan) => new(
        fan.FanId, fan.DisplayName, fan.Location.Value, fan.Live,
        open: new RelayCommand(() => GoToFan(fan)),
        tooltip: Localizer.Instance.Format("Onboarding.AirflowFanTooltip", fan.DisplayName, CaseSchema.FullName(fan.Location.Value, CaseType)),
        isHardwareAuto: fan.IsLeftAlone);

    // „Kalibrieren" in a notice: back to the fans step, where the calibration starts right away - for the fans that are not
    // calibrated yet (never, stopped or failed); „Neu kalibrieren" in the card measures them all again.
    private Task CalibrateFromAirflow()
    {
        GoToStep(OnboardingStep.Fans);
        return CanCalibrateAll()
            ? RunCalibrationAsync(ManagedFans.Where(f => f.CalibrationState != OnboardingCalibrationState.Done).ToList())
            : Task.CompletedTask;
    }

    /// <summary>The role curves of the chosen profile variant, with the fans each one drives.</summary>
    private void RefreshAirflowRoles(AppConfig? draft = null)
    {
        if (!UseAirflowProfiles || _cachedSnapshot is null)
        {
            AirflowRoles = [];
            return;
        }
        draft ??= BuildDraftConfig(_cachedSnapshot.Config);
        IReadOnlyList<Profile> profiles = AirflowTuneService.BuildProfiles(draft, ManagedFans.Select(f => f.FanId),
            AirflowText.CurveNames(), sensorLabels: SensorOption.Labels(TemperatureSensors), aggregation: ChosenAirflowAggregation);
        Profile profile = profiles.FirstOrDefault(p => p.Id == SelectedProfileId) ?? profiles[1];
        string SensorName(string id) => TemperatureSensors.FirstOrDefault(s => s.Id == id)?.Name ?? id;
        AirflowRoles = profile.Curves.Select(curve =>
        {
            var fanNames = profile.Assignments
                .Where(a => a.CurveId == curve.Id)
                .Select(a => Fans.FirstOrDefault(f => f.FanId == a.FanId)?.DisplayName ?? a.FanId)
                .ToList();
            return AirflowText.RoleTile(curve, CaseType, SensorName, fanNames);
        }).ToList();
    }

    // ── Finish / skip ───────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task Finish()
    {
        if (_cachedSnapshot is null)
        {
            CloseWizard();
            return;
        }

        AppConfig draft = BuildDraftConfig(_cachedSnapshot.Config);

        // Curves only for the fans LinFan drives - a read-only channel would only collect failed writes, a fan on
        // hardware auto is left alone anyway (FanControlScope.IsLeftAlone). Source is the live discovery, not the
        // possibly empty config, so fans that were not calibrated get an assignment too.
        var managedIds = ManagedFans.Select(f => f.FanId).ToHashSet(StringComparer.Ordinal);

        // Anzeigenamen lokalisiert durchreichen - die persistierten Profil-/Kurven-Namen folgen der
        // UI-Sprache beim Onboarding (Core bleibt sprachneutral).
        string silentName = Localizer.Instance["OnboardingCtrl.ProfileSilentName"];
        string balancedName = Localizer.Instance["OnboardingCtrl.ProfileBalancedName"];
        string performanceName = Localizer.Instance["OnboardingCtrl.ProfilePerformanceName"];

        IReadOnlyList<Profile> profiles;
        string? primarySensorName = null;
        // Recompute the gate here - Finish must not depend on the airflow step having been visited.
        bool useAirflow = ComputeUseAirflow();
        if (useAirflow)
        {
            // Same guard as the fallback branch: with every temperature sensor hidden the role curves
            // would get empty source lists and silently regulate nothing (per-tick NaN skip).
            if (!TemperatureSensors.Any(s => s.Visible))
            {
                StatusMessage = Localizer.Instance["OnboardingCtrl.NoTemperatureSensor"];
                return;
            }

            // Airflow mode: all three profiles carry role curves in the matching aggressiveness variant; sensor sources
            // come from the Core heuristic, so no primary sensor is required.
            profiles = AirflowTuneService.BuildProfiles(
                draft, managedIds, AirflowText.CurveNames(),
                silentName, balancedName, performanceName, SensorOption.Labels(TemperatureSensors), ChosenAirflowAggregation);
        }
        else
        {
            string? primarySensorId = SelectedPrimarySensor?.Id
                ?? SelectPrimarySensorId(TemperatureSensors, _cachedSnapshot.Sensors);

            if (string.IsNullOrEmpty(primarySensorId))
            {
                StatusMessage = Localizer.Instance["OnboardingCtrl.NoTemperatureSensor"];
                return;
            }

            primarySensorName = TemperatureSensors.FirstOrDefault(s => s.Id == primarySensorId)?.Name ?? primarySensorId;
            var managedFans = draft.Fans.Where(f => managedIds.Contains(f.FanId)).ToList();
            profiles = DefaultProfiles.Build(
                managedFans, primarySensorId!,
                silentName, balancedName, performanceName);
        }

        AppConfig withProfiles = draft with
        {
            Profiles = profiles.ToList(),
            ActiveProfileId = SelectedProfileId,
            OnboardingCompleted = true,
        };

        AppConfig result = ProfileService.Apply(withProfiles, SelectedProfileId);

        // Finish replaces the whole curve set, so any AssignedCurveId the profile assignments did not
        // rewrite (hidden fans, read-only channels) may now dangle. Null it as config hygiene - an
        // unassigned fan is a regular state (hardware auto). The ControlLoop independently treats a
        // dangling id like null at runtime; this pass keeps the persisted config honest.
        var curveIds = result.Curves.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        result = result with
        {
            Fans = result.Fans
                .Select(f => f.AssignedCurveId is { } id && !curveIds.Contains(id)
                    ? f with { AssignedCurveId = null }
                    : f)
                .ToList(),
        };

        // Latch BEFORE the send: closing the window mid-send runs OnClosing→Skip, which would
        // otherwise race a profile-less (OnboardingCompleted-only) config against the profile config
        // sent here. On the Done page the latch then also suppresses Skip's resend.
        _closeSent = true;
        StatusMessage = "";
        bool sent = await SendOwnAsync(result);
        if (!sent)
        {
            _closeSent = false; // failed save: re-arm so Skip / window close can still persist OnboardingCompleted
            StatusMessage = Localizer.Instance["OnboardingCtrl.SaveFailed"];
            return;
        }

        bool limitSent = await SendFailSafeAsync();

        _finished = true;
        PopulateDoneSummary(useAirflow, primarySensorName);
        CurrentStep = OnboardingStep.Done;
        if (!limitSent)
            StatusMessage = Localizer.Instance["OnboardingCtrl.FailSafeSendFailed"];
    }

    /// <summary>Closes the wizard from the Done page - the config is already saved, nothing to send.</summary>
    [RelayCommand]
    private void Close() => CloseWizard();

    /// <summary>Captures what the finished run set up - the done page's tiles and lines.</summary>
    private void PopulateDoneSummary(bool usedAirflow, string? primarySensorName)
    {
        _doneUsedAirflow = usedAirflow;
        _donePrimarySensorName = primarySensorName ?? "";
        List<OnboardingFanRow> managed = ManagedFans;
        string profileName = ProfileOptions.FirstOrDefault(p => p.Id == SelectedProfileId)?.DisplayName ?? SelectedProfileId;
        var toFans = new RelayCommand(() => GoToStep(OnboardingStep.Fans));
        DoneTiles =
        [
            new OnboardingDoneTile("IconCheckCircle", $"{managed.Count(f => f.CalibrationState == OnboardingCalibrationState.Done)} / {managed.Count}",
                Localizer.Instance["Onboarding.DoneTileCalibrated" + ManagedMix()], toFans),
            new OnboardingDoneTile("IconFan", $"{Fans.Count(f => f.Location.Value != FanLocation.Unspecified)} / {Fans.Count}",
                Localizer.Instance["Onboarding.DoneTilePlaced"], toFans),
            new OnboardingDoneTile("IconWindow", CaseTypeLabel, Localizer.Instance["Onboarding.DoneTileCase"], toFans),
            new OnboardingDoneTile("IconChartLine", profileName, Localizer.Instance["Onboarding.DoneTileProfile"],
                new RelayCommand(() => GoToStep(OnboardingStep.Airflow))),
            .. ShowFailSafe
                ? new[]
                {
                    new OnboardingDoneTile("IconThermometer", FailSafeLimitText, Localizer.Instance["Program.LimitTitle"],
                        new RelayCommand(() => GoToStep(OnboardingStep.Airflow))),
                }
                : [],
        ];
        DoneLead = usedAirflow
            ? Localizer.Instance.Format("OnboardingCtrl.DoneLeadAirflow", profileName)
            : Localizer.Instance.Format("OnboardingCtrl.DoneLeadSensor", profileName, _donePrimarySensorName);
        // An output marked as not connected is no fan hardware auto regulates: its own line names it.
        var leftAlone = ControllableFans.Where(f => f.IsLeftAlone && !AirflowTuneService.IsNotConnected(f.Location.Value))
            .Select(f => Localizer.Instance.Format("Onboarding.Quoted", f.DisplayName)).ToList();
        DoneLeftAloneText = leftAlone.Count == 0
            ? ""
            : Localizer.Instance.Format("OnboardingCtrl.DoneLeftAlone", string.Join(", ", leftAlone));
        var notConnected = Fans.Where(f => AirflowTuneService.IsNotConnected(f.Location.Value))
            .Select(f => Localizer.Instance.Format("Onboarding.Quoted", f.DisplayName)).ToList();
        DoneNotConnectedText = notConnected.Count == 0
            ? ""
            : Localizer.Instance.Format("OnboardingCtrl.DoneNotConnected", string.Join(", ", notConnected));
        string silentName = ProfileOptions.FirstOrDefault(p => p.Id == "silent")?.DisplayName ?? "";
        DoneSilentStopText = managed.Any(f => f.StopPresetOn && f.StopAtZero)
            ? Localizer.Instance.Format("OnboardingCtrl.DoneSilentStop", silentName)
            : "";
    }

    /// <summary>
    /// Builds the config draft the wizard persists BEFORE profiles are attached: fans from the live discovery with
    /// their names, positions and whether LinFan controls them (hidden read-only config fans re-merged verbatim - no
    /// wizard row, no data loss) plus the sensors with their groups. Shared by the airflow step and Finish so both
    /// operate on identical data.
    /// </summary>
    private AppConfig BuildDraftConfig(AppConfig baseConfig)
    {
        // Lüfter aus der Live-Discovery (nicht nur aus der persistierten Config - die ist bei übersprungener
        // Kalibrierung leer): bestehende Einträge je Id behalten (Kalibrierung/PWM-Grenzen bleiben erhalten),
        // gewählte Position einsetzen. ALLE Lüfter werden persistiert (auch read-only) - die Position zählt in
        // der Airflow-Druckbilanz.
        var baseFanById = baseConfig.Fans.ToDictionary(f => f.FanId);
        var fans = Fans
            .Select(row =>
            {
                FanConfig baseFan = baseFanById.TryGetValue(row.FanId, out FanConfig? existing)
                    ? existing
                    : new FanConfig { FanId = row.FanId };
                // The name the step showed: the one typed, or „Lüfter N" for an empty field instead of the hardware path
                // (that stays visible under the name in the settings). A read-only fan keeps its own Hidden (display).
                return baseFan with
                {
                    Name = row.DisplayName,
                    Location = DraftLocation(row),
                    // The row's marking: the user's (saved at once, its echo may still be on its way) or the service's, which an
                    // untouched row follows - a marking made in the settings meanwhile stays.
                    IsPump = row.CanControl ? row.IsPump : baseFan.IsPump,
                    // A pump is never left alone and never stops.
                    Hidden = row.CanControl ? !row.IsPump && !row.IsManaged : baseFan.Hidden,
                    // A value of this run (the user's, a preset's); otherwise the service's, which may have changed meanwhile.
                    StopAtZero = !(row.CanControl && row.IsPump) && (row.CanControl && row.StopFromRun ? row.StopAtZero : baseFan.StopAtZero),
                };
            })
            .ToList();

        // Hidden fans without a wizard row (read-only, or not detected right now) - carry their config over verbatim
        // (calibration, PWM limits, name, location, Hidden). Dropping them here would be silent data loss.
        var rowIds = fans.Select(f => f.FanId).ToHashSet(StringComparer.Ordinal);
        fans.AddRange(baseConfig.Fans.Where(f => f.Hidden && !rowIds.Contains(f.FanId)));

        // Every sensor gets the group it already has, or the suggested one - part of the draft, not only of Finish, so the
        // airflow step already sees them: its CPU/GPU detection reads the group too.
        SensorGroupPlan groups = PlanSensorGroups(baseConfig.SensorGroups);
        var sensors = TemperatureSensors.Select(s => s.ToConfig() with { Group = groups.GroupById[s.Id] }).ToList();

        // Same no-data-loss rule as for the fans above: config entries whose sensor is not in the current discovery
        // (unplugged device, EIO channel) carry over verbatim.
        var sensorIds = sensors.Select(s => s.SensorId).ToHashSet(StringComparer.Ordinal);
        sensors.AddRange(baseConfig.Sensors.Where(s => !sensorIds.Contains(s.SensorId)));

        // Over ConfigLimits.MaxSensorGroups the daemon would refuse the whole config; the names past it are new
        // ones (the configured list is within the limit), and their sensors still form the group without them.
        return baseConfig with
        {
            Fans = fans,
            Sensors = sensors,
            SensorGroups = groups.Names.Take(ConfigLimits.MaxSensorGroups).ToList(),
            CaseType = CaseType,
        };
    }

    /// <summary>
    /// Closes the assistant without building profiles. Sends only <c>OnboardingCompleted = true</c> (with the pump markings,
    /// which are saved already), so the daemon does not open the assistant again. Safe against a second call: the latch only
    /// suppresses the send - <see cref="CloseWizard"/> always runs, so closing the window after Finish (done page) also
    /// drops the Localizer subscription and resets the owner.
    /// </summary>
    [RelayCommand]
    private async Task Skip()
    {
        if (!_closeSent)
        {
            _closeSent = true;

            if (IsCalibrating)
                await StopCalibrationAsync();

            // Offline the snapshot carries no config of the service's - an empty one sent would wipe it.
            if (_cachedSnapshot is { Connected: true } snapshot)
            {
                // The pump markings ride along: the daemon keeps only the newest pending save, and this one would otherwise
                // replace a marking whose echo has not come back yet.
                AppConfig cfg = WithRowPumpMarkings(SaveBase(snapshot)) with { OnboardingCompleted = true };
                // A failed send is ignored: no crash; OnboardingCompleted and any marking in it stay unsaved.
                await SendOwnAsync(cfg);
            }
        }
        else
        {
            // Back from the done page and calibrating again: closing must still stop it.
            if (IsCalibrating)
                await StopCalibrationAsync();
            // A marking made since the finish, whose own save was lost or did not go out, still has to reach the service -
            // on top of the finish, never on a snapshot from before it.
            if (_cachedSnapshot is { Connected: true } snapshot && SaveBase(snapshot) is var saved
                && WithRowPumpMarkings(saved) is var marked && !ReferenceEquals(marked, saved))
                await SendOwnAsync(marked with { OnboardingCompleted = true });
        }

        CloseWizard();
    }

    // ── Populate ────────────────────────────────────────────────────────────────

    private static string HardwareSignature(MonitorSnapshot snapshot) =>
        string.Join('\n', snapshot.Fans.Select(f => f.Id)) + "\n\n" + string.Join('\n', snapshot.Sensors.Select(s => s.Id));

    private void Populate(MonitorSnapshot snapshot)
    {
        _populatedHardware = HardwareSignature(snapshot);
        // New rows: the next tick checks them against the evidence, the marks of the old rows are gone with them.
        _emptyVersionSeen = -1;
        _autoMarked.Clear();
        _markDeclined.Clear();
        // A first run starts from what the firmware says the machine is. Once the assistant ran (or was skipped), the saved
        // type stands - the config cannot tell a chosen tower from the default otherwise.
        // The case type is knowledge once the user picked it, a run saved it or the firmware named it - not the default tower.
        _caseTypeKnown = _caseTypeChosen || snapshot.Config.OnboardingCompleted == true || snapshot.SuggestedCaseType is not null;
        if (!_caseTypeChosen)
        {
            CaseType = snapshot.Config.OnboardingCompleted != true && snapshot.Config.CaseType == CaseType.Tower
                && snapshot.SuggestedCaseType is { } suggested
                ? suggested
                : snapshot.Config.CaseType;
        }
        // Position-/Steuer-Defaults aus der persistierten Config; bei Erststart leer → Defaults greifen.
        var fanCfgById = snapshot.Config.Fans.ToDictionary(f => f.FanId);
        var sensorCfgById = snapshot.Config.Sensors.ToDictionary(s => s.SensorId);

        // Every detected fan; the controllable subset shares the instances with the calibration (one truth per fan).
        Fans.Clear();
        ControllableFans.Clear();
        foreach (FanReading fan in snapshot.Fans)
        {
            fanCfgById.TryGetValue(fan.Id, out FanConfig? cfg);
            // A hidden read-only fan is "not present" for the user (display only). A controllable one is left to
            // hardware auto - it stays in the list with its switch off.
            if (cfg?.Hidden == true && !fan.CanControl)
                continue;
            FanLocation loc = cfg?.Location ?? FanLocation.Unspecified;
            var row = new OnboardingFanRow(fan.Id, cfg?.Name ?? "", loc, fan.CanControl, _sendIdentify,
                isPump: cfg?.IsPump == true, isManaged: cfg?.Hidden != true);
            // No unsubscribe: a rebuild on the welcome page replaces the rows wholesale, the old ones become unreachable.
            row.InitStopAtZero(cfg?.StopAtZero == true); // the config's value, not the user's move
            if (fan.CanControl && cfg is not null && SilentStop.HasStopEvidence(cfg with { StopAtZero = true, IsPump = false }))
                _stopChoosableBefore.Add(fan.Id);
            row.PropertyChanged += OnFanRowChanged;
            Fans.Add(row);
            if (fan.CanControl)
                ControllableFans.Add(row);
        }
        HasControllableFans = ControllableFans.Count > 0;
        // The block reason was set before the rows existed - without this the button stays locked until a switch moves.
        RefreshCalibrateCommands();
        OnPropertyChanged(nameof(CalibrationText)); // counts the fans LinFan drives
        OnPropertyChanged(nameof(ShowCalibrationPumpHint));
        // Numbered over every detected fan in its order, hidden ones too - as the settings and the overview count.
        _detectedFans = snapshot.Fans
            .Select(f => (f.Id, fanCfgById.TryGetValue(f.Id, out FanConfig? cfg) ? cfg.Name ?? "" : ""))
            .ToList();
        var detected = snapshot.Fans.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        _undetectedFanNames = snapshot.Config.Fans.Where(f => !detected.Contains(f.FanId)).Select(f => f.Name).ToList();
        RefreshDefaultFanNames();

        // Temperature sensors: visibility from the config, otherwise hidden while the sensor has no reading (NaN - e.g.
        // EIO channels). The assistant no longer lists them; Finish saves these defaults.
        TemperatureSensors.Clear();
        foreach (SensorReading sensor in snapshot.Sensors.Where(s => s.Kind == SensorKind.Temperature))
        {
            bool visible = sensorCfgById.TryGetValue(sensor.Id, out SensorConfig? sc)
                ? !sc.Hidden
                : !double.IsNaN(sensor.Value);
            var opt = new SensorOption(sensor.Id, sensor.Name, visible, sc?.Group, sensor.Unit, sensor.Label);
            opt.SetLive(sensor.Value);
            TemperatureSensors.Add(opt);
        }
        RebuildSensorGroups(snapshot.Config.SensorGroups);

        string? bestId = SelectPrimarySensorId(TemperatureSensors, snapshot.Sensors);
        if (bestId is not null)
            SelectedPrimarySensor = TemperatureSensors.FirstOrDefault(s => s.Id == bestId);

        SelectedFan = Fans.FirstOrDefault();
        RebuildSchema();
    }

    // Every detected fan in its order with its saved name - a hidden one has no row, but takes a number all the same.
    private IReadOnlyList<(string Id, string Name)> _detectedFans = [];

    // Own names of the config's fans that are not detected right now - „Lüfter N" must not reuse them.
    private IReadOnlyList<string> _undetectedFanNames = [];

    /// <summary>
    /// Gives every row its „Lüfter N" (<see cref="DefaultFanNames"/>) - placeholder and name of an empty field. Counted
    /// like the settings and the overview (<see cref="DefaultFanNames.ApplyTo"/>): over every detected fan, so a hidden fan
    /// without a name keeps the number it has there.
    /// </summary>
    private void RefreshDefaultFanNames()
    {
        var rows = new Dictionary<string, OnboardingFanRow>(StringComparer.Ordinal);
        foreach (OnboardingFanRow row in Fans)
            rows.TryAdd(row.FanId, row);
        IReadOnlyList<string> defaults = DefaultFanNames.For(
            _detectedFans.Select(f => rows.TryGetValue(f.Id, out OnboardingFanRow? row) ? row.Name : f.Name).ToList(),
            _undetectedFanNames);
        for (int i = 0; i < _detectedFans.Count; i++)
            if (rows.TryGetValue(_detectedFans[i].Id, out OnboardingFanRow? row))
                row.DefaultName = defaults[i];
    }

    private void OnFanRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not OnboardingFanRow fan)
            return;
        switch (e.PropertyName)
        {
            // A name typed in one row can take the number another row's placeholder showed.
            case nameof(OnboardingFanRow.Name):
                if (ReferenceEquals(fan, SelectedFan))
                    _selectionFollowsSequence = false;
                RefreshDefaultFanNames();
                RebuildSchema();
                break;
            case nameof(OnboardingFanRow.DefaultName):
                RebuildSchema();
                break;
            case nameof(OnboardingFanRow.Location):
                if (_autoMarked.Remove(fan.FanId))
                {
                    fan.IsAutoMarked = false;
                    _markDeclined.Add(fan.FanId);
                }
                PresetStopAtZero(fan); // the suggestion follows the position
                RebuildSchema();
                if (ReferenceEquals(fan, _sequence.CurrentFan))
                    OnPropertyChanged(nameof(CalibrationQuestion));
                break;
            case nameof(OnboardingFanRow.IsManaged):
                OnFanManagedChanged(fan);
                break;
            case nameof(OnboardingFanRow.IsPump):
                OnFanPumpChanged(fan);
                break;
            case nameof(OnboardingFanRow.CalibrationState) when ReferenceEquals(fan, SelectedFan):
                OnPropertyChanged(nameof(CalibrateSelectedLabel));
                break;
            case nameof(OnboardingFanRow.SpeedSeen) when ReferenceEquals(fan, SelectedFan):
                RebuildSchema(); // it turned: "Not connected" is no longer offered
                break;
        }
    }

    /// <summary>
    /// Heuristik zur Auswahl des primären Temperatursensors:
    /// (1) Erster, dessen Name oder Id auf CPU-Schlüsselwörter passt;
    /// (2) Der mit der aktuell höchsten Temperatur;
    /// (3) Der erste in der Liste. Leere Liste → null.
    /// </summary>
    public static string? SelectPrimarySensorId(
        IEnumerable<SensorOption> sensors,
        IReadOnlyList<SensorReading> readings)
    {
        var all = sensors.ToList();
        // Hidden sensors are "not present" for the user - consider them only if EVERYTHING is hidden,
        // so Finish cannot dead-end without a primary sensor.
        List<SensorOption> options = all.Where(s => s.Visible).ToList();
        if (options.Count == 0)
            options = all;
        if (options.Count == 0)
            return null;

        // (1) CPU-Namens-Match
        var cpuPattern = new Regex(@"cpu|tctl|tdie|package|core", RegexOptions.IgnoreCase);
        SensorOption? cpuMatch = options.FirstOrDefault(
            s => cpuPattern.IsMatch(s.Name) || cpuPattern.IsMatch(s.Id));
        if (cpuMatch is not null)
            return cpuMatch.Id;

        // (2) Wärmster Sensor
        if (readings.Count > 0)
        {
            string? hottestId = readings
                .Where(r => r.Kind == SensorKind.Temperature && options.Any(o => o.Id == r.Id))
                .OrderByDescending(r => r.Value)
                .Select(r => r.Id)
                .FirstOrDefault();
            if (hottestId is not null)
                return hottestId;
        }

        // (3) Erster
        return options[0].Id;
    }
}
