// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;
using Xunit;

namespace LinFan.App.Tests;

/// <summary>Settings › Airflow: „Bei mehreren Sensoren zählt" - derived from the target's role curves, a GUI draft otherwise.</summary>
public sealed class AirflowAggregationChoiceTests
{
    private sealed class SaveSink
    {
        public List<AppConfig> Saved { get; } = new();

        public Task<bool> SaveAsync(AppConfig config, IReadOnlyDictionary<string, byte> baseMinPwm)
        {
            Saved.Add(config);
            return Task.FromResult(true);
        }
    }

    private static CurveConfig CpuCurve(SensorAggregation aggregation) => new()
    {
        Id = AirflowTuneService.CpuCurveId,
        Name = "Airflow · CPU",
        SourceSensorIds = ["hwmon6/temp1", "hwmon6/temp2"],
        Aggregation = aggregation,
        Points = [new CurvePoint(30, 20), new CurvePoint(80, 100)],
    };

    // A CPU cooler on a role curve with two sensors in "default" (running); "other" has no role curve.
    private static MonitorSnapshot Snapshot(SensorAggregation cpuAggregation)
    {
        var config = new AppConfig
        {
            Sensors =
            [
                new SensorConfig { SensorId = "hwmon6/temp1", Name = "k10temp Tctl" },
                new SensorConfig { SensorId = "hwmon6/temp2", Name = "CPU Package" },
            ],
            Fans =
            [
                new FanConfig { FanId = "cpu", Name = "CPU", Location = FanLocation.CpuCooler, AssignedCurveId = AirflowTuneService.CpuCurveId },
            ],
            Curves = [CpuCurve(cpuAggregation)],
            Profiles =
            [
                new Profile
                {
                    Id = "default", Name = "Standard", Curves = [CpuCurve(cpuAggregation)],
                    Assignments = [new ProfileAssignment("cpu", AirflowTuneService.CpuCurveId)],
                },
                new Profile { Id = "other", Name = "Anderes", Curves = [], Assignments = [new ProfileAssignment("cpu", null)] },
            ],
            ActiveProfileId = "default",
        };
        return new MonitorSnapshot(
            "test",
            [
                new SensorReading("hwmon6/temp1", "k10temp Tctl", SensorKind.Temperature, "°C", 60),
                new SensorReading("hwmon6/temp2", "CPU Package", SensorKind.Temperature, "°C", 50),
            ],
            [new FanReading("cpu", "CPU", 1500, 128, true)],
            config);
    }

    private static AirflowRoleTile CpuTile(CurveEditorController ctrl) => ctrl.AirflowRoles[0];

    [Theory]
    [InlineData(SensorAggregation.Avg, AirflowAggregation.Automatic, "Mittelwert aus k10temp Tctl, CPU Package")]
    [InlineData(SensorAggregation.Max, AirflowAggregation.Maximum, "Höchster von k10temp Tctl, CPU Package")]
    public void TheChoice_FollowsTheTargetsRoleCurves_WithoutRows(
        SensorAggregation cpu, AirflowAggregation expected, string detail)
    {
        var ctrl = new CurveEditorController();
        ctrl.Initialize(Snapshot(cpu));

        Assert.Equal(expected, ctrl.SelectedAirflowAggregation.Value);
        Assert.Empty(ctrl.AirflowAggregationChanges);
        Assert.Equal(detail, CpuTile(ctrl).Detail);
        Assert.False(ctrl.HasUnsavedChanges);
    }

    [Fact]
    public void ADifferingPick_ShowsARow_AndWritesNothingYet()
    {
        var ctrl = new CurveEditorController();
        ctrl.Initialize(Snapshot(SensorAggregation.Avg));

        ctrl.SelectedAirflowAggregation = AirflowAggregationOption.For(AirflowAggregation.Maximum);

        AirflowAggregationRow row = Assert.Single(ctrl.AirflowAggregationChanges);
        Assert.Equal("CPU / Radiator · 2 Sensoren", row.Title);
        Assert.Equal(("Mittelwert", "Maximum"), (row.FromText, row.ToText));
        Assert.True(row.Apply);
        Assert.True(ctrl.HasAirflowChanges);
        Assert.Equal("1 Änderung", ctrl.AirflowChangesText);
        Assert.Equal("Höchster von k10temp Tctl, CPU Package", CpuTile(ctrl).Detail); // the tile shows what it would get
        Assert.False(ctrl.HasUnsavedChanges);
        Assert.Equal(SensorAggregation.Avg, ctrl.Curves.Single(c => c.Id == AirflowTuneService.CpuCurveId).Aggregation);

        row.Apply = false;
        Assert.Equal("Mittelwert aus k10temp Tctl, CPU Package", CpuTile(ctrl).Detail);
        Assert.False(ctrl.ApplyAirflowToTargetCommand.CanExecute(null));

        // Back to the value the profile shows: no change left.
        ctrl.SelectedAirflowAggregation = AirflowAggregationOption.For(AirflowAggregation.Automatic);
        Assert.Empty(ctrl.AirflowAggregationChanges);
    }

    [Fact]
    public async Task TheRow_GoesIntoTheTarget_AndIsSaved()
    {
        var sink = new SaveSink();
        var ctrl = new CurveEditorController(sink.SaveAsync);
        ctrl.Initialize(Snapshot(SensorAggregation.Avg));
        ctrl.SelectedAirflowAggregation = AirflowAggregationOption.For(AirflowAggregation.Maximum);

        ctrl.ApplyAirflowToTargetCommand.Execute(null);

        Assert.True(ctrl.HasUnsavedChanges);
        Assert.Equal(SensorAggregation.Max, ctrl.Curves.Single(c => c.Id == AirflowTuneService.CpuCurveId).Aggregation);
        Assert.Empty(ctrl.AirflowAggregationChanges); // the profile shows the pick now
        Assert.Equal(AirflowAggregation.Maximum, ctrl.SelectedAirflowAggregation.Value);

        await ctrl.SaveCommand.ExecuteAsync(null);
        AppConfig saved = Assert.Single(sink.Saved);
        Assert.Equal(SensorAggregation.Max, saved.Curves.Single(c => c.Id == AirflowTuneService.CpuCurveId).Aggregation);
    }

    [Fact]
    public void ANewProfile_TakesThePickedAggregation()
    {
        var ctrl = new CurveEditorController();
        ctrl.Initialize(Snapshot(SensorAggregation.Avg));
        ctrl.SelectedAirflowAggregation = AirflowAggregationOption.For(AirflowAggregation.Maximum);

        ctrl.CreateAirflowProfileCommand.Execute(null);

        ProfileRow created = ctrl.AirflowTarget!;
        Assert.NotEqual("default", created.Id);
        Assert.Equal(SensorAggregation.Max, created.Curves.Single(c => c.Id == AirflowTuneService.CpuCurveId).Aggregation);
        Assert.Equal(SensorAggregation.Avg,
            ctrl.Profiles.Single(p => p.Id == "default").Curves.Single(c => c.Id == AirflowTuneService.CpuCurveId).Aggregation);
    }

    [Fact]
    public void ThePick_HoldsPerTarget_AndNewRoleCurvesFollowIt()
    {
        var ctrl = new CurveEditorController();
        ctrl.Initialize(Snapshot(SensorAggregation.Avg));
        ctrl.SelectedAirflowAggregation = AirflowAggregationOption.For(AirflowAggregation.Maximum);

        // "other" has no role curve: derived automatic, its CPU template averages.
        ctrl.AirflowTarget = ctrl.Profiles.Single(p => p.Id == "other");
        Assert.Equal(AirflowAggregation.Automatic, ctrl.SelectedAirflowAggregation.Value);
        Assert.Empty(ctrl.AirflowAggregationChanges);
        Assert.Equal("Mittelwert aus k10temp Tctl, CPU Package", CpuTile(ctrl).Detail);

        // A pick there changes no existing curve, only the template it would add.
        ctrl.SelectedAirflowAggregation = AirflowAggregationOption.For(AirflowAggregation.Maximum);
        Assert.Empty(ctrl.AirflowAggregationChanges);
        Assert.Equal("Höchster von k10temp Tctl, CPU Package", CpuTile(ctrl).Detail);
        ctrl.ApplyAirflowToTargetCommand.Execute(null);
        Assert.Equal(SensorAggregation.Max,
            ctrl.Profiles.Single(p => p.Id == "other").Curves.Single(c => c.Id == AirflowTuneService.CpuCurveId).Aggregation);

        // The first target keeps its pick.
        ctrl.AirflowTarget = ctrl.Profiles.Single(p => p.Id == "default");
        Assert.Equal(AirflowAggregation.Maximum, ctrl.SelectedAirflowAggregation.Value);
        Assert.Single(ctrl.AirflowAggregationChanges);
    }
}
