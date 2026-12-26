// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace LinFan.App.Controls;

/// <summary>
/// <c>ctrl:KeepBelowInPlace.IsEnabled="True"</c> on a control in a scrolled list: when it grows or shrinks, the scroll
/// viewer's offset moves by the same amount, so the rows below it stay where they are on screen. The bulk bar of
/// Settings › Fans rewraps when a tick changes its texts ("1 fan selected", "Stop controlling"); without this
/// the row just ticked - and the next one under the pointer - would slide away. What lies above the control moves instead.
/// </summary>
public static class KeepBelowInPlace
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsEnabled", typeof(KeepBelowInPlace));

    // Subscribed per control while enabled: a class handler on Bounds would run for every control of the app.
    static KeepBelowInPlace() => IsEnabledProperty.Changed.AddClassHandler<Control>((control, e) =>
    {
        control.PropertyChanged -= OnPropertyChanged;
        if (e.NewValue is true)
            control.PropertyChanged += OnPropertyChanged;
    });

    private static void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Visual.BoundsProperty || sender is not Control control
            || e.OldValue is not Rect before || e.NewValue is not Rect after)
            return;
        double grown = after.Height - before.Height;
        // Not the first layout (nothing was on screen yet) and not while hidden.
        if (before.Height <= 0 || after.Height <= 0 || Math.Abs(grown) < 0.5 || !control.IsEffectivelyVisible)
            return;
        if (control.FindAncestorOfType<ScrollViewer>() is { } viewer)
            Scroll(viewer, grown);
    }

    // The new size reaches the viewer's extent only later in this layout pass - an offset set now would be clamped to the
    // old one (at the end of the list the rows would move after all). So it is set once the pass is done.
    private static void Scroll(ScrollViewer viewer, double by)
    {
        double target = Math.Max(0, viewer.Offset.Y + by);
        void Apply(object? sender, EventArgs e)
        {
            viewer.LayoutUpdated -= Apply;
            viewer.Offset = viewer.Offset.WithY(target);
        }
        viewer.LayoutUpdated += Apply;
    }

    public static bool GetIsEnabled(Control control) => control.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(Control control, bool value) => control.SetValue(IsEnabledProperty, value);
}
