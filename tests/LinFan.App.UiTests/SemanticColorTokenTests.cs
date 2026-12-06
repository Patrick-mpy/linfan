// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using LinFan.App.Services;

namespace LinFan.App.UiTests;

/// <summary>
/// Sichert die semantischen Farb-Tokens (Theme/SemanticColors.axaml, in App.axaml gemergt): jeder Key muss
/// für <b>alle</b> Varianten auflösen (Light/Dark, und die eigenen Varianten, die fehlende Keys von Dark erben). Ein
/// vertippter oder nur in einer Variante definierter Key würde sonst erst zur Laufzeit beim Theme-Wechsel als
/// leeres/fehlendes Binding auffallen.
/// </summary>
public class SemanticColorTokenTests
{
    private static readonly ThemeVariant[] Variants =
    [
        ThemeVariant.Light, ThemeVariant.Dark, ThemeVariantMap.Terminal, ThemeVariantMap.HighContrast,
        ThemeVariantMap.Blueprint, ThemeVariantMap.Brutal, ThemeVariantMap.Cockpit,
    ];

    private static readonly ThemeChoice[] Themes =
    [
        ThemeChoice.Light, ThemeChoice.Dark, ThemeChoice.Terminal, ThemeChoice.HighContrast,
        ThemeChoice.Blueprint, ThemeChoice.Brutal, ThemeChoice.Cockpit,
    ];

    private static readonly ThemeVariant[] NewVariants = [ThemeVariantMap.Blueprint, ThemeVariantMap.Brutal, ThemeVariantMap.Cockpit];

    private static T Resource<T>(string key, ThemeVariant variant)
    {
        Assert.True(Application.Current!.TryGetResource(key, variant, out object? value), $"{key} missing in {variant}.");
        return Assert.IsAssignableFrom<T>(value);
    }

    /// <summary>
    /// Services/AccentPalette derives accents without an application, so it repeats each theme's surfaces, its own accent
    /// and the ink on filled buttons - they must stay what the theme dictionaries say.
    /// </summary>
    [AvaloniaFact]
    public void AccentPalette_repeats_the_theme_dictionaries_faithfully()
    {
        foreach (ThemeChoice theme in Themes)
        {
            ThemeVariant variant = ThemeVariantMap.ToVariant(theme);
            Assert.Equal(Resource<Color>("AccentColor", variant), AccentPalette.StandardAccent(theme));
            Assert.Equal(
                new[] { "BgWindow", "BgCard", "BgCardAlt" }.Select(k => Resource<ISolidColorBrush>(k, variant).Color),
                AccentPalette.Backgrounds(theme));
            Assert.Equal(Resource<ISolidColorBrush>("OnAccent", variant).Color,
                AccentPalette.Derive(theme, AccentChoice.Indigo)!.OnAccent);
        }
    }

    private static readonly ThemeChoice[] TintedThemes = [ThemeChoice.Terminal, ThemeChoice.Cockpit, ThemeChoice.Blueprint];

    /// <summary>
    /// Services/ThemeTint names the keys a tint takes; their values come from the theme dictionaries. Every ladder key is
    /// a plain colour there (a colour or a solid brush), every dressing key a value made of them (a shadow or a brush of
    /// another kind).
    /// </summary>
    [AvaloniaFact]
    public void ThemeTint_names_keys_its_themes_have()
    {
        foreach (ThemeChoice theme in TintedThemes)
        {
            ThemeVariant variant = ThemeVariantMap.ToVariant(theme);
            foreach (string key in ThemeTint.Ladder(theme))
            {
                Assert.True(Application.Current!.TryGetResource(key, variant, out object? value), $"{theme} has no {key}");
                Assert.True(value is Color or ISolidColorBrush, $"{theme} {key} is a {value?.GetType().Name}, no plain colour");
            }
            foreach (string key in ThemeTint.Dressing(theme))
            {
                Assert.True(Application.Current!.TryGetResource(key, variant, out object? value), $"{theme} has no {key}");
                Assert.True(value is BoxShadows or IBrush and not ISolidColorBrush, $"{theme} {key} is a {value?.GetType().Name}");
            }
        }
    }

    /// <summary>
    /// Nothing a tinted theme's own dictionary colours is left out of the tint by accident: every colour there is on the
    /// ladder, in the dressing, one of the accent tokens, a status, temperature or airflow colour that stays - or white.
    /// </summary>
    [AvaloniaFact]
    public void A_tinted_theme_leaves_no_colour_of_its_own_untinted()
    {
        string[] stay =
        [
            "Accent", "AccentFill", "AccentHover", "AccentPressed", "AccentTint", "AccentColor", "AccentShadeColor", "ClampColor", "AccentGlow",
            "Success", "Warning", "WarningText", "WarningBg", "DangerBg", "DangerText", "DangerAccent", "DangerFill", "DangerHover", "DangerPressed",
            "TempCool", "TempWarm", "TempHot", "LiveColor", "IntakeColor", "IntakeBrush", "ExhaustColor", "ExhaustBrush", "ShadowSm",
        ];
        IResourceDictionary semantic = UiTestHelpers.SemanticColors();
        foreach (ThemeChoice theme in TintedThemes)
        {
            ThemeVariant variant = ThemeVariantMap.ToVariant(theme);
            var own = (IResourceDictionary)semantic.ThemeDictionaries[variant];
            Assert.NotEmpty(own.Keys);
            foreach (object key in own.Keys)
            {
                // Resolved, not enumerated: XAML entries stay deferred until looked up.
                Assert.True(own.TryGetResource(key, variant, out object? value));
                Color? colour = value switch { ISolidColorBrush b => b.Color, Color c => c, _ => null };
                bool listed = ThemeTint.Ladder(theme).Contains((string)key) || ThemeTint.Dressing(theme).Contains((string)key)
                    || stay.Contains((string)key);
                Assert.True(listed || colour is null || colour == Colors.White,
                    $"{theme}: {key} ({colour}) is neither tinted nor meant to stay");
            }
        }
    }

    /// <summary>The variants of their own really differ from dark - and inherit what they leave out (the exhaust colour).</summary>
    [AvaloniaFact]
    public void Terminal_and_high_contrast_override_dark_and_inherit_the_rest()
    {
        Assert.Equal(Color.Parse("#050805"), Resource<ISolidColorBrush>("BgWindow", ThemeVariantMap.Terminal).Color);
        Assert.Equal(Colors.Black, Resource<ISolidColorBrush>("BgWindow", ThemeVariantMap.HighContrast).Color);
        Assert.Equal(Resource<Color>("ExhaustColor", ThemeVariant.Dark), Resource<Color>("ExhaustColor", ThemeVariantMap.Terminal));
        // Intake keeps a colour of its own, apart from the accent.
        Assert.NotEqual(Resource<Color>("AccentColor", ThemeVariantMap.Terminal), Resource<Color>("IntakeColor", ThemeVariantMap.Terminal));
    }

    /// <summary>High contrast: every text token reaches 7:1 on every surface - the faint ones too.</summary>
    [AvaloniaFact]
    public void High_contrast_text_reaches_seven_to_one()
    {
        ThemeVariant hc = ThemeVariantMap.HighContrast;
        string[] texts = ["TextPrimary", "TextHeading", "TextSecondary", "TextMuted", "TextFaint", "TextFaintest", "Accent", "WarningText", "DangerAccent", "Success",
            "TempCool", "TempWarm", "TempHot", "TempNone"];
        foreach (string text in texts)
            foreach (string surface in new[] { "BgWindow", "BgCard", "BgCardAlt" })
            {
                double ratio = ColorContrast.Ratio(Resource<ISolidColorBrush>(text, hc).Color, Resource<ISolidColorBrush>(surface, hc).Color);
                Assert.True(ratio >= 7, $"{text} on {surface}: {ratio:0.00}:1");
            }
    }

    [AvaloniaTheory]
    [InlineData("BgWindow")]
    [InlineData("BgCard")]
    [InlineData("BgCardAlt")]
    [InlineData("BgInset")]
    [InlineData("TextPrimary")]
    [InlineData("TextHeading")]
    [InlineData("TextSecondary")]
    [InlineData("TextMuted")]
    [InlineData("TextFaint")]
    [InlineData("TextFaintest")]
    [InlineData("Accent")]
    [InlineData("Success")]
    [InlineData("Warning")]
    [InlineData("WarningText")]
    [InlineData("DangerBg")]
    [InlineData("DangerText")]
    [InlineData("DangerAccent")]
    [InlineData("InfoBg")]
    [InlineData("InfoText")]
    [InlineData("InfoAccent")]
    [InlineData("WarningBg")]
    [InlineData("AccentTint")]
    [InlineData("ControlHover")]
    [InlineData("ControlTrack")]
    [InlineData("AccentFill")]
    [InlineData("AccentHover")]
    [InlineData("AccentPressed")]
    [InlineData("OnAccent")]
    [InlineData("DangerFill")]
    [InlineData("DangerHover")]
    [InlineData("DangerPressed")]
    [InlineData("OnDanger")]
    [InlineData("IntakeBrush")]
    [InlineData("ExhaustBrush")]
    [InlineData("InternalBrush")]
    [InlineData("CardOutline")]
    [InlineData("TempCool")]
    [InlineData("TempWarm")]
    [InlineData("TempHot")]
    [InlineData("TempNone")]
    public void Brush_token_resolves_in_every_variant(string key)
    {
        foreach (ThemeVariant variant in Variants)
        {
            bool found = Application.Current!.TryGetResource(key, variant, out object? value);
            Assert.True(found, $"Brush-Token '{key}' fehlt in {variant}.");
            Assert.IsAssignableFrom<IBrush>(value);
        }
    }

    private static BoxShadows Shadow(string key, ThemeVariant variant)
    {
        Assert.True(Application.Current!.TryGetResource(key, variant, out object? value), $"{key} missing in {variant}.");
        return Assert.IsType<BoxShadows>(value);
    }

    /// <summary>
    /// Light and dark lift with one shadow each; terminal, high contrast and blueprint draw frames, the small lift is none;
    /// brutal lifts both with a hard offset; cockpit frames the floating bar and lifts it.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("ShadowLg", 1, 1, 2)]
    [InlineData("ShadowSm", 0, 1, 0)]
    public void Shadow_token_resolves_in_every_variant(string key, int framedCount, int brutalCount, int cockpitCount)
    {
        foreach (ThemeVariant variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            Assert.Equal(1, Shadow(key, variant).Count);
        foreach (ThemeVariant variant in new[] { ThemeVariantMap.Terminal, ThemeVariantMap.HighContrast, ThemeVariantMap.Blueprint })
            Assert.Equal(framedCount, Shadow(key, variant).Count);
        Assert.Equal(brutalCount, Shadow(key, ThemeVariantMap.Brutal).Count);
        Assert.Equal(cockpitCount, Shadow(key, ThemeVariantMap.Cockpit).Count);
    }

    /// <summary>Brutal's shadows are hard: an offset, no blur - black under cards, cream under buttons.</summary>
    [AvaloniaFact]
    public void Brutal_shadows_are_hard_offsets()
    {
        ThemeVariant brutal = ThemeVariantMap.Brutal;
        foreach (string key in new[] { "ShadowLg", "ShadowSm", "CardShadow", "ButtonShadow", "ButtonShadowPressed" })
        {
            BoxShadow shadow = Shadow(key, brutal)[0];
            Assert.Equal(0, shadow.Blur);
            Assert.True(shadow.OffsetX > 0 && shadow.OffsetX == shadow.OffsetY, $"{key}: {shadow}");
        }
        Assert.Equal(Colors.Black, Shadow("CardShadow", brutal)[0].Color);
        Assert.Equal(Resource<ISolidColorBrush>("CardOutline", brutal).Color, Shadow("ButtonShadow", brutal)[0].Color);
        Assert.True(Shadow("ButtonShadowPressed", brutal)[0].OffsetX < Shadow("ButtonShadow", brutal)[0].OffsetX);
    }

    /// <summary>
    /// Blueprint, brutal and cockpit: text and the coloured lines (accent, temperatures, airflow) reach 4.5:1 on every
    /// surface - all but the faintest text - and so do the inks on filled buttons and the texts of the banners. Frames and
    /// dividers are decoration, like the dark theme's.
    /// </summary>
    [AvaloniaFact]
    public void New_themes_text_and_lines_reach_four_and_a_half_to_one()
    {
        string[] texts = ["TextPrimary", "TextHeading", "TextSecondary", "TextMuted", "TextFaint", "Accent", "Success", "Warning", "WarningText",
            "DangerAccent", "InfoAccent", "TempCool", "TempWarm", "TempHot", "TempNone", "IntakeBrush", "ExhaustBrush"];
        (string Ink, string Surface)[] pairs =
        [
            ("OnAccent", "AccentFill"), ("OnAccent", "AccentHover"), ("OnAccent", "AccentPressed"),
            ("OnDanger", "DangerFill"), ("OnDanger", "DangerHover"), ("OnDanger", "DangerPressed"),
            ("DangerText", "DangerBg"), ("InfoText", "InfoBg"), ("WarningText", "WarningBg"),
        ];
        foreach (ThemeVariant variant in NewVariants)
        {
            Color Of(string key) => Resource<ISolidColorBrush>(key, variant).Color;
            foreach (string text in texts)
                foreach (string surface in new[] { "BgWindow", "BgCard", "BgCardAlt" })
                {
                    double ratio = ColorContrast.Ratio(Of(text), Of(surface));
                    Assert.True(ratio >= 4.5, $"{variant}: {text} on {surface}: {ratio:0.00}:1");
                }
            foreach ((string ink, string surface) in pairs)
            {
                double ratio = ColorContrast.Ratio(Of(ink), Of(surface));
                Assert.True(ratio >= 4.5, $"{variant}: {ink} on {surface}: {ratio:0.00}:1");
            }
        }
    }

    /// <summary>Brutal fills its buttons in signal yellow but draws lines in its violet-blue accent.</summary>
    [AvaloniaFact]
    public void Brutal_fills_in_yellow_and_draws_in_violet_blue()
    {
        Assert.Equal(Color.Parse("#FFD60A"), Resource<ISolidColorBrush>("AccentFill", ThemeVariantMap.Brutal).Color);
        Assert.Equal(Color.Parse("#9494FF"), Resource<ISolidColorBrush>("Accent", ThemeVariantMap.Brutal).Color);
    }

    /// <summary>The dressing that only some themes have resolves where their window styles use it.</summary>
    [AvaloniaFact]
    public void Theme_only_dressing_resolves_in_its_theme()
    {
        foreach (ThemeVariant variant in new[] { ThemeVariantMap.Blueprint, ThemeVariantMap.Cockpit })
        {
            Resource<IBrush>("WindowBackdrop", variant);
            Resource<IBrush>("CardSurface", variant);
        }
        Assert.IsType<DrawingBrush>(Resource<IBrush>("CardSurface", ThemeVariantMap.Blueprint));
        Assert.IsAssignableFrom<IRadialGradientBrush>(Resource<IBrush>("WindowBackdrop", ThemeVariantMap.Cockpit));
        foreach (string key in new[] { "CardShadow", "ButtonShadow", "ButtonShadowPressed" })
            Shadow(key, ThemeVariantMap.Brutal);
        Color glow = Shadow("AccentGlow", ThemeVariantMap.Cockpit)[0].Color;
        Assert.Equal(Resource<Color>("AccentColor", ThemeVariantMap.Cockpit), Color.FromRgb(glow.R, glow.G, glow.B));
    }

    /// <summary>
    /// The floating-surface shadow must really differ per theme: tuned for the dark window, it would smudge the
    /// light one.
    /// </summary>
    [AvaloniaFact]
    public void Floating_shadow_differs_per_variant() =>
        Assert.NotEqual(Shadow("ShadowLg", ThemeVariant.Light), Shadow("ShadowLg", ThemeVariant.Dark));

    [AvaloniaTheory]
    [InlineData("GridColor")]
    [InlineData("AxisColor")]
    [InlineData("HandleColor")]
    [InlineData("AccentColor")]
    [InlineData("AccentShadeColor")]
    [InlineData("ClampColor")]
    [InlineData("LiveColor")]
    public void Color_token_resolves_in_every_variant(string key)
    {
        foreach (ThemeVariant variant in Variants)
        {
            bool found = Application.Current!.TryGetResource(key, variant, out object? value);
            Assert.True(found, $"Color-Token '{key}' fehlt in {variant}.");
            Assert.IsType<Color>(value);
        }
    }
}
