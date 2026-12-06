// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using LinFan.App.Localization;
using LinFan.App.Services;

namespace LinFan.App.Controllers;

/// <summary>
/// A tile of the theme grid for <see cref="ThemeChoice"/> (enum + translated label and hint). Unlike
/// <see cref="LanguageOption"/> (endonyms, deliberately untranslated) the texts follow the UI language, and the hints of
/// the themes a chosen accent tints all over follow the accent colour (<see cref="Relabel"/>). The tiles are made once
/// and relabelled in place: the grid always has a selection, and a list whose items are replaced selects its first tile
/// and writes it back as the theme.
/// </summary>
public sealed partial class ThemeOption(ThemeChoice value) : ObservableObject
{
    public ThemeChoice Value { get; } = value;

    [ObservableProperty] private string _display = "";

    [ObservableProperty] private string _hint = "";

    /// <summary>The tiles in grid order - the order of the enum - labelled in the current UI language.</summary>
    public static IReadOnlyList<ThemeOption> Build()
    {
        ThemeOption[] all = Enum.GetValues<ThemeChoice>().Select(v => new ThemeOption(v)).ToArray();
        foreach (ThemeOption option in all)
            option.Relabel(accentChosen: false);
        return all;
    }

    /// <summary>A theme's name in the current UI language.</summary>
    public static string DisplayOf(ThemeChoice value) => Localizer.Instance[$"Theme.{value}"];

    /// <summary>
    /// Labels in the current UI language. A chosen accent colour (<paramref name="accentChosen"/>) tints terminal,
    /// cockpit and blueprint all over (<see cref="ThemeTint"/>), and their hints say so.
    /// </summary>
    public void Relabel(bool accentChosen)
    {
        Display = DisplayOf(Value);
        Hint = Localizer.Instance[accentChosen && ThemeTint.Tints(Value) ? $"Theme.{Value}TintedHint" : $"Theme.{Value}Hint"];
    }

    public override string ToString() => Display;
}
