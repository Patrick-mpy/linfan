// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using LinFan.App.Services;

namespace LinFan.App.Tests;

/// <summary>
/// Sichert die Off-Screen-Erkennung beim Wiederherstellen der Fensterposition: nur ausreichend sichtbare
/// Fenster werden akzeptiert, sonst startet die App zentriert (verhindert ein unsichtbares Fenster, wenn
/// der gespeicherte Monitor weg ist).
/// </summary>
public sealed class WindowPlacementTests
{
    private static readonly IReadOnlyList<PixelRect> SingleScreen = new[] { new PixelRect(0, 0, 1920, 1080) };

    private static readonly IReadOnlyList<PixelRect> DualScreen = new[]
    {
        new PixelRect(0, 0, 1920, 1080),
        new PixelRect(1920, 0, 1920, 1080), // zweiter Monitor rechts daneben
    };

    [Fact]
    public void Window_fully_inside_screen_is_visible() =>
        Assert.True(WindowPlacement.IsOnAnyScreen(new PixelRect(100, 100, 1000, 720), SingleScreen));

    [Fact]
    public void Window_on_second_monitor_is_visible() =>
        Assert.True(WindowPlacement.IsOnAnyScreen(new PixelRect(2200, 200, 1000, 720), DualScreen));

    [Fact]
    public void Window_completely_off_screen_is_not_visible() =>
        Assert.False(WindowPlacement.IsOnAnyScreen(new PixelRect(5000, 5000, 1000, 720), DualScreen));

    [Fact]
    public void Window_with_tiny_sliver_visible_is_rejected() =>
        // nur 10 px ragen rein (< minVisible 80) → als off-screen behandeln
        Assert.False(WindowPlacement.IsOnAnyScreen(new PixelRect(-990, 100, 1000, 720), SingleScreen));

    [Fact]
    public void Window_with_enough_edge_visible_is_accepted() =>
        // 200 px ragen rein (> minVisible 80) → akzeptiert
        Assert.True(WindowPlacement.IsOnAnyScreen(new PixelRect(-800, 100, 1000, 720), SingleScreen));

    // 1366×768 with a 40 px taskbar at the bottom: 728 px of height to work with.
    private static readonly PixelRect SmallWorkingArea = new(0, 0, 1366, 728);

    [Fact]
    public void A_window_that_fits_stays_as_it_is()
    {
        var window = new PixelRect(200, 50, 900, 600);
        Assert.Equal(window, WindowPlacement.FitInto(window, SmallWorkingArea));
    }

    [Fact]
    public void A_window_taller_than_the_working_area_shrinks_to_it_and_moves_inside()
    {
        PixelRect fitted = WindowPlacement.FitInto(new PixelRect(243, -25, 880, 818), SmallWorkingArea);
        Assert.Equal(new PixelRect(243, 0, 880, 728), fitted);
    }

    [Fact]
    public void A_window_reaching_past_the_taskbar_moves_up()
    {
        PixelRect fitted = WindowPlacement.FitInto(new PixelRect(100, 300, 880, 600), SmallWorkingArea);
        Assert.Equal(new PixelRect(100, 128, 880, 600), fitted);
    }

    [Fact]
    public void On_a_small_screen_at_150_percent_the_minimum_yields_to_the_fit()
    {
        // 1366×768 at 150 % with a 40 px (60 device px) taskbar: 708 device px = 472 logical px of height. The assistant
        // (880×780 client, a 31 px title bar) is 1320×1217 device px outside.
        var area = new PixelRect(0, 0, 1366, 708);
        var outer = new PixelRect(23, -250, 1320, 1217);
        PixelRect fitted = WindowPlacement.FitInto(outer, area);

        (Size client, Size minimum) = WindowPlacement.ShrinkClient(new Size(880, 780), new Size(560, 520), outer, fitted, 1.5);

        Assert.Equal(880, client.Width);
        Assert.Equal(780 - (1217 - 708) / 1.5, client.Height, 6); // below the 520 px minimum
        Assert.Equal(new Size(560, client.Height), minimum); // or the window could not get that small
        Assert.True((client.Height + 31) * 1.5 <= area.Height);
    }

    [Fact]
    public void A_minimum_the_fit_does_not_reach_stays()
    {
        var outer = new PixelRect(0, 0, 900, 900);
        PixelRect fitted = WindowPlacement.FitInto(outer, SmallWorkingArea);

        (Size client, Size minimum) = WindowPlacement.ShrinkClient(new Size(900, 870), new Size(560, 520), outer, fitted, 1);

        Assert.Equal(new Size(900, 698), client);
        Assert.Equal(new Size(560, 520), minimum);
    }

    [Fact]
    public void A_working_area_off_the_origin_is_respected()
    {
        var area = new PixelRect(1920, 40, 1366, 728); // second monitor, taskbar on top
        PixelRect fitted = WindowPlacement.FitInto(new PixelRect(1800, 0, 1500, 800), area);
        Assert.Equal(new PixelRect(1920, 40, 1366, 728), fitted);
    }
}
