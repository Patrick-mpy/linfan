// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace LinFan.App.Controls;

/// <summary>
/// The cut edges of a <see cref="Chamfer"/> element, drawn as its adorner: the element is clipped to its bevelled
/// outline, which removes its own frame there. The straight sides keep the element's frame; only the diagonals are
/// drawn here, in the element's current border brush and width (they follow hover and pressed states).
/// </summary>
internal sealed class ChamferEdges : Control
{
    private readonly Control _target;

    public ChamferEdges(Control target)
    {
        _target = target;
        IsHitTestVisible = false;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _target.PropertyChanged += OnTargetPropertyChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _target.PropertyChanged -= OnTargetPropertyChanged;
        base.OnDetachedFromVisualTree(e);
    }

    // Border's frame properties are the ones ContentPresenter and TemplatedControl own as well (AddOwner).
    private void OnTargetPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Border.BorderBrushProperty || e.Property == Border.BorderThicknessProperty || e.Property == IsVisibleProperty)
            InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        (IBrush? brush, double width) = _target switch
        {
            Border b => (b.BorderBrush, b.BorderThickness.Top),
            ContentPresenter p => (p.BorderBrush, p.BorderThickness.Top),
            TemplatedControl t => (t.BorderBrush, t.BorderThickness.Top),
            _ => (null, 0),
        };
        if (brush is null || width <= 0 || !_target.IsEffectivelyVisible)
            return;

        Size size = _target.Bounds.Size;
        // A frame lies inside the element: move each diagonal inwards by half the pen, along its normal.
        double inset = width / 2 * Math.Sqrt(2) / 2;
        var pen = new Pen(brush, width);
        double w = size.Width, h = size.Height;

        void Cut(double c, Point a, Point b, Vector inward)
        {
            if (c > 0)
                context.DrawLine(pen, a + inward * inset, b + inward * inset);
        }

        (double tl, double tr, double br, double bl) = Chamfer.Clamp(size, Chamfer.GetCorners(_target));
        Cut(tl, new Point(0, tl), new Point(tl, 0), new Vector(1, 1));
        Cut(tr, new Point(w - tr, 0), new Point(w, tr), new Vector(-1, 1));
        Cut(br, new Point(w, h - br), new Point(w - br, h), new Vector(-1, -1));
        Cut(bl, new Point(bl, h), new Point(0, h - bl), new Vector(1, -1));
    }
}
