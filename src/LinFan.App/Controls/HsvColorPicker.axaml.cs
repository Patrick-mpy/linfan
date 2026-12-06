// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using LinFan.App.Localization;

namespace LinFan.App.Controls;

/// <summary>
/// A colour picker like Avalonia's ColorView spectrum, without alpha or palette: a field of saturation (x) × value (y)
/// and a hue bar (top 0°, bottom 360°). Drag in either, or move the focused thumb with the arrow keys - 1 % or 1°, with
/// Shift 10; the bar also takes Home and End. <see cref="Color"/> is two-way and always opaque. The control takes no
/// focus itself, its two thumbs do, each named with its current values. The colour of a point is Avalonia's
/// <see cref="HsvColor"/>; the point itself is kept here, since the bar's end is 360° - the same red as 0°, which
/// <see cref="HsvColor"/> calls 0 and so would put the thumb back at the top.
/// </summary>
public partial class HsvColorPicker : UserControl
{
    public static readonly StyledProperty<Color> ColorProperty =
        AvaloniaProperty.Register<HsvColorPicker, Color>(nameof(Color), Colors.Black, defaultBindingMode: BindingMode.TwoWay);

    // Where the thumbs stand: hue 0..360°, saturation and value 0..1 - black, like the default colour.
    private double _hue, _saturation, _value;
    private Panel? _dragging; // the area holding the pointer
    private bool _commitPending;

    public HsvColorPicker()
    {
        InitializeComponent();
        SvField.SizeChanged += (_, _) => PlaceThumbs();
        HueBar.SizeChanged += (_, _) => PlaceThumbs();
        UpdateVisuals();
    }

    /// <summary>
    /// The colour (two-way). Alpha is ignored; what the picker writes is opaque, and it writes it on the dispatcher once
    /// the input queued so far is handled (background priority), not inside the pointer or key event.
    /// </summary>
    public Color Color
    {
        get => GetValue(ColorProperty);
        set => SetValue(ColorProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ColorProperty)
        {
            Follow(Color);
            UpdateVisuals();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Localizer.Instance.PropertyChanged += OnLanguageChanged;
        UpdateNames();
    }

    // The localizer lives as long as the app; a subscription left behind would keep every picker ever shown.
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Localizer.Instance.PropertyChanged -= OnLanguageChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e) => UpdateNames();

    // --- Pointer -------------------------------------------------------------------------------

    private void OnSvPressed(object? sender, PointerPressedEventArgs e) => BeginDrag(SvArea, SvThumb, e);

    private void OnHuePressed(object? sender, PointerPressedEventArgs e) => BeginDrag(HueArea, HueThumb, e);

    private void BeginDrag(Panel area, Control thumb, PointerPressedEventArgs e)
    {
        if (!IsEffectivelyEnabled || !e.GetCurrentPoint(area).Properties.IsLeftButtonPressed)
            return;
        _dragging = area;
        e.Pointer.Capture(area);
        // The arrow keys go on from where the pointer left off.
        thumb.Focus(NavigationMethod.Pointer);
        DragTo(e);
        e.Handled = true;
    }

    private void OnAreaMoved(object? sender, PointerEventArgs e)
    {
        if (_dragging is not null && ReferenceEquals(sender, _dragging))
            DragTo(e);
    }

    private void OnAreaReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragging is null)
            return;
        _dragging = null;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnAreaCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _dragging = null;

    private void DragTo(PointerEventArgs e)
    {
        if (_dragging == SvArea)
        {
            Point p = e.GetPosition(SvField);
            Pick(_hue, Fraction(p.X, SvField.Bounds.Width), 1 - Fraction(p.Y, SvField.Bounds.Height));
        }
        else if (_dragging == HueArea)
        {
            Pick(Fraction(e.GetPosition(HueBar).Y, HueBar.Bounds.Height) * 360, _saturation, _value);
        }
    }

    private static double Fraction(double position, double length) =>
        length > 0 ? Math.Clamp(position / length, 0, 1) : 0;

    // --- Keys ----------------------------------------------------------------------------------

    private void OnSvKeyDown(object? sender, KeyEventArgs e)
    {
        double step = Step(e.KeyModifiers) / 100;
        (double ds, double dv) = e.Key switch
        {
            Key.Left => (-step, 0.0),
            Key.Right => (step, 0.0),
            Key.Down => (0.0, -step),
            Key.Up => (0.0, step),
            _ => (0.0, 0.0),
        };
        if (ds == 0 && dv == 0)
            return;
        // Each stops at its ends.
        Pick(_hue, Math.Clamp(_saturation + ds, 0, 1), Math.Clamp(_value + dv, 0, 1));
        e.Handled = true;
    }

    private void OnHueKeyDown(object? sender, KeyEventArgs e)
    {
        double step = Step(e.KeyModifiers);
        double? hue = step == 0 ? null : e.Key switch
        {
            Key.Up or Key.Left => Round(-step),
            Key.Down or Key.Right => Round(step),
            Key.Home => 0,
            Key.End => 360,
            _ => null,
        };
        if (hue is not { } h)
            return;
        Pick(h, _saturation, _value);
        e.Handled = true;
    }

    // Round the circle: past 360° on from 0°, and back.
    private double Round(double by) => ((_hue + by) % 360 + 360) % 360;

    // 1 (% or °), with Shift 10; a key with any other modifier is left to others (shortcuts).
    private static double Step(KeyModifiers modifiers) => modifiers switch
    {
        KeyModifiers.None => 1,
        KeyModifiers.Shift => 10,
        _ => 0,
    };

    // --- State and drawing ---------------------------------------------------------------------

    private void Pick(double hue, double saturation, double value)
    {
        (_hue, _saturation, _value) = (hue, saturation, value);
        UpdateVisuals();
        // The thumbs follow at once; the colour goes out once per batch of queued moves or key repeats, after them. What
        // binds it may be slow to take it - the app re-themes every window for a new accent, far slower than the pointer.
        if (_commitPending)
            return;
        _commitPending = true;
        Dispatcher.UIThread.Post(Commit, DispatcherPriority.Background);
    }

    // From the coordinates as they are by then, so a colour set from outside meanwhile is not undone.
    private void Commit()
    {
        _commitPending = false;
        SetCurrentValue(ColorProperty, Shown);
    }

    /// <summary>The colour where the thumbs stand.</summary>
    private Color Shown => new HsvColor(1, _hue, _saturation, _value).ToRgb();

    /// <summary>
    /// Stays where it is while that already is <paramref name="colour"/> - so the hue (and on black the saturation) the
    /// user dragged to stays while it changes nothing, as on grey and black - else goes to the colour's own coordinates.
    /// </summary>
    private void Follow(Color colour)
    {
        Color opaque = Color.FromRgb(colour.R, colour.G, colour.B);
        if (Shown == opaque)
            return;
        HsvColor own = opaque.ToHsv();
        (_hue, _saturation, _value) = (own.H, own.S, own.V);
    }

    private void UpdateVisuals()
    {
        SvHue.Background = new ImmutableSolidColorBrush(new HsvColor(1, _hue, 1, 1).ToRgb());
        SvThumb.Background = new ImmutableSolidColorBrush(Shown);
        PlaceThumbs();
        UpdateNames();
    }

    private void PlaceThumbs()
    {
        Canvas.SetLeft(SvThumb, _saturation * SvField.Bounds.Width - SvThumb.Width / 2);
        Canvas.SetTop(SvThumb, (1 - _value) * SvField.Bounds.Height - SvThumb.Height / 2);
        Canvas.SetLeft(HueThumb, (HueBar.Bounds.Width - HueThumb.Width) / 2);
        Canvas.SetTop(HueThumb, _hue / 360 * HueBar.Bounds.Height - HueThumb.Height / 2);
    }

    private void UpdateNames()
    {
        AutomationProperties.SetName(SvThumb,
            Localizer.Instance.Format("ColorPicker.FieldName", Percent(_saturation), Percent(_value)));
        AutomationProperties.SetName(HueThumb, Localizer.Instance.Format("ColorPicker.HueName", (int)Math.Round(_hue)));
    }

    private static int Percent(double fraction) => (int)Math.Round(fraction * 100);
}
