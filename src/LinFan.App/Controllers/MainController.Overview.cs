// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.Controllers;

// The overview tab: status tiles, hints, control loops, temperature tiles and the fan table. Everything is derived from
// the last connected snapshot - offline it stays as it was (frozen, dimmed) instead of emptying.
public partial class MainController
{
    private const int MaxLoopHistory = 60;

    private readonly Dictionary<string, ObservableCollection<double>> _loopHistory = new(StringComparer.Ordinal);
    private readonly HashSet<string> _openGroupKeys = new(StringComparer.OrdinalIgnoreCase);
    private string _loopsSignature = "";
    private string _visibleFansSignature = "";
    private MonitorSnapshot? _lastLive;
    private IReadOnlySet<string>? _hintsNearLimit; // of the last snapshot, for a rebuild between ticks
    private DateTimeOffset _lastLiveAt;
    private bool _hintsConnected;

    /// <summary>One row per curve of the running profile that has a sensor and a fan.</summary>
    public ObservableCollection<LoopRow> Loops { get; } = new();

    /// <summary>The overview's hints, heaviest first - the hint strip below the tiles.</summary>
    public ObservableCollection<OverviewHint> Hints { get; } = new();

    /// <summary>The hints after the first: the strip lists them below it while <see cref="IsHintsOpen"/>.</summary>
    public ObservableCollection<OverviewHint> MoreHints { get; } = new();

    /// <summary>Asks the view to scroll to a section (pure UI, done in the code-behind).</summary>
    public event EventHandler<OverviewSection>? OverviewScrollRequested;

    /// <summary>True once a connected snapshot arrived - before that the overview says "Connecting …".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverviewConnecting), nameof(OverviewFrozen), nameof(ShowNoSensors), nameof(ShowNoFans))]
    private bool _hasLiveData;

    /// <summary>No connected snapshot yet: the overview shows "Connecting …", never "no sensors detected".</summary>
    public bool OverviewConnecting => !HasLiveData;

    /// <summary>Offline after having been connected: the overview shows the last state, dimmed, with its time.</summary>
    public bool OverviewFrozen => HasLiveData && !Connected;

    /// <summary>"As of 14:03:12" - when the frozen state was received.</summary>
    [ObservableProperty] private string _frozenAtText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusIsNotice), nameof(StatusIsCritical))]
    private OverviewStatus _overviewStatus = new(OverviewLevel.Ok, "", "");

    public bool StatusIsNotice => OverviewStatus.Level == OverviewLevel.Notice;
    public bool StatusIsCritical => OverviewStatus.Level == OverviewLevel.Critical;

    /// <summary>The hottest-sensor, average and fans tiles, the running profile's name and the section captions.</summary>
    [ObservableProperty] private OverviewTiles _tiles = OverviewTiles.Empty;

    /// <summary>The heaviest hint: it always stands on top of the strip, with its action.</summary>
    [ObservableProperty] private OverviewHint? _firstHint;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHints), nameof(HasMoreHints))]
    private int _hintCount;

    /// <summary>The hints after the first are listed too (only possible from two hints on).</summary>
    [ObservableProperty] private bool _isHintsOpen;

    /// <summary>The "+N" button's tooltip: show the other hints, or hide them again.</summary>
    [ObservableProperty] private string _toggleHintsTooltip = "";

    /// <summary>The "+N" button's accessible name: its visible text first, so voice control finds it by what it shows.</summary>
    [ObservableProperty] private string _toggleHintsName = "";

    /// <summary>Without hints the strip says that temperatures and fans are within range.</summary>
    public bool HasHints => HintCount > 0;

    /// <summary>From two hints on the strip offers the rest ("+N").</summary>
    public bool HasMoreHints => HintCount > 1;

    /// <summary>"+2 more" on the button that lists the other hints.</summary>
    [ObservableProperty] private string _moreHintsText = "";

    /// <summary>
    /// The strip without hints: within range - or, without a single readable sensor, that LinFan finds none (then
    /// "within range" would claim what nothing measures).
    /// </summary>
    [ObservableProperty] private string _noHintsText = "";

    /// <summary>The strip without hints has a readable sensor behind it: a check mark, else the info shape.</summary>
    [ObservableProperty] private bool _noHintsAllGood = true;

    partial void OnIsHintsOpenChanged(bool value) => RefreshToggleHintsTooltip();

    /// <summary>With every hint rebuild too, so the texts follow the count and a language switch.</summary>
    private void RefreshToggleHintsTooltip()
    {
        Localizer l = Localizer.Instance;
        int more = Math.Max(0, HintCount - 1);
        MoreHintsText = more == 1 ? l["Overview.MoreHintOne"] : l.Format("Overview.MoreHints", more);
        ToggleHintsTooltip = l[IsHintsOpen ? "Overview.HideMoreHints" : "Overview.ShowMoreHints"];
        ToggleHintsName = $"{MoreHintsText} - {ToggleHintsTooltip}";
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoLoops))]
    private bool _hasLoops;

    public bool ShowNoLoops => !HasLoops;

    [RelayCommand(CanExecute = nameof(CanToggleHints))]
    private void ToggleHints() => IsHintsOpen = !IsHintsOpen;

    private bool CanToggleHints() => HasMoreHints;

    /// <summary>The status tile: opens the rest of the hints (when there is a rest) and brings the strip into view.</summary>
    [RelayCommand]
    private void ShowHints()
    {
        if (HasMoreHints)
            IsHintsOpen = true;
        OverviewScrollRequested?.Invoke(this, OverviewSection.Hints);
    }

    [RelayCommand]
    private void ShowTemperatures() => OverviewScrollRequested?.Invoke(this, OverviewSection.Temperatures);

    [RelayCommand]
    private void ShowFans() => OverviewScrollRequested?.Invoke(this, OverviewSection.Fans);

    /// <summary>The profile menu's "Edit profiles …": the running profile in the curves tab's profile pane.</summary>
    [RelayCommand]
    private void OpenRunningProfile()
    {
        SelectRunningProfile();
        Editor.Pane = CurveTabPane.Profile;
        SelectedTabIndex = 1;
    }

    /// <summary>
    /// Opens a curve of the running profile in the editor. A curve the editor no longer has (deleted there, not saved
    /// yet) falls back to the running profile's page instead of whatever curve happens to be selected.
    /// </summary>
    public void EditCurve(string curveId)
    {
        SelectRunningProfile();
        if (Editor.Curves.FirstOrDefault(c => c.Id == curveId) is { } row)
        {
            Editor.SelectedCurve = row;
            Editor.Pane = CurveTabPane.Curve;
        }
        else
        {
            Editor.Pane = CurveTabPane.Profile;
        }
        SelectedTabIndex = 1;
    }

    /// <summary>Opens a profile - and optionally one of its curves - in the curves tab (links of the airflow page).</summary>
    public void OpenInEditor(EditorJump jump)
    {
        if (Editor.Profiles.FirstOrDefault(p => p.Id == jump.ProfileId) is { } profile && !ReferenceEquals(Editor.SelectedProfile, profile))
            Editor.SelectedProfile = profile;
        if (jump.CurveId is { } curveId && Editor.Curves.FirstOrDefault(c => c.Id == curveId) is { } curve)
        {
            Editor.SelectedCurve = curve;
            Editor.Pane = CurveTabPane.Curve;
        }
        else
        {
            Editor.Pane = CurveTabPane.Profile;
        }
        SelectedTabIndex = 1;
    }

    /// <summary>The overview mirrors the daemon, so its links lead to the running profile, not to the one being edited.</summary>
    private void SelectRunningProfile()
    {
        if (Editor.ActiveProfile is { } active && !ReferenceEquals(Editor.SelectedProfile, active))
            Editor.SelectedProfile = active;
    }

    /// <summary>Recomputes the overview from the last connected snapshot (every tick, connected or not).</summary>
    private void ApplyOverview(MonitorSnapshot snapshot, bool fresh)
    {
        if (_lastLive is not { } live)
            return;

        FrozenAtText = Localizer.Instance.Format("Overview.FrozenAt",
            _lastLiveAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
        // Every tick, also offline: the signature holds the "ungrouped" label, so a language switch renames that tile.
        RebuildSensorGroupsIfChanged(live.Config.SensorGroups);
        ApplyFanControl(live);
        RebuildLoopsIfChanged(live);
        foreach (LoopRow loop in Loops)
        {
            bool daemonEnabled = live.Config.Curves.FirstOrDefault(c => c.Id == loop.Curve.Id)?.Enabled ?? loop.Curve.Enabled;
            loop.Refresh(canToggle: Connected, daemonEnabled, fresh: fresh && snapshot.Connected);
        }
        foreach (SensorGroup tile in SensorGroups)
            tile.Refresh();
        ApplyHints(live);
        Tiles = OverviewTiles.Build(live, Connected);
        NoHintsAllGood = Tiles.HasReadableSensor;
        NoHintsText = Localizer.Instance[NoHintsAllGood ? "Overview.NoHints" : "Overview.NoSensorsFound"];
    }

    private void ApplyFanControl(MonitorSnapshot live)
    {
        string blocked = DeviceActionBlock.Reason(Connection.Problem, live.DryRun, DeviceActionBlock.Busy(live),
            Editor.HasUnsavedPumpMarking);
        foreach (FanReading reading in live.Fans)
        {
            if (!_fanRows.TryGetValue(reading.Id, out FanRow? row))
                continue;
            row.PumpPending = Editor.Fans.FirstOrDefault(f => f.FanId == reading.Id)?.PumpMarkingUnsaved == true;
            row.PumpMarkingUnsaved = Editor.HasUnsavedPumpMarking;
            row.Control = FanControlResolver.Resolve(reading, live, Connected);
            row.PumpHeld = Connected && !live.DryRun && live.LatchedPumps?.Contains(reading.Id) == true;
            row.OverriddenCurveName = FanControlResolver.AssignedCurve(reading.Id, live.Config) is { Enabled: true } curve
                ? curve.Name
                : null;
            row.IsOffline = !Connected;
            if (row.PumpPending)
                row.LetGo(); // every tick: a let-go that got lost, or a manual state a snapshot brought back
            row.IsDryRun = live.DryRun;
            row.CalibrateBlockedReason = DeviceActionBlock.CalibrateReason(blocked, live, reading);
            row.RefreshTexts();
        }
    }

    private void ApplyHints(MonitorSnapshot live)
    {
        _hintsNearLimit = _nearLimit.Update(live, Connection.Problem == ConnectionProblem.None);
        RebuildHints(live);
    }

    /// <summary>
    /// The sensor driver card changed what the overview should say (hidden, shown again, a load gave up): the hints follow
    /// at once, from the last snapshot and its near-limit set - not with the next tick. A change while a snapshot is being
    /// applied is left to that snapshot's own pass.
    /// </summary>
    private void OnSensorDriverChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SensorDriverController.NeedsSetup) && !_applying && _lastLive is { } live)
            RebuildHints(live);
    }

    // The calibration revision whose "recalibrate" hint the user hid (UiSettings.DismissedCalibrationRevision), read once.
    private int? _dismissedCalibrationRevision;
    private bool _dismissedCalibrationRevisionRead;

    private int? DismissedCalibrationRevision
    {
        get
        {
            if (!_dismissedCalibrationRevisionRead)
            {
                _dismissedCalibrationRevision = Settings.Store.Load().DismissedCalibrationRevision;
                _dismissedCalibrationRevisionRead = true;
            }
            return _dismissedCalibrationRevision;
        }
    }

    /// <summary>
    /// Settings › Diagnostics: the user hid the hint to recalibrate, and fans with an outdated calibration are still there -
    /// the way back (<see cref="ShowCalibrationHintAgainCommand"/>).
    /// </summary>
    [ObservableProperty] private bool _calibrationHintHidden;

    [RelayCommand]
    private void ShowCalibrationHintAgain() => SetDismissedCalibrationRevision(null);

    private void SetDismissedCalibrationRevision(int? revision)
    {
        _dismissedCalibrationRevision = revision;
        _dismissedCalibrationRevisionRead = true;
        Settings.Store.Update(s => s with { DismissedCalibrationRevision = revision });
        if (_lastLive is { } live)
            RebuildHints(live);
    }

    private void RebuildHints(MonitorSnapshot live)
    {
        int? dismissedRevision = DismissedCalibrationRevision;
        // This GUI's run of several fans counts between two of them too, when the service reports none running.
        bool calibrating = Editor.IsCalibratingFans || OverviewHints.CalibrationRunning(live);
        OverviewHints.Sync(Hints, OverviewHints.Build(live, Connection.Problem, _hintsNearLimit, Editor.HasUnsavedPumpMarking,
            SensorDriver.NeedsSetup, dismissedRevision, live.CalibrationRevision, calibrating));
        // Like the hint it brings back: not while a calibration runs.
        CalibrationHintHidden = Connected && !calibrating && live.CalibrationRevision is { } current
                                && dismissedRevision >= current && OverviewHints.OutdatedCalibrations(live, current) > 0;
        foreach (OverviewHint hint in Hints)
        {
            if (hint.Command is null)
            {
                OverviewHint bound = hint;
                hint.Command = new RelayCommand(() => ActOnHint(bound, bound.Action), () => !bound.NeedsDaemon || Connected);
                hint.SecondCommand = new RelayCommand(() => ActOnHint(bound, bound.SecondAction));
                hint.DismissCommand = new RelayCommand(() => DismissHint(bound));
            }
            else if (_hintsConnected != Connected)
            {
                ((RelayCommand)hint.Command).NotifyCanExecuteChanged();
            }
        }
        _hintsConnected = Connected;
        FirstHint = Hints.Count > 0 ? Hints[0] : null;
        FilteredListView.Reorder(MoreHints, Hints.Skip(1).ToList());
        HintCount = Hints.Count;
        ToggleHintsCommand.NotifyCanExecuteChanged();
        if (Hints.Count < 2)
            IsHintsOpen = false;
        RefreshToggleHintsTooltip();
        OverviewStatus = OverviewStatus.From(Hints, OverviewStatus.ServiceLine(Connection.Problem, live.DryRun, live.FailSafe,
            live.Fans.Any(f => f.ControlState is FanControlState.Curve or FanControlState.Stopped)));
        ApplyNavBadge();
    }

    /// <summary>„Don't show again" on a hint that offers it.</summary>
    private void DismissHint(OverviewHint hint)
    {
        if (hint.Key == OverviewHints.CalibrationOutdatedKey && _lastLive?.CalibrationRevision is { } current)
            SetDismissedCalibrationRevision(current);
    }

    private void ActOnHint(OverviewHint hint, HintAction action)
    {
        switch (action)
        {
            case HintAction.ShowTemperatureGroup:
                string key = hint.Target ?? "";
                _openGroupKeys.Add(key);
                foreach (SensorGroup tile in SensorGroups.Where(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase)))
                    tile.IsOpen = true;
                OverviewScrollRequested?.Invoke(this, OverviewSection.Temperatures);
                break;
            case HintAction.BackToCurve when hint.Target is { } fanId && _fanRows.TryGetValue(fanId, out FanRow? fan):
                if (fan.BackToCurveCommand.CanExecute(null))
                    fan.BackToCurveCommand.Execute(null);
                break;
            case HintAction.EnableCurve when Connected && Editor.LiveCurves.FirstOrDefault(c => c.Id == hint.Target) is { } curve:
                Editor.SetCurveEnabled(curve, true);
                break;
            case HintAction.OpenCurve when hint.Target is { } curveId:
                EditCurve(curveId);
                break;
            case HintAction.RecalibrateOutdated:
                ShowFansAndCalibrateOutdated();
                break;
            case HintAction.ShowFans:
                OverviewScrollRequested?.Invoke(this, OverviewSection.Fans);
                break;
            // The fan row's own command: the same lock (offline, dry run, another device action) as its button.
            case HintAction.Calibrate when hint.Target is { } fanId && _fanRows.TryGetValue(fanId, out FanRow? fan):
                fan.CalibrateCommand.Execute(null);
                break;
            case HintAction.ReviewHardware:
                ReviewHardwareChanges();
                break;
            case HintAction.OpenFanSettings when hint.Target is { } fanId:
                OpenSettings();
                Settings.OpenSection(SettingsSection.Fans);
                if (Editor.Fans.FirstOrDefault(f => f.FanId == fanId) is { } settingsRow)
                    settingsRow.ShowAdvanced = true; // the pump switch and the speed sensor live there
                break;
            case HintAction.OpenSensorDriver:
                OpenSettings();
                Settings.OpenSection(SettingsSection.Diagnostics);
                break;
            case HintAction.AcknowledgePumpStop when Connected && hint.Target is { } fanId && _sink is not null:
                _ = _sink.SendAcknowledgePumpStopAsync(fanId);
                break;
        }
    }

    /// <summary>
    /// Brings the control loops in line with the daemon's set (<c>Editor.LiveCurves</c> + the config's assignments) - not
    /// the editor: another profile may be open there, and even the running one may carry unsaved edits that regulate
    /// nothing yet. A fan LinFan does not control (<see cref="FanConfig.Hidden"/>) is skipped by its curve and does not
    /// count. Rows are kept per curve id and re-pointed at the rebuilt curve, so a toggle (which rebuilds the set once the
    /// daemon confirms it) does not take the focus away.
    /// </summary>
    private void RebuildLoopsIfChanged(MonitorSnapshot live)
    {
        var fansByCurve = new Dictionary<string, List<FanRow>>(StringComparer.Ordinal);
        foreach (FanConfig fan in live.Config.Fans)
        {
            if (FanControlScope.IsLeftAlone(fan) || fan.AssignedCurveId is not { } curveId || _fanRows.GetValueOrDefault(fan.FanId) is not { } row)
                continue;
            if (!fansByCurve.TryGetValue(curveId, out List<FanRow>? list))
                fansByCurve[curveId] = list = new List<FanRow>();
            if (!list.Contains(row)) // a hand-edited config may list a fan twice
                list.Add(row);
        }

        var rows = new List<(CurveEditRow Curve, List<FanRow> Fans)>();
        foreach (CurveEditRow curve in Editor.LiveCurves)
        {
            if (curve.Sources.Count > 0 && fansByCurve.TryGetValue(curve.Id, out List<FanRow>? fans) && fans.Count > 0)
                rows.Add((curve, fans));
        }

        // The revision belongs in the signature: an edited and saved curve keeps its id, but its row is replaced - without
        // it the loop would stay on the discarded row, which no longer receives live values.
        string signature = Editor.LiveCurvesRevision + "␝" + string.Join("|", rows.Select(r =>
            $"{r.Curve.Id}␟{string.Join(",", r.Fans.Select(f => f.FanId))}␟{string.Join(",", r.Curve.Sources.Select(s => s.Id))}"));
        if (signature != _loopsSignature)
        {
            _loopsSignature = signature;
            var existing = Loops.ToDictionary(l => l.Curve.Id, StringComparer.Ordinal);
            var target = new List<LoopRow>();
            foreach (var (curve, fans) in rows)
            {
                if (existing.TryGetValue(curve.Id, out LoopRow? kept))
                {
                    kept.Rebind(curve, fans);
                    target.Add(kept);
                }
                else
                {
                    string curveId = curve.Id;
                    target.Add(new LoopRow(curve, fans, LoopHistory(curveId),
                        enabled => SetLoopEnabled(curveId, enabled),
                        () => EditCurve(curveId)));
                }
            }
            FilteredListView.Reorder(Loops, target);
            HasLoops = Loops.Count > 0;
            foreach (string stale in _loopHistory.Keys.Where(id => Editor.LiveCurves.All(c => c.Id != id)).ToList())
                _loopHistory.Remove(stale);
        }

        if (!Connected)
            return; // frozen: no new points
        foreach (CurveEditRow curve in Editor.LiveCurves)
        {
            if (double.IsNaN(curve.LiveTemperature))
                continue;
            ObservableCollection<double> history = LoopHistory(curve.Id);
            history.Add(curve.LiveTemperature);
            while (history.Count > MaxLoopHistory)
                history.RemoveAt(0);
        }
    }

    private ObservableCollection<double> LoopHistory(string curveId)
    {
        if (!_loopHistory.TryGetValue(curveId, out ObservableCollection<double>? history))
            _loopHistory[curveId] = history = new ObservableCollection<double>();
        return history;
    }

    /// <summary>
    /// The loop switch. Offline it is locked in the view and refused by the editor (see <c>SetCurveEnabled</c>); the row
    /// itself returns to the daemon's state on the next ticks if the toggle is not confirmed.
    /// </summary>
    private void SetLoopEnabled(string curveId, bool enabled)
    {
        if (Editor.LiveCurves.FirstOrDefault(c => c.Id == curveId) is { } curve)
            Editor.SetCurveEnabled(curve, enabled);
    }

    /// <summary>The visible fans in the table's order: by position (coolers, intakes, exhausts, …, none last), then as discovered.</summary>
    private void SyncVisibleFans(IReadOnlySet<string> hidden)
    {
        List<FanRow> visible = _fanOrder.Where(r => !hidden.Contains(r.FanId)).OrderBy(r => r.LocationRank).ToList();
        string signature = string.Join("|", visible.Select(r => r.FanId));
        if (signature == _visibleFansSignature)
            return;
        _visibleFansSignature = signature;
        Fans.Clear();
        foreach (FanRow row in visible)
            Fans.Add(row);
    }

    /// <summary>
    /// Builds the temperature tiles when membership, the configured group order or the language changes: the saved order
    /// (<see cref="SensorGroupOrder.Merge"/>), "ungrouped" last. Case-insensitive, so "cpu"/"CPU" are one tile. Which
    /// tiles are open is kept per group key.
    /// </summary>
    private void RebuildSensorGroupsIfChanged(IReadOnlyList<string> configuredGroups)
    {
        string signature = string.Join("|", configuredGroups) + "␝" + GroupLabels.Ungrouped + "␝"
                           + string.Join("|", Temperatures.Select(s => $"{s.GroupKey}␟{s.Name}"));
        if (signature == _sensorGroupSignature)
            return;
        _sensorGroupSignature = signature;

        // Tell duplicate display names apart (e.g. two "amdgpu edge"): only on a collision, with the hardware id as a
        // quiet suffix. Follows the signature, so it runs only when names or groups change.
        HashSet<string> duplicateNames = Temperatures
            .GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (SensorRow s in Temperatures)
            s.Disambiguator = duplicateNames.Contains(s.Name) ? s.Id : "";

        IReadOnlyList<string> names = SensorGroupOrder.Merge(
            configuredGroups, Temperatures.Select(s => s.GroupKey).Where(k => k.Length > 0));
        SensorGroups.Clear();
        foreach (string key in names.Append(""))
        {
            List<SensorRow> members = Temperatures
                .Where(s => string.Equals(s.GroupKey, key, StringComparison.OrdinalIgnoreCase))
                .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (members.Count == 0)
                continue;
            var tile = new SensorGroup(key.Length == 0 ? GroupLabels.Ungrouped : key, key, OnTileToggled)
            {
                IsOpen = _openGroupKeys.Contains(key),
            };
            foreach (SensorRow sensor in members)
                tile.Sensors.Add(sensor);
            tile.Refresh();
            SensorGroups.Add(tile);
        }
    }

    private void OnTileToggled(SensorGroup tile)
    {
        if (tile.IsOpen)
            _openGroupKeys.Add(tile.Key);
        else
            _openGroupKeys.Remove(tile.Key);
    }
}
