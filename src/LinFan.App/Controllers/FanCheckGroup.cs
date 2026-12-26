// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Localization;

namespace LinFan.App.Controllers;

/// <summary>
/// A block of fans (by position) in the assignment of the selected curve, with a tri-state header that assigns or
/// removes the whole block. A fan's assignment lives on its <see cref="FanAssignRow"/>, so the controller calls
/// <see cref="Refresh"/> whenever one changes.
/// </summary>
public sealed partial class FanCheckGroup : ObservableObject
{
    public string Name { get; }

    public IReadOnlyList<FanCurveCheck> Fans { get; }

    private readonly Action<Action> _runAsStep;
    private readonly Action<IEnumerable<FanAssignRow>, bool>? _setSilentStop;

    /// <param name="runAsStep">Runs the header toggle as an undo step of its own; without it the toggle just runs.</param>
    /// <param name="setSilentStop">Switches the silent stop of fans, one undo step
    /// (<see cref="CurveEditorController.SetSilentStop"/>).</param>
    public FanCheckGroup(string name, IReadOnlyList<FanCurveCheck> fans, Action<Action>? runAsStep = null,
                         Action<IEnumerable<FanAssignRow>, bool>? setSilentStop = null)
    {
        Name = name;
        Fans = fans;
        _runAsStep = runAsStep ?? (change => change());
        _setSilentStop = setSilentStop;
        ShowsSilentStop = HasSilentStop;
    }

    private int AssignedCount => Fans.Count(f => f.Assigned);

    /// <summary>The header check: <c>true</c> = all assigned, <c>false</c> = none, <c>null</c> = some.</summary>
    public bool? AllState => AssignedCount switch
    {
        0 => false,
        int n when n == Fans.Count => true,
        _ => null,
    };

    /// <summary>Any fan of the block follows this curve - the block's border is tinted then.</summary>
    public bool AnyAssigned => AssignedCount > 0;

    /// <summary>„1 von 3" / „keiner".</summary>
    public string Summary => AssignedCount is int n and > 0
        ? Localizer.Instance.Format("FanCheckGroup.Assigned", n, Fans.Count)
        : Localizer.Instance["FanCheckGroup.NoneAssigned"];

    /// <summary>Accessible name of the header check.</summary>
    public string ToggleAllName => Localizer.Instance.Format("FanCheckGroup.ToggleAllName", Name, AssignedCount, Fans.Count);

    /// <summary>
    /// The header check: removes the block from the curve when all of it follows it, otherwise assigns all of it. One
    /// undo step, never merged into an edit just before it.
    /// </summary>
    [RelayCommand]
    private void ToggleAll()
    {
        bool assign = AllState != true;
        _runAsStep(() =>
        {
            foreach (FanCurveCheck fan in Fans)
                fan.Assigned = assign;
        });
    }

    // Only the fans that follow this curve: the switch belongs to the fan, and one in another curve is not in question here.
    private List<FanAssignRow> SilentStopRows =>
        Fans.Where(f => f.Assigned).Select(f => f.Fan).Where(f => f.StopEligible || f.StopAtZero).ToList();

    /// <summary>Some fan of the block that follows the curve could stop (or is switched on): there is something to switch.</summary>
    public bool HasSilentStop => _setSilentStop is not null && SilentStopRows.Count > 0;

    /// <summary>
    /// The switch shows once there was something to switch. It stays then (off, locked) when the last such fan is
    /// unticked: the page must not shrink under the pointer.
    /// </summary>
    public bool ShowsSilentStop { get; private set; }

    /// <summary>
    /// „Bei 0 % anhalten" for those fans, as in the settings' section header
    /// (<see cref="FanLocationSection.SilentStopAll"/>): <c>true</c> = all on, <c>false</c> = none, <c>null</c> = some.
    /// </summary>
    public bool? SilentStopAll
    {
        get
        {
            List<FanAssignRow> rows = SilentStopRows;
            int on = rows.Count(r => r.StopAtZero);
            return on == 0 ? false : on == rows.Count ? true : null;
        }
    }

    public string SilentStopTooltip => WithSome(Localizer.Instance["SilentStop.BlockTooltip"], "{1} - {0}");

    public string SilentStopName => WithSome(Localizer.Instance.Format("SilentStop.SectionName", Name), "{0} ({1})");

    // While only some fans are on, how many - the three-state check itself only shows that it is mixed.
    private string WithSome(string text, string format)
    {
        if (SilentStopAll is not null)
            return text;
        List<FanAssignRow> rows = SilentStopRows;
        return string.Format(CultureInfo.InvariantCulture, format, text,
            Localizer.Instance.Format("SilentStop.SectionSome", rows.Count(r => r.StopAtZero), rows.Count));
    }

    [RelayCommand(CanExecute = nameof(HasSilentStop))]
    private void ToggleSilentStop()
    {
        _setSilentStop?.Invoke(SilentStopRows, SilentStopAll != true);
        OnPropertyChanged(nameof(SilentStopAll)); // the click toggled the box itself - keep it in line
    }

    internal void RefreshSilentStop()
    {
        ShowsSilentStop |= HasSilentStop;
        OnPropertyChanged(nameof(HasSilentStop));
        OnPropertyChanged(nameof(ShowsSilentStop));
        ToggleSilentStopCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SilentStopAll));
        OnPropertyChanged(nameof(SilentStopTooltip));
        OnPropertyChanged(nameof(SilentStopName));
    }

    /// <summary>Re-reads the assignments (the header and every row's check and hint).</summary>
    public void Refresh()
    {
        foreach (FanCurveCheck fan in Fans)
            fan.Refresh();
        OnPropertyChanged(nameof(AllState));
        OnPropertyChanged(nameof(AnyAssigned));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(ToggleAllName));
        RefreshSilentStop();
    }
}
