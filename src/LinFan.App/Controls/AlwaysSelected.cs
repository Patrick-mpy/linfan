// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace LinFan.App.Controls;

/// <summary>
/// <c>ctrl:AlwaysSelected.IsEnabled="True"</c> keeps one entry of a list box selected, like
/// <see cref="SelectionMode.AlwaysSelected"/> - but switches that mode on only once the list has loaded. Set while the list
/// is built, Avalonia 12.0.4 selects the first entry before it applies the bound selection, and the two-way binding writes
/// that entry into the controller: a saved theme was replaced on every start, a curve on Avg or Spline counted as edited
/// once the curve editor opened. By the time the list has loaded, the bindings have set its selection.
/// </summary>
public static class AlwaysSelected
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<ListBox, bool>("IsEnabled", typeof(AlwaysSelected));

    static AlwaysSelected() => IsEnabledProperty.Changed.AddClassHandler<ListBox>((list, e) =>
    {
        if (e.NewValue is not true)
            return;
        if (list.IsLoaded)
            SwitchOn(list);
        else
            list.Loaded += OnLoaded;
    });

    public static bool GetIsEnabled(ListBox list) => list.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(ListBox list, bool value) => list.SetValue(IsEnabledProperty, value);

    private static void OnLoaded(object? sender, RoutedEventArgs e)
    {
        var list = (ListBox)sender!;
        list.Loaded -= OnLoaded;
        SwitchOn(list);
    }

    private static void SwitchOn(ListBox list) => list.SelectionMode |= SelectionMode.AlwaysSelected;
}
