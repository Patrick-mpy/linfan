// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace LinFan.App.Controls;

/// <summary>
/// <c>ctrl:StickyTop.IsEnabled="True"</c> keeps a control of a scrolled list at the top of the scroll viewer's viewport once
/// its own place has scrolled out above it - the bulk bar of Settings › Fans stays at hand while rows further down are
/// ticked. Only a render transform moves it: the layout does not change, so nothing below slides under the pointer. It
/// never leaves its parent (it stops at the parent's bottom edge). Give it a ZIndex above its siblings and a background,
/// as it is drawn over the rows it passes. It owns the control's RenderTransform: the control must not set one itself.
/// </summary>
public static class StickyTop
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsEnabled", typeof(StickyTop));

    private static readonly AttachedProperty<Tracker?> TrackerProperty =
        AvaloniaProperty.RegisterAttached<Control, Tracker?>("Tracker", typeof(StickyTop));

    static StickyTop() => IsEnabledProperty.Changed.AddClassHandler<Control>((control, e) =>
    {
        if (e.NewValue is true)
        {
            if (control.GetValue(TrackerProperty) is null)
                control.SetValue(TrackerProperty, new Tracker(control));
        }
        else if (control.GetValue(TrackerProperty) is { } tracker)
        {
            tracker.Dispose();
            control.SetValue(TrackerProperty, null);
        }
    });

    public static bool GetIsEnabled(Control control) => control.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(Control control, bool value) => control.SetValue(IsEnabledProperty, value);

    // Follows the scroll viewer the control sits in while it is in the visual tree; the subscription on the viewer is
    // dropped when the control leaves the tree or sticking ends.
    private sealed class Tracker : IDisposable
    {
        private readonly Control _control;
        private readonly TranslateTransform _shift = new();
        private ScrollViewer? _viewer;

        public Tracker(Control control)
        {
            _control = control;
            _control.RenderTransform = _shift;
            _control.AttachedToVisualTree += OnAttached;
            _control.DetachedFromVisualTree += OnDetached;
            _control.LayoutUpdated += OnLayoutUpdated;
            if (_control.IsAttachedToVisualTree())
                Follow();
        }

        public void Dispose()
        {
            _control.AttachedToVisualTree -= OnAttached;
            _control.DetachedFromVisualTree -= OnDetached;
            _control.LayoutUpdated -= OnLayoutUpdated;
            Unfollow();
            _shift.Y = 0;
        }

        private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e) => Follow();

        private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Unfollow();

        private void OnLayoutUpdated(object? sender, EventArgs e) => Update();

        private void OnScrollChanged(object? sender, ScrollChangedEventArgs e) => Update();

        private void Follow()
        {
            Unfollow();
            _viewer = _control.FindAncestorOfType<ScrollViewer>();
            if (_viewer is not null)
                _viewer.ScrollChanged += OnScrollChanged;
            Update();
        }

        private void Unfollow()
        {
            if (_viewer is not null)
                _viewer.ScrollChanged -= OnScrollChanged;
            _viewer = null;
        }

        private void Update()
        {
            double y = 0;
            if (_viewer?.Presenter is ScrollContentPresenter viewport && _control.IsEffectivelyVisible
                && _control.TranslatePoint(default, viewport) is { } shown)
            {
                // Where the control would be without the shift; above the viewport's top it is pulled down to it.
                double natural = shown.Y - _shift.Y;
                y = Math.Max(0, -natural);
                if (_control.GetVisualParent() is Visual parent)
                    y = Math.Min(y, Math.Max(0, parent.Bounds.Height - _control.Bounds.Bottom));
            }
            if (Math.Abs(_shift.Y - y) > 0.01)
                _shift.Y = y;
        }
    }
}
