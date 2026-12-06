// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Services;

namespace LinFan.App.Tests;

/// <summary>
/// Sichert die GUI-lokale Settings-Persistenz: ein Round-Trip erhält die Werte, und eine fehlende oder
/// kaputte Datei führt zu Defaults statt zu einem Crash (die Geometrie ist nicht kritisch).
/// </summary>
public sealed class UiSettingsStoreTests
{
    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), $"linfan-uitest-{Guid.NewGuid():N}.json");

    [Fact]
    public void Save_then_Load_round_trips_values()
    {
        string path = TempPath();
        try
        {
            var store = new UiSettingsStore(path);
            var settings = new UiSettings
            {
                Width = 1234,
                Height = 800,
                X = 40,
                Y = 60,
                Maximized = true,
                Theme = ThemeChoice.Light,
                MinimizeToTray = true,
            };

            store.Save(settings);
            UiSettings loaded = store.Load();

            Assert.Equal(settings, loaded);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Load_missing_file_returns_defaults()
    {
        var store = new UiSettingsStore(TempPath()); // existiert nicht
        UiSettings loaded = store.Load();

        Assert.Equal(new UiSettings(), loaded);
        Assert.Null(loaded.Width);
        Assert.False(loaded.Maximized);
        Assert.Equal(ThemeChoice.System, loaded.Theme); // Default: dem OS folgen
        Assert.False(loaded.MinimizeToTray);
    }

    [Fact]
    public void Theme_and_accent_round_trip()
    {
        string path = TempPath();
        try
        {
            var store = new UiSettingsStore(path);
            var settings = new UiSettings { Theme = ThemeChoice.HighContrast, Accent = AccentChoice.Custom, AccentCustom = "#7C3AED" };

            store.Save(settings);

            Assert.Equal(settings, store.Load());
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>A file from before accent colours has no such fields: the theme's own accent, no own colour.</summary>
    [Fact]
    public void A_file_without_accent_loads_the_themes_own()
    {
        string path = TempPath();
        try
        {
            File.WriteAllText(path, """{ "Theme": 2, "Language": 1 }""");
            UiSettings loaded = new UiSettingsStore(path).Load();

            Assert.Equal(ThemeChoice.Dark, loaded.Theme);
            Assert.Equal(AccentChoice.Standard, loaded.Accent);
            Assert.Null(loaded.AccentCustom);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Load_corrupt_file_returns_defaults()
    {
        string path = TempPath();
        try
        {
            File.WriteAllText(path, "{ this is not valid json ");
            UiSettings loaded = new UiSettingsStore(path).Load();

            Assert.Equal(new UiSettings(), loaded);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Update_keeps_the_other_keys_and_repairs_a_corrupt_file()
    {
        string path = TempPath();
        try
        {
            var store = new UiSettingsStore(path);
            store.Save(new UiSettings { Width = 900, AutostartSeeded = true });
            store.Update(s => s with { Theme = ThemeChoice.Dark });
            Assert.Equal(new UiSettings { Width = 900, AutostartSeeded = true, Theme = ThemeChoice.Dark }, store.Load());

            File.WriteAllText(path, "{ broken");
            Assert.True(store.TryLoad(out _));
            store.Update(s => s with { Theme = ThemeChoice.Light });
            Assert.Equal(new UiSettings { Theme = ThemeChoice.Light }, store.Load());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_file_that_cannot_be_read_hands_out_nothing_to_change()
    {
        string path = TempPath();
        try
        {
            var store = new UiSettingsStore(path);
            store.Save(new UiSettings { Width = 900, AutostartSeeded = true });

            // Held exclusively, as a virus scanner might: reading fails (Windows share mode, Unix advisory lock).
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.False(store.TryLoad(out UiSettings settings));
                Assert.Equal(new UiSettings(), settings);
                // A write would fail under the lock as well - what counts is that no defaults are handed out to change.
                bool changed = false;
                store.Update(s => { changed = true; return s; });
                Assert.False(changed);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
