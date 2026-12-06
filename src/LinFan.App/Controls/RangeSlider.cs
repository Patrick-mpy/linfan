// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;

namespace LinFan.App.Controls;

/// <summary>
/// A slider with two thumbs for a range (fan › Advanced: min and max power) and an optional marker on the track (the
/// calibrated start point). The thumbs cannot pass each other, so lower ≤ upper holds in the view already. Pointer only:
/// the keyboard path is the pair of steppers next to it (like the list beside the case diagram), so the control takes
/// no focus. Values are whole numbers. Theme colours are resolved like <see cref="CurveChart"/> does.
/// <para>
/// With <see cref="IsSingleValue"/> the same track holds one thumb for <see cref="Value"/> instead (the fan driven by
/// hand): the range stays as a faint band and the marker stays, for orientation, but neither can be moved. Then the
/// control takes focus and the arrow, page, Home and End keys move the thumb.
/// </para>
/// </summary>
public sealed class RangeSlider : ThemedControl
{
    public static readonly StyledProperty<double> MinimumProperty =
        AvaloniaProperty.Register<RangeSlider, double>(nameof(Minimum));

    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<RangeSlider, double>(nameof(Maximum), 100);

    public static readonly StyledProperty<double> LowerMinimumProperty =
        AvaloniaProperty.Register<RangeSlider, double>(nameof(LowerMinimum), double.NegativeInfinity);

    public static readonly StyledProperty<double> LowerValueProperty =
        AvaloniaProperty.Register<RangeSlider, double>(nameof(LowerValue), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> UpperValueProperty =
        AvaloniaProperty.Register<RangeSlider, double>(nameof(UpperValue), 100, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double?> MarkerProperty =
        AvaloniaProperty.Register<RangeSlider, double?>(nameof(Marker));

    public static readonly StyledProperty<string?> MarkerLabelProperty =
        AvaloniaProperty.Register<RangeSlider, string?>(nameof(MarkerLabel));

    public static readonly StyledProperty<bool> IsSingleValueProperty =
        AvaloniaProperty.Register<RangeSlider, bool>(nameof(IsSingleValue));

    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<RangeSlider, double>(nameof(Value), defaultBindingMode: BindingMode.TwoWay);

    public double Minimum
    {
        get => GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    /// <summary>
    /// The lowest value the left thumb can be dragged to (a pump's floor); unset or at most <see cref="Minimum"/> it
    /// changes nothing. The track still shows the whole range.
    /// </summary>
    public double LowerMinimum
    {
        get => GetValue(LowerMinimumProperty);
        set => SetValue(LowerMinimumProperty, value);
    }

    /// <summary>Value of the left thumb (two-way).</summary>
    public double LowerValue
    {
        get => GetValue(LowerValueProperty);
        set => SetValue(LowerValueProperty, value);
    }

    /// <summary>Value of the right thumb (two-way).</summary>
    public double UpperValue
    {
        get => GetValue(UpperValueProperty);
        set => SetValue(UpperValueProperty, value);
    }

    /// <summary>A value marked on the track, or <c>null</c> for none.</summary>
    public double? Marker
    {
        get => GetValue(MarkerProperty);
        set => SetValue(MarkerProperty, value);
    }

    /// <summary>Text above the marker.</summary>
    public string? MarkerLabel
    {
        get => GetValue(MarkerLabelProperty);
        set => SetValue(MarkerLabelProperty, value);
    }

    /// <summary>One thumb for <see cref="Value"/> instead of the two range thumbs; the range shows as a band.</summary>
    public bool IsSingleValue
    {
        get => GetValue(IsSingleValueProperty);
        set => SetValue(IsSingleValueProperty, value);
    }

    /// <summary>
    /// Value of the single thumb (two-way); only shown and moved while <see cref="IsSingleValue"/>. It keeps to
    /// <see cref="LowerMinimum"/> as the lower thumb does (a pump's floor, which the service writes anyway).
    /// </summary>
    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>The keyboard's step for Page Up / Page Down (the arrows move by 1).</summary>
    public const double LargeChange = 10;

    // Room above the thumbs for the marker label - always kept, so the block does not jump when a marker appears.
    private const double LabelHeight = 16;
    private const double ThumbSize = 2 * RangeSliderLayout.Inset;
    private const double TrackHeight = 4;
    private const double MarkerLabelSize = 10.5;
    private const double BandOpacity = 0.35;

    private IBrush _accent = new SolidColorBrush(Color.Parse("#38BDF8"));
    private IBrush _band = new SolidColorBrush(Color.Parse("#38BDF8"), BandOpacity);
    private Pen _focusPen = new(new SolidColorBrush(Color.Parse("#38BDF8")), 2);
    private IBrush _track = new SolidColorBrush(Color.Parse("#47FFFFFF"));
    private IBrush _marker = new SolidColorBrush(Color.Parse("#F59E0B"));
    private IBrush _markerText = new SolidColorBrush(Color.Parse("#FBBF24"));
    private Pen _markerPen = null!;

    private RangeSliderLayout.Thumb? _dragging;
    private bool _draggingValue;
    private RangeSliderAutomationPeer? _peer;

    static RangeSlider()
    {
        AffectsRender<RangeSlider>(MinimumProperty, MaximumProperty, LowerValueProperty, UpperValueProperty,
            MarkerProperty, MarkerLabelProperty, IsSingleValueProperty, ValueProperty);
        FocusableProperty.OverrideDefaultValue<RangeSlider>(false);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsSingleValueProperty)
        {
            _dragging = null;
            Focusable = IsSingleValue;
        }
        // The value a screen reader follows: the single thumb's, or the lower thumb's as a range (see the peer).
        if (_peer is not null && change.Property == (IsSingleValue ? ValueProperty : LowerValueProperty))
            _peer.RaiseValueChanged(change.GetOldValue<double>(), change.GetNewValue<double>());
    }

    protected override AutomationPeer OnCreateAutomationPeer() => _peer = new RangeSliderAutomationPeer(this);

    public RangeSlider()
    {
        Height = LabelHeight + ThumbSize + 4;
        MinWidth = 2 * RangeSliderLayout.Inset + 40;
        Cursor = new Cursor(StandardCursorType.Hand);
        _markerPen = new Pen(_marker, 2);
    }

    protected override void ResolveBrushes()
    {
        _accent = ColorBrush("AccentColor", _accent);
        _band = ColorBrush("AccentColor", _band, BandOpacity);
        _focusPen = new Pen(Brush("TextPrimary", _focusPen.Brush!), 2);
        _track = Brush("ControlTrack", _track);
        _marker = Brush("Warning", _marker);
        _markerText = Brush("WarningText", _markerText);
        _markerPen = new Pen(_marker, 2);
    }

    private IBrush Brush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out object? value) && value is IBrush b ? b : fallback;

    // --- Interaction ---------------------------------------------------------------------------

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEffectivelyEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        double width = Bounds.Width, x = e.GetPosition(this).X;
        if (IsSingleValue)
        {
            _draggingValue = true;
            Focus(NavigationMethod.Pointer);
            e.Pointer.Capture(this);
            MoveValueTo(x);
            e.Handled = true;
            return;
        }
        _dragging = RangeSliderLayout.Pick(x,
            RangeSliderLayout.XOf(LowerValue, Minimum, Maximum, width),
            RangeSliderLayout.XOf(UpperValue, Minimum, Maximum, width),
            upperAtMaximum: UpperValue >= Maximum, lowerAtMinimum: LowerValue <= Math.Max(Minimum, LowerMinimum));
        e.Pointer.Capture(this);
        MoveTo(x);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_draggingValue)
            MoveValueTo(e.GetPosition(this).X);
        else if (_dragging is not null)
            MoveTo(e.GetPosition(this).X);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragging is null && !_draggingValue)
            return;
        _dragging = null;
        _draggingValue = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = null;
        _draggingValue = false;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!IsSingleValue || !IsEffectivelyEnabled || e.Handled)
            return;
        double? target = e.Key switch
        {
            Key.Left or Key.Down => Value - 1,
            Key.Right or Key.Up => Value + 1,
            Key.PageDown => Value - LargeChange,
            Key.PageUp => Value + LargeChange,
            Key.Home => double.NegativeInfinity, // the lowest it may go
            Key.End => Maximum,
            _ => null,
        };
        if (target is not { } value)
            return;
        SetSingleValue(value);
        e.Handled = true;
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        InvalidateVisual();
    }

    private void MoveValueTo(double x) => SetSingleValue(RangeSliderLayout.ValueAt(x, Minimum, Maximum, Bounds.Width));

    /// <summary>Sets the single thumb to <paramref name="value"/>, rounded and within the track - also the automation path.</summary>
    internal void SetSingleValue(double value)
    {
        if (!IsSingleValue)
            return;
        double lowest = Math.Min(Math.Max(Minimum, LowerMinimum), Maximum);
        SetCurrentValue(ValueProperty, Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), lowest, Maximum));
    }

    private void MoveTo(double x)
    {
        if (_dragging is not { } thumb)
            return;
        double value = RangeSliderLayout.Constrain(thumb,
            RangeSliderLayout.ValueAt(x, Minimum, Maximum, Bounds.Width), LowerValue, UpperValue, LowerMinimum);
        if (thumb == RangeSliderLayout.Thumb.Lower)
            SetCurrentValue(LowerValueProperty, value);
        else
            SetCurrentValue(UpperValueProperty, value);
    }

    // --- Drawing -------------------------------------------------------------------------------

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        double width = Bounds.Width;
        double centerY = LabelHeight + ThumbSize / 2;
        double lowerX = RangeSliderLayout.XOf(LowerValue, Minimum, Maximum, width);
        double upperX = RangeSliderLayout.XOf(UpperValue, Minimum, Maximum, width);

        var track = new Rect(RangeSliderLayout.Inset, centerY - TrackHeight / 2, Math.Max(0, width - 2 * RangeSliderLayout.Inset), TrackHeight);
        // One thumb takes a press anywhere on its row, like a plain slider - not only on the thin track.
        if (IsSingleValue)
            ctx.FillRectangle(Brushes.Transparent, new Rect(0, LabelHeight, width, Math.Max(0, Bounds.Height - LabelHeight)));
        ctx.DrawRectangle(_track, null, track, TrackHeight / 2, TrackHeight / 2);
        ctx.DrawRectangle(IsSingleValue ? _band : _accent, null,
            new Rect(lowerX, track.Y, Math.Max(0, upperX - lowerX), TrackHeight), TrackHeight / 2, TrackHeight / 2);

        if (Marker is { } marker)
        {
            double markerX = RangeSliderLayout.XOf(marker, Minimum, Maximum, width);
            ctx.DrawLine(_markerPen, new Point(markerX, LabelHeight + 1), new Point(markerX, LabelHeight + ThumbSize - 1));
            if (!string.IsNullOrEmpty(MarkerLabel))
            {
                var text = new FormattedText(MarkerLabel, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    Typeface.Default, MarkerLabelSize, _markerText);
                double left = Math.Clamp(markerX - text.Width / 2, 0, Math.Max(0, width - text.Width));
                ctx.DrawText(text, new Point(left, LabelHeight - text.Height - 1));
            }
        }

        double radius = ThumbSize / 2;
        if (IsSingleValue)
        {
            var thumb = new Point(RangeSliderLayout.XOf(Value, Minimum, Maximum, width), centerY);
            ctx.DrawEllipse(_accent, null, thumb, radius, radius);
            if (IsFocused && Classes.Contains(":focus-visible"))
                ctx.DrawEllipse(null, _focusPen, thumb, radius + 2, radius + 2);
            return;
        }
        ctx.DrawEllipse(_accent, null, new Point(lowerX, centerY), radius, radius);
        ctx.DrawEllipse(_accent, null, new Point(upperX, centerY), radius, radius);
    }
}
