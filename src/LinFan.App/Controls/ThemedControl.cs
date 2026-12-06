// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace LinFan.App.Controls;

/// <summary>
/// A self-drawing control whose colours come from the theme resources. They are resolved once attached (app resources
/// are not reachable in the constructor) and again on every theme or accent change, followed by a redraw.
/// </summary>
public abstract class ThemedControl : Control
{
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ResolveBrushes();
        ActualThemeVariantChanged += OnThemeChanged;
        ResourcesChanged += OnResourcesChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnThemeChanged;
        ResourcesChanged -= OnResourcesChanged;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>Reads the control's colours from the current theme; the fields keep their fallbacks where a key is missing.</summary>
    protected abstract void ResolveBrushes();

    /// <summary>The theme colour <paramref name="key"/> as a brush, or <paramref name="fallback"/>.</summary>
    protected IBrush ColorBrush(string key, IBrush fallback, double opacity = 1) =>
        this.TryFindResource(key, ActualThemeVariant, out object? value) && value is Color c
            ? new SolidColorBrush(c, opacity)
            : fallback;

    /// <summary>The theme colour <paramref name="key"/>, or <paramref name="fallback"/>.</summary>
    protected Color ResolveColor(string key, Color fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out object? value) && value is Color c ? c : fallback;

    // A chosen accent colour arrives as a resource change, not as a change of the theme variant.
    private void OnResourcesChanged(object? sender, ResourcesChangedEventArgs e) => OnThemeChanged(sender, EventArgs.Empty);

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        ResolveBrushes();
        InvalidateVisual();
    }
}
