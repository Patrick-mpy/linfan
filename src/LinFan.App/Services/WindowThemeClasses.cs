// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;

namespace LinFan.App.Services;

/// <summary>
/// Marks every window with the theme it shows when that theme differs from light and dark in more than colours:
/// <see cref="Terminal"/>, <see cref="HighContrast"/>, <see cref="Blueprint"/>, <see cref="Brutal"/> or
/// <see cref="Cockpit"/>. Theme/Layout.axaml (and MainWindow for its own classes) hangs what a resource value cannot
/// express on these classes - frames, shadows and corner marks around cards, the wider focus ring, square switches.
/// The same handler themes the native title bar on Windows (<see cref="WindowFrameTheme"/>).
/// </summary>
public static class WindowThemeClasses
{
    public const string Terminal = "themeTerminal";
    public const string HighContrast = "themeHighContrast";
    public const string Blueprint = "themeBlueprint";
    public const string Brutal = "themeBrutal";
    public const string Cockpit = "themeCockpit";

    private static readonly (string Class, ThemeChoice Theme)[] ThemeClasses =
    [
        (Terminal, ThemeChoice.Terminal),
        (HighContrast, ThemeChoice.HighContrast),
        (Blueprint, ThemeChoice.Blueprint),
        (Brutal, ThemeChoice.Brutal),
        (Cockpit, ThemeChoice.Cockpit),
    ];

    private static bool _attached;

    /// <summary>
    /// Registers one class handler for all windows - main window, setup assistant and dialogs alike, including those a
    /// later theme switch finds open. Idempotent.
    /// </summary>
    public static void AttachAll()
    {
        if (_attached)
            return;
        _attached = true;

        Control.LoadedEvent.AddClassHandler<Window>((window, _) =>
        {
            Apply(window);
            // Loaded fires again when a window is re-shown (tray restore); subscribing idempotently keeps handlers from
            // stacking up.
            window.ActualThemeVariantChanged -= OnThemeVariantChanged;
            window.ActualThemeVariantChanged += OnThemeVariantChanged;
        });
    }

    private static void OnThemeVariantChanged(object? sender, EventArgs e)
    {
        if (sender is Window window)
            Apply(window);
    }

    private static void Apply(Window window)
    {
        ThemeChoice shown = ThemeVariantMap.Concrete(window.ActualThemeVariant);
        foreach ((string name, ThemeChoice theme) in ThemeClasses)
            window.Classes.Set(name, shown == theme);
        WindowFrameTheme.Apply(window);
    }
}
