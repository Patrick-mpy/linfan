// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Localization;
using LinFan.App.Services;

namespace LinFan.App.Tests;

/// <summary>
/// Sichert den <see cref="SettingsController"/>: er lädt die persistierten Werte, schreibt Änderungen zurück
/// und erhält dabei die separat gespeicherte Fenster-Geometrie (Load-modify-write - Regression gegen das
/// versehentliche Überschreiben der einen <c>ui.json</c> durch den jeweils anderen Schreibpfad).
/// </summary>
public sealed class SettingsControllerTests
{
    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), $"linfan-settingsctrl-{Guid.NewGuid():N}.json");

    [Fact]
    public void Loads_persisted_values_on_construction()
    {
        string path = TempPath();
        try
        {
            new UiSettingsStore(path).Save(new UiSettings { Theme = ThemeChoice.Dark, MinimizeToTray = true });

            var controller = new SettingsController(new UiSettingsStore(path));

            Assert.Equal(ThemeChoice.Dark, controller.Theme);
            Assert.True(controller.MinimizeToTray);
            Assert.Equal(ThemeChoice.Dark, controller.SelectedThemeOption.Value);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_file_locked_at_the_start_keeps_the_choices_the_controller_could_not_read()
    {
        string path = TempPath();
        try
        {
            var store = new UiSettingsStore(path);
            store.Save(new UiSettings { Language = LanguageChoice.German, MinimizeToTray = true, UpdateChecksEnabled = false });

            SettingsController controller;
            // Held exclusively, as a virus scanner might: the controller starts with the defaults.
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                controller = new SettingsController(store);
            Assert.False(controller.MinimizeToTray);

            controller.Theme = ThemeChoice.Dark;

            UiSettings saved = store.Load();
            Assert.Equal(ThemeChoice.Dark, saved.Theme);
            Assert.Equal(LanguageChoice.German, saved.Language);
            Assert.True(saved.MinimizeToTray);
            Assert.False(saved.UpdateChecksEnabled);
            controller.Dispose();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Changing_theme_persists_and_keeps_window_geometry()
    {
        string path = TempPath();
        try
        {
            var store = new UiSettingsStore(path);
            store.Save(new UiSettings { Width = 1000, Height = 700, X = 10, Y = 20, Maximized = true });

            var controller = new SettingsController(new UiSettingsStore(path));
            controller.Theme = ThemeChoice.Light;
            controller.MinimizeToTray = true;

            UiSettings reloaded = store.Load();
            Assert.Equal(ThemeChoice.Light, reloaded.Theme);
            Assert.True(reloaded.MinimizeToTray);
            // Geometrie unangetastet:
            Assert.Equal(1000, reloaded.Width);
            Assert.Equal(700, reloaded.Height);
            Assert.Equal(10, reloaded.X);
            Assert.Equal(20, reloaded.Y);
            Assert.True(reloaded.Maximized);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SelectedThemeOption_setter_updates_theme()
    {
        var controller = new SettingsController(new UiSettingsStore(TempPath()))
        {
            SelectedThemeOption = new ThemeOption(ThemeChoice.Dark),
        };

        Assert.Equal(ThemeChoice.Dark, controller.Theme);
    }

    // --- Event-Leak-Regression (2026-07-05 Review): das Localizer-Abo muss lösbar sein. --------------

    [Fact]
    public void Construction_subscribes_and_Dispose_unsubscribes_localizer()
    {
        int before = LocalizerProbe.SubscriberCount();

        var controller = new SettingsController(new UiSettingsStore(TempPath()));
        Assert.Equal(before + 1, LocalizerProbe.SubscriberCount());

        controller.Dispose();
        Assert.Equal(before, LocalizerProbe.SubscriberCount());
    }

    [Fact]
    public void Repeated_create_dispose_does_not_accumulate_localizer_handlers()
    {
        int before = LocalizerProbe.SubscriberCount();

        for (int i = 0; i < 5; i++)
            new SettingsController(new UiSettingsStore(TempPath())).Dispose();

        Assert.Equal(before, LocalizerProbe.SubscriberCount());
    }

    /// <summary>
    /// The theme labels live inside the tiles, not in the binding - without relabelling, the grid would stay in the
    /// language the controller was created in. They are relabelled in place: replacing the list would make the grid
    /// (it always has a selection) write its first tile back as the theme.
    /// </summary>
    [Fact]
    public void ThemeOptions_AreRelabelledInPlace_OnLanguageChange_KeepingTheSelection()
    {
        string path = TempPath();
        try
        {
            new UiSettingsStore(path).Save(new UiSettings { Theme = ThemeChoice.Dark });
            using var controller = new SettingsController(new UiSettingsStore(path));
            IReadOnlyList<ThemeOption> tiles = controller.ThemeOptions;
            ThemeOption selected = controller.SelectedThemeOption;

            Localizer.Instance.SetLanguage(LanguageChoice.English);
            Assert.Same(tiles, controller.ThemeOptions);
            Assert.Same(selected, controller.SelectedThemeOption);
            Assert.Equal("Dark", selected.Display);

            Localizer.Instance.SetLanguage(LanguageChoice.German);
            Assert.Equal("Dunkel", selected.Display);
            Assert.Contains(controller.SelectedThemeOption, controller.ThemeOptions);
            Assert.Equal(ThemeChoice.Dark, controller.SelectedThemeOption.Value);
        }
        finally
        {
            Localizer.Instance.SetLanguage(LanguageChoice.German); // restore the pinned test culture
            File.Delete(path);
        }
    }

    [Fact]
    public void Navigation_HasOneAppearancePage_ForThemeAndLanguage_AndStartupAndBackground()
    {
        string path = TempPath();
        try
        {
            using var controller = new SettingsController(new UiSettingsStore(path));

            Assert.Equal(
                new[]
                {
                    SettingsSection.Sensors, SettingsSection.Fans, SettingsSection.Airflow,
                    SettingsSection.Appearance, SettingsSection.Program, SettingsSection.Diagnostics, SettingsSection.Backup,
                },
                controller.Sections.Select(s => s.Section));
            SettingsSectionItem appearance = controller.Sections.Single(s => s.Section == SettingsSection.Appearance);
            Assert.Equal("Darstellung", appearance.Label);
            Assert.True(appearance.IsFirstInGroup);
            Assert.Equal("Programm", controller.Sections.Single(s => s.Section == SettingsSection.Program).Label);
            Assert.Equal("Diagnose", controller.Sections.Single(s => s.Section == SettingsSection.Diagnostics).Label);

            // Backup and the setup assistant share one page in the application group - no third group.
            SettingsSectionItem backup = controller.Sections.Single(s => s.Section == SettingsSection.Backup);
            Assert.Equal("Sicherung & Einrichtung", backup.Label);
            Assert.Equal(appearance.Group, backup.Group);
            Assert.False(backup.IsFirstInGroup);
            Assert.Equal(2, controller.Sections.Count(s => s.IsFirstInGroup));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ThemeTiles_CarryNameAndHint_InEnumOrder()
    {
        IReadOnlyList<ThemeOption> options = ThemeOption.Build();

        Assert.Equal(new[]
            {
                ThemeChoice.System, ThemeChoice.Light, ThemeChoice.Dark, ThemeChoice.Terminal, ThemeChoice.HighContrast,
                ThemeChoice.Blueprint, ThemeChoice.Brutal, ThemeChoice.Cockpit,
            },
            options.Select(o => o.Value));
        Assert.Equal(new[] { "Bauplan", "Brutal", "Cockpit" }, options.Skip(5).Select(o => o.Display));
        Assert.Equal(new[]
            {
                "Folgt dem Betriebssystem", "Helle Flächen, dunkle Schrift", "Dunkle Flächen, helle Schrift",
                "Phosphor-Grün, Monospace, eckig", "Schwarz/Weiß, kräftige Ränder", "Helle Linien auf Blau, Eck-Marken",
                "Dunkel, harte Kanten und Schatten", "Sci-Fi: Navy, angeschrägte Ecken",
            },
            options.Select(o => o.Hint));
    }

    [Fact]
    public void LanguageMenu_MarksTheCurrentLanguage_AndPickingOneSetsIt()
    {
        string path = TempPath();
        try
        {
            using var controller = new SettingsController(new UiSettingsStore(path));
            Assert.Equal(new[] { "System", "Deutsch", "English" }, controller.LanguageMenu.Select(m => m.Header));
            Assert.True(controller.LanguageMenu[0].IsCurrent);
            Assert.StartsWith("Betriebssystem · ", controller.LanguageMenu[0].Detail);

            controller.LanguageMenu[2].Command!.Execute(null);

            Assert.Equal(LanguageChoice.English, controller.Language);
            Assert.Equal(new[] { false, false, true }, controller.LanguageMenu.Select(m => m.IsCurrent));
            Assert.Equal(LanguageChoice.English, new UiSettingsStore(path).Load().Language);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(LanguageChoice.German, "System (Deutsch)")]
    [InlineData(LanguageChoice.English, "System (English)")]
    public void LanguageSystemOption_NamesTheLanguageItResolvesTo(LanguageChoice system, string label)
    {
        IReadOnlyList<LanguageOption> options = LanguageOption.Build(system);

        Assert.Equal(label, options[0].Display);
        Assert.Equal(new[] { "Deutsch", "English" }, options.Skip(1).Select(o => o.Display));
        Assert.Equal(LanguageChoice.System, options[0].Value);
    }
}
