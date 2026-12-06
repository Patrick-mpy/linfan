// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using LinFan.App.Services;

namespace LinFan.App.UiTests;

/// <summary>
/// Sichert die Layout-Skala-Tokens (Theme/Tokens.axaml, in App.axaml gemergt): jeder Spacing-/Radius-Key
/// muss auf seinen erwarteten Wert auflösen. Ein vertippter Key oder ein nicht gemergtes Dictionary würde
/// sonst erst zur Laufzeit als nicht aufgelöstes Binding auffallen (Build bleibt grün).
/// </summary>
public class LayoutTokenTests
{
    [AvaloniaTheory]
    [InlineData("SpacingXxs", 2.0)]
    [InlineData("SpacingXs", 6.0)]
    [InlineData("SpacingSm", 8.0)]
    [InlineData("SpacingMd", 10.0)]
    [InlineData("SpacingLg", 12.0)]
    [InlineData("SpacingXl", 16.0)]
    public void Spacing_token_resolves(string key, double expected)
    {
        bool found = Application.Current!.TryGetResource(key, null, out object? value);
        Assert.True(found, $"Spacing-Token '{key}' fehlt.");
        Assert.Equal(expected, Assert.IsType<double>(value));
    }

    /// <summary>
    /// The radii differ per theme: rounded in light, dark and high contrast, square in terminal, blueprint, brutal and
    /// cockpit (whose corners are cut by Controls/Chamfer instead).
    /// </summary>
    [AvaloniaTheory]
    [InlineData("RadiusXxs", 2.0)]
    [InlineData("RadiusXs", 4.0)]
    [InlineData("RadiusSm", 6.0)]
    [InlineData("RadiusMd", 8.0)]
    [InlineData("RadiusLg", 10.0)]
    [InlineData("RadiusXl", 12.0)]
    [InlineData("RadiusXxl", 14.0)]
    [InlineData("RadiusPill", 999.0)]
    public void Radius_token_resolves_per_theme(string key, double expected)
    {
        foreach (ThemeVariant variant in new[] { ThemeVariant.Light, ThemeVariant.Dark, ThemeVariantMap.HighContrast, ThemeVariant.Default })
        {
            Assert.True(Application.Current!.TryGetResource(key, variant, out object? value), $"Radius-Token '{key}' fehlt in {variant}.");
            Assert.Equal(new CornerRadius(expected), Assert.IsType<CornerRadius>(value));
        }
        foreach (ThemeVariant variant in new[] { ThemeVariantMap.Terminal, ThemeVariantMap.Blueprint, ThemeVariantMap.Brutal, ThemeVariantMap.Cockpit })
        {
            Assert.True(Application.Current!.TryGetResource(key, variant, out object? square), $"Radius-Token '{key}' fehlt in {variant}.");
            Assert.Equal(new CornerRadius(0), Assert.IsType<CornerRadius>(square));
        }
    }

    /// <summary>
    /// Terminal also squares FluentTheme's own controls and sets one monospace face (a point smaller) for the whole
    /// interface; the other themes keep Fluent's values.
    /// </summary>
    [AvaloniaFact]
    public void Terminal_squares_fluent_and_sets_the_monospace_face()
    {
        object? Get(string key, ThemeVariant variant) =>
            Application.Current!.TryGetResource(key, variant, out object? value) ? value : null;

        foreach (string key in new[] { "ControlCornerRadius", "OverlayCornerRadius", "SliderThumbCornerRadius" })
        {
            Assert.Equal(new CornerRadius(0), Get(key, ThemeVariantMap.Terminal));
            Assert.NotEqual(new CornerRadius(0), Get(key, ThemeVariant.Dark));
        }

        Assert.Same(Get("MonoFontFamily", ThemeVariant.Dark), Get("ContentControlThemeFontFamily", ThemeVariantMap.Terminal));
        Assert.NotSame(Get("MonoFontFamily", ThemeVariant.Dark), Get("ContentControlThemeFontFamily", ThemeVariant.Dark));
        Assert.Equal(13.0, Get("ControlContentThemeFontSize", ThemeVariantMap.Terminal));
        Assert.Equal(14.0, Get("ControlContentThemeFontSize", ThemeVariant.Dark));
    }

    /// <summary>The square themes square FluentTheme's own controls too - the slider thumb included.</summary>
    [AvaloniaFact]
    public void Square_themes_square_fluent()
    {
        foreach (ThemeVariant variant in new[] { ThemeVariantMap.Blueprint, ThemeVariantMap.Brutal, ThemeVariantMap.Cockpit })
            foreach (string key in new[] { "ControlCornerRadius", "OverlayCornerRadius", "SliderThumbCornerRadius" })
            {
                Assert.True(Application.Current!.TryGetResource(key, variant, out object? value), $"{key} missing in {variant}.");
                Assert.Equal(new CornerRadius(0), value);
            }
    }

    /// <summary>
    /// Blueprint and brutal set the interface in a face of their own; cockpit keeps Inter for body text and has its
    /// condensed face for headings. Nothing is bundled: each chain ends in Inter, the app's own face.
    /// </summary>
    [AvaloniaFact]
    public void New_themes_name_their_faces_with_inter_last()
    {
        object? Get(string key, ThemeVariant variant) =>
            Application.Current!.TryGetResource(key, variant, out object? value) ? value : null;

        Assert.Same(Get("BlueprintFontFamily", ThemeVariant.Dark), Get("ContentControlThemeFontFamily", ThemeVariantMap.Blueprint));
        Assert.Same(Get("BrutalFontFamily", ThemeVariant.Dark), Get("ContentControlThemeFontFamily", ThemeVariantMap.Brutal));
        Assert.Same(Get("ContentControlThemeFontFamily", ThemeVariant.Dark), Get("ContentControlThemeFontFamily", ThemeVariantMap.Cockpit));

        foreach (string key in new[] { "BlueprintFontFamily", "BrutalFontFamily", "CockpitHeadingFontFamily" })
        {
            FontFamily family = Assert.IsType<FontFamily>(Get(key, ThemeVariant.Dark));
            Assert.True(family.FamilyNames.Count > 2, key);
            Assert.Equal("Inter", family.FamilyNames[family.FamilyNames.Count - 1]);
        }
    }

    /// <summary>The header's area tabs: 15 px text, 52 px tall beside the wordmark, 44 px in their own row (narrow window).</summary>
    [AvaloniaTheory]
    [InlineData("NavTabFontSize", 15.0)]
    [InlineData("NavTabHeight", 52.0)]
    [InlineData("NavTabHeightNarrow", 44.0)]
    public void Nav_tab_token_resolves(string key, double expected)
    {
        Assert.True(Application.Current!.TryGetResource(key, null, out object? value), $"Nav-Token '{key}' fehlt.");
        Assert.Equal(expected, Assert.IsType<double>(value));
    }
}
