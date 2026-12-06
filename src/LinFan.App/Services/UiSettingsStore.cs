// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;

namespace LinFan.App.Services;

/// <summary>
/// Loads and saves the GUI's own <see cref="UiSettings"/> as JSON, at <b>one per-user path</b> (no OS branch):
/// <c>~/.config/linfan/ui.json</c> (Linux/macOS) or <c>%AppData%\linfan\ui.json</c> (Windows). Deliberately apart
/// from the daemon's config, which lives machine-wide under <c>%ProgramData%</c> on Windows so the SYSTEM service reads
/// the same file - wrong for prefs of one user.
/// Reading and writing are defensive: a missing or broken file → defaults; a write error must not disturb the app's
/// shutdown (best-effort).
/// </summary>
public sealed class UiSettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>Full path of the settings file.</summary>
    public string FilePath { get; }

    public UiSettingsStore(string? filePath = null) => FilePath = filePath ?? DefaultPath();

    /// <summary>Per-user path without an OS branch - <c>ApplicationData</c> is <c>~/.config</c> or <c>%AppData%</c>.</summary>
    public static string DefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "linfan", "ui.json");

    /// <summary>Loads the settings; a missing, broken or unreadable file yields the defaults.</summary>
    public UiSettings Load()
    {
        TryLoad(out UiSettings settings);
        return settings;
    }

    /// <summary>
    /// Loads the settings like <see cref="Load"/>, but returns false when the file exists and could not be read (locked by a
    /// virus scanner, no permission): the defaults in <paramref name="settings"/> are then not what the user set. A missing
    /// or broken file counts as read - its defaults are all there is, and overwriting it repairs it.
    /// </summary>
    public bool TryLoad(out UiSettings settings)
    {
        settings = new UiSettings();
        try
        {
            if (File.Exists(FilePath))
                settings = JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(FilePath)) ?? settings;
            return true;
        }
        catch (JsonException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Load-modify-write that keeps the other prefs of the same file. Writes nothing when the file could not be read: writing
    /// back the defaults would wipe geometry, dismissed hints and <see cref="UiSettings.AutostartSeeded"/>.
    /// </summary>
    public void Update(Func<UiSettings, UiSettings> change)
    {
        if (TryLoad(out UiSettings settings))
            Save(change(settings));
    }

    /// <summary>Saves the settings (best-effort; a write error is swallowed).</summary>
    public void Save(UiSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, Options));
        }
        catch
        {
            // UI prefs are not critical - a write error (permissions, disk full) must not disturb quitting.
        }
    }
}
