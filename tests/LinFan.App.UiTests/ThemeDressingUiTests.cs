// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LinFan.App.Controllers;
using LinFan.App.Controls;
using LinFan.App.Services;
using LinFan.App.Views;

namespace LinFan.App.UiTests;

/// <summary>
/// What blueprint, brutal and cockpit put on the rendered controls beyond colours (Theme/Layout.axaml and MainWindow's
/// window styles): the grid and sheen on the window, corner marks, hard shadows, cut corners - and that a flat card and
/// the other themes stay undressed.
/// </summary>
public class ThemeDressingUiTests : IDisposable
{
    private readonly string _settingsPath = Path.Combine(Path.GetTempPath(), $"linfan-dressing-{Guid.NewGuid():N}.json");
    private readonly SettingsController _settings;
    private readonly MainController _ctrl;
    private readonly MainWindow _window;

    private static App TheApp => (App)Application.Current!;

    public ThemeDressingUiTests()
    {
        WindowThemeClasses.AttachAll();
        _settings = new SettingsController(new UiSettingsStore(_settingsPath));
        _ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(UiTestHelpers.SampleSnapshot()), settings: _settings);
        _window = new MainWindow(_ctrl);
        _window.Show();
        UiTestHelpers.PumpUntil(() => _ctrl.Editor.IsReady);
    }

    // The main window stays open on purpose: closing it would write its geometry. The shared app goes back to dark.
    public void Dispose()
    {
        TheApp.RequestedThemeVariant = ThemeVariant.Dark;
        Dispatcher.UIThread.RunJobs();
        _ctrl.Dispose();
        _settings.Dispose();
        File.Delete(_settingsPath);
        GC.SuppressFinalize(this);
    }

    private void Show(ThemeVariant variant, int tab)
    {
        TheApp.RequestedThemeVariant = variant;
        _window.Find<TabControl>().Single().SelectedIndex = tab;
        Dispatcher.UIThread.RunJobs();
    }

    private static object Resource(string key, ThemeVariant variant)
    {
        Assert.True(Application.Current!.TryGetResource(key, variant, out object? value), $"{key} missing in {variant}.");
        return value!;
    }

    private Border Visible(string cssClass, string? also = null) =>
        _window.Find<Border>().First(b => b.Classes.Contains(cssClass) && (also is null || b.Classes.Contains(also)) && b.IsEffectivelyVisible);

    private Border FlatCard() => _window.Find<Border>().First(b => b.Classes.Contains("card") && b.Classes.Contains("flat") && b.IsEffectivelyVisible);

    private ContentPresenter Chrome(Button button) =>
        button.GetVisualDescendants().OfType<ContentPresenter>().First(p => p.Name == "PART_ContentPresenter");

    private Button DuplicateCurve() =>
        _window.Find<Button>().First(b => ReferenceEquals(b.Command, _ctrl.Editor.DuplicateCurveCommand) && b.IsEffectivelyVisible);

    private ContentPresenter WindowContent() =>
        _window.GetVisualDescendants().OfType<ContentPresenter>().First(p => p.Name == "PART_ContentPresenter" && p.TemplatedParent == _window);

    [AvaloniaFact]
    public void Blueprint_draws_its_cards_with_corner_marks_on_a_grid()
    {
        ThemeVariant blueprint = ThemeVariantMap.Blueprint;
        Show(blueprint, tab: 0);
        Assert.Same(Resource("WindowBackdrop", blueprint), WindowContent().Background);
        Border card = Visible("ovCard");
        Assert.Same(Resource("CardSurface", blueprint), card.Background);
        Assert.Same(Resource("CardOutline", blueprint), card.BorderBrush);

        Show(blueprint, tab: 1);
        Assert.Equal(Brushes.Transparent, FlatCard().Background);
        Assert.Equal(default, FlatCard().BorderThickness);

        Show(ThemeVariant.Dark, tab: 0);
        Assert.Null(WindowContent().Background);
        Assert.Same(Resource("BgCard", ThemeVariant.Dark), Visible("ovCard").Background);
    }

    [AvaloniaFact]
    public void Brutal_puts_cards_and_buttons_on_hard_shadows()
    {
        ThemeVariant brutal = ThemeVariantMap.Brutal;
        Show(brutal, tab: 0);
        Border card = Visible("ovCard");
        Assert.Equal(new Thickness(2), card.BorderThickness);
        Assert.Equal((BoxShadows)Resource("CardShadow", brutal), card.BoxShadow);
        Assert.False(card.ClipToBounds); // the shadow lies outside

        Show(brutal, tab: 1);
        Button duplicate = DuplicateCurve();
        Assert.False(duplicate.ClipToBounds);
        Assert.Equal((BoxShadows)Resource("ButtonShadow", brutal), Chrome(duplicate).BoxShadow);
        Assert.Equal(default, FlatCard().BoxShadow);

        // The switched-on track is the button yellow, not Fluent's (line) accent.
        ToggleSwitch toggle = _window.Find<ToggleSwitch>().First(t => t.Name == "CurveEnabledSwitch");
        Border track = toggle.GetVisualDescendants().OfType<Border>().First(b => b.Name == "SwitchKnobBounds");
        Assert.Same(Resource("AccentFill", brutal), track.Background);

        Show(ThemeVariant.Dark, tab: 1);
        Assert.Equal(default, Chrome(DuplicateCurve()).BoxShadow);
        Assert.True(DuplicateCurve().ClipToBounds);
    }

    [AvaloniaFact]
    public void Cockpit_cuts_the_corners_of_cards_and_buttons()
    {
        Show(ThemeVariantMap.Cockpit, tab: 0);
        Assert.IsAssignableFrom<IRadialGradientBrush>(WindowContent().Background);
        Border card = Visible("ovCard");
        Assert.Equal(new CornerRadius(12), Chamfer.GetCorners(card));
        Assert.NotNull(card.Clip);
        Assert.NotNull(Chamfer.EdgesOf(card));

        // A text-like button keeps its corners - a cut would clip its last letter.
        Button link = _window.Find<Button>().First(b => b.Classes.Contains("link") && b.IsEffectivelyVisible);
        Assert.Null(Chrome(link).Clip);

        Show(ThemeVariantMap.Cockpit, tab: 1);
        ContentPresenter chrome = Chrome(DuplicateCurve());
        Assert.Equal(new CornerRadius(0, 0, 9, 0), Chamfer.GetCorners(chrome));
        Assert.NotNull(chrome.Clip);
        Assert.Equal(default, Chamfer.GetCorners(FlatCard()));

        // Back to dark: nothing cut, nothing drawn over.
        Show(ThemeVariant.Dark, tab: 1);
        Assert.Null(chrome.Clip);
        Assert.Null(Chamfer.EdgesOf(chrome));
        Show(ThemeVariant.Dark, tab: 0);
        Assert.Null(Visible("ovCard").Clip);
    }

    /// <summary>The cut outline: each corner cut by its value, never more than half the shorter side.</summary>
    [AvaloniaFact]
    public void A_chamfer_cuts_each_corner_by_its_value()
    {
        var outline = Assert.IsType<PolylineGeometry>(Chamfer.Outline(new Size(100, 40), new CornerRadius(0, 14, 0, 30)));

        // Clockwise from the top left; the bottom left asks for 30, more than half of 40, and is cut by 20.
        Assert.Equal(
            new[]
            {
                new Point(0, 0), new Point(86, 0), new Point(100, 14), new Point(100, 40),
                new Point(100, 40), new Point(20, 40), new Point(0, 20), new Point(0, 0),
            },
            outline.Points);
        Assert.True(outline.IsFilled);
    }

    [AvaloniaFact]
    public void Taking_the_chamfer_back_restores_the_element()
    {
        var border = new Border { Width = 80, Height = 40, BorderThickness = new Thickness(1), BorderBrush = Brushes.White };
        var window = new Window { Content = border };
        window.Show();
        try
        {
            Chamfer.SetCorners(border, new CornerRadius(8));
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(border.Clip);
            Assert.NotNull(Chamfer.EdgesOf(border));

            Chamfer.SetCorners(border, default);
            Assert.Null(border.Clip);
            Assert.Null(Chamfer.EdgesOf(border));
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// Cut edges that leave - the element goes out of the tree (a tab not shown) or its corners back to zero (another
    /// theme) - are gone for good: Avalonia's adorner layer kept every adorner taken back through SetAdorner reachable
    /// from the window, so each switch away from the cockpit used to leave all its edges behind.
    /// </summary>
    [AvaloniaFact]
    public void Cut_edges_that_leave_are_let_go()
    {
        var border = new Border { Width = 80, Height = 40, BorderThickness = new Thickness(1), BorderBrush = Brushes.White };
        var host = new StackPanel { Children = { border } };
        var window = new Window { Content = host };
        window.Show();
        try
        {
            Chamfer.SetCorners(border, new CornerRadius(8));
            Dispatcher.UIThread.RunJobs();
            WeakReference first = EdgesNow(border);

            host.Children.Remove(border);
            Assert.Null(Chamfer.EdgesOf(border));
            host.Children.Add(border);
            Dispatcher.UIThread.RunJobs();
            WeakReference second = EdgesNow(border); // back in the tree, cut again

            Chamfer.SetCorners(border, default);
            // A frame commits the compositor's batch, which holds the visuals changed since the last one.
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.False(first.IsAlive);
            Assert.False(second.IsAlive);
            Assert.Empty(AdornerLayer.GetAdornerLayer(border)!.Children.OfType<ChamferEdges>());
        }
        finally
        {
            window.Close();
        }
    }

    // Outside the test's own frame, so no local there keeps the edges alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference EdgesNow(Border border)
    {
        ChamferEdges? edges = Chamfer.EdgesOf(border);
        Assert.NotNull(edges);
        Assert.Same(edges, Assert.Single(AdornerLayer.GetAdornerLayer(border)!.Children.OfType<ChamferEdges>()));
        return new WeakReference(edges);
    }
}
