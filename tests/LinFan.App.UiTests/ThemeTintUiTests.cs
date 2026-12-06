// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using LinFan.App.Services;

namespace LinFan.App.UiTests;

/// <summary>
/// What tinting does to the ladders of terminal, cockpit and blueprint as Theme/SemanticColors.axaml has them, built the
/// way the app builds it (<see cref="AccentResources.Build"/> from the themes' own resources): every contrast stays,
/// every step keeps its luminance and rounds the safe way, a grey accent gives a neutral theme, the theme's own accent
/// changes nothing. The OKLCH maths itself: ThemeTintTests.
/// </summary>
public class ThemeTintUiTests
{
    private static readonly ThemeChoice[] TintedThemes = [ThemeChoice.Terminal, ThemeChoice.Cockpit, ThemeChoice.Blueprint];

    /// <summary>All presets, grey, pure red, blue and yellow, a very dark and a very light colour of the user's own.</summary>
    private static readonly (AccentChoice Choice, string Own)[] Accents =
    [
        .. AccentPalette.Presets.Select(p => (p, "")),
        (AccentChoice.Custom, "#808080"),
        (AccentChoice.Custom, "#FF0000"),
        (AccentChoice.Custom, "#0000FF"),
        (AccentChoice.Custom, "#FFFF00"),
        (AccentChoice.Custom, "#120A1E"),
        (AccentChoice.Custom, "#F4FBF6"),
    ];

    public static TheoryData<ThemeChoice, AccentChoice, string> EveryAccentInEveryTintedTheme()
    {
        var data = new TheoryData<ThemeChoice, AccentChoice, string>();
        foreach (ThemeChoice theme in TintedThemes)
            foreach ((AccentChoice choice, string own) in Accents)
                data.Add(theme, choice, own);
        return data;
    }

    /// <summary>The theme's ladder as its dictionary has it: key → colour.</summary>
    private static Dictionary<string, Color> Own(ThemeChoice theme) =>
        ThemeTint.Ladder(theme).ToDictionary(k => k, k => UiTestHelpers.OwnColour(k, ThemeVariantMap.ToVariant(theme)));

    /// <summary>The ladder - and the clamp line - the accent override carries for the theme.</summary>
    private static Dictionary<string, Color> Tinted(ThemeChoice theme, AccentChoice choice, string own = "")
    {
        ResourceDictionary overrides = AccentResources.Build(choice, own.Length > 0 ? own : null, [UiTestHelpers.SemanticColors()])!;
        var entry = (ResourceDictionary)overrides.ThemeDictionaries[ThemeVariantMap.ToVariant(theme)];
        return ThemeTint.Ladder(theme).Append("ClampColor").ToDictionary(k => k, k =>
        {
            Assert.True(entry.TryGetValue(k, out object? value), $"{theme} {k} is not tinted");
            return value switch
            {
                Color c => c,
                ISolidColorBrush b => b.Color,
                _ => throw new InvalidOperationException($"{theme} {k}: a {value?.GetType().Name}"),
            };
        });
    }

    private static Color LineAccent(ThemeChoice theme, AccentChoice choice, string own) =>
        AccentPalette.AccentOf(theme, choice, own.Length > 0 ? Color.Parse(own) : default);

    private static bool IsTheAccent(Color c, ThemeChoice theme)
    {
        Color reference = AccentPalette.StandardAccent(theme);
        return c.R == reference.R && c.G == reference.G && c.B == reference.B;
    }

    /// <summary>Rounding to 8 bit never costs contrast: a dark step never comes out lighter, a light one never darker.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(EveryAccentInEveryTintedTheme))]
    public void Rounding_keeps_dark_steps_dark_and_light_steps_light(ThemeChoice theme, AccentChoice choice, string own)
    {
        Dictionary<string, Color> tinted = Tinted(theme, choice, own);
        foreach ((string key, Color c) in Own(theme))
        {
            if (IsTheAccent(c, theme))
                continue;
            double before = ColorContrast.Luminance(c), after = ColorContrast.Luminance(tinted[key]);
            Assert.True(before < 0.179 ? after <= before : after >= before, $"{theme}/{choice}{own} {key}: {before:0.00000} → {after:0.00000}");
        }
    }

    /// <summary>With the theme's own accent, nothing moves by more than rounding.</summary>
    [AvaloniaTheory]
    [InlineData(ThemeChoice.Terminal)]
    [InlineData(ThemeChoice.Cockpit)]
    [InlineData(ThemeChoice.Blueprint)]
    public void The_themes_own_accent_leaves_its_ladder_as_it_is(ThemeChoice theme)
    {
        Color reference = AccentPalette.StandardAccent(theme);
        Assert.Equal(reference, LineAccent(theme, AccentChoice.Custom, ColorContrast.ToHex(reference)));
        Dictionary<string, Color> tinted = Tinted(theme, AccentChoice.Custom, ColorContrast.ToHex(reference));
        foreach ((string key, Color own) in Own(theme))
        {
            Color t = tinted[key];
            Assert.True(Math.Abs(t.R - own.R) <= 1 && Math.Abs(t.G - own.G) <= 1 && Math.Abs(t.B - own.B) <= 1 && t.A == own.A,
                $"{theme} {key}: {own} became {t}");
        }
    }

    /// <summary>Grey makes a neutral theme: every step loses its hue.</summary>
    [AvaloniaTheory]
    [InlineData(ThemeChoice.Terminal)]
    [InlineData(ThemeChoice.Cockpit)]
    [InlineData(ThemeChoice.Blueprint)]
    public void Grey_gives_a_neutral_theme(ThemeChoice theme)
    {
        foreach ((string key, Color c) in Tinted(theme, AccentChoice.Custom, "#808080"))
        {
            if (key == "ClampColor")
                continue; // a mix with the accent, grey as well - but through sRGB, not graded
            Assert.True(ThemeTint.ToOklch(c).C < 0.01, $"{theme} {key}: {c}");
        }
    }

    /// <summary>The theme's own accent on the ladder - control fills, frames, tracks - becomes the accent, alpha kept.</summary>
    [AvaloniaFact]
    public void The_ladders_own_accent_becomes_the_accent()
    {
        Color Violet(ThemeChoice theme, byte alpha)
        {
            Color violet = LineAccent(theme, AccentChoice.Violet, "");
            return Color.FromArgb(alpha, violet.R, violet.G, violet.B);
        }

        Dictionary<string, Color> terminal = Tinted(ThemeChoice.Terminal, AccentChoice.Violet);
        Assert.Equal(Violet(ThemeChoice.Terminal, 0x66), terminal["ButtonBorderBrush"]);
        Assert.Equal(Violet(ThemeChoice.Terminal, 0x26), terminal["ControlHover"]);
        Assert.Equal(Violet(ThemeChoice.Cockpit, 0xCC), Tinted(ThemeChoice.Cockpit, AccentChoice.Violet)["ButtonBorderBrushPointerOver"]);

        // Blueprint draws its controls in its line colour, not its accent: tinted like any step.
        ThemeVariant blueprint = ThemeVariantMap.Blueprint;
        Color frame = UiTestHelpers.OwnColour("ButtonBorderBrush", blueprint);
        Assert.False(IsTheAccent(frame, ThemeChoice.Blueprint));
        Assert.Equal(ThemeTint.Tint(frame, AccentPalette.StandardAccent(ThemeChoice.Blueprint), Violet(ThemeChoice.Blueprint, 0xFF)),
            Tinted(ThemeChoice.Blueprint, AccentChoice.Violet)["ButtonBorderBrush"]);
    }

    [AvaloniaFact]
    public void The_clamp_line_is_the_accent_mixed_into_the_tinted_card()
    {
        Dictionary<string, Color> cockpit = Tinted(ThemeChoice.Cockpit, AccentChoice.Orange);
        Assert.Equal(ColorContrast.Mix(LineAccent(ThemeChoice.Cockpit, AccentChoice.Orange, ""), cockpit["BgCard"], 0.45), cockpit["ClampColor"]);
    }

    /// <summary>
    /// Whatever the accent: every text on every surface keeps its contrast (within rounding), so what read at least
    /// <see cref="AccentPalette.MinContrast"/> still does - and so do the info banner and the ink on filled buttons.
    /// </summary>
    [AvaloniaTheory]
    [MemberData(nameof(EveryAccentInEveryTintedTheme))]
    public void Every_contrast_stays(ThemeChoice theme, AccentChoice choice, string own)
    {
        Dictionary<string, Color> standard = Own(theme);
        Dictionary<string, Color> tinted = Tinted(theme, choice, own);
        double min = AccentPalette.MinContrast(theme);

        string[] texts = ["TextPrimary", "TextHeading", "TextSecondary", "TextMuted", "TextFaint", "TextFaintest", "TempNone", "InfoAccent", "InfoText"];
        string[] surfaces = ["BgWindow", "BgCard", "BgCardAlt", "BgInset", "InfoBg"];
        var pairs = texts.Where(standard.ContainsKey)
            .SelectMany(t => surfaces.Select(s => (Text: t, Surface: s)))
            .Append(("TextControlForeground", "TextControlBackground"));
        foreach ((string text, string surface) in pairs)
        {
            double before = ColorContrast.Ratio(standard[text], standard[surface]);
            double after = ColorContrast.Ratio(tinted[text], tinted[surface]);
            Assert.True(Math.Abs(after - before) <= before * 0.02, $"{theme}/{choice}{own}: {text} on {surface} {before:0.00} → {after:0.00}");
            if (before >= min)
                Assert.True(after >= min, $"{theme}/{choice}{own}: {text} on {surface} {after:0.00} < {min}");
        }

        // The accent and the fills are the accent's own (AccentPalette, fitted to the untinted surfaces and ink); they
        // still read on the tinted surfaces and carry the tinted ink.
        AccentTokens accent = AccentPalette.Derive(theme, choice, own.Length > 0 ? Color.Parse(own) : default)!;
        foreach (string surface in new[] { "BgWindow", "BgCard", "BgCardAlt" })
            Assert.True(ColorContrast.Ratio(accent.Accent, tinted[surface]) >= min, $"{theme}/{choice}{own}: Accent on {surface}");
        if (tinted.TryGetValue("OnAccent", out Color ink))
            foreach (Color fill in new[] { accent.Fill, accent.Hover, accent.Pressed })
                Assert.True(ColorContrast.Ratio(ink, fill) >= min, $"{theme}/{choice}{own}: OnAccent on {fill}");
    }

    /// <summary>Every step keeps its luminance - lightness is what the grading solves for, never the hue's side effect.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(EveryAccentInEveryTintedTheme))]
    public void Every_step_keeps_its_luminance(ThemeChoice theme, AccentChoice choice, string own)
    {
        Dictionary<string, Color> tinted = Tinted(theme, choice, own);
        foreach ((string key, Color c) in Own(theme))
        {
            if (IsTheAccent(c, theme))
                continue; // the accent itself
            double before = ColorContrast.Luminance(c), after = ColorContrast.Luminance(tinted[key]);
            // One step of 8-bit rounding near black is a large share of a tiny luminance - compare as contrast-like ratio.
            Assert.True(Math.Abs((after + 0.05) / (before + 0.05) - 1) < 0.02, $"{theme}/{choice}{own} {key}: {before:0.0000} → {after:0.0000}");
        }
    }
}
