// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Localization;
using LinFan.Core.Models;

namespace LinFan.App.Controllers;

// Settings › Lüfter: one section per mounting position, the position menu, selection, bulk actions and drag.
// A position change is an editor edit (history, unsaved bar); the selection is not.
public partial class CurveEditorController
{
    private bool _fanSectionsStale; // a rebuild was asked for during a WithoutHistory scope
    private bool _deviceBusy;       // the daemon runs a calibration, identification or tach coupling
    private bool _dryRun;           // the daemon refuses every device action (it writes no fan)

    /// <summary>
    /// The fan list of the settings, one section per position in use (of the controlled and shown fans), ordered by
    /// <see cref="FanLocationOption.Rank"/> - „Ohne Position" last, then the block „Nicht gesteuert" while it has fans.
    /// </summary>
    public ObservableCollection<FanLocationSection> FanLocationSections { get; } = new();

    // The block „Nicht gesteuert" - one instance for the editor's lifetime, so its open state survives rebuilds.
    private readonly FanLocationSection _unmanagedSection = FanLocationSection.Unmanaged();

    /// <summary>At least one fan is ticked - the bulk bar shows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeepsBulkAreaInView))]
    private bool _hasFanSelection;

    /// <summary>„2 Lüfter ausgewählt".</summary>
    [ObservableProperty] private string _fanSelectionText = "";

    /// <summary>„Nicht mehr steuern" while every selected fan (pumps aside) is controlled, otherwise „Wieder steuern".</summary>
    [ObservableProperty] private string _fanBulkControlText = "";

    /// <summary>Why the bulk switch is locked: only pumps are selected, and LinFan always controls a pump.</summary>
    [ObservableProperty] private string? _fanBulkControlTooltip;

    /// <summary>The bulk bar's „Position setzen ▾" entries (no current one, no diagram).</summary>
    [ObservableProperty] private IReadOnlyList<MenuChoice> _bulkPositionMenu = Array.Empty<MenuChoice>();

    /// <summary>
    /// The row menu's „Im Gehäuse-Diagramm wählen …" was picked: the view opens the case diagram for the fan and hands
    /// the result to <see cref="ApplyLocationPick"/>.
    /// </summary>
    public event EventHandler<FanAssignRow>? LocationDialogRequested;

    // The last „Position wählen" handed out - a resync closes it (see Resync). Once its dialog is closed, asking it to
    // close reaches no one.
    private LocationPickController? _locationPick;

    /// <summary>
    /// The „Position wählen" dialog for <paramref name="row"/>: the other fans that move air (<see cref="FanAssignRow.InAirflow"/>)
    /// stand dimmed in the schema. „Nicht angeschlossen" only for a fan that read no speed so far.
    /// </summary>
    public LocationPickController CreateLocationPick(FanAssignRow row) => _locationPick = new(
        row.FanId, row.DisplayName, row.Location.Value, CaseType, row.Manual,
        Fans.Where(f => f.InAirflow && !ReferenceEquals(f, row))
            .Select(f => new CaseFan(f.FanId, f.DisplayName, f.Location.Value, f.Manual))
            .ToList(),
        offerNotConnected: !row.SpeedSeen, manualMinimum: row.MinFloorPercent);

    private void RebuildFanSections()
    {
        if (_nonEditDepth > 0)
        {
            _fanSectionsStale = true;
            return;
        }
        _fanSectionsStale = false;

        // A fan LinFan does not control (or a hidden read-only one) leaves its position for the block below.
        List<IGrouping<FanLocation, FanAssignRow>> groups = FilteredFans
            .Where(f => f.Visible)
            .GroupBy(f => f.Location.Value)
            .OrderBy(g => FanLocationOption.Rank(g.Key))
            .ToList();
        for (int i = 0; i < groups.Count; i++)
        {
            FanLocation location = groups[i].Key;
            int at = -1;
            for (int j = i; j < FanLocationSections.Count; j++)
            {
                if (!FanLocationSections[j].IsUnmanaged && FanLocationSections[j].Location == location)
                {
                    at = j;
                    break;
                }
            }
            FanLocationSection section;
            if (at < 0)
            {
                section = new FanLocationSection(location, SetSilentStop);
                FanLocationSections.Insert(i, section);
            }
            else
            {
                section = FanLocationSections[at];
                if (at != i)
                    FanLocationSections.Move(at, i);
            }
            section.Update(groups[i].ToList());
        }
        // Past the positions only the block „Nicht gesteuert" may stay - kept in place rather than re-added, so its
        // container (and what has the focus in it) survives a rebuild.
        for (int j = FanLocationSections.Count - 1; j >= groups.Count; j--)
        {
            if (!FanLocationSections[j].IsUnmanaged)
                FanLocationSections.RemoveAt(j);
        }

        List<FanAssignRow> unmanaged = FilteredFans.Where(f => !f.Visible).ToList();
        _unmanagedSection.Update(unmanaged);
        bool listed = FanLocationSections.Contains(_unmanagedSection);
        if (unmanaged.Count > 0 && !listed)
            FanLocationSections.Add(_unmanagedSection);
        else if (unmanaged.Count == 0 && listed)
            FanLocationSections.Remove(_unmanagedSection);

        // Only what the list holds can be selected (as for the sensors): a search must not leave an invisible selection
        // behind.
        var shown = new HashSet<FanAssignRow>(FilteredFans);
        foreach (FanAssignRow fan in Fans.Where(f => f.IsSelected && !shown.Contains(f)))
            fan.IsSelected = false;
        RefreshFanSelection();
    }

    /// <summary>
    /// The silent stop of several fans - a section header's or a curve's fan block's switch: on switches the fans that could
    /// stop, off every fan switched on (off is always allowed). One undo step; nothing happens when they are all there already.
    /// </summary>
    internal void SetSilentStop(IEnumerable<FanAssignRow> fans, bool on)
    {
        var rows = fans.Where(r => r.StopAtZero != on && (!on || r.StopEligible)).ToList();
        if (rows.Count == 0)
            return;
        RecordStep(() =>
        {
            foreach (FanAssignRow fan in rows)
                fan.StopAtZero = on;
        });
    }

    // A switch, its eligibility or a row's section changed: the switches over several fans follow.
    private void RefreshSilentStopSections()
    {
        foreach (FanLocationSection section in FanLocationSections)
            section.RefreshSilentStop();
        foreach (FanCheckGroup block in SelectedCurveFanGroups)
            block.RefreshSilentStop();
    }

    /// <summary>The block „Nicht gesteuert" folds open, so a fan that just moved there (or a hit in it) is in sight.</summary>
    private void OpenUnmanagedSection() => _unmanagedSection.IsOpen = true;

    /// <summary>
    /// Sets the position of fans - the target of the row menu, the bulk menu, the case diagram and a drop on a section.
    /// One undo step; nothing happens when they are all there already.
    /// </summary>
    public void SetFanLocations(IReadOnlyCollection<string> fanIds, FanLocation location)
    {
        List<FanAssignRow> rows = Fans.Where(f => fanIds.Contains(f.FanId)).ToList();
        if (rows.Count == 0 || rows.All(f => f.Location.Value == location))
            return;
        RecordStep(() =>
        {
            foreach (FanAssignRow fan in rows)
                fan.Location = FanLocationOption.For(location);
        });
        SetStatus(PositionStatus(rows.Count, location), autoHide: true);
    }

    // „Position: Gehäuse vorn · Einlass" / „3 Lüfter: …".
    private static string PositionStatus(int count, FanLocation location)
    {
        string label = location == FanLocation.Unspecified
            ? Localizer.Instance["FanSections.NoPosition"]
            : FanLocationOption.For(location).Display;
        return count == 1
            ? Localizer.Instance.Format("FanSections.PositionSetOne", label)
            : Localizer.Instance.Format("FanSections.PositionSet", count, label);
    }

    /// <summary>
    /// Fans dropped on a section: they move to its position. „Nicht gesteuert" has none - a drop there changes nothing
    /// (its fans keep their own position).
    /// </summary>
    public void SetFanLocations(IReadOnlyCollection<string> fanIds, FanLocationSection target)
    {
        if (!target.IsUnmanaged)
            SetFanLocations(fanIds, target.Location);
    }

    // --- Position menu -------------------------------------------------------------------------

    /// <summary>
    /// The position menu (<see cref="PositionMenu"/>); a fan's own menu marks its position and ends with the case diagram.
    /// <paramref name="offerNotConnected"/>: the fans it acts on read no speed so far.
    /// </summary>
    private List<MenuChoice> BuildPositionMenu(FanLocation? current, Action<FanLocation> pick, FanAssignRow? diagramFor,
                                               bool offerNotConnected)
    {
        Localizer l = Localizer.Instance;
        List<MenuChoice> menu = PositionMenu.Build(current, pick, CaseType, offerNotConnected: offerNotConnected);
        if (diagramFor is { } row)
        {
            menu.Add(MenuChoice.Separator());
            menu.Add(MenuChoice.Action(l["FanPositionMenu.PickInDiagram"],
                                       new RelayCommand(() => LocationDialogRequested?.Invoke(this, row))));
        }
        return menu;
    }

    private void RefreshPositionMenu(FanAssignRow fan) =>
        fan.PositionMenu = BuildPositionMenu(fan.Location.Value, loc => SetFanLocations(new[] { fan.FanId }, loc), fan,
                                             offerNotConnected: !fan.SpeedSeen);

    private void RefreshPositionMenus()
    {
        RefreshBulkPositionMenu();
        foreach (FanAssignRow fan in Fans)
            RefreshPositionMenu(fan);
    }

    // The bulk bar's menu offers „Nicht angeschlossen" only while none of the selected fans read a speed.
    private void RefreshBulkPositionMenu() =>
        BulkPositionMenu = BuildPositionMenu(null, loc =>
        {
            SetFanLocations(SelectedFanIds(), loc);
            ClearFanSelection();
        }, diagramFor: null, offerNotConnected: !Fans.Any(f => f.IsSelected && f.SpeedSeen));

    // --- Selection and bulk actions ------------------------------------------------------------

    private List<string> SelectedFanIds() => Fans.Where(f => f.IsSelected).Select(f => f.FanId).ToList();

    private void RefreshFanSelection()
    {
        List<FanAssignRow> selected = Fans.Where(f => f.IsSelected).ToList();
        HasFanSelection = selected.Count > 0;
        FanSelectionText = selected.Count == 1
            ? Localizer.Instance["FanSections.SelectedOne"]
            : Localizer.Instance.Format("FanSections.Selected", selected.Count);
        List<FanAssignRow> switchable = selected.Where(f => f.CanToggleControl).ToList();
        // None can switch now (pumps, a device action): the locked button still names what it would do for them.
        List<FanAssignRow> named = switchable.Count > 0 ? switchable : selected;
        bool hide = named.All(f => f.Visible);
        // Only read-only fans: LinFan controls none of them anyway - the action just hides or shows them.
        FanBulkControlText = Localizer.Instance[named.Any(f => f.CanControl)
            ? hide ? "FanSections.StopControl" : "FanSections.ResumeControl"
            : hide ? "FanSections.Hide" : "FanSections.Show"];
        // None can switch: the first one says why (a pump, or one busy with a calibration, identification or coupling).
        FanBulkControlTooltip = selected.Count > 0 && switchable.Count == 0 ? selected[0].ControlTooltip : null;
        ToggleSelectedFansControlCommand.NotifyCanExecuteChanged();
        CalibrateSelectedCommand.NotifyCanExecuteChanged();
        foreach (FanLocationSection section in FanLocationSections)
            section.RefreshSelection();
        RefreshBulkPositionMenu();
    }

    /// <summary>„Auswahl aufheben".</summary>
    [RelayCommand]
    private void ClearFanSelection()
    {
        foreach (FanAssignRow fan in Fans)
            fan.IsSelected = false;
    }

    private bool CanToggleSelectedFansControl() => Fans.Any(f => f.IsSelected && f.CanToggleControl);

    /// <summary>
    /// „Nicht mehr steuern" / „Wieder steuern": leaves the selected fans to hardware auto (a read-only one: hides it) while
    /// all of them are controlled, otherwise takes them all back. Pumps stay as they are - LinFan always controls a pump -
    /// and so does a fan busy with a calibration, identification or coupling.
    /// One undo step; the block „Nicht gesteuert" opens when fans move there.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanToggleSelectedFansControl))]
    private void ToggleSelectedFansControl()
    {
        List<FanAssignRow> selected = Fans.Where(f => f.IsSelected && f.CanToggleControl).ToList();
        if (selected.Count == 0)
            return;
        bool control = !selected.All(f => f.Visible);
        RecordStep(() =>
        {
            foreach (FanAssignRow fan in selected)
                fan.Visible = control;
        });
        if (!control)
            OpenUnmanagedSection();
    }

    // --- Drag at the grip (started and dropped by the view) -----------------------------------

    /// <summary>A drag starts at <paramref name="row"/>'s grip: a selected row takes the whole selection along. Returns the ids for the drop.</summary>
    public IReadOnlyList<string> BeginFanDrag(FanAssignRow row)
    {
        List<FanAssignRow> dragged = row.IsSelected ? Fans.Where(f => f.IsSelected).ToList() : new List<FanAssignRow> { row };
        foreach (FanAssignRow fan in dragged)
            fan.IsDragged = true;
        return dragged.Select(f => f.FanId).ToList();
    }

    /// <summary>The drag ended (dropped or cancelled).</summary>
    public void EndFanDrag()
    {
        foreach (FanAssignRow fan in Fans)
            fan.IsDragged = false;
    }

    // --- Device actions (calibrate, identify, couple) ------------------------------------------

    // Whether calibrate, identify and couple are locked - the airflow page offers „Kalibrieren" only while they are not.
    private bool _deviceActionsBlocked;

    /// <summary>
    /// A fan is marked as a pump here that the service does not run as one yet (<see cref="FanAssignRow.PumpMarkingUnsaved"/>):
    /// the overview and the setup assistant hold their device actions back as well.
    /// </summary>
    [ObservableProperty] private bool _hasUnsavedPumpMarking;

    /// <summary>
    /// Calibrate, identify and couple wait for the service and for a running calibration, identification or tach
    /// coupling to end - the daemon refuses a second one with only a log line, and every one in a dry run. They also
    /// wait while a pump marking has not reached the service: it would run them on a pump it does not know of. The reason
    /// becomes their tooltip.
    /// </summary>
    private void RefreshDeviceActionsBlocked()
    {
        HasUnsavedPumpMarking = Fans.Any(f => f.PumpMarkingUnsaved);
        string reason = DeviceActionBlock.Reason(OfflineProblem, _dryRun, _deviceBusy || IsCalibratingFans, HasUnsavedPumpMarking);
        _calibrationBlockedReason = reason;
        string pumpReason = DeviceActionBlock.Reason(OfflineProblem, dryRun: false, _deviceBusy || IsCalibratingFans);
        foreach (FanAssignRow fan in Fans)
        {
            fan.BlockDeviceActions(reason);
            fan.BlockPumpSwitch(pumpReason);
        }
        RefreshCalibrationAvailability();
        if ((reason.Length > 0) == _deviceActionsBlocked)
            return;
        _deviceActionsBlocked = reason.Length > 0;
        if (_airflowResult is { } result) // none before Initialize has built the page
            AirflowHints = BuildAirflowHints(result); // the notices are not rebuilt per tick
    }
}
