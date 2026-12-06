// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LinFan.App.Controllers;
using LinFan.App.Controls;
using LinFan.App.Services;
using LinFan.App.Views;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.UiTests;

/// <summary>
/// „Lüfter steuern statt ausblenden" in the real window: Settings › Lüfter gives a controllable fan the switch „Von
/// LinFan steuern" and a read-only fan the eye, the fans LinFan leaves alone stand in the folding block „Nicht gesteuert",
/// a pump's switch is locked on, the curve editor names a fan on hardware auto, the airflow schema marks it, and the
/// overview's control loop leaves it out.
/// </summary>
public class FanControlUiTests
{
    private const int TabCurves = 1;
    private const int TabSettings = 2;

    private static MonitorSnapshot Snapshot()
    {
        var curve = new CurveConfig
        {
            Id = "c1",
            Name = "Quiet",
            SourceSensorIds = ["hwmon0/temp1"],
            Points = [new CurvePoint(30, 20), new CurvePoint(80, 100)],
        };
        return new MonitorSnapshot(
            "Verbunden",
            [new SensorReading("hwmon0/temp1", "Tctl", SensorKind.Temperature, "°C", 50)],
            [
                new FanReading("cpu", "CPU", 1200, 128, CanControl: true, ControlState: FanControlState.Curve, ControlCurveId: "c1"),
                // Not saved as "not controlled" yet as far as the daemon goes: it still drives the fan.
                new FanReading("front", "Front", 900, 100, CanControl: true, ControlState: FanControlState.Curve, ControlCurveId: "c1"),
                new FanReading("pump", "Pump", 2400, 200, CanControl: true, ControlState: FanControlState.Curve),
                new FanReading("gpu", "GPU", 1500, 0, CanControl: false, ControlState: FanControlState.NotControllable),
                new FanReading("dead", "Dead", null, 0, CanControl: false, ControlState: FanControlState.NotControllable),
            ],
            new AppConfig
            {
                Sensors = [new SensorConfig { SensorId = "hwmon0/temp1", Name = "Tctl" }],
                Fans =
                [
                    new FanConfig { FanId = "cpu", Name = "CPU", Location = FanLocation.CpuCooler, AssignedCurveId = "c1" },
                    new FanConfig
                    {
                        FanId = "front", Name = "Front", Location = FanLocation.CaseFrontIntake, AssignedCurveId = "c1", Hidden = true,
                    },
                    new FanConfig { FanId = "pump", Name = "Pump", Location = FanLocation.Radiator, IsPump = true, MinPwm = 77 },
                    new FanConfig { FanId = "gpu", Name = "GPU", Location = FanLocation.GpuCooler },
                    new FanConfig { FanId = "dead", Name = "Dead", Hidden = true },
                ],
                Curves = [curve],
                Profiles =
                [
                    new Profile
                    {
                        Id = "p1", Name = "Standard", Curves = [curve],
                        Assignments = [new ProfileAssignment("cpu", "c1"), new ProfileAssignment("front", "c1")],
                    },
                ],
                ActiveProfileId = "p1",
            },
            Connected: true);
    }

    private static (MainController Ctrl, MainWindow Window) Show(SettingsSection? section = SettingsSection.Fans)
    {
        var ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(Snapshot()), pollInterval: TimeSpan.FromMilliseconds(10));
        var window = new MainWindow(ctrl) { Height = 1800 };
        window.Show();
        UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady);
        if (section is { } open)
        {
            Assert.Single(window.Find<TabControl>()).SelectedIndex = TabSettings;
            ctrl.Settings.OpenSection(open);
        }
        Dispatcher.UIThread.RunJobs();
        return (ctrl, window);
    }

    private static FanAssignRow Fan(MainController ctrl, string id) => ctrl.Editor.Fans.Single(f => f.FanId == id);

    private static FanLocationSection Block(MainController ctrl) => ctrl.Editor.FanLocationSections.Single(s => s.IsUnmanaged);

    private static T Named<T>(MainWindow window, FanAssignRow row, string name) where T : Control =>
        window.Find<T>().Single(c => c.Name == name && ReferenceEquals(c.DataContext, row));

    // A folded block does not even build its rows - "not on screen" either way.
    private static bool OnScreen<T>(MainWindow window, FanAssignRow row, string name) where T : Control =>
        window.Find<T>().Any(c => c.Name == name && ReferenceEquals(c.DataContext, row) && c.IsEffectivelyVisible);

    [AvaloniaFact]
    public void ControllableFans_HaveTheSwitch_ReadOnlyFans_KeepTheEye()
    {
        var (ctrl, window) = Show();
        Block(ctrl).IsOpen = true;
        Dispatcher.UIThread.RunJobs();

        foreach (FanAssignRow row in ctrl.Editor.Fans)
        {
            Assert.Equal(row.CanControl, Named<ToggleSwitch>(window, row, "FanControlSwitch").IsEffectivelyVisible);
            Assert.Equal(!row.CanControl, Named<Button>(window, row, "FanEyeButton").IsEffectivelyVisible);
        }

        ToggleSwitch front = Named<ToggleSwitch>(window, Fan(ctrl, "front"), "FanControlSwitch");
        Assert.False(front.IsChecked);
        Assert.Equal("Von LinFan steuern: Front", Avalonia.Automation.AutomationProperties.GetName(front));
        front.IsChecked = true; // as a click does
        Dispatcher.UIThread.RunJobs();
        Assert.True(Fan(ctrl, "front").Visible);
        Assert.True(ctrl.Editor.HasUnsavedChanges);
    }

    [AvaloniaFact]
    public void UnmanagedBlock_IsFolded_OpensWithItsToggle_AndWhenAFanIsSwitchedOff()
    {
        var (ctrl, window) = Show();
        FanAssignRow front = Fan(ctrl, "front");
        FanAssignRow cpu = Fan(ctrl, "cpu");
        Border block = window.Find<Border>().Single(b => b.Classes.Contains("groupSection") && b.DataContext is FanLocationSection { IsUnmanaged: true });
        ToggleButton toggle = block.GetVisualDescendants().OfType<ToggleButton>().Single(t => t.Name == "UnmanagedToggle");
        Assert.True(toggle.IsEffectivelyVisible);
        Assert.Equal(1, window.Find<ToggleButton>().Count(t => t.Name == "UnmanagedToggle" && t.IsEffectivelyVisible)); // only there

        // Folded: the header counts both, the rows and the note stay out of sight.
        Assert.False(OnScreen<ToggleSwitch>(window, front, "FanControlSwitch"));
        TextBlock note = block.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.Text == "LinFan steuert diese Lüfter nicht. Die Übersicht zeigt sie nicht, die Kurven überspringen sie. Die mit „Hardware-Auto“ zählen im Airflow weiter mit.");
        Assert.False(note.IsEffectivelyVisible);

        toggle.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(Block(ctrl).IsOpen);
        Assert.True(note.IsEffectivelyVisible);
        Assert.True(Named<ToggleSwitch>(window, front, "FanControlSwitch").IsEffectivelyVisible);
        StatusChip chip = Named<StatusChip>(window, front, "FanStateChip");
        Assert.True(chip.IsEffectivelyVisible);
        Assert.Equal("Hardware-Auto", chip.Text);
        Assert.Equal("ausgeblendet", Named<StatusChip>(window, Fan(ctrl, "dead"), "FanStateChip").Text);
        // No "Advanced" for a fan on hardware auto - a sentence instead. A hidden read-only fan keeps its note there.
        Assert.True(Named<TextBlock>(window, front, "UnmanagedNote").IsEffectivelyVisible);
        Assert.DoesNotContain(window.Find<ToggleButton>(),
            t => t.Classes.Contains("advHeader") && ReferenceEquals(t.DataContext, front) && t.IsEffectivelyVisible);
        Assert.False(Named<TextBlock>(window, Fan(ctrl, "dead"), "UnmanagedNote").IsEffectivelyVisible);

        toggle.IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(Block(ctrl).IsOpen);

        Named<ToggleSwitch>(window, cpu, "FanControlSwitch").IsChecked = false; // off by hand: it moves down, the block opens
        UiTestHelpers.PumpUntil(() => OnScreen<ToggleSwitch>(window, cpu, "FanControlSwitch"));
        Assert.True(Block(ctrl).IsOpen);
        Assert.Contains(cpu, Block(ctrl).Rows);
        Assert.True(Named<StatusChip>(window, cpu, "FanStateChip").IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public void Pump_SwitchIsLockedOn_AndSaysWhy()
    {
        var (ctrl, window) = Show();
        ToggleSwitch pump = Named<ToggleSwitch>(window, Fan(ctrl, "pump"), "FanControlSwitch");

        Assert.True(pump.IsEffectivelyVisible);
        Assert.True(pump.IsChecked);
        Assert.False(pump.IsEnabled);
        Assert.True(ToolTip.GetShowOnDisabled(pump));
        Assert.Equal("Eine Pumpe steuert LinFan immer - die automatische Regelung des Mainboards könnte sie sonst anhalten.", ToolTip.GetTip(pump));
    }

    [AvaloniaFact]
    public void BulkBar_StopsAndResumesControl()
    {
        var (ctrl, window) = Show();
        Fan(ctrl, "cpu").IsSelected = true;
        Dispatcher.UIThread.RunJobs();
        Button bulk = window.Find<Button>().Single(b => b.Name == "FanBulkControlButton");
        Assert.True(bulk.IsEffectivelyVisible);
        Assert.Equal("Nicht mehr steuern", UiTestHelpers.ButtonLabel(bulk));

        bulk.Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(Fan(ctrl, "cpu").Visible);
        Assert.Equal("Wieder steuern", UiTestHelpers.ButtonLabel(bulk));
        Assert.True(Block(ctrl).IsOpen);
    }

    [AvaloniaFact]
    public void CurveEditor_NamesTheFanOnHardwareAuto()
    {
        var (ctrl, window) = Show(section: null);
        Assert.Single(window.Find<TabControl>()).SelectedIndex = TabCurves;
        ctrl.Editor.Pane = CurveTabPane.Curve;
        Dispatcher.UIThread.RunJobs();

        TextBlock hint = window.Find<TextBlock>().Single(t => t.Name == "CurveUnmanagedHint");
        Assert.True(hint.IsEffectivelyVisible);
        Assert.Equal("„Front“ läuft gerade auf Hardware-Auto. Die Kurve überspringt ihn.", hint.Text);

        Fan(ctrl, "front").Visible = true;
        Dispatcher.UIThread.RunJobs();
        Assert.False(hint.IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public void Airflow_MarksTheFanOnHardwareAuto_InsteadOfItsBar()
    {
        var (ctrl, window) = Show(SettingsSection.Airflow);
        UiTestHelpers.PumpUntil(() => Fan(ctrl, "front").Manual.LivePercent is not null);
        Dispatcher.UIThread.RunJobs();

        Button front = window.Find<Button>().Single(b => b.DataContext is CaseFan { FanId: "front" });
        Button cpu = window.Find<Button>().Single(b => b.DataContext is CaseFan { FanId: "cpu" });
        Assert.DoesNotContain(window.Find<Button>(), b => b.DataContext is CaseFan { FanId: "dead" });

        TextBlock Mark(Button b) => b.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("caseFanHardwareAuto"));
        ProgressBar Bar(Button b) => b.GetVisualDescendants().OfType<ProgressBar>().Single();
        Assert.True(Mark(front).IsEffectivelyVisible);
        Assert.Equal("Hardware-Auto", Mark(front).Text);
        Assert.False(Bar(front).IsVisible); // the daemon still drives it until saved - the mark wins
        Assert.False(Mark(cpu).IsEffectivelyVisible);
        Assert.True(Bar(cpu).IsVisible);
    }

    [AvaloniaFact]
    public void Overview_LoopLeavesTheFanOut_AndTheCountNamesIt()
    {
        var (ctrl, _) = Show(section: null);
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Loops.Count == 1);

            Assert.Equal(["cpu"], ctrl.Loops.Single().Fans.Select(f => f.FanId));
            Assert.Equal("3 Lüfter · dazu 1 nicht gesteuert · Verlauf: letzte 60 Sek.", ctrl.Tiles.FanCountText);
        }
        finally { ctrl.Dispose(); }
    }
}
