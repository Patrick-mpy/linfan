// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using LinFan.App.Services;

namespace LinFan.App.Tests;

/// <summary>
/// What puts an accent on screen besides the tokens: the accent of Fluent's two palettes per theme, and the cockpit's
/// glow, which follows a chosen accent like the tokens do.
/// </summary>
public sealed class AccentResourcesTests
{
    /// <summary>No theme resources - the plain tokens do not need them.</summary>
    private static readonly IReadOnlyList<IResourceProvider> NoThemes = [];

    private static ResourceDictionary Entry(ResourceDictionary overrides, ThemeChoice theme) =>
        (ResourceDictionary)overrides.ThemeDictionaries[ThemeVariantMap.ToVariant(theme)];

    /// <summary>Fluent resolves every variant of our own under its dark palette, so that one carries the accent of the theme on screen.</summary>
    [Theory]
    [InlineData(ThemeChoice.Terminal)]
    [InlineData(ThemeChoice.HighContrast)]
    [InlineData(ThemeChoice.Blueprint)]
    [InlineData(ThemeChoice.Brutal)]
    [InlineData(ThemeChoice.Cockpit)]
    public void The_dark_palette_carries_the_accent_of_an_own_theme(ThemeChoice theme)
    {
        (Color light, Color dark) = AccentResources.FluentAccents(theme, AccentChoice.Standard, null);

        Assert.Equal(AccentPalette.StandardAccent(ThemeChoice.Light), light);
        Assert.Equal(AccentPalette.StandardAccent(theme), dark);
        Assert.Equal(AccentPalette.AccentOf(theme, AccentChoice.Pink), AccentResources.FluentAccents(theme, AccentChoice.Pink, null).Dark);
    }

    [Theory]
    [InlineData(ThemeChoice.System)]
    [InlineData(ThemeChoice.Light)]
    [InlineData(ThemeChoice.Dark)]
    [InlineData((ThemeChoice)99)] // a value of a newer GUI
    public void Light_dark_and_system_keep_the_dark_themes_accent_in_the_dark_palette(ThemeChoice theme) =>
        Assert.Equal(AccentPalette.StandardAccent(ThemeChoice.Dark), AccentResources.FluentAccents(theme, AccentChoice.Standard, null).Dark);

    [Fact]
    public void A_chosen_accent_reaches_the_cockpits_glow_only()
    {
        ResourceDictionary overrides = AccentResources.Build(AccentChoice.Orange, null, NoThemes)!;
        Color accent = AccentPalette.Derive(ThemeChoice.Cockpit, AccentChoice.Orange)!.Accent;

        var cockpit = (ResourceDictionary)overrides.ThemeDictionaries[ThemeVariantMap.Cockpit];
        BoxShadows glow = Assert.IsType<BoxShadows>(cockpit["AccentGlow"]);
        Assert.Equal(Color.FromArgb(0x99, accent.R, accent.G, accent.B), glow[0].Color);
        Assert.Equal(10, glow[0].Blur);

        var brutal = (ResourceDictionary)overrides.ThemeDictionaries[ThemeVariantMap.Brutal];
        Assert.False(brutal.ContainsKey("AccentGlow"));
    }

    /// <summary>Every theme gets an entry - one without would fall back to the dark entry and beat its own tokens.</summary>
    [Fact]
    public void The_override_has_an_entry_for_every_theme()
    {
        ResourceDictionary overrides = AccentResources.Build(AccentChoice.Violet, null, NoThemes)!;

        foreach (ThemeChoice theme in Enum.GetValues<ThemeChoice>().Where(t => t != ThemeChoice.System))
        {
            var entry = (ResourceDictionary)overrides.ThemeDictionaries[ThemeVariantMap.ToVariant(theme)];
            Assert.Equal(AccentPalette.Derive(theme, AccentChoice.Violet)!.Fill, Assert.IsAssignableFrom<ISolidColorBrush>(entry["AccentFill"]).Color);
        }
    }

    [Fact]
    public void The_themes_own_accent_overrides_nothing() =>
        Assert.Null(AccentResources.Build(AccentChoice.Standard, null, NoThemes));

    /// <summary>
    /// Terminal, cockpit and blueprint take their ladder in the accent, read from the themes' own resources - a colour as
    /// a colour, a brush as a brush, whatever the key is called - and the clamp line from the tinted card; brutal and the
    /// others keep their surfaces and text.
    /// </summary>
    [Theory]
    [InlineData(AccentChoice.Violet)]
    [InlineData(AccentChoice.Gray)]
    public void A_chosen_accent_tints_terminal_cockpit_and_blueprint_only(AccentChoice accent)
    {
        Color window = Color.Parse("#0A1F3A"), card = Color.Parse("#0D2645"), grid = Color.Parse("#183659"), axis = Color.Parse("#8FA9D0");
        ThemeChoice[] tinted = [ThemeChoice.Terminal, ThemeChoice.Cockpit, ThemeChoice.Blueprint];
        var themes = new ResourceDictionary();
        foreach (ThemeChoice theme in Enum.GetValues<ThemeChoice>().Where(t => t != ThemeChoice.System))
            themes.ThemeDictionaries[ThemeVariantMap.ToVariant(theme)] = new ResourceDictionary
            {
                ["BgWindow"] = new SolidColorBrush(window),
                ["BgCard"] = new SolidColorBrush(card),
                ["GridColor"] = grid,
                ["AxisColor"] = new SolidColorBrush(axis), // a brush, though its name says colour
            };

        ResourceDictionary overrides = AccentResources.Build(accent, null, [themes])!;

        foreach (ThemeChoice theme in tinted)
        {
            ResourceDictionary entry = Entry(overrides, theme);
            Color line = AccentPalette.AccentOf(theme, accent);
            Func<Color, Color> map = ThemeTint.Map(theme, line)!;
            Assert.Equal(map(window), Assert.IsAssignableFrom<ISolidColorBrush>(entry["BgWindow"]).Color);
            Assert.Equal(map(grid), Assert.IsType<Color>(entry["GridColor"]));
            Assert.Equal(map(axis), Assert.IsAssignableFrom<ISolidColorBrush>(entry["AxisColor"]).Color);
            Assert.Equal(ColorContrast.Mix(line, map(card), 0.45), Assert.IsType<Color>(entry["ClampColor"]));
            Assert.NotEqual(window, map(window));
        }

        foreach (ThemeChoice theme in new[] { ThemeChoice.Light, ThemeChoice.Dark, ThemeChoice.HighContrast, ThemeChoice.Brutal })
            foreach (string key in new[] { "BgWindow", "BgCard", "GridColor", "AxisColor" })
                Assert.False(Entry(overrides, theme).ContainsKey(key), $"{theme} overrides {key}");
    }

    /// <summary>The dressing of a tinted theme (shadows, gradients, drawings) comes out as new instances, every colour mapped.</summary>
    [Fact]
    public void The_dressing_is_recoloured_from_the_themes_own()
    {
        var grid = new DrawingBrush
        {
            TileMode = TileMode.Tile,
            DestinationRect = new RelativeRect(0, 0, 120, 120, RelativeUnit.Absolute),
            Stretch = Stretch.None,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top,
            Drawing = new DrawingGroup
            {
                Children =
                {
                    new GeometryDrawing { Brush = Brushes.Transparent },
                    new GeometryDrawing { Brush = new SolidColorBrush(Color.Parse("#0AD6E8FF")) },
                },
            },
        };
        var sheen = new RadialGradientBrush
        {
            Center = RelativePoint.Parse("72%,-14%"),
            GradientStops = { new GradientStop(Color.Parse("#12395A"), 0), new GradientStop(Color.Parse("#0012395A"), 0.7) },
        };
        var themes = new ResourceDictionary();
        themes.ThemeDictionaries[ThemeVariantMap.Blueprint] = new ResourceDictionary
        {
            ["WindowBackdrop"] = grid,
            ["ShadowLg"] = BoxShadows.Parse("0 0 0 1 #8FA9D0"),
        };
        themes.ThemeDictionaries[ThemeVariantMap.Cockpit] = new ResourceDictionary { ["WindowBackdrop"] = sheen };

        ResourceDictionary overrides = AccentResources.Build(AccentChoice.Orange, null, [themes])!;

        Func<Color, Color> blueprint = ThemeTint.Map(ThemeChoice.Blueprint, AccentPalette.AccentOf(ThemeChoice.Blueprint, AccentChoice.Orange))!;
        var tintedGrid = Assert.IsType<DrawingBrush>(Entry(overrides, ThemeChoice.Blueprint)["WindowBackdrop"]);
        Assert.NotSame(grid, tintedGrid);
        Assert.Equal(TileMode.Tile, tintedGrid.TileMode);
        Assert.Equal(grid.DestinationRect, tintedGrid.DestinationRect);
        Assert.Equal(AlignmentX.Left, tintedGrid.AlignmentX);
        var lines = (GeometryDrawing)((DrawingGroup)tintedGrid.Drawing!).Children[1];
        Assert.Equal(blueprint(Color.Parse("#0AD6E8FF")), ((ISolidColorBrush)lines.Brush!).Color);
        Assert.Equal(0x0A, ((ISolidColorBrush)lines.Brush!).Color.A);
        Assert.Equal(blueprint(Color.Parse("#8FA9D0")), Assert.IsType<BoxShadows>(Entry(overrides, ThemeChoice.Blueprint)["ShadowLg"])[0].Color);

        Func<Color, Color> cockpit = ThemeTint.Map(ThemeChoice.Cockpit, AccentPalette.AccentOf(ThemeChoice.Cockpit, AccentChoice.Orange))!;
        var tintedSheen = Assert.IsType<RadialGradientBrush>(Entry(overrides, ThemeChoice.Cockpit)["WindowBackdrop"]);
        Assert.Equal(sheen.Center, tintedSheen.Center);
        Assert.Equal(new[] { cockpit(Color.Parse("#12395A")), cockpit(Color.Parse("#0012395A")) }, tintedSheen.GradientStops.Select(s => s.Color));
        Assert.Equal(new[] { 0, 0.7 }, tintedSheen.GradientStops.Select(s => s.Offset));

        // Brutal is not tinted - nothing of its dressing is copied.
        Assert.False(Entry(overrides, ThemeChoice.Brutal).ContainsKey("WindowBackdrop"));
    }
}
