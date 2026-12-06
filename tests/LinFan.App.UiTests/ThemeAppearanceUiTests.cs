// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LinFan.App.Controllers;
using LinFan.App.Controls;
using LinFan.App.Services;
using LinFan.App.Views;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;

namespace LinFan.App.UiTests;

/// <summary>
/// The themes of our own (terminal, high contrast, blueprint, brutal, cockpit), and a chosen accent colour, on the real
/// app: the tokens and FluentTheme's own accent follow per theme, every window carries the class of the theme it shows,
/// and what goes beyond colour (square or cut corners, frames, shadows, corner marks, faces, the focus ring) reaches the
/// rendered controls.
/// </summary>
public class ThemeAppearanceUiTests : IDisposable
{
    private static readonly ThemeChoice[] Themes =
    [
        ThemeChoice.Light, ThemeChoice.Dark, ThemeChoice.Terminal, ThemeChoice.HighContrast,
        ThemeChoice.Blueprint, ThemeChoice.Brutal, ThemeChoice.Cockpit,
    ];

    private readonly List<(SettingsController Settings, string Path)> _made = [];

    private static App TheApp => (App)Application.Current!;

    // The shared headless app keeps the last applied settings; the next test applies its own, so they can go here.
    public void Dispose()
    {
        foreach ((SettingsController settings, string path) in _made)
        {
            settings.Dispose();
            File.Delete(path);
        }
        GC.SuppressFinalize(this);
    }

    private SettingsController NewSettings()
    {
        string path = Path.Combine(Path.GetTempPath(), $"linfan-appearance-{Guid.NewGuid():N}.json");
        var settings = new SettingsController(new UiSettingsStore(path));
        _made.Add((settings, path));
        return settings;
    }

    private void Apply(ThemeChoice theme, AccentChoice accent = AccentChoice.Standard, string? custom = null)
    {
        SettingsController settings = NewSettings();
        settings.Theme = theme;
        settings.AccentCustom = custom;
        settings.Accent = accent;
        TheApp.ApplyAppearance(settings);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Back to how the test app starts (App.axaml): dark, the themes' own accent - the app is shared by all tests.</summary>
    private void Restore() => Apply(ThemeChoice.Dark);

    private static T Resource<T>(string key, ThemeVariant variant)
    {
        Assert.True(Application.Current!.TryGetResource(key, variant, out object? value), $"{key} missing in {variant}.");
        return Assert.IsAssignableFrom<T>(value);
    }

    private static Color Brush(string key, ThemeVariant variant) => Resource<ISolidColorBrush>(key, variant).Color;

    /// <summary>
    /// A check, radio dot or switch knob stands out from the accent it sits on (3:1, graphics) in every theme, with the
    /// theme's own accent and with each preset.
    /// </summary>
    [AvaloniaFact]
    public void Checks_and_knobs_stand_out_on_the_accent()
    {
        try
        {
            foreach (AccentChoice accent in AccentPalette.Presets.Prepend(AccentChoice.Standard))
            {
                Apply(ThemeChoice.Light, accent);
                foreach (ThemeChoice theme in Themes)
                {
                    ThemeVariant variant = ThemeVariantMap.ToVariant(theme);
                    foreach ((string glyph, string fill) in new[]
                    {
                        ("CheckBoxCheckGlyphForegroundChecked", "CheckBoxCheckBackgroundFillChecked"),
                        ("ToggleSwitchKnobFillOn", "ToggleSwitchFillOn"),
                    })
                    {
                        double ratio = ColorContrast.Ratio(Brush(glyph, variant), Brush(fill, variant));
                        Assert.True(ratio >= 3, $"{glyph} on {fill}, {theme}/{accent}: {ratio:0.00}:1");
                    }
                }
                // Brutal draws the switched-on track in its button fill instead (Layout.axaml).
                double knob = ColorContrast.Ratio(Brush("ToggleSwitchKnobFillOn", ThemeVariantMap.Brutal), Brush("AccentFill", ThemeVariantMap.Brutal));
                Assert.True(knob >= 3, $"Brutal knob on its fill, {accent}: {knob:0.00}:1");
            }
        }
        finally
        {
            Restore();
        }
    }

    /// <summary>A temperature takes its level's colour in the theme on screen - and follows a switch of either.</summary>
    [AvaloniaFact]
    public void A_temperature_colour_follows_its_level_and_the_theme()
    {
        try
        {
            var text = new TextBlock { Text = "85 °C" };
            var line = new Sparkline();
            var window = new Window { Content = new StackPanel { Children = { text, line } } };
            window.Show();
            Apply(ThemeChoice.Dark);
            TemperatureColor.SetValue(text, 85);
            TemperatureColor.SetValue(line, 85);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Brush("TempHot", ThemeVariant.Dark), Assert.IsAssignableFrom<ISolidColorBrush>(text.Foreground).Color);
            Assert.Equal(Brush("TempHot", ThemeVariant.Dark), Assert.IsAssignableFrom<ISolidColorBrush>(line.Stroke).Color);

            Apply(ThemeChoice.HighContrast);
            ThemeVariant hc = ThemeVariantMap.HighContrast;
            Assert.NotEqual(Brush("TempHot", ThemeVariant.Dark), Brush("TempHot", hc));
            Assert.Equal(Brush("TempHot", hc), Assert.IsAssignableFrom<ISolidColorBrush>(text.Foreground).Color);

            TemperatureColor.SetValue(text, double.NaN);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Brush("TempNone", hc), Assert.IsAssignableFrom<ISolidColorBrush>(text.Foreground).Color);
            window.Close();
        }
        finally
        {
            Restore();
        }
    }

    /// <summary>High contrast frames a hovered button in the accent - the chosen one, not its own cyan.</summary>
    [AvaloniaFact]
    public void High_contrast_frames_a_hovered_button_in_the_chosen_accent()
    {
        try
        {
            Apply(ThemeChoice.HighContrast, AccentChoice.Violet);
            ThemeVariant variant = ThemeVariantMap.ToVariant(ThemeChoice.HighContrast);
            var button = new Button { Content = "x" };
            var window = new Window { Content = button };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.True(button.TryFindResource("ButtonBorderBrushPointerOver", variant, out object? frame));
            Assert.Equal(AccentPalette.Derive(ThemeChoice.HighContrast, AccentChoice.Violet)!.Accent,
                Assert.IsAssignableFrom<ISolidColorBrush>(frame).Color);
            window.Close();
        }
        finally
        {
            Restore();
        }
    }

    [AvaloniaFact]
    public void A_chosen_accent_reaches_every_theme_and_fluents_controls()
    {
        try
        {
            Apply(ThemeChoice.Light, AccentChoice.Pink);

            foreach (ThemeChoice theme in Themes)
            {
                ThemeVariant variant = ThemeVariantMap.ToVariant(theme);
                AccentTokens expected = AccentPalette.Derive(theme, AccentChoice.Pink)!;
                Assert.Equal(expected.Accent, Brush("Accent", variant));
                Assert.Equal(expected.Fill, Brush("AccentFill", variant));
                // Terminal and blueprint tint their ink along with the rest of the ladder (same luminance).
                Color ink = ThemeTint.Tints(theme) && ThemeTint.Ladder(theme).Contains("OnAccent")
                    ? ThemeTint.Map(theme, expected.Accent)!(UiTestHelpers.OwnColour("OnAccent", variant))
                    : expected.OnAccent;
                Assert.Equal(ink, Brush("OnAccent", variant));
                Assert.Equal(expected.Accent, Resource<Color>("AccentColor", variant));
                Assert.Equal(expected.Shade, Resource<Color>("AccentShadeColor", variant));
            }

            // FluentTheme's own controls: its light and dark palette carry the accent as those themes show it.
            Color light = AccentPalette.Derive(ThemeChoice.Light, AccentChoice.Pink)!.Accent;
            Assert.Equal(light, Resource<Color>("SystemAccentColor", ThemeVariant.Light));
            Assert.Equal(light, Brush("CheckBoxCheckBackgroundFillChecked", ThemeVariant.Light));
            Assert.Equal(AccentPalette.Derive(ThemeChoice.Dark, AccentChoice.Pink)!.Accent,
                Brush("ToggleSwitchFillOn", ThemeVariant.Dark));

            // Back to the themes' own accent: nothing overrides the theme dictionaries any more - the tinted ones included.
            Apply(ThemeChoice.Light);
            foreach (ThemeChoice theme in Themes)
                Assert.Equal(AccentPalette.StandardAccent(theme), Brush("Accent", ThemeVariantMap.ToVariant(theme)));
            foreach (ThemeChoice theme in new[] { ThemeChoice.Terminal, ThemeChoice.Cockpit, ThemeChoice.Blueprint })
                foreach (string key in new[] { "BgWindow", "TextPrimary", "CardOutline", "ButtonBorderBrush" })
                    Assert.Equal(UiTestHelpers.OwnColour(key, ThemeVariantMap.ToVariant(theme)), Brush(key, ThemeVariantMap.ToVariant(theme)));
            Assert.Equal(AccentPalette.StandardAccent(ThemeChoice.Light), Brush("CheckBoxCheckBackgroundFillChecked", ThemeVariant.Light));
        }
        finally
        {
            Restore();
        }
    }

    [AvaloniaFact]
    public void An_invalid_own_colour_shows_the_themes_own_accent()
    {
        try
        {
            Apply(ThemeChoice.Dark, AccentChoice.Custom, custom: null);
            Assert.Equal(AccentPalette.StandardAccent(ThemeChoice.Dark), Brush("Accent", ThemeVariant.Dark));
        }
        finally
        {
            Restore();
        }
    }

    /// <summary>
    /// Fluent resolves its accent under the dark key for variants of our own, so while terminal or high contrast is on,
    /// the dark palette carries their accent - their own one included.
    /// </summary>
    [AvaloniaFact]
    public void Terminal_and_high_contrast_put_their_accent_into_fluents_dark_palette()
    {
        try
        {
            Apply(ThemeChoice.Terminal);
            Assert.Same(ThemeVariantMap.Terminal, TheApp.RequestedThemeVariant);
            Assert.Equal(Color.Parse("#39FF6A"), Brush("CheckBoxCheckBackgroundFillChecked", ThemeVariantMap.Terminal));
            Assert.Equal(Color.Parse("#050805"), Brush("CheckBoxCheckGlyphForegroundChecked", ThemeVariantMap.Terminal));

            Apply(ThemeChoice.HighContrast, AccentChoice.Violet);
            Assert.Equal(AccentPalette.Derive(ThemeChoice.HighContrast, AccentChoice.Violet)!.Accent,
                Brush("ToggleSwitchFillOn", ThemeVariantMap.HighContrast));

            Apply(ThemeChoice.Cockpit);
            Assert.Equal(Color.Parse("#5CC8FF"), Brush("CheckBoxCheckBackgroundFillChecked", ThemeVariantMap.Cockpit));
            Apply(ThemeChoice.Brutal);
            Assert.Equal(Color.Parse("#9494FF"), Brush("CheckBoxCheckBackgroundFillChecked", ThemeVariantMap.Brutal));

            Apply(ThemeChoice.Dark);
            Assert.Equal(AccentPalette.StandardAccent(ThemeChoice.Dark), Brush("ToggleSwitchFillOn", ThemeVariant.Dark));
        }
        finally
        {
            Restore();
        }
    }

    /// <summary>
    /// A chosen accent leaves warning, error, success, temperature and airflow colours each theme's own - also in the
    /// themes it tints all over (terminal, cockpit, blueprint) and in brutal, which keeps even its neutral airflow grey.
    /// </summary>
    [AvaloniaFact]
    public void A_chosen_accent_leaves_status_and_airflow_colours_alone()
    {
        try
        {
            string[] brushes =
            [
                "Warning", "WarningText", "WarningBg", "DangerBg", "DangerText", "DangerAccent", "DangerFill", "DangerHover", "DangerPressed",
                "Success", "TempCool", "TempWarm", "TempHot", "IntakeBrush", "ExhaustBrush",
            ];
            string[] colours = ["IntakeColor", "ExhaustColor", "LiveColor"];
            ThemeVariant[] variants = [ThemeVariantMap.Terminal, ThemeVariantMap.Blueprint, ThemeVariantMap.Brutal, ThemeVariantMap.Cockpit];
            Apply(ThemeChoice.Dark);
            Dictionary<(ThemeVariant, string), Color> own = variants.SelectMany(v => brushes.Select(b => (v, b))).ToDictionary(k => k, k => Brush(k.b, k.v));
            Dictionary<(ThemeVariant, string), Color> ownColours = variants.SelectMany(v => colours.Select(c => (v, c)))
                .ToDictionary(k => k, k => Resource<Color>(k.c, k.v));
            Color brutalInternal = Brush("InternalBrush", ThemeVariantMap.Brutal);

            foreach (AccentChoice accent in new[] { AccentChoice.Orange, AccentChoice.Gray })
            {
                Apply(ThemeChoice.Cockpit, accent);
                foreach (((ThemeVariant variant, string key), Color color) in own)
                    Assert.True(color == Brush(key, variant), $"{variant} {key} changed with {accent}");
                foreach (((ThemeVariant variant, string key), Color color) in ownColours)
                    Assert.True(color == Resource<Color>(key, variant), $"{variant} {key} changed with {accent}");
                Assert.Equal(brutalInternal, Brush("InternalBrush", ThemeVariantMap.Brutal));
            }
            Assert.NotEqual(Color.Parse("#5CC8FF"), Brush("Accent", ThemeVariantMap.Cockpit));
        }
        finally
        {
            Restore();
        }
    }

    /// <summary>
    /// Terminal, cockpit and blueprint take the accent all over - surfaces, text, frames, the curve grid - and every text
    /// keeps its contrast on every surface (within rounding); what read at the theme's minimum still does, the accent on
    /// the tinted surfaces and the ink on the filled buttons too. Brutal keeps its charcoal.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(AccentChoice.Indigo, null)]
    [InlineData(AccentChoice.Violet, null)]
    [InlineData(AccentChoice.Pink, null)]
    [InlineData(AccentChoice.Orange, null)]
    [InlineData(AccentChoice.Emerald, null)]
    [InlineData(AccentChoice.Gray, null)]
    [InlineData(AccentChoice.Custom, "#808080")]
    [InlineData(AccentChoice.Custom, "#FF0000")]
    [InlineData(AccentChoice.Custom, "#0000FF")]
    [InlineData(AccentChoice.Custom, "#FFFF00")]
    [InlineData(AccentChoice.Custom, "#120A1E")]
    [InlineData(AccentChoice.Custom, "#F4FBF6")]
    public void A_chosen_accent_tints_terminal_cockpit_and_blueprint_and_keeps_every_contrast(AccentChoice accent, string? custom)
    {
        string[] texts = ["TextPrimary", "TextHeading", "TextSecondary", "TextMuted", "TextFaint", "TextFaintest", "TempNone", "InfoAccent",
            "Success", "Warning", "WarningText", "DangerAccent", "TempCool", "TempWarm", "TempHot", "IntakeBrush", "ExhaustBrush"];
        string[] surfaces = ["BgWindow", "BgCard", "BgCardAlt", "BgInset"];
        (string Ink, string Surface)[] pairs =
        [
            .. texts.SelectMany(t => surfaces.Select(s => (t, s))),
            ("InfoText", "InfoBg"), ("DangerText", "DangerBg"), ("WarningText", "WarningBg"),
            ("OnDanger", "DangerFill"), ("OnDanger", "DangerHover"), ("OnDanger", "DangerPressed"),
            ("TextControlForeground", "TextControlBackground"), ("ToolTipForeground", "ToolTipBackground"),
        ];
        ThemeChoice[] tinted = [ThemeChoice.Terminal, ThemeChoice.Cockpit, ThemeChoice.Blueprint];
        try
        {
            Apply(ThemeChoice.Dark);
            Dictionary<(ThemeChoice, string, string), double> before = tinted
                .SelectMany(t => pairs.Select(p => (t, p.Ink, p.Surface)))
                .ToDictionary(k => k, k => Ratio(k.Item1, k.Item2, k.Item3));
            Color brutalCard = Brush("BgCard", ThemeVariantMap.Brutal);

            Apply(ThemeChoice.Dark, accent, custom);
            foreach (ThemeChoice theme in tinted)
            {
                ThemeVariant variant = ThemeVariantMap.ToVariant(theme);
                double min = AccentPalette.MinContrast(theme);
                Assert.NotEqual(UiTestHelpers.OwnColour("BgWindow", variant), Brush("BgWindow", variant));
                Assert.Equal(ThemeTint.Map(theme, Brush("Accent", variant))!(UiTestHelpers.OwnColour("GridColor", variant)), Resource<Color>("GridColor", variant));

                foreach ((string ink, string surface) in pairs)
                {
                    double was = before[(theme, ink, surface)], now = Ratio(theme, ink, surface);
                    Assert.True(Math.Abs(now - was) <= was * 0.02, $"{theme}/{accent}{custom}: {ink} on {surface} {was:0.00} → {now:0.00}");
                    if (was >= min)
                        Assert.True(now >= min, $"{theme}/{accent}{custom}: {ink} on {surface} {now:0.00} < {min}");
                }
                foreach (string surface in surfaces.Take(3))
                    Assert.True(Ratio(theme, "Accent", surface) >= min, $"{theme}/{accent}{custom}: Accent on {surface}");
                foreach (string fill in new[] { "AccentFill", "AccentHover", "AccentPressed" })
                    Assert.True(Ratio(theme, "OnAccent", fill) >= min, $"{theme}/{accent}{custom}: OnAccent on {fill}");
            }
            Assert.Equal(brutalCard, Brush("BgCard", ThemeVariantMap.Brutal));
        }
        finally
        {
            Restore();
        }
    }

    private static double Ratio(ThemeChoice theme, string ink, string surface)
    {
        ThemeVariant variant = ThemeVariantMap.ToVariant(theme);
        return ColorContrast.Ratio(Brush(ink, variant), Brush(surface, variant));
    }

    /// <summary>
    /// What the window styles dress a tinted theme with - the blueprint grid and corner marks, the cockpit sheen and its
    /// lit cards, the frames of floating bars - follows the accent as new brushes (a drawing brush is captured when a
    /// control renders), from the theme's own each time: a second accent does not tint the first one's tint.
    /// </summary>
    [AvaloniaFact]
    public void The_dressing_of_a_tinted_theme_follows_the_accent()
    {
        try
        {
            Apply(ThemeChoice.Blueprint);
            object ownGrid = Resource<IBrush>("WindowBackdrop", ThemeVariantMap.Blueprint);
            object ownSheen = Resource<IBrush>("WindowBackdrop", ThemeVariantMap.Cockpit);

            Apply(ThemeChoice.Blueprint, AccentChoice.Orange);
            var marks = Assert.IsType<DrawingBrush>(Resource<IBrush>("CardSurface", ThemeVariantMap.Blueprint));
            Assert.NotSame(ownGrid, Resource<IBrush>("WindowBackdrop", ThemeVariantMap.Blueprint));
            Color[] orangeMarks = DrawingColours(marks);
            Assert.Equal(Brush("BgCard", ThemeVariantMap.Blueprint), orangeMarks[0]); // the card under the marks is the tinted card
            Color frame = Resource<BoxShadows>("ShadowLg", ThemeVariantMap.Blueprint)[0].Color;
            Assert.Equal(Brush("TextFaint", ThemeVariantMap.Blueprint), frame);

            var sheen = Assert.IsAssignableFrom<IRadialGradientBrush>(Resource<IBrush>("WindowBackdrop", ThemeVariantMap.Cockpit));
            Assert.NotSame(ownSheen, sheen);
            Assert.Equal(0, sheen.GradientStops[1].Color.A); // fades out in its own hue
            var lit = Assert.IsAssignableFrom<ILinearGradientBrush>(Resource<IBrush>("CardSurface", ThemeVariantMap.Cockpit));
            Assert.Equal(Brush("BgCard", ThemeVariantMap.Cockpit), lit.GradientStops[1].Color);
            Assert.Equal(Brush("ToolTipBorderBrush", ThemeVariantMap.Cockpit), Resource<BoxShadows>("ShadowLg", ThemeVariantMap.Cockpit)[0].Color);
            Assert.Equal(Brush("ToolTipBorderBrush", ThemeVariantMap.Terminal), Resource<BoxShadows>("ShadowLg", ThemeVariantMap.Terminal)[0].Color);

            Apply(ThemeChoice.Blueprint, AccentChoice.Violet);
            Apply(ThemeChoice.Blueprint, AccentChoice.Orange);
            Assert.Equal(orangeMarks, DrawingColours(Assert.IsType<DrawingBrush>(Resource<IBrush>("CardSurface", ThemeVariantMap.Blueprint))));

            Apply(ThemeChoice.Blueprint);
            Assert.Same(ownGrid, Resource<IBrush>("WindowBackdrop", ThemeVariantMap.Blueprint));
        }
        finally
        {
            Restore();
        }
    }

    private static Color[] DrawingColours(DrawingBrush brush) =>
        ((DrawingGroup)brush.Drawing!).Children.OfType<GeometryDrawing>().Select(d => ((ISolidColorBrush)d.Brush!).Color).ToArray();

    [AvaloniaFact]
    public void The_settings_learn_which_theme_is_on_screen()
    {
        try
        {
            SettingsController settings = NewSettings();
            settings.Theme = ThemeChoice.System;
            TheApp.ApplyAppearance(settings);
            Assert.Equal(ThemeVariantMap.Concrete(TheApp.ActualThemeVariant), settings.ActiveTheme);

            // A later switch of the variant (the OS turning light) reaches the settings too.
            TheApp.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(ThemeChoice.Light, settings.ActiveTheme);
        }
        finally
        {
            Restore();
        }
    }

    [AvaloniaFact]
    public void Every_window_carries_the_class_of_the_theme_it_shows()
    {
        WindowThemeClasses.AttachAll();
        var ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(UiTestHelpers.SampleSnapshot()), settings: NewSettings());
        var main = new MainWindow(ctrl);
        main.Show();
        UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady);
        var onboarding = new OnboardingWindow
        {
            DataContext = new OnboardingController(_ => Task.CompletedTask, () => Task.CompletedTask, _ => Task.FromResult(true), () => { }),
        };
        var confirm = new ConfirmDialog("Titel", "Meldung", "OK");
        var unsaved = new UnsavedChangesDialog("Titel", "Meldung", "Verwerfen", "Speichern", null);
        var location = new FanLocationDialog(ctrl.Editor.CreateLocationPick(ctrl.Editor.Fans[0]));
        Window[] windows = [main, onboarding, confirm, unsaved, location];
        foreach (Window w in windows.Skip(1))
            w.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            string[] all = [WindowThemeClasses.Terminal, WindowThemeClasses.HighContrast, WindowThemeClasses.Blueprint, WindowThemeClasses.Brutal, WindowThemeClasses.Cockpit];

            void AssertClasses(ThemeVariant variant, string? expected)
            {
                TheApp.RequestedThemeVariant = variant;
                Dispatcher.UIThread.RunJobs();
                foreach (Window w in windows)
                    foreach (string name in all)
                        Assert.Equal(name == expected, w.Classes.Contains(name));
            }

            AssertClasses(ThemeVariantMap.Terminal, WindowThemeClasses.Terminal);
            AssertClasses(ThemeVariantMap.HighContrast, WindowThemeClasses.HighContrast);
            AssertClasses(ThemeVariantMap.Blueprint, WindowThemeClasses.Blueprint);
            AssertClasses(ThemeVariantMap.Brutal, WindowThemeClasses.Brutal);
            AssertClasses(ThemeVariantMap.Cockpit, WindowThemeClasses.Cockpit);
            AssertClasses(ThemeVariant.Dark, null);
        }
        finally
        {
            foreach (Window w in windows.Skip(1))
                w.Close();
            ctrl.Dispose();
            Restore();
            // The main window stays open on purpose: closing it would write its geometry.
        }
    }

    [AvaloniaFact]
    public void Terminal_cards_are_square_framed_and_monospace()
    {
        WindowThemeClasses.AttachAll();
        var ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(UiTestHelpers.SampleSnapshot()), settings: NewSettings());
        var window = new MainWindow(ctrl);
        window.Show();
        UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady);
        try
        {
            window.Find<TabControl>().Single().SelectedIndex = 1; // the curve editor sits on a card
            Dispatcher.UIThread.RunJobs();
            Border Card() => window.Find<Border>().First(b => b.Classes.Contains("card") && b.IsEffectivelyVisible);

            TheApp.RequestedThemeVariant = ThemeVariantMap.Terminal;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new CornerRadius(0), Card().CornerRadius);
            Assert.Equal(new Thickness(1), Card().BorderThickness);
            Assert.Equal(Brush("CardOutline", ThemeVariantMap.Terminal), Assert.IsAssignableFrom<ISolidColorBrush>(Card().BorderBrush).Color);
            Assert.Same(Resource<FontFamily>("MonoFontFamily", ThemeVariant.Dark), window.FontFamily);

            TheApp.RequestedThemeVariant = ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new CornerRadius(12), Card().CornerRadius);
            Assert.Equal(default, Card().BorderThickness);
            Assert.NotSame(Resource<FontFamily>("MonoFontFamily", ThemeVariant.Dark), window.FontFamily);
        }
        finally
        {
            ctrl.Dispose();
            Restore();
        }
    }

    /// <summary>High contrast: keyboard focus is a 3 px ring in the warning yellow instead of Fluent's own.</summary>
    [AvaloniaFact]
    public void High_contrast_focus_is_a_wide_ring()
    {
        WindowThemeClasses.AttachAll();
        var button = new Button { Content = "OK" };
        var window = new Window { Content = button };
        window.Show();
        try
        {
            TheApp.RequestedThemeVariant = ThemeVariantMap.HighContrast;
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(button.FocusAdorner);
            var ring = Assert.IsType<Border>(button.FocusAdorner!.Build());
            Assert.Equal(new Thickness(3), ring.BorderThickness);

            TheApp.RequestedThemeVariant = ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            Assert.Null(button.FocusAdorner); // Fluent's own again
        }
        finally
        {
            window.Close();
            Restore();
        }
    }

    /// <summary>
    /// Picking a dot in the real list box sets the accent and keeps the list - replacing it while the list box changes
    /// its own selection made the selection fall back to the first dot ("Standard").
    /// </summary>
    [AvaloniaFact]
    public void Picking_an_accent_dot_keeps_the_choice_and_the_list()
    {
        SettingsController settings = NewSettings();
        var ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(UiTestHelpers.SampleSnapshot()), settings: settings);
        var window = new MainWindow(ctrl);
        window.Show();
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady);
            window.Find<TabControl>().Single().SelectedIndex = 2;
            settings.OpenSection(SettingsSection.Appearance);
            Dispatcher.UIThread.RunJobs();
            ListBox dots = window.Find<ListBox>().Single(l => l.Name == "AccentSwatches");
            Assert.True(dots.IsEffectivelyVisible);
            Assert.Equal(8, dots.ItemCount);

            dots.SelectedIndex = 3;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(AccentChoice.Pink, settings.Accent);

            settings.ActiveTheme = ThemeChoice.Light; // the dots recolour …
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(8, dots.ItemCount);           // … in place
            Assert.Same(settings.SelectedAccentSwatch, dots.SelectedItem);
            Assert.Equal(AccentChoice.Pink, settings.Accent);

            Ellipse wheel = window.Find<Ellipse>().Single(e => e.Classes.Contains("swatchWheel") && e.Classes.Contains("custom"));
            Assert.True(wheel.IsVisible);              // the own colour shows a wheel until it is chosen …

            dots.SelectedIndex = 7;                    // the own colour shows its row
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.Find<Border>().Single(b => b.Classes.Contains("accentCustom")).IsEffectivelyVisible);
            Assert.NotNull(settings.AccentCustom);
            Assert.False(wheel.IsVisible);             // … then its dot is the colour itself
            Assert.DoesNotContain(window.Find<Ellipse>(), e => e.Classes.Contains("swatchWheel") && e.IsVisible);
        }
        finally
        {
            ctrl.Dispose();
        }
    }

    /// <summary>
    /// Each theme tile draws its preview with the tokens of its own variant - also the tile of the theme on screen
    /// (a scope bound to the variant it already inherits kept its resources unresolved) - and "System" shows light and
    /// dark side by side.
    /// </summary>
    [AvaloniaFact]
    public void Every_theme_tile_previews_its_own_variant()
    {
        SettingsController settings = NewSettings();
        var ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(UiTestHelpers.SampleSnapshot()), settings: settings);
        var window = new MainWindow(ctrl);
        window.Show();
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady);
            window.Find<TabControl>().Single().SelectedIndex = 2;
            settings.OpenSection(SettingsSection.Appearance);
            Dispatcher.UIThread.RunJobs();
            ListBox grid = window.Find<ListBox>().Single(l => l.Name == "ThemeGrid");
            Assert.Equal(8, grid.ItemCount);
            foreach (ListBoxItem tile in grid.GetVisualDescendants().OfType<ListBoxItem>())
            {
                ThemeChoice value = ((ThemeOption)tile.DataContext!).Value;
                ThemeVariant[] expected = value == ThemeChoice.System
                    ? [ThemeVariant.Light, ThemeVariant.Dark]
                    : [ThemeVariantMap.ToVariant(value)];
                Assert.Equal(expected, tile.GetVisualDescendants().OfType<ThemeVariantScope>().Where(s => s.IsVisible).Select(s => s.RequestedThemeVariant));
            }

            foreach (ThemeVariant onScreen in new[] { ThemeVariant.Dark, ThemeVariant.Light, ThemeVariantMap.Terminal, ThemeVariantMap.Cockpit })
            {
                TheApp.RequestedThemeVariant = onScreen;
                Dispatcher.UIThread.RunJobs();
                ThemeVariantScope[] scopes = grid.GetVisualDescendants().OfType<ThemeVariantScope>().Where(s => s.IsVisible).ToArray();
                Assert.Equal(9, scopes.Length); // System shows two halves
                foreach (ThemeVariantScope scope in scopes)
                {
                    Panel pane = scope.GetVisualDescendants().OfType<Panel>().First();
                    Assert.Equal(Brush("BgWindow", scope.RequestedThemeVariant!),
                        Assert.IsAssignableFrom<ISolidColorBrush>(pane.Background).Color);
                }
            }
        }
        finally
        {
            ctrl.Dispose();
            Restore();
        }
    }

    /// <summary>
    /// A window opened with a theme and an accent already chosen keeps both (a theme grid whose tiles were replaced wrote
    /// its first tile, "System", back as the theme).
    /// </summary>
    [AvaloniaFact]
    public void A_window_opened_with_a_chosen_accent_keeps_the_theme()
    {
        SettingsController settings = NewSettings();
        settings.Theme = ThemeChoice.Terminal;
        settings.Accent = AccentChoice.Violet;
        var ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(UiTestHelpers.SampleSnapshot()), settings: settings);
        var window = new MainWindow(ctrl);
        window.Show();
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady);
            window.Find<TabControl>().Single().SelectedIndex = 2;
            settings.OpenSection(SettingsSection.Appearance);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(ThemeChoice.Terminal, settings.Theme);
            Assert.Equal(AccentChoice.Violet, settings.Accent);
            ListBox grid = window.Find<ListBox>().Single(l => l.Name == "ThemeGrid");
            Assert.Equal(ThemeChoice.Terminal, ((ThemeOption)grid.SelectedItem!).Value);
        }
        finally
        {
            ctrl.Dispose();
            Restore();
        }
    }

    /// <summary>
    /// Building the window writes neither the theme nor the accent back. The theme grid and the accent list - single
    /// selections that always have one - selected their first entry while they were initialised, before their bound
    /// selection, and wrote "System" and "Standard" over the saved choice for a moment: each persisted and re-themed the
    /// whole app.
    /// </summary>
    [AvaloniaFact]
    public void Building_the_window_writes_neither_theme_nor_accent_back()
    {
        SettingsController settings = NewSettings();
        settings.Theme = ThemeChoice.Terminal;
        settings.AccentCustom = "#E11D48";
        settings.Accent = AccentChoice.Custom;
        var written = new List<string?>();
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SettingsController.Theme) or nameof(SettingsController.Accent) or nameof(SettingsController.AccentCustom))
                written.Add(e.PropertyName);
        };
        var ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(UiTestHelpers.SampleSnapshot()), settings: settings);
        var window = new MainWindow(ctrl);
        window.Show();
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady);
            window.Find<TabControl>().Single().SelectedIndex = 2;
            settings.OpenSection(SettingsSection.Appearance);
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(written);
            ListBox grid = window.Find<ListBox>().Single(l => l.Name == "ThemeGrid");
            ListBox dots = window.Find<ListBox>().Single(l => l.Name == "AccentSwatches");
            Assert.Equal(ThemeChoice.Terminal, ((ThemeOption)grid.SelectedItem!).Value);
            Assert.Equal(AccentChoice.Custom, ((AccentSwatch)dots.SelectedItem!).Choice);
            // Both keep a selection whatever the user does.
            Assert.True(grid.SelectionMode.HasFlag(SelectionMode.AlwaysSelected));
            Assert.True(dots.SelectionMode.HasFlag(SelectionMode.AlwaysSelected));
        }
        finally
        {
            ctrl.Dispose();
            Restore();
        }
    }

    /// <summary>
    /// A new colour re-resolves the resources of every control once for the override and once per Fluent palette - not
    /// once per theme dictionary in the override, as taking it out and adding it would: a colour dragged through the
    /// picker asks for this many times a second.
    /// </summary>
    [AvaloniaFact]
    public void A_new_colour_is_announced_once_per_source()
    {
        var window = new Window();
        window.Show();
        try
        {
            Apply(ThemeChoice.Dark, AccentChoice.Custom, "#FF8800");
            int announced = 0;
            window.ResourcesChanged += (_, _) => announced++;

            Apply(ThemeChoice.Dark, AccentChoice.Custom, "#2288FF");

            Assert.Equal(3, announced); // the override, Fluent's light and its dark palette
        }
        finally
        {
            window.Close();
            Restore();
        }
    }

    /// <summary>
    /// A tint that cannot be built - a brush of a kind the recolouring does not know - leaves the app as it was: the
    /// accent on screen is only taken out once the new one stands.
    /// </summary>
    [AvaloniaFact]
    public void A_tint_that_cannot_be_built_leaves_the_appearance_as_it_was()
    {
        var odd = new ResourceDictionary();
        odd.ThemeDictionaries[ThemeVariantMap.Cockpit] = new ResourceDictionary { ["CardSurface"] = new ConicGradientBrush() };
        try
        {
            Apply(ThemeChoice.Terminal, AccentChoice.Violet);
            Color violet = Brush("BgWindow", ThemeVariantMap.Terminal);
            Assert.NotEqual(UiTestHelpers.OwnColour("BgWindow", ThemeVariantMap.Terminal), violet);
            // Behind the override, in front of the themes: what a tint reads.
            TheApp.Resources.MergedDictionaries.Insert(TheApp.Resources.MergedDictionaries.Count - 1, odd);

            Assert.Throws<NotSupportedException>(() => Apply(ThemeChoice.Light, AccentChoice.Orange));

            Assert.Equal(violet, Brush("BgWindow", ThemeVariantMap.Terminal));
            Assert.Same(ThemeVariantMap.Terminal, TheApp.RequestedThemeVariant);
        }
        finally
        {
            TheApp.Resources.MergedDictionaries.Remove(odd);
            Restore();
        }
    }

    /// <summary>
    /// With an accent chosen, the tiles of terminal, cockpit and blueprint already show them tinted before a switch, and
    /// their hints say so; the note under the accent appears once one of those themes is on screen.
    /// </summary>
    [AvaloniaFact]
    public void The_theme_tiles_preview_the_tint_before_switching()
    {
        SettingsController settings = NewSettings();
        var ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(UiTestHelpers.SampleSnapshot()), settings: settings);
        var window = new MainWindow(ctrl);
        window.Show();
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady);
            window.Find<TabControl>().Single().SelectedIndex = 2;
            settings.OpenSection(SettingsSection.Appearance);
            settings.Theme = ThemeChoice.Dark;
            settings.Accent = AccentChoice.Violet;
            TheApp.ApplyAppearance(settings);
            Dispatcher.UIThread.RunJobs();

            ListBox grid = window.Find<ListBox>().Single(l => l.Name == "ThemeGrid");
            Color PaneOf(ThemeVariant variant)
            {
                ThemeVariantScope scope = grid.GetVisualDescendants().OfType<ThemeVariantScope>()
                    .Single(s => s.IsVisible && s.RequestedThemeVariant == variant);
                return Assert.IsAssignableFrom<ISolidColorBrush>(scope.GetVisualDescendants().OfType<Panel>().First().Background).Color;
            }
            foreach (ThemeChoice theme in new[] { ThemeChoice.Terminal, ThemeChoice.Cockpit, ThemeChoice.Blueprint })
            {
                ThemeVariant variant = ThemeVariantMap.ToVariant(theme);
                Color expected = ThemeTint.Map(theme, AccentPalette.AccentOf(theme, AccentChoice.Violet))!(UiTestHelpers.OwnColour("BgWindow", variant));
                Assert.Equal(expected, PaneOf(variant));
            }
            Assert.Equal(Color.Parse("#23221F"), PaneOf(ThemeVariantMap.Brutal));

            foreach (string hint in new[] { "Phosphor in deiner Akzentfarbe, eckig", "Helle Linien auf deiner Akzentfarbe", "Sci-Fi in deiner Akzentfarbe, angeschrägt" })
                Assert.Contains(grid.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == hint);
            Assert.Equal(ThemeChoice.Dark, ((ThemeOption)grid.SelectedItem!).Value);
            TextBlock note = window.Find<TextBlock>().Single(t => t.Text == settings.AccentTintNote);
            Assert.False(note.IsVisible); // dark is not tinted

            settings.Theme = ThemeChoice.Cockpit;
            TheApp.ApplyAppearance(settings);
            Dispatcher.UIThread.RunJobs();
            Assert.True(note.IsEffectivelyVisible);
            Assert.StartsWith("Im Theme „Cockpit“", note.Text);
            Assert.Equal(ThemeChoice.Cockpit, ((ThemeOption)grid.SelectedItem!).Value);

            // Back to the theme's own accent: the terminal tile goes back to phosphor green, the selection stays.
            settings.Accent = AccentChoice.Standard;
            TheApp.ApplyAppearance(settings);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(grid.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Phosphor-Grün, Monospace, eckig");
            Assert.Equal(ThemeChoice.Cockpit, settings.Theme);
            Assert.Equal(ThemeChoice.Cockpit, ((ThemeOption)grid.SelectedItem!).Value);
            Assert.False(note.IsVisible);
        }
        finally
        {
            ctrl.Dispose();
            Restore();
        }
    }

    /// <summary>
    /// The theme tiles start at the left edge, like the accent colours below, and a wider window puts more of them in a
    /// row (a width limit kept them at four and centred the grid in a wide window).
    /// </summary>
    [AvaloniaFact]
    public void The_theme_tiles_start_at_the_left_and_take_the_row_the_page_has_room_for()
    {
        SettingsController settings = NewSettings();
        var ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(UiTestHelpers.SampleSnapshot()), settings: settings);
        var window = new MainWindow(ctrl) { Width = 2500 };
        window.Show();
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady);
            window.Find<TabControl>().Single().SelectedIndex = 2;
            settings.OpenSection(SettingsSection.Appearance);
            Dispatcher.UIThread.RunJobs();
            ListBox grid = window.Find<ListBox>().Single(l => l.Name == "ThemeGrid");
            ListBox swatches = window.Find<ListBox>().Single(l => l.Name == "AccentSwatches");
            ListBoxItem[] tiles = grid.GetVisualDescendants().OfType<ListBoxItem>().ToArray();
            Assert.Equal(8, tiles.Length);
            double Left(Visual visual) => visual.TranslatePoint(default, window)!.Value.X;
            int Rows() => tiles.Select(t => t.Bounds.Y).Distinct().Count();

            Assert.Equal(Left(swatches), Left(tiles[0]), 1);
            Assert.Equal(1, Rows());

            window.Width = 1000;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Left(swatches), Left(tiles[0]), 1);
            Assert.True(Rows() > 1);
        }
        finally
        {
            ctrl.Dispose();
        }
    }

    /// <summary>
    /// The app paces its re-theming (App wires the settings to a PacedAction): a colour dragged on while the last one is
    /// still resting is not lost - the run after the rest, back on the UI thread, puts the last colour on screen.
    /// </summary>
    [AvaloniaFact]
    public void A_colour_asked_for_during_the_rest_still_lands()
    {
        SettingsController settings = NewSettings();
        settings.Theme = ThemeChoice.Dark;
        settings.AccentCustom = "#E11D48";
        settings.Accent = AccentChoice.Custom;
        using var paced = new PacedAction(() => TheApp.ApplyAppearance(settings));
        try
        {
            paced.Request(); // rested: at once
            Color first = settings.AccentLineColor;
            Assert.Equal(first, Brush("Accent", ThemeVariant.Dark));

            settings.AccentCustom = "#22C55E";
            paced.Request(); // right after the first run: waits out its rest
            Color last = settings.AccentLineColor;
            Assert.NotEqual(first, last);
            Assert.Equal(first, Brush("Accent", ThemeVariant.Dark));

            UiTestHelpers.PumpUntil(() => Brush("Accent", ThemeVariant.Dark) == last);
            Assert.Equal(last, Brush("Accent", ThemeVariant.Dark));
        }
        finally
        {
            Restore();
        }
    }
}
