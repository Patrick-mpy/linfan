// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Localization;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.Controllers;

// Settings › Airflow: the case schema with the fans, the pressure balance, notices with actions, the proposal for a
// target profile (only what changes, ticked rows taken over into that profile or into a new one) and the role curves.
// Everything is recomputed with the dirty check after every edit (curves and profiles included), right away when a fan's
// position, control, assignment or calibration changes, and after every rebuild - there is no "analyse" step any more.
// A fan on hardware auto still moves air: it stands in the schema and counts in the balance and the notices, but gets
// no proposal. Only a hidden read-only fan stays out.
public partial class CurveEditorController
{
    /// <summary>A link on the airflow page leads to another settings section („Zu den Lüftern").</summary>
    public event EventHandler<SettingsSection>? SettingsSectionRequested;

    /// <summary>A link on the airflow page leads into the curves tab (a profile, or one of its curves).</summary>
    public event EventHandler<EditorJump>? EditorJumpRequested;

    private bool _airflowStale; // a refresh was asked for during a WithoutHistory scope

    /// <summary>The zones of the case schema (grid part).</summary>
    [ObservableProperty] private IReadOnlyList<CaseZone> _airflowZones = [];

    /// <summary>„Ohne Position" / „Sonstige" below the case.</summary>
    [ObservableProperty] private IReadOnlyList<CaseZone> _airflowTray = [];

    [ObservableProperty] private AirflowBalance _airflowBalance = AirflowBalance.Empty;

    [ObservableProperty] private IReadOnlyList<AirflowHintRow> _airflowHints = [];

    /// <summary>The profile the proposal is for; the running one unless the user picks another.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AirflowTargetName), nameof(AirflowTargetIsRunning))]
    private ProfileRow? _airflowTarget;

    /// <summary>The target menu: every profile, the running one marked.</summary>
    [ObservableProperty] private IReadOnlyList<MenuChoice> _airflowTargetMenu = [];

    /// <summary>The fans whose curve the proposal changes in the target profile.</summary>
    public ObservableCollection<AirflowChangeRow> AirflowChanges { get; } = new();

    /// <summary>The target's role curves that would count their sensors otherwise under the picked aggregation.</summary>
    public ObservableCollection<AirflowAggregationRow> AirflowAggregationChanges { get; } = new();

    /// <summary>The options of „Bei mehreren Sensoren zählt".</summary>
    public IReadOnlyList<AirflowAggregationOption> AirflowAggregationOptions => AirflowAggregationOption.All;

    // The aggregation the user picked per target profile in this session. Without a pick the proposal derives it from the
    // target's role curves again on every refresh (AirflowTuneService.DeriveAggregation) - it is no config field.
    private readonly Dictionary<string, AirflowAggregation> _airflowAggregationPicks = new(StringComparer.Ordinal);

    /// <summary>
    /// „Bei mehreren Sensoren zählt" for the target profile: the user's pick, else what its role curves show. A write of
    /// the value already shown is ignored - the switch writes its selection back when it is built, and that is no pick.
    /// </summary>
    public AirflowAggregationOption SelectedAirflowAggregation
    {
        get => AirflowAggregationOption.For(_airflowProposal?.Aggregation ?? AirflowAggregation.Automatic);
        set
        {
            if (value is null || AirflowTarget is not { } target || _airflowProposal is not { } proposal
                || value.Value == proposal.Aggregation)
                return;
            _airflowAggregationPicks[target.Id] = value.Value;
            RefreshAirflowProposal();
        }
    }

    /// <summary>„Name · Kurve" of the fans that stay as they are.</summary>
    [ObservableProperty] private IReadOnlyList<string> _airflowUnchanged = [];

    [ObservableProperty] private bool _showAirflowUnchanged;

    [ObservableProperty] private IReadOnlyList<AirflowRoleTile> _airflowRoles = [];

    /// <summary>Curves of the target that would lose all their fans („Danach ohne Lüfter: …"); empty if none.</summary>
    [ObservableProperty] private string _airflowEmptiedText = "";

    private AirflowProposal? _airflowProposal;

    // Unticked rows, per target profile and fan - so switching the target back and forth keeps the user's choice.
    private readonly HashSet<string> _airflowSkipped = new(StringComparer.Ordinal);

    public string AirflowTargetName => AirflowTarget?.Name ?? "";

    public bool AirflowTargetIsRunning => AirflowTarget is not null && ReferenceEquals(AirflowTarget, ActiveProfile);

    public bool HasAirflowChanges => AirflowChanges.Count + AirflowAggregationChanges.Count > 0;

    public bool HasAirflowFanChanges => AirflowChanges.Count > 0;

    public bool HasAirflowAggregationChanges => AirflowAggregationChanges.Count > 0;

    public bool HasAirflowHints => AirflowHints.Count > 0;

    public bool HasAirflowUnchanged => AirflowUnchanged.Count > 0;

    public bool HasAirflowEmptied => AirflowEmptiedText.Length > 0;

    private int PickedAirflowChanges => AirflowChanges.Count(r => r.Apply) + AirflowAggregationChanges.Count(r => r.Apply);

    /// <summary>„1 Änderung" / „3 Änderungen · 2 gewählt".</summary>
    public string AirflowChangesText
    {
        get
        {
            int total = AirflowChanges.Count + AirflowAggregationChanges.Count;
            string count = total == 1
                ? Localizer.Instance["Airflow.OneChange"]
                : Localizer.Instance.Format("Airflow.Changes", total);
            int picked = PickedAirflowChanges;
            return picked == total ? count : count + Localizer.Instance.Format("Airflow.Picked", picked);
        }
    }

    /// <summary>„1 Lüfter bleibt gleich" / „N Lüfter bleiben gleich".</summary>
    public string AirflowUnchangedText => AirflowUnchanged.Count == 1
        ? Localizer.Instance["Airflow.OneUnchanged"]
        : Localizer.Instance.Format("Airflow.Unchanged", AirflowUnchanged.Count);

    /// <summary>„„X" folgt bereits dem Vorschlag." - shown when nothing would change.</summary>
    public string AirflowFollowsText => Localizer.Instance.Format("Airflow.Follows", AirflowTargetName);

    public string AirflowApplyLabel => Localizer.Instance.Format("Airflow.ApplyTo", AirflowTargetName);

    /// <summary>Why taking the ticked changes over is locked, or what it does.</summary>
    public string AirflowApplyTooltip =>
        PickedAirflowChanges == 0 ? Localizer.Instance["Airflow.NothingPicked"]
        : _airflowCurveLimitReached ? Localizer.Instance.Format("Airflow.TooManyCurves", ConfigLimits.MaxCurvesPerSet)
        : Localizer.Instance.Format("Airflow.ApplyTooltip", AirflowTargetName);

    public string AirflowCreateTooltip =>
        PickedAirflowChanges == 0 ? Localizer.Instance["Airflow.NothingPicked"]
        : Profiles.Count >= ConfigLimits.MaxProfiles ? Localizer.Instance.Format("Airflow.TooManyProfiles", ConfigLimits.MaxProfiles)
        : _airflowCurveLimitReached ? Localizer.Instance.Format("Airflow.TooManyCurves", ConfigLimits.MaxCurvesPerSet)
        : Localizer.Instance["Airflow.CreateTooltip"];

    /// <summary>„„X" läuft gerade nicht - wirkt erst nach dem Profilwechsel. Landet im Editor; erst Speichern …".</summary>
    public string AirflowFootText => (AirflowTargetIsRunning ? "" : Localizer.Instance.Format("Airflow.NotRunning", AirflowTargetName))
                                     + Localizer.Instance["Airflow.SaveToApply"];

    // The ticked changes would add more role curves than a profile may hold (the daemon would refuse the whole config) -
    // worked out with the emptied curves whenever the proposal or a tick changes (RefreshAirflowAfter).
    private bool _airflowCurveLimitReached;

    private bool CanApplyAirflow => AirflowTarget is not null && PickedAirflowChanges > 0 && !_airflowCurveLimitReached;

    private bool CanCreateAirflowProfile => CanApplyAirflow && Profiles.Count < ConfigLimits.MaxProfiles;

    private IReadOnlyList<AirflowChange> PickedChanges() => AirflowChanges.Where(r => r.Apply).Select(r => r.Change).ToList();

    // The fans whose ticked row also switches the silent stop on - set in the same history step as the assignments, checked
    // once more in case the switch moved since the rows were built.
    private List<FanAssignRow> PickedSilentStops() => AirflowChanges
        .Where(r => r.Apply && r.SetsSilentStop)
        .Select(r => Fans.FirstOrDefault(f => f.FanId == r.Change.FanId))
        .OfType<FanAssignRow>()
        .Where(f => f.OffersSilentStop(CaseType))
        .ToList();


    private IReadOnlyList<AirflowAggregationChange> PickedAggregationChanges() =>
        AirflowAggregationChanges.Where(r => r.Apply).Select(r => r.Change).ToList();

    partial void OnAirflowTargetChanged(ProfileRow? value)
    {
        ShowAirflowUnchanged = false;
        RefreshAirflowProposal();
        AirflowTargetMenu = BuildAirflowTargetMenu();
    }

    /// <summary>
    /// Recomputes the airflow page: schema, balance, notices, the proposal and the role curves. Called after every
    /// rebuild of the editor and whenever something it depends on changes (see <see cref="OnFanRowChanged"/>).
    /// </summary>
    private void RefreshAirflow(AppConfig? config = null)
    {
        // A rebuild (WithoutHistory) changes many rows at once - recompute once when it ends, not per row.
        if (_nonEditDepth > 0)
        {
            _airflowStale = true;
            return;
        }
        _airflowStale = false;

        if (!_initialized)
        {
            ClearAirflow();
            return;
        }

        config ??= BuildConfig();
        AirflowTuneResult result = AirflowTuneService.Analyze(config, AirflowText.CurveNames(), SensorOption.Labels(Sensors),
            ControllableFanIds());
        _airflowResult = result;

        var fans = Fans.Where(f => f.InAirflow).Select(SchemaFan).ToList();
        IReadOnlyList<CaseZone> zones = CaseSchema.Build(fans, CaseType);
        AirflowZones = zones.Where(z => !z.IsTray).ToList();
        AirflowTray = zones.Where(z => z.IsTray).ToList();
        AirflowBalance = AirflowText.Balance(result);
        AirflowHints = BuildAirflowHints(result);

        // Undo/redo, discard and a resync rebuild the profile rows: the target is found again by its id. Only a target
        // that is gone (deleted) falls back to the running profile.
        ProfileRow? target = AirflowTarget is { } current && Profiles.Contains(current)
            ? current
            : Profiles.FirstOrDefault(p => p.Id == AirflowTarget?.Id) ?? ActiveProfile ?? SelectedProfile ?? Profiles.FirstOrDefault();
        if (!ReferenceEquals(target, AirflowTarget))
        {
            AirflowTarget = target; // runs the proposal and rebuilds the menu
            return;
        }
        RefreshAirflowProposal(config);
        AirflowTargetMenu = BuildAirflowTargetMenu(); // profile names and the running profile may have changed
    }

    private void ClearAirflow()
    {
        _airflowResult = null;
        AirflowZones = [];
        AirflowTray = [];
        AirflowBalance = AirflowBalance.Empty;
        AirflowHints = [];
        AirflowTargetMenu = [];
        AirflowRoles = [];
        AirflowUnchanged = [];
        AirflowEmptiedText = "";
        _airflowCurveLimitReached = false;
        SetAirflowChanges([]);
        SetAirflowAggregationChanges([]);
        _airflowProposal = null;
        _airflowSkipped.Clear();
        _airflowAggregationPicks.Clear();
        AirflowTarget = null;
    }

    /// <summary>The fans the backend can control - a hidden one among them still moves air (<see cref="AirflowTuneService.Analyze(AppConfig, IReadOnlyDictionary{string, string}?, IReadOnlyDictionary{string, string}?, IReadOnlySet{string}?)"/>).</summary>
    private HashSet<string> ControllableFanIds() =>
        Fans.Where(f => f.CanControl).Select(f => f.FanId).ToHashSet(StringComparer.Ordinal);

    private CaseFan SchemaFan(FanAssignRow fan) => new(
        fan.FanId, fan.DisplayName, fan.Location.Value, fan.Manual,
        open: new RelayCommand(() => LocationDialogRequested?.Invoke(this, fan)),
        tooltip: Localizer.Instance.Format(
            !fan.CanControl ? "Airflow.FanTooltipReadOnly" : fan.IsUnmanaged ? "Airflow.FanTooltipHardwareAuto" : "Airflow.FanTooltip",
            fan.DisplayName, fan.Location.Display),
        isHardwareAuto: fan.IsUnmanaged);

    private IReadOnlyList<MenuChoice> BuildAirflowTargetMenu() => Profiles
        .Select(p => MenuChoice.Value(p.Name, new RelayCommand(() => AirflowTarget = p), ReferenceEquals(p, AirflowTarget),
            detail: ReferenceEquals(p, ActiveProfile) ? Localizer.Instance["Airflow.Running"] : ""))
        .ToList();

    private void RefreshAirflowProposal(AppConfig? config = null)
    {
        if (!_initialized || AirflowTarget is not { } target)
        {
            _airflowProposal = null;
            _airflowCurveLimitReached = false;
            SetAirflowChanges([]);
            SetAirflowAggregationChanges([]);
            AirflowUnchanged = [];
            AirflowRoles = [];
            AirflowEmptiedText = "";
            OnPropertyChanged(nameof(SelectedAirflowAggregation));
            return;
        }

        Profile state = CurrentStateOf(target);
        var fanIds = Fans.Where(f => f.IsControlled).Select(f => f.FanId);
        AirflowAggregation? picked = _airflowAggregationPicks.TryGetValue(target.Id, out AirflowAggregation pick) ? pick : null;
        AirflowProposal proposal = AirflowTuneService.Propose(
            config ?? BuildConfig(), state, fanIds, AirflowText.CurveNames(), SensorOption.Labels(Sensors), picked);
        _airflowProposal = proposal;
        OnPropertyChanged(nameof(SelectedAirflowAggregation));

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (CurveConfig curve in state.Curves)
            names.TryAdd(curve.Id, curve.Name);
        foreach (AirflowRoleCurve role in proposal.RoleCurves)
            names.TryAdd(role.Curve.Id, role.Curve.Name);
        string NameOf(string? curveId) => curveId is null
            ? Localizer.Instance["CurveEditorCtrl.NoCurveHardwareAuto"]
            : names.GetValueOrDefault(curveId, curveId);

        var rows = new List<AirflowChangeRow>();
        var unchanged = new List<string>();
        foreach (AirflowChange change in proposal.Changes)
        {
            FanAssignRow fan = Fans.First(f => f.FanId == change.FanId);
            if (!change.Changed)
            {
                unchanged.Add(Localizer.Instance.Format("Airflow.UnchangedEntry", fan.DisplayName, NameOf(change.CurrentCurveId)));
                continue;
            }
            CurveConfig? existing = change.ProposedCurveId is { } proposed ? state.Curves.FirstOrDefault(c => c.Id == proposed) : null;
            rows.Add(new AirflowChangeRow(change, fan.DisplayName, CaseSchema.Label(fan.Location.Value, CaseType),
                FanLocationOption.DirectionOf(fan.Location.Value), NameOf(change.CurrentCurveId), NameOf(change.ProposedCurveId),
                isNewCurve: change.ProposedCurveId is not null && existing is null, isCurveOff: existing is { Enabled: false },
                apply: !_airflowSkipped.Contains(SkipKey(target, change.FanId)),
                setsSilentStop: ReferenceEquals(target, ActiveProfile) && fan.OffersSilentStop(CaseType)
                    && proposal.RoleCurves.FirstOrDefault(r => r.Curve.Id == change.ProposedCurveId) is { } role
                    // The flag is a fan's, not a profile's: only for the running profile, and only where the proposed curve
                    // has a leading 0 % zone (the silent tables) - with any other the fan would never stop.
                    && SilentStop.HasStopZone(role.Curve.Points)));
        }
        SetAirflowChanges(rows);
        AirflowUnchanged = unchanged;

        SetAirflowAggregationChanges(proposal.AggregationChanges
            .Select(change => new AirflowAggregationRow(change,
                Localizer.Instance.Format("Airflow.AggregationChangeTitle", AirflowText.RoleTitle(change.CurveId, CaseType), change.SourceCount),
                NameOf(change.CurveId), apply: !_airflowSkipped.Contains(AggregationSkipKey(target, change.CurveId))))
            .ToList());

        RefreshAirflowRoles();
        RefreshAirflowAfter();
        NotifyAirflowCounts();
    }

    // The role tiles name each curve's sources by the aggregation it would have: a ticked aggregation row counts.
    private void RefreshAirflowRoles()
    {
        if (AirflowTarget is not { } target || _airflowProposal is not { } proposal)
        {
            AirflowRoles = [];
            return;
        }
        var aggregations = PickedAggregationChanges().ToDictionary(c => c.CurveId, c => c.Proposed, StringComparer.Ordinal);
        AirflowRoles = proposal.RoleCurves.Select(r => RoleTile(target, r, proposal,
            aggregations.TryGetValue(r.Curve.Id, out SensorAggregation aggregation) ? aggregation : r.Curve.Aggregation)).ToList();
    }

    private AirflowRoleTile RoleTile(ProfileRow target, AirflowRoleCurve role, AirflowProposal proposal, SensorAggregation aggregation)
    {
        CurveConfig curve = role.Curve with { Aggregation = aggregation };
        var fanNames = proposal.Changes
            .Where(c => c.ProposedCurveId == curve.Id)
            .Select(c => Fans.First(f => f.FanId == c.FanId).DisplayName)
            .ToList();
        // The proposal takes a role curve the profile has as it is - switched off too, which leaves its fans on hardware auto.
        bool off = role.InProfile && !curve.Enabled;
        return AirflowText.RoleTile(curve, CaseType, id => Sensors.FirstOrDefault(s => s.Id == id)?.Name ?? id, fanNames) with
        {
            InProfile = role.InProfile,
            StateText = Localizer.Instance[off ? "Airflow.CurveOff" : role.InProfile ? "Airflow.CurveExists" : "Airflow.CurveFromTemplate"],
            StateTone = off ? StatusTone.Warn : role.InProfile ? StatusTone.Ok : StatusTone.Muted,
            StateTooltip = off ? Localizer.Instance["Airflow.CurveOffTooltip"] : null,
            Open = role.InProfile ? new RelayCommand(() => EditorJumpRequested?.Invoke(this, new EditorJump(target.Id, curve.Id))) : null,
        };
    }

    private static string SkipKey(ProfileRow target, string fanId) => target.Id + "\n" + fanId;

    // Its own part after the target id, so a curve id never meets a fan id; ForgetAirflowTicks clears both.
    private static string AggregationSkipKey(ProfileRow target, string curveId) => target.Id + "\n\naggregation\n" + curveId;

    private void SetAirflowAggregationChanges(IReadOnlyList<AirflowAggregationRow> rows)
    {
        foreach (AirflowAggregationRow row in AirflowAggregationChanges)
            row.PropertyChanged -= OnAirflowAggregationTicked;
        AirflowAggregationChanges.Clear();
        foreach (AirflowAggregationRow row in rows)
        {
            row.PropertyChanged += OnAirflowAggregationTicked;
            AirflowAggregationChanges.Add(row);
        }
        NotifyAirflowCounts();
    }

    private void OnAirflowAggregationTicked(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AirflowAggregationRow.Apply) || sender is not AirflowAggregationRow row
            || AirflowTarget is not { } target)
            return;
        string key = AggregationSkipKey(target, row.Change.CurveId);
        if (row.Apply)
            _airflowSkipped.Remove(key);
        else
            _airflowSkipped.Add(key);
        RefreshAirflowRoles();
        RefreshAirflowAfter();
        NotifyAirflowCounts();
    }

    private void SetAirflowChanges(IReadOnlyList<AirflowChangeRow> rows)
    {
        foreach (AirflowChangeRow row in AirflowChanges)
            row.PropertyChanged -= OnAirflowChangeTicked;
        AirflowChanges.Clear();
        foreach (AirflowChangeRow row in rows)
        {
            row.PropertyChanged += OnAirflowChangeTicked;
            AirflowChanges.Add(row);
        }
        NotifyAirflowCounts();
    }

    private void OnAirflowChangeTicked(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AirflowChangeRow.Apply) || sender is not AirflowChangeRow row || AirflowTarget is not { } target)
            return;
        string key = SkipKey(target, row.Change.FanId);
        if (row.Apply)
            _airflowSkipped.Remove(key);
        else
            _airflowSkipped.Add(key);
        RefreshAirflowAfter();
        NotifyAirflowCounts();
    }

    // What the ticked changes would leave behind: the target's curves that had fans and would have none, and whether the
    // profile would hold more curves than allowed.
    private void RefreshAirflowAfter()
    {
        if (AirflowTarget is not { } target || _airflowProposal is not { } proposal)
        {
            AirflowEmptiedText = "";
            _airflowCurveLimitReached = false;
            return;
        }
        Profile state = CurrentStateOf(target);
        Profile after = AirflowTuneService.ApplyTo(state, proposal, PickedChanges(), PickedAggregationChanges());
        _airflowCurveLimitReached = after.Curves.Count > ConfigLimits.MaxCurvesPerSet;
        var usedAfter = after.Assignments.Select(a => a.CurveId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var usedBefore = state.Assignments.Select(a => a.CurveId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var emptied = state.Curves.Where(c => usedBefore.Contains(c.Id) && !usedAfter.Contains(c.Id)).Select(c => c.Name).ToList();
        AirflowEmptiedText = emptied.Count == 0
            ? ""
            : Localizer.Instance.Format("Airflow.Emptied", string.Join(", ", emptied.Select(n => Localizer.Instance.Format("Airflow.EmptiedCurve", n))));
    }

    partial void OnAirflowEmptiedTextChanged(string value) => OnPropertyChanged(nameof(HasAirflowEmptied));

    partial void OnAirflowHintsChanged(IReadOnlyList<AirflowHintRow> value) => OnPropertyChanged(nameof(HasAirflowHints));

    partial void OnAirflowUnchangedChanged(IReadOnlyList<string> value)
    {
        OnPropertyChanged(nameof(HasAirflowUnchanged));
        OnPropertyChanged(nameof(AirflowUnchangedText));
    }

    private void NotifyAirflowCounts()
    {
        OnPropertyChanged(nameof(HasAirflowChanges));
        OnPropertyChanged(nameof(HasAirflowFanChanges));
        OnPropertyChanged(nameof(HasAirflowAggregationChanges));
        OnPropertyChanged(nameof(AirflowChangesText));
        OnPropertyChanged(nameof(AirflowApplyLabel));
        OnPropertyChanged(nameof(AirflowApplyTooltip));
        OnPropertyChanged(nameof(AirflowCreateTooltip));
        OnPropertyChanged(nameof(AirflowFollowsText));
        OnPropertyChanged(nameof(AirflowFootText));
        OnPropertyChanged(nameof(AirflowTargetName));
        OnPropertyChanged(nameof(AirflowTargetIsRunning));
        ApplyAirflowToTargetCommand.NotifyCanExecuteChanged();
        CreateAirflowProfileCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Writes the ticked changes into the target profile - the one shown in the editor through the editor, any other
    /// straight into its row. One history step; it takes effect with Save (and, for a profile that is not running,
    /// once it is switched to).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanApplyAirflow))]
    private void ApplyAirflowToTarget()
    {
        if (AirflowTarget is not { } target || _airflowProposal is not { } proposal)
            return;
        Profile updated = AirflowTuneService.ApplyTo(CurrentStateOf(target), proposal, PickedChanges(), PickedAggregationChanges());
        List<FanAssignRow> silent = PickedSilentStops();
        ForgetAirflowTicks(target);
        RecordStep(() => // its dirty check recomputes the page
        {
            foreach (FanAssignRow fan in silent)
                fan.StopAtZero = true;
            if (ReferenceEquals(target, SelectedProfile))
            {
                ReloadEditor(updated.Curves, updated.Assignments);
            }
            else
            {
                target.Curves = updated.Curves;
                target.Assignments = Normalized(updated.Assignments);
            }
        });
        SetStatus(Localizer.Instance.Format("Airflow.Applied", target.Name), autoHide: true);
    }

    /// <summary>
    /// Creates a copy of the target profile with the ticked changes („X · Airflow"); the target stays as it is. Curves
    /// that lose all their fans are left out of the copy. The new profile is not running; it becomes the target.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCreateAirflowProfile))]
    private void CreateAirflowProfile()
    {
        if (AirflowTarget is not { } source || _airflowProposal is not { } proposal)
            return;
        Profile created = AirflowTuneService.AsNewProfile(CurrentStateOf(source), proposal, PickedChanges(),
            NewProfileId(), UniqueAirflowProfileName(source.Name), PickedAggregationChanges());
        ProfileRow row = RowOf(created);
        ForgetAirflowTicks(source);
        RecordStep(() =>
        {
            Profiles.Add(row);
            NotifyProfileActivationChanged();
        });
        AirflowTarget = row; // runs the proposal for it
        SetStatus(Localizer.Instance.Format("Airflow.Created", row.Name), autoHide: true);
    }

    private string UniqueAirflowProfileName(string sourceName)
    {
        return UniqueName(Localizer.Instance.Format("Airflow.NewProfileName", sourceName),
            name => Profiles.Any(p => string.Equals(p.Name, name, StringComparison.CurrentCultureIgnoreCase)));
    }

    private void ForgetAirflowTicks(ProfileRow target) => _airflowSkipped.RemoveWhere(k => k.StartsWith(target.Id + "\n", StringComparison.Ordinal));

    /// <summary>„Im Editor öffnen" when the target already follows the proposal.</summary>
    [RelayCommand]
    private void OpenAirflowTarget()
    {
        if (AirflowTarget is { } target)
            EditorJumpRequested?.Invoke(this, new EditorJump(target.Id));
    }

    // The analysis the airflow page shows - kept to rebuild its notices alone when only their actions change.
    private AirflowTuneResult? _airflowResult;

    // Notices with the action that resolves each - built from the analysis and the rows; the actions open „Position
    // wählen", calibrate the fan or lead to Settings › Lüfter.
    private IReadOnlyList<AirflowHintRow> BuildAirflowHints(AirflowTuneResult result)
    {
        // The fans on the page, and one turning on an output marked as not connected (its notice offers „Position wählen").
        var rows = Fans.Where(f => f.InAirflow || f.TurnsOnEmptyMark)
            .ToDictionary(f => f.FanId, StringComparer.Ordinal);
        var fans = rows.Values
            .Select(f => new AirflowHintFan(f.FanId, f.DisplayName, f.Location.Value, f.IsControlled, f.CalibrateCommand, f.TurnsOnEmptyMark))
            .ToList();
        var actions = new AirflowHintActions(
            Open: fan => new RelayCommand(() => LocationDialogRequested?.Invoke(this, rows[fan.FanId])),
            ToFans: new RelayCommand(() => SettingsSectionRequested?.Invoke(this, SettingsSection.Fans)),
            PositionTooltip: Localizer.Instance["Airflow.SetPositionTooltip"],
            DirectionTooltip: Localizer.Instance["Airflow.CheckDirectionTooltip"],
            InCaseTooltip: caseName => Localizer.Instance.Format("Airflow.SetPositionInCaseTooltip", caseName),
            CalibrateTooltip: Localizer.Instance["Airflow.CalibrateTooltip"]);
        return AirflowHintBuilder.Build(result, fans, CaseType, _deviceActionsBlocked, actions);
    }
}
