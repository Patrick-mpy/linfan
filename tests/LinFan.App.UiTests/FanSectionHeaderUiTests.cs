// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.App.Views;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.UiTests;

/// <summary>
/// The position headers of Settings › Fans in the narrowest window (its MinWidth, 760 px): the structure that lets a
/// header wrap - its controls move below the name instead of squeezing it. Whether anything is clipped on screen is
/// judged elsewhere; here only how the header is built.
/// </summary>
public class FanSectionHeaderUiTests
{
    private const int TabSettings = 2;

    private static MonitorSnapshot FansInSeveralPositions() => new(
        "Verbunden",
        [new SensorReading("hwmon0/temp1", "CPU", SensorKind.Temperature, "°C", 45)],
        [
            new FanReading("cpu", "CPU", 1200, 128, CanControl: true, ControlState: FanControlState.Curve),
            new FanReading("front", "Front", 900, 100, CanControl: true, ControlState: FanControlState.Curve),
            new FanReading("rad", "Radiator", 1100, 110, CanControl: true, ControlState: FanControlState.Curve),
            new FanReading("rear", "Rear", 800, 90, CanControl: true, ControlState: FanControlState.HardwareAuto),
        ],
        new AppConfig
        {
            Sensors = [new SensorConfig { SensorId = "hwmon0/temp1", Name = "CPU" }],
            Fans =
            [
                new FanConfig { FanId = "cpu", Name = "CPU", Location = FanLocation.CpuCooler },
                new FanConfig { FanId = "front", Name = "Front", Location = FanLocation.CaseFrontIntake },
                new FanConfig { FanId = "rad", Name = "Radiator", Location = FanLocation.Radiator },
                new FanConfig { FanId = "rear", Name = "Rear", Hidden = true }, // the block „Nicht gesteuert"
            ],
        },
        Connected: true);

    private static (MainController Ctrl, MainWindow Window) NarrowFansSection()
    {
        var ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(FansInSeveralPositions()));
        var window = new MainWindow(ctrl) { Width = 700, Height = 1200 }; // clamped to the window's MinWidth
        window.Show();
        UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady && ctrl.Editor.FanLocationSections.Count >= 3);
        Assert.Single(window.Find<TabControl>()).SelectedIndex = TabSettings;
        ctrl.Settings.SelectedSectionItem = ctrl.Settings.Sections.Single(s => s.Section == SettingsSection.Fans);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(window.MinWidth, window.Bounds.Width);
        return (ctrl, window);
    }

    private static List<TextBlock> PositionNames(MainWindow window) =>
        window.Find<TextBlock>().Where(t => t.Classes.Contains("positionName") && t.IsEffectivelyVisible).ToList();

    [AvaloniaFact]
    public void InANarrowWindow_EveryPositionHeader_IsAWrappingRow_WithTheNameInItsFirstItem()
    {
        var (ctrl, window) = NarrowFansSection();

        List<TextBlock> names = PositionNames(window);
        Assert.Equal(ctrl.Editor.FanLocationSections.Count, names.Count);
        foreach (TextBlock name in names)
        {
            Border header = name.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("groupHeader"));
            WrapPanel wrap = Assert.IsType<WrapPanel>(header.Child);
            Control first = wrap.Children[0];
            Assert.True(first == name || first.IsVisualAncestorOf(name), $"„{name.Text}“ is not in the header's first item");
            // The section's own controls are further items of the wrap, never beside the name in its group.
            Assert.All(wrap.Children.Skip(1), c => Assert.False(c.IsVisualAncestorOf(name)));
        }
    }
}
