// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace LinFan.App.Services;

/// <summary>
/// What puts a chosen accent colour on screen, in two parts.
/// <para>
/// <see cref="Build"/>: a resource dictionary with the accent tokens of every theme. The app shows it through a
/// <see cref="ResourceSlot"/> after Theme/SemanticColors.axaml, so its keys win over the themes' own (merged
/// dictionaries are searched last to first).
/// It carries one entry per theme with the same keys - a variant without an entry would fall back to the dark one inside
/// this dictionary and beat its own theme's tokens. Terminal, cockpit and blueprint get their whole ladder and dressing on
/// top, read from the theme dictionaries and tinted in the accent (<see cref="ThemeTint"/>) - keys that only their entries
/// carry, so no other variant can inherit them here.
/// </para>
/// <para>
/// <see cref="FluentAccents"/>: the accent of FluentTheme's own controls (check boxes, switches, sliders, focus
/// frames). It cannot go into that dictionary: Fluent only has a light and a dark palette and resolves its accent under
/// those two keys, never under a variant of our own, and its light brushes ignore an application-level
/// <c>SystemAccentColor</c> altogether (headless spike, Avalonia 12.0.4). So the app sets the accent of the two palettes
/// - the dark one to the accent of the theme on screen when that is one of the variants of our own (they all inherit
/// Dark).
/// </para>
/// </summary>
public static class AccentResources
{
    /// <summary>
    /// The token override for an accent; <c>null</c> for the themes' own accent. An own colour that is not a valid hex
    /// value counts as the themes' own accent. <paramref name="themes"/> are the dictionaries with the themes' own
    /// resources (never an override already applied), searched last to first like merged dictionaries: the ladder and the
    /// dressing of a tinted theme are recoloured from there.
    /// </summary>
    /// <exception cref="NotSupportedException">A tinted key holds a kind of value the tint cannot recolour.</exception>
    public static ResourceDictionary? Build(AccentChoice accent, string? customHex, IReadOnlyList<IResourceProvider> themes)
    {
        if (!IsChosen(accent, customHex, out Color custom))
            return null;

        var overrides = new ResourceDictionary();
        foreach (ThemeChoice theme in Enum.GetValues<ThemeChoice>().Where(t => t != ThemeChoice.System))
        {
            AccentTokens tokens = AccentPalette.Derive(theme, accent, custom)!;
            var entry = new ResourceDictionary
            {
                ["Accent"] = new SolidColorBrush(tokens.Accent),
                ["AccentFill"] = new SolidColorBrush(tokens.Fill),
                ["AccentHover"] = new SolidColorBrush(tokens.Hover),
                ["AccentPressed"] = new SolidColorBrush(tokens.Pressed),
                ["AccentTint"] = new SolidColorBrush(tokens.Tint),
                ["AccentColor"] = tokens.Accent,
                ["AccentShadeColor"] = tokens.Shade,
                ["ClampColor"] = tokens.Clamp,
            };
            // Only the cockpit has a glow (Theme/SemanticColors.axaml).
            if (theme == ThemeChoice.Cockpit)
                entry["AccentGlow"] = Glow(tokens.Accent);
            if (ThemeTint.Map(theme, tokens.Accent) is { } map)
                Tint(entry, theme, tokens.Accent, map, themes);
            overrides.ThemeDictionaries[ThemeVariantMap.ToVariant(theme)] = entry;
        }
        return overrides;
    }

    /// <summary>
    /// The theme's ladder and dressing as the theme has them, recoloured - a colour stays a colour, a brush becomes a new
    /// brush of its kind - and the clamp line of the curve chart mixed from the accent and the tinted card, as
    /// <see cref="AccentPalette"/> mixes it into the theme's own card.
    /// </summary>
    private static void Tint(ResourceDictionary entry, ThemeChoice theme, Color accent, Func<Color, Color> map,
        IReadOnlyList<IResourceProvider> themes)
    {
        // New instances rather than colours swapped inside the theme's own: a new value is what reaches every control
        // through its resource binding and makes it draw again.
        ThemeVariant variant = ThemeVariantMap.ToVariant(theme);
        foreach (string key in ThemeTint.Ladder(theme).Concat(ThemeTint.Dressing(theme)))
            if (Own(themes, key, variant) is { } own)
                entry[key] = Recolour(own, map);

        if (entry.TryGetValue("BgCard", out object? card) && card is ISolidColorBrush tintedCard)
            entry["ClampColor"] = ColorContrast.Mix(accent, tintedCard.Color, 0.45);
    }

    /// <summary>A key's value in the themes' own dictionaries, the last one that has it winning.</summary>
    private static object? Own(IReadOnlyList<IResourceProvider> themes, string key, ThemeVariant variant)
    {
        for (int i = themes.Count - 1; i >= 0; i--)
            if (themes[i].TryGetResource(key, variant, out object? value))
                return value;
        return null;
    }

    /// <summary>A copy of a colour, shadow or brush with every colour in it mapped.</summary>
    private static object Recolour(object value, Func<Color, Color> map) => value switch
    {
        Color colour => map(colour),
        BoxShadows shadows => Recolour(shadows, map),
        IBrush brush => Recolour(brush, map),
        _ => throw new NotSupportedException($"Cannot tint a {value.GetType().Name}."),
    };

    private static BoxShadows Recolour(BoxShadows shadows, Func<Color, Color> map)
    {
        var all = new BoxShadow[shadows.Count];
        for (int i = 0; i < all.Length; i++)
            all[i] = shadows[i] with { Color = map(shadows[i].Color) };
        return new BoxShadows(all[0], all[1..]);
    }

    private static IBrush Recolour(IBrush brush, Func<Color, Color> map)
    {
        Brush copy = brush switch
        {
            ISolidColorBrush solid => new SolidColorBrush(map(solid.Color)),
            LinearGradientBrush linear => new LinearGradientBrush
            {
                StartPoint = linear.StartPoint,
                EndPoint = linear.EndPoint,
                SpreadMethod = linear.SpreadMethod,
                GradientStops = Recolour(linear.GradientStops, map),
            },
            RadialGradientBrush radial => new RadialGradientBrush
            {
                Center = radial.Center,
                GradientOrigin = radial.GradientOrigin,
                RadiusX = radial.RadiusX,
                RadiusY = radial.RadiusY,
                SpreadMethod = radial.SpreadMethod,
                GradientStops = Recolour(radial.GradientStops, map),
            },
            DrawingBrush drawing => new DrawingBrush
            {
                Drawing = drawing.Drawing is { } d ? Recolour(d, map) : null,
                TileMode = drawing.TileMode,
                DestinationRect = drawing.DestinationRect,
                SourceRect = drawing.SourceRect,
                Stretch = drawing.Stretch,
                AlignmentX = drawing.AlignmentX,
                AlignmentY = drawing.AlignmentY,
            },
            _ => throw new NotSupportedException($"Cannot tint a {brush.GetType().Name}."),
        };
        copy.Opacity = brush.Opacity;
        copy.Transform = brush.Transform;
        copy.TransformOrigin = brush.TransformOrigin;
        return copy;
    }

    private static GradientStops Recolour(IReadOnlyList<IGradientStop> stops, Func<Color, Color> map)
    {
        var copy = new GradientStops();
        copy.AddRange(stops.Select(s => new GradientStop(map(s.Color), s.Offset)));
        return copy;
    }

    private static Drawing Recolour(Drawing drawing, Func<Color, Color> map)
    {
        switch (drawing)
        {
            case DrawingGroup group:
                var copy = new DrawingGroup
                {
                    Opacity = group.Opacity,
                    Transform = group.Transform,
                    ClipGeometry = group.ClipGeometry,
                    OpacityMask = group.OpacityMask,
                };
                foreach (Drawing child in group.Children)
                    copy.Children.Add(Recolour(child, map));
                return copy;
            case GeometryDrawing shape:
                return new GeometryDrawing
                {
                    Geometry = shape.Geometry,
                    Brush = shape.Brush is { } fill ? Recolour(fill, map) : null,
                    Pen = shape.Pen is { } pen
                        ? new Pen(pen.Brush is { } stroke ? Recolour(stroke, map) : null, pen.Thickness, pen.DashStyle, pen.LineCap,
                            pen.LineJoin, pen.MiterLimit)
                        : null,
                };
            default:
                throw new NotSupportedException($"Cannot tint a {drawing.GetType().Name}.");
        }
    }

    /// <summary>The cockpit's glow in an accent colour: a 10 px blur at 60 %, like its own.</summary>
    private static BoxShadows Glow(Color accent) =>
        new(new BoxShadow { Blur = 10, Color = Color.FromArgb(0x99, accent.R, accent.G, accent.B) });

    /// <summary>
    /// The accent of Fluent's light and dark palette for a theme choice: the light one as the light theme shows the
    /// accent, the dark one as the dark theme - or as a variant of our own while one of those is chosen.
    /// </summary>
    public static (Color Light, Color Dark) FluentAccents(ThemeChoice theme, AccentChoice accent, string? customHex)
    {
        if (!IsChosen(accent, customHex, out Color custom))
            accent = AccentChoice.Standard;
        ThemeChoice shown = ThemeVariantMap.Concrete(ThemeVariantMap.ToVariant(theme));
        ThemeChoice dark = shown == ThemeChoice.Light ? ThemeChoice.Dark : shown;
        return (AccentPalette.AccentOf(ThemeChoice.Light, accent, custom), AccentPalette.AccentOf(dark, accent, custom));
    }

    private static bool IsChosen(AccentChoice accent, string? customHex, out Color custom)
    {
        custom = default;
        return accent != AccentChoice.Standard
            && (accent != AccentChoice.Custom || ColorContrast.TryParseHex(customHex, out custom));
    }
}
