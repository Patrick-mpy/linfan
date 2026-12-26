// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.App.Views;
using LinFan.Core.Models;

namespace LinFan.App.UiTests;

/// <summary>
/// The bulk bar of Settings › Fans in a long list: it stays at the top of the viewport while fans are ticked, and ticking
/// a fan - at the top or far down - moves nothing under the pointer.
/// </summary>
public class FanBulkBarUiTests
{
    private const int TabSettings = 2;
    private const int FanCount = 16;

    private static MonitorSnapshot Snapshot() => new(
        "Verbunden",
        [new SensorReading("hwmon0/temp1", "CPU", SensorKind.Temperature, "°C", 45)],
        Enumerable.Range(1, FanCount).Select(i => new FanReading($"nct/pwm{i}", $"Fan {i}", 900, 100, CanControl: true)).ToArray(),
        new AppConfig
        {
            Fans = Enumerable.Range(1, FanCount)
                .Select(i => new FanConfig { FanId = $"nct/pwm{i}", Name = $"Lüfter {i}", Location = FanLocation.CaseFrontIntake })
                .ToArray(),
        },
        Connected: true);

    private static (MainController Ctrl, MainWindow Window) Show(double width = 1100)
    {
        var ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(Snapshot()));
        var window = new MainWindow(ctrl) { Width = width, Height = 700 };
        window.Show();
        UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady && ctrl.Editor.Fans.Count == FanCount);
        Assert.Single(window.Find<TabControl>()).SelectedIndex = TabSettings;
        ctrl.Settings.SelectedSectionItem = ctrl.Settings.Sections.Single(s => s.Section == SettingsSection.Fans);
        Settle();
        return (ctrl, window);
    }

    private static void Settle()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static CheckBox RowCheck(MainWindow window, string fanId) =>
        window.Find<CheckBox>().Single(c => c.DataContext is FanAssignRow row && row.FanId == fanId
            && AutomationProperties.GetName(c) == row.SelectName);

    private static Point At(Visual target, Visual root) =>
        target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), root)
        ?? throw new InvalidOperationException("Not rendered.");

    private static void Click(MainWindow window, Point point)
    {
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle();
    }

    // 760: the bar wraps to several lines there, and its German hint to two.
    [AvaloniaTheory]
    [InlineData(1, 1100)]
    [InlineData(FanCount, 1100)]
    [InlineData(1, 760)]
    [InlineData(FanCount, 760)]
    public void TickingAFan_MovesNothingUnderThePointer_AndTheBarStaysInView(int fan, double width)
    {
        var (ctrl, window) = Show(width);
        CheckBox check = RowCheck(window, $"nct/pwm{fan}");
        check.BringIntoView();
        Settle();
        Point before = At(check, window);

        Click(window, before);

        Assert.True(ctrl.Editor.Fans.Single(f => f.FanId == $"nct/pwm{fan}").IsSelected);
        Assert.Equal(before, At(check, window));

        // The bar's actions sit inside the viewport, at its top once its own place has scrolled out - and take the click there.
        Border bar = window.Find<Border>().Single(b => b.Name == "FanBulkBar");
        ScrollContentPresenter viewport = bar.FindAncestorOfType<ScrollViewer>()!.Presenter as ScrollContentPresenter
                                          ?? throw new InvalidOperationException("No viewport.");
        Point barTop = bar.TranslatePoint(default, viewport)!.Value;
        Assert.InRange(barTop.Y, 0, viewport.Bounds.Height - bar.Bounds.Height);
        if (fan == FanCount)
            Assert.Equal(0, barTop.Y, 0.5);
        Button clear = window.Find<Button>().Single(b => b.Command == ctrl.Editor.ClearFanSelectionCommand);
        Click(window, At(clear, window));
        Assert.False(ctrl.Editor.HasFanSelection);
        Assert.Equal(before, At(check, window)); // clearing moves nothing either
    }

    /// <summary>Without a ticked fan the bar only explains itself; its actions come with the first tick.</summary>
    [AvaloniaFact]
    public void WithoutASelection_TheBarShowsItsHint()
    {
        var (ctrl, window) = Show();
        Button position = window.Find<Button>().Single(b => b.Name == "FanBulkPositionButton");
        TextBlock hint = window.Find<TextBlock>().Single(t => t.Name == "FanBulkHint");

        Assert.True(hint.IsEffectivelyVisible);
        Assert.False(position.IsEffectivelyVisible);

        ctrl.Editor.Fans[0].IsSelected = true;
        Settle();
        Assert.False(hint.IsEffectivelyVisible);
        Assert.True(position.IsEffectivelyVisible);
    }
}
