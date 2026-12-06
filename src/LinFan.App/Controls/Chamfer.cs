// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace LinFan.App.Controls;

/// <summary>
/// Bevelled instead of rounded corners (the cockpit theme): <c>ctrl:Chamfer.Corners="0,14,0,14"</c> on a Border, or on
/// the ContentPresenter that is a button's chrome, cuts each corner straight by its value in px. Border and
/// ContentPresenter seal their rendering, so the element is clipped to the bevelled outline instead and
/// <see cref="ChamferEdges"/>, in its adorner layer, draws the cut edges in the element's own border brush. Set from
/// styles (Theme/Layout.axaml), so the views keep plain Borders and the other themes stay untouched; zero takes it all
/// back.
/// </summary>
/// <remarks>
/// The edges go into the adorner layer by hand rather than through <c>AdornerLayer.SetAdorner</c>: Avalonia (12.0.4,
/// and its master as of 2026-11) gives every adorner a watch on the adorned element and all its ancestors and drops
/// that watch only when the adorned element changes while the adorner still sits in the layer - never when the
/// adorner leaves it. An adorner taken back through <c>SetAdorner</c> stayed reachable, with its transform and clip,
/// as long as the element lived - from the window while the element was attached, watching the ancestors again after
/// each re-attach (a tab shown again) - and kept re-measuring the layer: every switch away from the cockpit theme
/// left all its edges behind. So the edges are added while the element is attached and taken out, their adorned
/// element cleared first, whenever it detaches or its corners go back to zero.
/// </remarks>
public static class Chamfer
{
    public static readonly AttachedProperty<CornerRadius> CornersProperty =
        AvaloniaProperty.RegisterAttached<Control, CornerRadius>("Corners", typeof(Chamfer));

    // The edges an element shows right now - only while it is attached and its corners are cut.
    private static readonly AttachedProperty<ChamferEdges?> EdgesProperty =
        AvaloniaProperty.RegisterAttached<Control, ChamferEdges?>("Edges", typeof(Chamfer));

    static Chamfer() => CornersProperty.Changed.AddClassHandler<Control>((control, _) => Update(control));

    public static CornerRadius GetCorners(Control control) => control.GetValue(CornersProperty);

    public static void SetCorners(Control control, CornerRadius value) => control.SetValue(CornersProperty, value);

    /// <summary>The cut edges drawn over <paramref name="control"/>, if it shows any.</summary>
    internal static ChamferEdges? EdgesOf(Control control) => control.GetValue(EdgesProperty);

    /// <summary>The bevelled outline of a <paramref name="size"/>-sized element: each corner cut as <see cref="Clamp"/> has it.</summary>
    public static Geometry Outline(Size size, CornerRadius corners)
    {
        (double tl, double tr, double br, double bl) = Clamp(size, corners);
        double w = size.Width, h = size.Height;
        return new PolylineGeometry(
            [
                new Point(tl, 0), new Point(w - tr, 0), new Point(w, tr), new Point(w, h - br),
                new Point(w - br, h), new Point(bl, h), new Point(0, h - bl), new Point(0, tl),
            ],
            isFilled: true);
    }

    /// <summary>
    /// How far each corner of a <paramref name="size"/>-sized element is cut: by its value, at most half the shorter side
    /// so neighbouring cuts never cross.
    /// </summary>
    internal static (double TopLeft, double TopRight, double BottomRight, double BottomLeft) Clamp(Size size, CornerRadius corners)
    {
        double max = Math.Min(size.Width, size.Height) / 2;
        return (Math.Min(corners.TopLeft, max), Math.Min(corners.TopRight, max),
            Math.Min(corners.BottomRight, max), Math.Min(corners.BottomLeft, max));
    }

    private static void Update(Control control)
    {
        control.SizeChanged -= OnSizeChanged;
        control.AttachedToVisualTree -= OnAttached;
        control.DetachedFromVisualTree -= OnDetached;
        if (GetCorners(control) == default)
        {
            control.ClearValue(Visual.ClipProperty);
            RemoveEdges(control);
            return;
        }

        control.SizeChanged += OnSizeChanged;
        control.AttachedToVisualTree += OnAttached;
        control.DetachedFromVisualTree += OnDetached;
        Clip(control);
        if (EdgesOf(control) is { } edges)
            edges.InvalidateVisual();
        else if (control.IsAttachedToVisualTree())
            AddEdges(control);
    }

    private static void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is Control control)
            Clip(control);
    }

    private static void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control control)
            AddEdges(control);
    }

    private static void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control control)
            RemoveEdges(control);
    }

    private static void AddEdges(Control control)
    {
        if (EdgesOf(control) is not null || AdornerLayer.GetAdornerLayer(control) is not { } layer)
            return;
        var edges = new ChamferEdges(control);
        AdornerLayer.SetAdornedElement(edges, control);
        layer.Children.Add(edges);
        control.SetValue(EdgesProperty, edges);
    }

    private static void RemoveEdges(Control control)
    {
        if (EdgesOf(control) is not { } edges)
            return;
        control.ClearValue(EdgesProperty);
        if (edges.GetVisualParent() is AdornerLayer layer)
        {
            // Cleared while still in the layer - the only way the layer drops its watch (see the remarks).
            AdornerLayer.SetAdornedElement(edges, null);
            layer.Children.Remove(edges);
        }
    }

    private static void Clip(Control control) => control.Clip = Outline(control.Bounds.Size, GetCorners(control));
}
