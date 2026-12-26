// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;

namespace LinFan.App.Controllers;

/// <summary>
/// One mounting position in Settings › Lüfter: the fans at that <see cref="FanLocation"/> under a header that selects
/// them, shows the airflow direction and counts them. Only positions in use get a section; „Ohne Position" comes last.
/// Dropping fans on a section moves them to its position (<see cref="CurveEditorController.SetFanLocations"/>).
/// Below them all stands the block „Nicht gesteuert" (<see cref="Unmanaged"/>): the fans LinFan leaves alone, whatever
/// their position - it folds away and takes no drop.
/// </summary>
public sealed partial class FanLocationSection : ObservableObject
{
    public FanLocationSection(FanLocation location, Action<IEnumerable<FanAssignRow>, bool> setSilentStop)
    {
        Location = location;
        _setSilentStop = setSilentStop;
    }

    // Switches the silent stop of the section's fans - the editor's, one history step (CurveEditorController.SetSilentStop).
    private readonly Action<IEnumerable<FanAssignRow>, bool>? _setSilentStop; // null only for the block „Nicht gesteuert"

    private FanLocationSection() => IsUnmanaged = true;

    /// <summary>The block „Nicht gesteuert" - one per editor, kept across rebuilds so its open state stays.</summary>
    public static FanLocationSection Unmanaged() => new();

    /// <summary>The position of the section's fans; <see cref="FanLocation.Unspecified"/> for the block „Nicht gesteuert".</summary>
    public FanLocation Location { get; }

    /// <summary>The block „Nicht gesteuert": hidden and fans on hardware auto, at any position.</summary>
    public bool IsUnmanaged { get; }

    /// <summary>The block's name - the same short name the overview groups the fans under.</summary>
    public string Name => IsUnmanaged ? Localizer.Instance["FanSections.Unmanaged"]
        : Location == FanLocation.Unspecified ? Localizer.Instance["FanSections.NoPosition"]
        : FanLocationOption.GroupNameFor(Location);

    /// <summary>„Ohne Position" and „Nicht gesteuert" read muted.</summary>
    public bool IsUnspecified => IsUnmanaged || Location == FanLocation.Unspecified;

    // The direction colours the header icon. Like the design, a position that is neither intake nor exhaust counts as
    // internal (coolers, PSU, other); only "no position" and the unmanaged block stay neutral.
    public bool IsIntake => !IsUnmanaged && FanLocationOption.DirectionOf(Location) == AirflowDirection.Intake;

    public bool IsExhaust => !IsUnmanaged && FanLocationOption.DirectionOf(Location) == AirflowDirection.Exhaust;

    public bool IsInternal => !IsUnspecified && !IsIntake && !IsExhaust;

    /// <summary>What the direction icon means (its tooltip).</summary>
    public string FlowTooltip => Localizer.Instance[
        IsUnmanaged ? "FanSections.FlowUnmanaged"
        : IsIntake ? "FanSections.FlowIntake"
        : IsExhaust ? "FanSections.FlowExhaust"
        : IsInternal ? "FanSections.FlowInternal"
        : "FanSections.FlowNone"];

    /// <summary>The fans at this position as the list shows them (search applied).</summary>
    public ObservableCollection<FanAssignRow> Rows { get; } = new();

    /// <summary>„1 Lüfter" / „3 Lüfter".</summary>
    public string CountText => Rows.Count == 1
        ? Localizer.Instance["FanSections.OneFan"]
        : Localizer.Instance.Format("FanSections.Fans", Rows.Count);

    /// <summary>The header check: <c>true</c> = all rows selected, <c>false</c> = none, <c>null</c> = some.</summary>
    [ObservableProperty] private bool? _allSelected = false;

    /// <summary>
    /// The block „Nicht gesteuert" is unfolded (view state only - the controller opens it when a fan moves in or a search
    /// starts). A position section ignores it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsRows))]
    private bool _isOpen;

    /// <summary>The rows (and the block's note) are on screen.</summary>
    public bool ShowsRows => !IsUnmanaged || IsOpen;

    /// <summary>Accessible name of the header check („Front · Einlass: alle Lüfter auswählen").</summary>
    public string SelectAllName => Localizer.Instance.Format("FanSections.SelectAllName", Name);

    /// <summary>Selects all rows - or clears them when all are selected already. Selection only, no edit.</summary>
    [RelayCommand]
    private void ToggleSelectAll()
    {
        bool select = AllSelected != true;
        foreach (FanAssignRow row in Rows.ToList())
            row.IsSelected = select;
        OnPropertyChanged(nameof(AllSelected)); // the click toggled the box itself - keep it in line (see SensorGroupSection)
    }

    internal void Update(IReadOnlyList<FanAssignRow> rows)
    {
        FilteredListView.Sync(Rows, rows);
        OnPropertyChanged(nameof(CountText));
        RefreshSelection();
        RefreshSilentStop();
    }

    /// <summary>
    /// The header's silent stop (<c>SilentStop.Section</c>) for the fans it concerns (those that could stop, and those switched on):
    /// <c>true</c> = all on, <c>false</c> = all off, <c>null</c> = some. A click switches them all on, or all off when all
    /// are on; the fans are saved one by one as ever.
    /// </summary>
    [ObservableProperty] private bool? _silentStopAll = false;

    /// <summary>Some fan of the section could stop (or is switched on) - only then the header shows the switch.</summary>
    [ObservableProperty] private bool _hasSilentStop;

    /// <summary>The check's label.</summary>
    public string SilentStopText => Localizer.Instance["SilentStop.Section"];

    // While only some fans are on, how many - the three-state check shows the state, the words go to the tooltip and the screen reader.
    private string _silentStopSome = "";

    public string SilentStopTooltip => _silentStopSome.Length == 0
        ? Localizer.Instance["SilentStop.SectionTooltip"]
        : _silentStopSome + " - " + Localizer.Instance["SilentStop.SectionTooltip"];

    public string SilentStopName => _silentStopSome.Length == 0
        ? Localizer.Instance.Format("SilentStop.SectionName", Name)
        : Localizer.Instance.Format("SilentStop.SectionName", Name) + " (" + _silentStopSome + ")";

    /// <summary>The fans the header's switch concerns, as the list shows them (search applied).</summary>
    internal IEnumerable<FanAssignRow> SilentStopRows => Rows.Where(r => r.StopEligible || r.StopAtZero);

    [RelayCommand]
    private void ToggleSilentStop()
    {
        _setSilentStop?.Invoke(SilentStopRows, SilentStopAll != true);
        OnPropertyChanged(nameof(SilentStopAll)); // the click toggled the switch itself - keep it in line (see ToggleSelectAll)
    }

    internal void RefreshSilentStop()
    {
        var rows = SilentStopRows.ToList();
        int on = rows.Count(r => r.StopAtZero);
        HasSilentStop = !IsUnmanaged && rows.Count > 0;
        SilentStopAll = on == 0 ? false : on == rows.Count ? true : null;
        _silentStopSome = SilentStopAll is null ? Localizer.Instance.Format("SilentStop.SectionSome", on, rows.Count) : "";
        OnPropertyChanged(nameof(SilentStopText));
        OnPropertyChanged(nameof(SilentStopTooltip));
        OnPropertyChanged(nameof(SilentStopName));
    }

    internal void RefreshSelection()
    {
        int selected = Rows.Count(r => r.IsSelected);
        AllSelected = selected == 0 ? false : selected == Rows.Count ? true : null;
    }

    /// <summary>The language changed: name, tooltip and count have to be read again.</summary>
    internal void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(FlowTooltip));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(SelectAllName));
        OnPropertyChanged(nameof(SilentStopName));
        RefreshSilentStop();
    }
}
