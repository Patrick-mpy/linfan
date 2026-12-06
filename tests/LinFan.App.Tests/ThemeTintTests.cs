// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Media;
using LinFan.App.Services;

namespace LinFan.App.Tests;

/// <summary>
/// Tinting a whole theme in the accent (terminal, cockpit, blueprint): the OKLCH maths and the grading of a single step
/// (hue turned, chroma scaled, luminance and alpha kept). What that means for the themes' own ladders - every contrast
/// stays, a grey accent gives a neutral theme - needs their colours from Theme/SemanticColors.axaml: ThemeTintUiTests.
/// </summary>
public sealed class ThemeTintTests
{
    private static Color Hex(string hex) => Color.Parse(hex);

    [Theory]
    [InlineData("#000000")]
    [InlineData("#FFFFFF")]
    [InlineData("#39FF6A")]
    [InlineData("#0A1F3A")]
    [InlineData("#FF0000")]
    [InlineData("#0000FF")]
    [InlineData("#7C3AED")]
    [InlineData("#808080")]
    public void Oklch_round_trips_an_srgb_colour(string hex)
    {
        Color c = Hex(hex);
        (double l, double chroma, double hue) = ThemeTint.ToOklch(c);
        Assert.Equal(c, ThemeTint.FromOklch(l, chroma, hue));
    }

    /// <summary>Known values of OKLCH (Björn Ottosson's reference): white, pure red and blue.</summary>
    [Theory]
    [InlineData("#FFFFFF", 1.0, 0.0, null)]
    [InlineData("#FF0000", 0.62796, 0.25768, 29.2339)]
    [InlineData("#0000FF", 0.45201, 0.31321, 264.052)]
    public void Oklch_matches_the_reference_values(string hex, double lightness, double chroma, double? hue)
    {
        (double l, double c, double h) = ThemeTint.ToOklch(Hex(hex));
        Assert.Equal(lightness, l, 3);
        Assert.Equal(chroma, c, 3);
        if (hue is { } expected)
            Assert.Equal(expected, h, 1);
    }

    [Fact]
    public void A_colour_outside_srgb_keeps_lightness_and_hue_and_gives_up_chroma()
    {
        Assert.Null(ThemeTint.OklchToLinear(0.7, 0.4, 145));

        Color fitted = ThemeTint.FromOklch(0.7, 0.4, 145);
        (double l, double c, double h) = ThemeTint.ToOklch(fitted);
        Assert.Equal(0.7, l, 2);
        Assert.Equal(145, h, 0);
        Assert.True(c < 0.4 && c > 0.15, $"chroma {c}");
    }

    /// <summary>
    /// The board's own numbers (canvas "Vorschlag · Neue Themes", tintTokens): terminal in violet, cockpit in orange,
    /// blueprint in grey - to one 8-bit step: where rounding would cost contrast, the step goes the other way.
    /// </summary>
    [Theory]
    [InlineData("#39FF6A", "#A78BFA", "#050805", "#07070A")]
    [InlineData("#39FF6A", "#A78BFA", "#0A100B", "#0F0E12")]
    [InlineData("#39FF6A", "#A78BFA", "#C8F7D0", "#EEE8FF")]
    [InlineData("#39FF6A", "#A78BFA", "#5A8A66", "#847B9B")]
    [InlineData("#5CC8FF", "#FB923C", "#06121D", "#1A0F04")]
    [InlineData("#5CC8FF", "#FB923C", "#E3EEF7", "#F5EBE1")]
    [InlineData("#5CC8FF", "#FB923C", "#12395A", "#4F3001")]
    [InlineData("#8ECFFF", "#A1A1AA", "#0A1F3A", "#1F1E22")]
    [InlineData("#8ECFFF", "#A1A1AA", "#D6E8FF", "#E7E6E9")]
    public void A_step_is_graded_like_the_board(string reference, string accent, string step, string expected)
    {
        Color board = Hex(expected), tinted = ThemeTint.Tint(Hex(step), Hex(reference), Hex(accent));
        Assert.True(Math.Abs(tinted.R - board.R) <= 1 && Math.Abs(tinted.G - board.G) <= 1 && Math.Abs(tinted.B - board.B) <= 1,
            $"{step} became {ColorContrast.ToHex(tinted)}, the board has {expected}");
    }

    [Fact]
    public void A_tint_keeps_the_alpha()
    {
        Color tinted = ThemeTint.Tint(Hex("#80D6E8FF"), Hex("#8ECFFF"), Hex("#FB923C"));
        Assert.Equal(0x80, tinted.A);
        Assert.Equal(Hex("#FFD6E8FF").A, ThemeTint.Tint(Hex("#D6E8FF"), Hex("#8ECFFF"), Hex("#FB923C")).A);
    }

    [Theory]
    [InlineData(ThemeChoice.Light)]
    [InlineData(ThemeChoice.Dark)]
    [InlineData(ThemeChoice.HighContrast)]
    [InlineData(ThemeChoice.Brutal)]
    public void Only_terminal_cockpit_and_blueprint_tint(ThemeChoice theme)
    {
        Assert.False(ThemeTint.Tints(theme));
        Assert.Null(ThemeTint.Map(theme, Hex("#A78BFA")));
    }

    /// <summary>A tint maps the theme's own accent - with whatever alpha a step carries it at - to the accent itself.</summary>
    [Theory]
    [InlineData(ThemeChoice.Terminal)]
    [InlineData(ThemeChoice.Cockpit)]
    [InlineData(ThemeChoice.Blueprint)]
    public void The_themes_own_accent_becomes_the_accent(ThemeChoice theme)
    {
        Color own = AccentPalette.StandardAccent(theme), violet = Hex("#A78BFA");
        Func<Color, Color> map = ThemeTint.Map(theme, violet)!;
        Assert.Equal(violet, map(own));
        Assert.Equal(Color.FromArgb(0x66, violet.R, violet.G, violet.B), map(Color.FromArgb(0x66, own.R, own.G, own.B)));
    }
}
