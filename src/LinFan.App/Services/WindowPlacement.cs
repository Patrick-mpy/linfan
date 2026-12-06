// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;

namespace LinFan.App.Services;

/// <summary>
/// Pure geometry helpers for placing windows - testable without a window or the Avalonia runtime (<see cref="PixelRect"/>
/// is a value type). They keep a window from starting off-screen when its saved monitor is gone (notebook undocked,
/// resolution changed), and a fixed-size window from reaching past a small screen.
/// </summary>
public static class WindowPlacement
{
    /// <summary>
    /// True, wenn das Fenster-Rechteck mit mindestens <paramref name="minVisible"/> px Kantenüberlappung auf
    /// einem der Bildschirme sichtbar wäre. Sonst sollte die gespeicherte Position verworfen und zentriert
    /// gestartet werden.
    /// </summary>
    public static bool IsOnAnyScreen(PixelRect window, IReadOnlyList<PixelRect> screens, int minVisible = 80)
    {
        foreach (PixelRect screen in screens)
        {
            PixelRect overlap = screen.Intersect(window);
            if (overlap.Width >= minVisible && overlap.Height >= minVisible)
                return true;
        }
        return false;
    }

    /// <summary>
    /// The window's outer rectangle (<paramref name="window"/>, decorations included) shrunk to fit
    /// <paramref name="workingArea"/> (the screen without the taskbar) and moved inside it - unchanged when it fits.
    /// </summary>
    public static PixelRect FitInto(PixelRect window, PixelRect workingArea)
    {
        int width = Math.Min(window.Width, workingArea.Width);
        int height = Math.Min(window.Height, workingArea.Height);
        int x = Math.Clamp(window.X, workingArea.X, workingArea.Right - width);
        int y = Math.Clamp(window.Y, workingArea.Y, workingArea.Bottom - height);
        return new PixelRect(x, y, width, height);
    }

    /// <summary>
    /// The logical client size and minimum size of a window whose outer rectangle shrinks from <paramref name="outer"/> to
    /// <paramref name="fitted"/> (<see cref="FitInto"/>, device pixels at <paramref name="scaling"/>). The minimum yields to
    /// the fit: on a small screen at a high scaling (1366×768 at 150 %) the usable height is below the layout's minimum, and
    /// a minimum kept above it would hold the window past the screen again.
    /// </summary>
    public static (Size Client, Size Minimum) ShrinkClient(Size client, Size minimum, PixelRect outer, PixelRect fitted,
                                                           double scaling)
    {
        var size = new Size(client.Width - (outer.Width - fitted.Width) / scaling,
                            client.Height - (outer.Height - fitted.Height) / scaling);
        return (size, new Size(Math.Min(minimum.Width, size.Width), Math.Min(minimum.Height, size.Height)));
    }
}
