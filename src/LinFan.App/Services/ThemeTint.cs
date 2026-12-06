// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Media;

namespace LinFan.App.Services;

/// <summary>
/// Tints a whole theme in the chosen accent colour - terminal, cockpit and blueprint, whose own colours are all shades
/// of their own accent. Every colour of such a theme's ladder (surfaces, text, frames, grid, control fields and what the
/// window styles dress it with) is turned in OKLCH by the hue of the accent minus the hue of the theme's own accent,
/// keeps its chroma in proportion to how colourful the accent is next to the theme's own (never more), and gets the
/// lightness that keeps its WCAG luminance - so every contrast of the theme stays. A grey accent gives a neutral theme;
/// a colour outside sRGB gives up chroma, never luminance. The theme's own accent on the ladder (control fills, frames,
/// tracks - with their alpha) becomes the accent itself. Status, temperature and airflow colours are on no ladder and stay.
/// <para>
/// The colours live in Theme/SemanticColors.axaml only. This names the keys a tint takes (<see cref="Ladder"/>,
/// <see cref="Dressing"/>) and maps a colour (<see cref="Map"/>); <see cref="AccentResources"/> reads each value from the
/// theme and recolours it. The theme's own accent is <see cref="AccentPalette.StandardAccent"/>. Pure; spec: the canvas
/// board "Vorschlag · Neue Themes".
/// </para>
/// </summary>
public static class ThemeTint
{
    // Fluent's marks on the filled accent: checks, radio dots, switch knobs, a checked toggle button's text.
    private static readonly string[] OnAccentMarks =
    [
        "CheckBoxCheckGlyphForegroundChecked", "CheckBoxCheckGlyphForegroundCheckedPointerOver",
        "CheckBoxCheckGlyphForegroundCheckedPressed", "CheckBoxCheckGlyphForegroundIndeterminate",
        "CheckBoxCheckGlyphForegroundIndeterminatePointerOver", "CheckBoxCheckGlyphForegroundIndeterminatePressed",
        "ToggleSwitchKnobFillOn", "ToggleSwitchKnobFillOnPointerOver", "ToggleSwitchKnobFillOnPressed",
        "RadioButtonCheckGlyphFill", "RadioButtonCheckGlyphFillPointerOver", "RadioButtonCheckGlyphFillPressed",
        "ToggleButtonForegroundChecked", "ToggleButtonForegroundCheckedPointerOver", "ToggleButtonForegroundCheckedPressed",
    ];

    private static readonly string[] Fields = ["TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused"];

    private static readonly string[] FieldText =
    [
        "TextControlForeground", "TextControlForegroundPointerOver", "TextControlForegroundFocused",
        "ButtonForeground", "ButtonForegroundPressed", "ToggleButtonForeground", "ToggleButtonForegroundPressed", "ToolTipForeground",
    ];

    private static readonly string[] FieldTextHover = ["ButtonForegroundPointerOver", "ToggleButtonForegroundPointerOver"];

    private static readonly string[] Placeholders = ["TextControlPlaceholderForeground", "TextControlPlaceholderForegroundPointerOver"];

    private static readonly string[] Frames =
    [
        "CheckBoxCheckBackgroundStrokeUnchecked", "RadioButtonOuterEllipseStroke", "ToggleSwitchStrokeOff",
        "TextControlBorderBrush", "ButtonBorderBrush", "ButtonBorderBrushPressed",
    ];

    private static readonly string[] FramesHover =
    [
        "CheckBoxCheckBackgroundStrokeUncheckedPointerOver", "RadioButtonOuterEllipseStrokePointerOver",
        "ToggleSwitchStrokeOffPointerOver", "TextControlBorderBrushPointerOver", "ButtonBorderBrushPointerOver",
    ];

    private static readonly string[] ControlFill = ["ButtonBackground", "ToggleButtonBackground"];
    private static readonly string[] ControlFillHover = ["ButtonBackgroundPointerOver", "ToggleButtonBackgroundPointerOver"];
    private static readonly string[] ControlFillPressed = ["ButtonBackgroundPressed", "ToggleButtonBackgroundPressed"];

    // What all three draw in shades of their accent: surfaces, text, frames, the curve grid and Fluent's controls.
    private static readonly string[] Shared =
    [
        "BgWindow", "BgCard", "BgCardAlt", "BgInset", "Divider", "CardOutline", "GridColor",
        "TextPrimary", "TextSecondary", "TextMuted", "TextFaint", "TextFaintest", "TempNone", "AxisColor",
        "InfoBg", "InfoText", "InfoAccent", "InternalColor", "InternalBrush",
        "ControlHover", "ControlTrack", "SliderTrackFill", "SliderTrackFillPointerOver",
        "ToggleSwitchKnobFillOff", "ToggleSwitchKnobFillOffPointerOver", "TextControlPlaceholderForegroundFocused",
        "ToolTipBackground", "ToolTipBorderBrush",
        .. OnAccentMarks, .. Fields, .. FieldText, .. Placeholders, .. Frames, .. FramesHover,
        .. ControlFill, .. ControlFillHover, .. ControlFillPressed,
    ];

    // The dark ink on the bright accent of terminal and blueprint (the cockpit's is white).
    private static readonly string[] Ink = ["OnAccent", "OnDanger"];

    // The brightest text of terminal and cockpit.
    private static readonly string[] Brightest = ["TextHeading", "HandleColor", .. FieldTextHover];

    /// <param name="Ladder">Keys of plain colours (a colour or a solid brush), each graded on its own.</param>
    /// <param name="Dressing">Keys whose values are made of ladder colours but are no plain colour (shadows, gradients,
    /// drawings) - <see cref="AccentResources"/> recolours them with <see cref="Map"/> as well.</param>
    private sealed record Spec(IReadOnlyList<string> Ladder, IReadOnlyList<string> Dressing);

    private static readonly Spec TerminalSpec = new([.. Shared, .. Ink, .. Brightest], ["ShadowLg"]);

    private static readonly Spec CockpitSpec = new([.. Shared, .. Brightest], ["ShadowLg", "WindowBackdrop", "CardSurface"]);

    // Blueprint draws its controls and its window grid in the paper's line colour, hovered frames and the card corner
    // marks in its tick colour, not in its accent - tinted like any other step. White stays white under any tint, so the
    // white text of blueprint (heading, handle, hovered button) is not listed.
    private static readonly Spec BlueprintSpec = new([.. Shared, .. Ink], ["ShadowLg", "WindowBackdrop", "CardSurface"]);

    /// <summary>Whether a chosen accent tints the whole theme (terminal, cockpit, blueprint) or only its accent tokens.</summary>
    public static bool Tints(ThemeChoice theme) => SpecOf(theme) is not null;

    /// <summary>The keys of the theme's ladder - colours and solid brushes in shades of its accent.</summary>
    public static IReadOnlyList<string> Ladder(ThemeChoice theme) => Require(theme).Ladder;

    /// <summary>The keys of the theme's dressing - values of ladder colours that are no plain colour (shadows, gradients, drawings).</summary>
    public static IReadOnlyList<string> Dressing(ThemeChoice theme) => Require(theme).Dressing;

    /// <summary>
    /// The colour map of a tint: the theme's own accent (<see cref="AccentPalette.StandardAccent"/>, with any alpha)
    /// becomes <paramref name="accent"/>, every other colour is <see cref="Tint"/>ed; <c>null</c> for a theme that does
    /// not tint.
    /// </summary>
    public static Func<Color, Color>? Map(ThemeChoice theme, Color accent)
    {
        if (!Tints(theme))
            return null;
        Color reference = AccentPalette.StandardAccent(theme);
        Turn turn = TurnOf(reference, accent);
        return c => c.R == reference.R && c.G == reference.G && c.B == reference.B
            ? Color.FromArgb(c.A, accent.R, accent.G, accent.B)
            : Tinted(c, turn);
    }

    /// <summary>
    /// <paramref name="colour"/> graded from <paramref name="reference"/> to <paramref name="accent"/>: its OKLCH hue
    /// turned by theirs, its chroma scaled by theirs (at most 1), its WCAG luminance and its alpha kept.
    /// </summary>
    public static Color Tint(Color colour, Color reference, Color accent) => Tinted(colour, TurnOf(reference, accent));

    /// <param name="Degrees">Added to every hue.</param>
    /// <param name="Scale">Multiplies every chroma, 0..1.</param>
    private readonly record struct Turn(double Degrees, double Scale);

    private static Turn TurnOf(Color reference, Color accent)
    {
        (_, double refC, double refH) = ToOklch(reference);
        (_, double accC, double accH) = ToOklch(accent);
        return new Turn(accH - refH, refC > 0 ? Math.Min(1, accC / refC) : 0);
    }

    private static Color Tinted(Color colour, Turn turn)
    {
        (_, double chroma, double hue) = ToOklch(colour);
        double h = ((hue + turn.Degrees) % 360 + 360) % 360;
        double c = chroma * turn.Scale;
        double target = ColorContrast.Luminance(colour);

        // At a fixed hue and chroma the luminance grows with the lightness: search the lightness that meets it.
        double lo = 0, hi = 1;
        double[] best = [];
        for (int i = 0; i < 24; i++)
        {
            double mid = (lo + hi) / 2;
            best = Fitted(mid, c, h);
            if (LinearLuminance(best) < target)
                lo = mid;
            else
                hi = mid;
        }
        return Rounded(best, colour.A, target);
    }

    /// <summary>
    /// <paramref name="linear"/> rounded to 8 bit - unless that crosses <paramref name="target"/> the wrong way: a dark
    /// colour (a surface, an ink) must not come out lighter, a light one (a text) not darker. Then the corner of the
    /// rounding cube closest to the target that does not, so rounding cannot cost the contrast between them, and an
    /// accent fitted to just reach it on the theme's own surfaces still does on the tinted ones.
    /// </summary>
    private static Color Rounded(double[] linear, byte alpha, double target)
    {
        // The luminance that contrasts equally with black and white.
        const double Middle = 0.179;
        bool dark = target < Middle;
        bool Crosses(Color c) => dark ? ColorContrast.Luminance(c) > target : ColorContrast.Luminance(c) < target;

        Color rounded = FromLinear(linear, alpha);
        if (!Crosses(rounded))
            return rounded;
        double[] srgb = linear.Select(v => Math.Clamp(ToSrgb(v) * 255, 0, 255)).ToArray();
        Color best = rounded;
        double bestError = double.MaxValue;
        for (int corner = 0; corner < 8; corner++)
        {
            double[] step = [.. srgb.Select((v, i) => (corner & (1 << i)) != 0 ? Math.Ceiling(v) : Math.Floor(v))];
            var c = Color.FromArgb(alpha, (byte)step[0], (byte)step[1], (byte)step[2]);
            double error = Math.Abs(ColorContrast.Luminance(c) - target);
            if (!Crosses(c) && error < bestError)
            {
                bestError = error;
                best = c;
            }
        }
        return best;
    }

    /// <summary>The colour at that lightness and hue with as much of the chroma as sRGB holds.</summary>
    private static double[] Fitted(double lightness, double chroma, double hue)
    {
        if (OklchToLinear(lightness, chroma, hue) is { } inside)
            return inside;
        double lo = 0, hi = chroma;
        for (int i = 0; i < 16; i++)
        {
            double mid = (lo + hi) / 2;
            if (OklchToLinear(lightness, mid, hue) is null)
                hi = mid;
            else
                lo = mid;
        }
        // Chroma 0 is a grey, inside sRGB for any lightness 0..1.
        return OklchToLinear(lightness, lo, hue) ?? OklchToLinear(lightness, 0, hue)!;
    }

    private static double LinearLuminance(double[] rgb) => 0.2126 * rgb[0] + 0.7152 * rgb[1] + 0.0722 * rgb[2];

    /// <summary>OKLCH of an sRGB colour (alpha ignored): lightness 0..1, chroma ≥ 0, hue in degrees 0..360.</summary>
    public static (double L, double C, double H) ToOklch(Color c)
    {
        double r = ToLinear(c.R), g = ToLinear(c.G), b = ToLinear(c.B);
        double l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
        double m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
        double s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
        double lightness = 0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s;
        double oa = 1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s;
        double ob = 0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s;
        double hue = Math.Atan2(ob, oa) * 180 / Math.PI;
        return (lightness, Math.Sqrt(oa * oa + ob * ob), hue < 0 ? hue + 360 : hue);
    }

    /// <summary>
    /// The sRGB colour of an OKLCH value, opaque; outside sRGB its chroma is reduced at the same lightness and hue until
    /// it fits.
    /// </summary>
    internal static Color FromOklch(double lightness, double chroma, double hue) =>
        FromLinear(Fitted(Math.Clamp(lightness, 0, 1), Math.Max(0, chroma), hue), 0xFF);

    /// <summary>Linear sRGB (0..1 per channel) of an OKLCH value; <c>null</c> outside sRGB.</summary>
    internal static double[]? OklchToLinear(double lightness, double chroma, double hue)
    {
        double rad = hue * Math.PI / 180;
        double oa = chroma * Math.Cos(rad), ob = chroma * Math.Sin(rad);
        double l = Math.Pow(lightness + 0.3963377774 * oa + 0.2158037573 * ob, 3);
        double m = Math.Pow(lightness - 0.1055613458 * oa - 0.0638541728 * ob, 3);
        double s = Math.Pow(lightness - 0.0894841775 * oa - 1.2914855480 * ob, 3);
        double[] rgb =
        [
            4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s,
            -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s,
            -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s,
        ];
        // A hair of tolerance: the matrices round, and a grey must not fall outside.
        const double Tolerance = 1e-4;
        if (rgb.Any(v => v < -Tolerance || v > 1 + Tolerance))
            return null;
        return rgb.Select(v => Math.Clamp(v, 0, 1)).ToArray();
    }

    /// <summary>
    /// An sRGB channel as linear light (IEC 61966-2-1). WCAG 2 names 0.03928 as the threshold instead of 0.04045; no
    /// byte value lies between the two, so <see cref="ColorContrast.Luminance"/> uses this one as well.
    /// </summary>
    internal static double ToLinear(byte v)
    {
        double s = v / 255.0;
        return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    private static double ToSrgb(double v) => v <= 0.0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055;

    private static Color FromLinear(double[] rgb, byte alpha)
    {
        static byte Channel(double v) => (byte)Math.Clamp(Math.Round(ToSrgb(v) * 255, MidpointRounding.AwayFromZero), 0, 255);
        return Color.FromArgb(alpha, Channel(rgb[0]), Channel(rgb[1]), Channel(rgb[2]));
    }

    private static Spec? SpecOf(ThemeChoice theme) => theme switch
    {
        ThemeChoice.Terminal => TerminalSpec,
        ThemeChoice.Cockpit => CockpitSpec,
        ThemeChoice.Blueprint => BlueprintSpec,
        _ => null,
    };

    private static Spec Require(ThemeChoice theme) =>
        SpecOf(theme) ?? throw new ArgumentOutOfRangeException(nameof(theme), theme, "Only terminal, cockpit and blueprint tint.");
}
