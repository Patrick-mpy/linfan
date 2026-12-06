// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Styling;

namespace LinFan.App.Services;

/// <summary>
/// Reine Abbildung zwischen dem nutzersichtbaren <see cref="ThemeChoice"/> und Avalonias
/// <see cref="ThemeVariant"/>. Bewusst ohne Bezug auf <c>Application</c>, damit die Logik ohne
/// laufende Avalonia-App unit-testbar bleibt; das eigentliche Anwenden
/// (<c>Application.RequestedThemeVariant = …</c>) liegt in der View-/App-Schicht.
/// </summary>
public static class ThemeVariantMap
{
    /// <summary>
    /// Phosphor green on black, monospace, square. Inherits Dark: a resource its own theme dictionaries
    /// (Theme/SemanticColors.axaml, Theme/Tokens.axaml) leave out falls back to the dark one. Always use this
    /// instance - <c>RequestedThemeVariant="Terminal"</c> in XAML would build a variant without that inheritance.
    /// </summary>
    public static readonly ThemeVariant Terminal = new("Terminal", ThemeVariant.Dark);

    /// <summary>Black and white, every text at least 7:1, outlined surfaces. Inherits Dark like <see cref="Terminal"/>.</summary>
    public static readonly ThemeVariant HighContrast = new("HighContrast", ThemeVariant.Dark);

    /// <summary>Light lines on muted blue, a hint of grid, cards drawn with corner marks, square. Inherits Dark.</summary>
    public static readonly ThemeVariant Blueprint = new("Blueprint", ThemeVariant.Dark);

    /// <summary>Charcoal with cream edges and hard shadows, signal-yellow buttons, square. Inherits Dark.</summary>
    public static readonly ThemeVariant Brutal = new("Brutal", ThemeVariant.Dark);

    /// <summary>Navy console with glowing frames and chamfered corners. Inherits Dark.</summary>
    public static readonly ThemeVariant Cockpit = new("Cockpit", ThemeVariant.Dark);

    /// <summary>The themes that are variants of their own, each with its one instance.</summary>
    private static readonly (ThemeChoice Choice, ThemeVariant Variant)[] OwnVariants =
    [
        (ThemeChoice.Terminal, Terminal),
        (ThemeChoice.HighContrast, HighContrast),
        (ThemeChoice.Blueprint, Blueprint),
        (ThemeChoice.Brutal, Brutal),
        (ThemeChoice.Cockpit, Cockpit),
    ];

    /// <summary><c>System</c> → <see cref="ThemeVariant.Default"/> (folgt OS), sonst die feste Variante.</summary>
    public static ThemeVariant ToVariant(ThemeChoice choice) => choice switch
    {
        ThemeChoice.Light => ThemeVariant.Light,
        ThemeChoice.Dark => ThemeVariant.Dark,
        _ => OwnVariants.FirstOrDefault(o => o.Choice == choice).Variant ?? ThemeVariant.Default,
    };

    /// <summary>
    /// The concrete theme an actual (OS-resolved) variant shows - never <see cref="ThemeChoice.System"/>. An unknown
    /// variant counts as what it inherits from, finally as dark.
    /// </summary>
    public static ThemeChoice Concrete(ThemeVariant? actual)
    {
        for (ThemeVariant? v = actual; v is not null; v = v.InheritVariant)
        {
            if (v == ThemeVariant.Light)
                return ThemeChoice.Light;
            if (v == ThemeVariant.Dark)
                return ThemeChoice.Dark;
            foreach ((ThemeChoice choice, ThemeVariant own) in OwnVariants)
            {
                if (v == own)
                    return choice;
            }
        }
        return ThemeChoice.Dark;
    }

    /// <summary>Whether a variant is dark - Dark itself or one that inherits from it (native title bar, Windows).</summary>
    public static bool IsDark(ThemeVariant? variant)
    {
        for (ThemeVariant? v = variant; v is not null; v = v.InheritVariant)
        {
            if (v == ThemeVariant.Dark)
                return true;
        }
        return false;
    }
}
