// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.App.Views;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;

namespace LinFan.App.UiTests;

/// <summary>
/// „Bei mehreren Sensoren zählt" in Settings › Airflow and in the setup assistant: building either writes no choice back
/// (the switch's first option is „Automatisch", the profile shows „Maximum"), and a click on the switch reaches the
/// controller.
/// </summary>
public class AirflowAggregationUiTests
{
    private const int TabSettings = 2;

    private static readonly CurveConfig CpuMax = new()
    {
        Id = AirflowTuneService.CpuCurveId,
        Name = "Airflow · CPU",
        SourceSensorIds = ["hwmon0/temp1", "hwmon0/temp2"],
        Aggregation = SensorAggregation.Max,
        Points = [new CurvePoint(30, 20), new CurvePoint(80, 100)],
    };

    private static readonly SensorReading[] Sensors =
    [
        new("hwmon0/temp1", "k10temp Tctl", SensorKind.Temperature, "°C", 60),
        new("hwmon0/temp2", "CPU Package", SensorKind.Temperature, "°C", 50),
    ];

    private static MonitorSnapshot SettingsSnapshot() => new("Verbunden", Sensors,
        [new FanReading("cpu", "CPU", 1200, 128, CanControl: true, ControlState: FanControlState.Curve, ControlCurveId: CpuMax.Id)],
        new AppConfig
        {
            Sensors =
            [
                new SensorConfig { SensorId = "hwmon0/temp1", Name = "k10temp Tctl" },
                new SensorConfig { SensorId = "hwmon0/temp2", Name = "CPU Package" },
            ],
            Fans = [new FanConfig { FanId = "cpu", Name = "CPU", Location = FanLocation.CpuCooler, AssignedCurveId = CpuMax.Id }],
            Curves = [CpuMax],
            Profiles =
            [
                new Profile { Id = "p1", Name = "Standard", Curves = [CpuMax], Assignments = [new ProfileAssignment("cpu", CpuMax.Id)] },
            ],
            ActiveProfileId = "p1",
        }, Connected: true);

    [AvaloniaFact]
    public void TheSettingsSwitch_WritesNothingBack_WhenBuilt_AndAClickReachesTheController()
    {
        // The editor is ready before the window exists: the switch is built with „Maximum" bound, not set later.
        var ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(SettingsSnapshot()));
        UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady);
        Assert.Equal(AirflowAggregation.Maximum, ctrl.Editor.SelectedAirflowAggregation.Value);
        var window = new MainWindow(ctrl) { Height = 1800 };
        window.Show();
        Assert.Single(window.Find<TabControl>()).SelectedIndex = TabSettings;
        ctrl.Settings.OpenSection(SettingsSection.Airflow);
        Dispatcher.UIThread.RunJobs();

        ListBox choice = Assert.Single(window.Find<ListBox>(), l => l.Name == "AirflowAggregationSwitch");
        Assert.True(choice.IsEffectivelyVisible);
        Assert.Equal(AirflowAggregation.Maximum, ctrl.Editor.SelectedAirflowAggregation.Value);
        Assert.Equal(AirflowAggregationOption.For(AirflowAggregation.Maximum), choice.SelectedItem);
        Assert.Empty(ctrl.Editor.AirflowAggregationChanges);
        Assert.False(ctrl.Editor.HasUnsavedChanges);
        Assert.True(choice.SelectionMode.HasFlag(SelectionMode.AlwaysSelected));

        choice.SelectedIndex = 0; // Automatisch
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(AirflowAggregation.Automatic, ctrl.Editor.SelectedAirflowAggregation.Value);
        AirflowAggregationRow row = Assert.Single(ctrl.Editor.AirflowAggregationChanges);
        Assert.Equal(("Maximum", "Mittelwert"), (row.FromText, row.ToText));
        Assert.Contains(window.Find<CheckBox>(), c => c.IsEffectivelyVisible && c.DataContext == row);
        Assert.False(ctrl.Editor.HasUnsavedChanges);
    }

    [AvaloniaFact]
    public void TheAssistantSwitch_WritesNothingBack_WhenBuilt()
    {
        var ctrl = new OnboardingController(
            sendStartCalibration: _ => Task.CompletedTask,
            sendCancelCalibration: () => Task.CompletedTask,
            sendConfig: _ => Task.FromResult(true),
            onClose: () => { });
        ctrl.Apply(new MonitorSnapshot("test", Sensors, [new FanReading("cpu", "CPU", 1200, 128, CanControl: true)],
            new AppConfig
            {
                Fans = [new FanConfig { FanId = "cpu", Name = "CPU", Location = FanLocation.CpuCooler }],
                Profiles = [new Profile { Id = "balanced", Name = "Ausgewogen", Curves = [CpuMax], Assignments = [] }],
            }, Connected: true), fresh: true);
        ctrl.CurrentStep = OnboardingStep.Airflow;

        var window = new OnboardingWindow { DataContext = ctrl };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        ListBox choice = Assert.Single(window.Find<ListBox>(), l => l.Name == "AggregationSwitch");
        Assert.True(choice.IsEffectivelyVisible);
        Assert.Equal(AirflowAggregation.Maximum, ctrl.SelectedAirflowAggregation.Value);
        Assert.Equal(AirflowAggregationOption.For(AirflowAggregation.Maximum), choice.SelectedItem);
        Assert.True(choice.SelectionMode.HasFlag(SelectionMode.AlwaysSelected));
        // Without a pick the choice still follows the profile of the chosen id.
        ctrl.SelectedProfile = ctrl.ProfileOptions.Single(p => p.Id == "silent");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(AirflowAggregation.Automatic, ctrl.SelectedAirflowAggregation.Value);
        Assert.Equal(AirflowAggregationOption.For(AirflowAggregation.Automatic), choice.SelectedItem);
        window.Close();
    }
}
