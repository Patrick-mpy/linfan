// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using LinFan.App.Controllers;
using LinFan.App.Views;

namespace LinFan.App.UiTests;

/// <summary>Settings › Program in the real window: the fail-safe slider and the switches are bound both ways.</summary>
public class ProgramSettingsUiTests
{
    private static (MainController Ctrl, MainWindow Window, FakeLiveMonitor Monitor, FakeAutostart Autostart) Show(double? limit)
    {
        var monitor = new FakeLiveMonitor(UiTestHelpers.SampleSnapshot() with { FailSafeTempC = limit });
        var autostart = new FakeAutostart();
        var ctrl = UiTestHelpers.NewController(monitor, sink: monitor, autostart: autostart);
        var window = new MainWindow(ctrl);
        window.Show();
        UiTestHelpers.PumpUntil(() => UiTestHelpers.Applied(ctrl));
        Assert.Single(window.Find<TabControl>()).SelectedIndex = 2;
        ctrl.Settings.OpenSection(SettingsSection.Program);
        UiTestHelpers.PumpUntil(() => window.Find<Slider>().Any(s => s.Name == "FailSafeSlider" && s.IsEffectivelyVisible));
        return (ctrl, window, monitor, autostart);
    }

    private static Slider LimitSlider(MainWindow window) => window.Find<Slider>().Single(s => s.Name == "FailSafeSlider");

    [AvaloniaFact]
    public void TheSlider_ShowsTheServicesLimit_AndSendsAMove()
    {
        var (_, window, monitor, _) = Show(85);
        Slider slider = LimitSlider(window);
        Assert.Equal(85, slider.Value);
        Assert.True(slider.IsEnabled);

        slider.Value = 80;
        UiTestHelpers.PumpUntil(() => monitor.FailSafeTempCalls.Count > 0);

        Assert.Equal([80], monitor.FailSafeTempCalls);
    }

    [AvaloniaFact]
    public void AServiceThatDoesNotReportTheLimit_LocksTheSlider()
    {
        var (_, window, _, _) = Show(null);
        Assert.False(LimitSlider(window).IsEnabled);
    }

    [AvaloniaFact]
    public void TheAutostartSwitch_WritesTheEntry()
    {
        var (_, window, _, autostart) = Show(90);
        ToggleSwitch toggle = window.Find<ToggleSwitch>().Single(t => t.FindAncestorOfType<Border>()?.Name == "ProgramAutostart");

        toggle.IsChecked = true;

        Assert.True(autostart.State.Enabled);
    }

    [AvaloniaFact]
    public void AFailedWrite_SnapsTheSwitchBack_AndSaysSo()
    {
        var (_, window, _, autostart) = Show(90);
        autostart.FailWrites = true;
        ToggleSwitch toggle = window.Find<ToggleSwitch>().Single(t => t.FindAncestorOfType<Border>()?.Name == "ProgramAutostart");

        toggle.IsChecked = true;
        UiTestHelpers.PumpUntil(() => true);

        Assert.Single(autostart.Writes);
        Assert.False(toggle.IsChecked);
        Assert.Contains(window.Find<TextBlock>(), t => t.Text == "Der Autostart-Eintrag ließ sich nicht ändern." && t.IsEffectivelyVisible);
    }
}
