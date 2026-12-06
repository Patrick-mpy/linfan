// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.Core.Models;
using Xunit;

namespace LinFan.App.Tests;

/// <summary>
/// The daemon rescans its hardware and adds fans and sensors while the GUI runs. The editor appends rows for them on the
/// live tick - and what the daemon detected is no user edit: neither unsaved nor an undo step, while pending edits stay.
/// </summary>
public sealed class CurveEditorDetectedHardwareTests
{
    private const string FanA = "hwmon7/pwm1";
    private const string FanB = "hwmon7/pwm2";
    private const string Temp = "hwmon6/temp1";
    private const string NewTemp = "hwmon8/temp1";
    private const string Rpm = "hwmon7/fan1";
    private const string NewRpm = "hwmon7/fan2";

    private sealed class Sink
    {
        public List<AppConfig> Saved { get; } = new();
        public List<(string Fan, string? Sensor)> TachPicks { get; } = new();
        public TaskCompletionSource<bool>? Pending { get; set; }

        public Task<bool> SaveAsync(AppConfig config, IReadOnlyDictionary<string, byte> baseMinPwm)
        {
            Saved.Add(config);
            return Pending?.Task ?? Task.FromResult(true);
        }
    }

    private static readonly CurveConfig Quiet = new()
    {
        Id = "c1",
        Name = "Quiet",
        SourceSensorIds = new[] { Temp },
        Points = new[] { new CurvePoint(30, 20), new CurvePoint(80, 100) },
    };

    private static readonly SensorReading TempReading = new(Temp, "k10temp Tctl", SensorKind.Temperature, "°C", 40);
    private static readonly SensorReading RpmReading = new(Rpm, "fan1", SensorKind.FanRpm, "RPM", 1200);
    private static readonly FanReading FanAReading = new(FanA, "pwm1", 1200, 120, true);
    private static readonly FanReading FanBReading = new(FanB, "pwm2", 900, 100, true);

    /// <summary>
    /// p1 (running) and p2 both drive fan A with c1 - and fan B, which the config knows (own name, start point,
    /// calibration) from an earlier run, with c1 in p1 and nothing in p2.
    /// </summary>
    private static AppConfig Config(bool knowsFanB = true, string? rpmSourceA = null)
    {
        var fans = new List<FanConfig>
        {
            new() { FanId = FanA, Name = "Front", MinPwm = 40, MaxPwm = 255, AssignedCurveId = "c1", RpmSource = rpmSourceA },
        };
        var p1 = new List<ProfileAssignment> { new(FanA, "c1") };
        var p2 = new List<ProfileAssignment> { new(FanA, "c1") };
        if (knowsFanB)
        {
            fans.Add(new FanConfig
            {
                FanId = FanB,
                Name = "Heck",
                MinPwm = 60,
                MaxPwm = 255,
                AssignedCurveId = "c1",
                Location = FanLocation.CaseRearExhaust,
                Calibration = new FanCalibration { StartPwm = 60, MinRpm = 400, MaxRpm = 1500 },
            });
            p1.Add(new ProfileAssignment(FanB, "c1"));
            p2.Add(new ProfileAssignment(FanB, null));
        }
        return new AppConfig
        {
            Curves = new[] { Quiet },
            Fans = fans,
            Sensors = new[] { new SensorConfig { SensorId = NewTemp, Name = "Wasser", Group = "Kühlung" } },
            SensorGroups = new[] { "Kühlung" },
            Profiles = new[]
            {
                new Profile { Id = "p1", Name = "Eins", Curves = new[] { Quiet }, Assignments = p1 },
                new Profile { Id = "p2", Name = "Zwei", Curves = new[] { Quiet }, Assignments = p2 },
            },
            ActiveProfileId = "p1",
        };
    }

    private static MonitorSnapshot Snapshot(AppConfig config, IEnumerable<FanReading> fans, params SensorReading[] extraSensors) =>
        new("test", new[] { TempReading, RpmReading }.Concat(extraSensors).ToList(), fans.ToList(), config);

    private static MonitorSnapshot OneFan(AppConfig config) => Snapshot(config, new[] { FanAReading });

    private static MonitorSnapshot TwoFans(AppConfig config) => Snapshot(config, new[] { FanAReading, FanBReading });

    private static (CurveEditorController Ctrl, ManualClock Clock, Sink Sink) Editor(AppConfig config)
    {
        var sink = new Sink();
        var clock = new ManualClock();
        var ctrl = new CurveEditorController(
            sink.SaveAsync,
            setFanTachometer: (fan, sensor) => { sink.TachPicks.Add((fan, sensor)); return Task.CompletedTask; },
            clock: clock)
        {
            IsConnected = true,
        };
        ctrl.Initialize(OneFan(config));
        ctrl.UpdateLive(OneFan(config), fresh: true);
        return (ctrl, clock, sink);
    }

    private static void Tick(CurveEditorController ctrl, ManualClock clock, MonitorSnapshot snapshot)
    {
        clock.AdvanceMs(1000);
        ctrl.UpdateLive(snapshot, fresh: true);
    }

    [Fact]
    public void A_fan_detected_later_gets_a_row_without_an_unsaved_change_or_an_undo_step()
    {
        AppConfig config = Config(knowsFanB: false);
        var (ctrl, clock, _) = Editor(config);
        Assert.Single(ctrl.Fans);

        Tick(ctrl, clock, TwoFans(config));

        FanAssignRow b = Assert.Single(ctrl.Fans, f => f.FanId == FanB);
        Assert.Same(b, ctrl.Fans[^1]); // appended
        Assert.Contains(b, ctrl.FilteredFans);
        Assert.Equal("Lüfter 1", b.DefaultName); // fan A has an own name
        Assert.Contains("900", b.LiveRpm);
        Assert.False(ctrl.HasUnsavedChanges);
        Assert.False(ctrl.UndoCommand.CanExecute(null));

        Tick(ctrl, clock, TwoFans(config)); // the next tick adds nothing more
        Assert.Equal(2, ctrl.Fans.Count);
        Assert.False(ctrl.HasUnsavedChanges);
    }

    [Fact]
    public void A_fan_the_config_knows_comes_back_with_its_entry_and_the_curve_the_running_profile_gave_it()
    {
        AppConfig config = Config();
        var (ctrl, clock, _) = Editor(config);

        Tick(ctrl, clock, TwoFans(config));

        FanAssignRow b = Assert.Single(ctrl.Fans, f => f.FanId == FanB);
        Assert.Equal("Heck", b.Name);
        Assert.Equal(60, b.MinPwm);
        Assert.Equal("c1", b.Selected?.Id);
        Assert.Contains(ctrl.SelectedCurveFans, c => c.Fan == b && c.Assigned);
        Assert.False(ctrl.HasUnsavedChanges);
        Assert.False(ctrl.UndoCommand.CanExecute(null));

        // The other profile listed the fan too: opening it is no change either.
        ctrl.SelectedProfile = ctrl.Profiles.Single(p => p.Id == "p2");
        Assert.Null(b.Selected);
        Assert.False(ctrl.HasUnsavedChanges);
        ctrl.SelectedProfile = ctrl.Profiles.Single(p => p.Id == "p1");
        Assert.Equal("c1", b.Selected?.Id);
        Assert.False(ctrl.HasUnsavedChanges);
    }

    [Fact]
    public async Task A_pending_edit_stays_unsaved_and_the_save_carries_it_with_the_new_fan()
    {
        AppConfig config = Config();
        var (ctrl, clock, sink) = Editor(config);
        ctrl.Curves.Single().Name = "Leise";
        Assert.True(ctrl.HasUnsavedChanges);

        Tick(ctrl, clock, TwoFans(config));

        Assert.True(ctrl.HasUnsavedChanges);
        await ctrl.SaveCommand.ExecuteAsync(null);
        AppConfig saved = sink.Saved.Single();
        Assert.Equal("Leise", saved.Curves.Single().Name);
        FanConfig b = Assert.Single(saved.Fans, f => f.FanId == FanB);
        Assert.Equal("c1", b.AssignedCurveId);
        Assert.Equal(60, b.MinPwm);
        Assert.Contains(saved.Profiles.Single(p => p.Id == "p1").Assignments, a => a == new ProfileAssignment(FanB, "c1"));
        Assert.False(ctrl.HasUnsavedChanges);
    }

    [Fact]
    public void Undo_and_discard_after_a_detection_keep_the_new_row_and_end_clean()
    {
        AppConfig config = Config();
        var (ctrl, clock, _) = Editor(config);
        ctrl.Curves.Single().Name = "Leise";
        Tick(ctrl, clock, TwoFans(config));

        ctrl.UndoCommand.Execute(null);
        Assert.Equal("Quiet", ctrl.Curves.Single().Name);
        FanAssignRow b = Assert.Single(ctrl.Fans, f => f.FanId == FanB);
        Assert.Equal("Heck", b.Name);
        Assert.Equal("c1", b.Selected?.Id);
        Assert.False(ctrl.HasUnsavedChanges);

        ctrl.RedoCommand.Execute(null);
        Assert.True(ctrl.HasUnsavedChanges);
        ctrl.RevertCommand.Execute(null);
        Assert.Equal("Quiet", ctrl.Curves.Single().Name);
        Assert.Equal(60, ctrl.Fans.Single(f => f.FanId == FanB).MinPwm);
        Assert.False(ctrl.HasUnsavedChanges);
    }

    [Fact]
    public async Task A_fan_detected_while_a_save_is_on_its_way_is_appended_after_it_without_an_unsaved_change()
    {
        AppConfig config = Config();
        var (ctrl, clock, sink) = Editor(config);
        ctrl.Curves.Single().Name = "Leise";
        sink.Pending = new TaskCompletionSource<bool>();

        Task save = ctrl.SaveCommand.ExecuteAsync(null);
        Tick(ctrl, clock, TwoFans(config));
        Assert.Single(ctrl.Fans); // waits for the save
        sink.Pending.SetResult(true);
        await save;
        Assert.False(ctrl.HasUnsavedChanges);

        Tick(ctrl, clock, TwoFans(config));
        Assert.Equal(2, ctrl.Fans.Count);
        Assert.False(ctrl.HasUnsavedChanges);
    }

    [Fact]
    public void A_speed_sensor_detected_later_can_be_picked_and_resolves_a_coupling_without_a_command()
    {
        AppConfig config = Config(knowsFanB: false, rpmSourceA: NewRpm);
        var (ctrl, clock, sink) = Editor(config);
        FanAssignRow a = ctrl.Fans.Single();
        Assert.Null(a.SelectedTach); // coupled to a sensor that is not there
        a.ShowTachChoices = true;

        var newRpm = new SensorReading(NewRpm, "fan2", SensorKind.FanRpm, "RPM", 800);
        Tick(ctrl, clock, Snapshot(config, new[] { FanAReading }, newRpm));

        Assert.Equal(NewRpm, ctrl.AvailableTachSensors[^1].Id);
        Assert.Null(ctrl.AvailableTachSensors[0].Id); // „Automatisch" stays first
        Assert.Equal(NewRpm, a.SelectedTach?.Id);
        Assert.Contains(a.TachChoices, c => c.Option.Id == NewRpm); // the open list took it in
        Assert.Empty(sink.TachPicks);
        Assert.False(ctrl.HasUnsavedChanges);
        Assert.False(ctrl.UndoCommand.CanExecute(null));
    }

    [Fact]
    public void A_temperature_sensor_detected_later_is_listed_and_offered_as_a_curve_source()
    {
        AppConfig config = Config(knowsFanB: false);
        var (ctrl, clock, _) = Editor(config);

        var water = new SensorReading(NewTemp, "Wasser", SensorKind.Temperature, "°C", 31, Label: "temp1");
        Tick(ctrl, clock, Snapshot(config, new[] { FanAReading }, water));

        SensorOption sensor = Assert.Single(ctrl.Sensors, s => s.Id == NewTemp);
        Assert.Equal("Kühlung", sensor.Group); // from the daemon's entry
        Assert.Contains(sensor, ctrl.VisibleSensors);
        Assert.Contains(sensor, ctrl.FilteredSensors);
        Assert.NotEmpty(sensor.GroupMenu);
        Assert.Contains(ctrl.Curves.Single().SensorChecks, c => c.Sensor == sensor && !c.Selected);
        Assert.False(ctrl.HasUnsavedChanges);
        Assert.False(ctrl.UndoCommand.CanExecute(null));

        // Picking it is an edit of its own.
        ctrl.Curves.Single().SensorChecks.Single(c => c.Sensor == sensor).Selected = true;
        Assert.True(ctrl.HasUnsavedChanges);
    }

    /// <summary>
    /// A curve source the daemon does not detect right now keeps a check marked as such - a save carries it, and once the
    /// sensor is detected the real sensor takes its place, picked, with nothing unsaved.
    /// </summary>
    [Fact]
    public async Task A_curve_source_not_detected_at_load_survives_a_save_and_is_picked_once_detected()
    {
        CurveConfig mixed = Quiet with { SourceSensorIds = new[] { NewTemp, Temp } };
        AppConfig config = Config(knowsFanB: false) with
        {
            Curves = new[] { mixed },
            Profiles = Config(knowsFanB: false).Profiles.Select(p => p with { Curves = new[] { mixed } }).ToList(),
        };
        var (ctrl, clock, sink) = Editor(config);
        CurveEditRow curve = ctrl.Curves.Single();
        Assert.Contains(curve.SensorChecks, c => c.Sensor.Id == NewTemp && c.Selected && !ctrl.Sensors.Contains(c.Sensor));
        Assert.False(ctrl.HasUnsavedChanges);

        curve.Name = "Leise";
        await ctrl.SaveCommand.ExecuteAsync(null);
        Assert.Equal(new[] { NewTemp, Temp }, sink.Saved.Single().Curves.Single().SourceSensorIds);

        var water = new SensorReading(NewTemp, "Wasser", SensorKind.Temperature, "°C", 31, Label: "temp1");
        Tick(ctrl, clock, Snapshot(config, new[] { FanAReading }, water));

        SensorCheck detected = Assert.Single(curve.SensorChecks, c => c.Sensor.Id == NewTemp);
        Assert.True(detected.Selected);
        Assert.Contains(detected.Sensor, ctrl.Sensors); // the real sensor took the marked check's place
        Assert.Equal(new[] { NewTemp, Temp }, curve.ToConfig().SourceSensorIds);
        Assert.False(ctrl.HasUnsavedChanges);
    }

    [Fact]
    public void The_history_takes_the_new_rows_in_so_an_edit_set_back_leaves_no_step()
    {
        // Without the rows in the history's capture, the edit's start state would lack fan B and the burst would stay a
        // step even though the user set everything back.
        AppConfig config = Config();
        var (ctrl, clock, _) = Editor(config);
        Tick(ctrl, clock, TwoFans(config));

        CurveEditRow curve = ctrl.Curves.Single();
        decimal before = curve.Hysteresis;
        curve.Hysteresis = before + 1;
        clock.AdvanceMs(100);
        curve.Hysteresis = before;
        Tick(ctrl, clock, TwoFans(config));

        Assert.False(ctrl.UndoCommand.CanExecute(null));
        Assert.False(ctrl.HasUnsavedChanges);
    }

    [Fact]
    public void Undo_after_a_detected_temperature_sensor_keeps_its_group()
    {
        AppConfig config = Config(knowsFanB: false);
        var (ctrl, clock, _) = Editor(config);
        ctrl.Curves.Single().Name = "Leise";
        var water = new SensorReading(NewTemp, "Wasser", SensorKind.Temperature, "°C", 31, Label: "temp1");
        Tick(ctrl, clock, Snapshot(config, new[] { FanAReading }, water));

        ctrl.UndoCommand.Execute(null);

        Assert.Equal("Kühlung", ctrl.Sensors.Single(s => s.Id == NewTemp).Group);
        Assert.False(ctrl.HasUnsavedChanges);
    }

    [Fact]
    public void A_fan_detected_while_another_profile_is_open_takes_that_profiles_assignment()
    {
        AppConfig config = Config();
        var (ctrl, clock, _) = Editor(config);
        ctrl.SelectedProfile = ctrl.Profiles.Single(p => p.Id == "p2");

        Tick(ctrl, clock, TwoFans(config));

        FanAssignRow b = ctrl.Fans.Single(f => f.FanId == FanB);
        Assert.Null(b.Selected); // p2 gives it no curve
        Assert.False(ctrl.HasUnsavedChanges);
        ctrl.SelectedProfile = ctrl.Profiles.Single(p => p.Id == "p1");
        Assert.Equal("c1", b.Selected?.Id);
        Assert.False(ctrl.HasUnsavedChanges);
    }

    [Fact]
    public void Without_profiles_a_detected_fan_takes_the_curve_of_its_config_entry()
    {
        AppConfig config = Config() with { Profiles = [], ActiveProfileId = null };
        var (ctrl, clock, _) = Editor(config);

        Tick(ctrl, clock, TwoFans(config));

        Assert.Equal("c1", ctrl.Fans.Single(f => f.FanId == FanB).Selected?.Id);
        Assert.False(ctrl.HasUnsavedChanges);
        Assert.False(ctrl.UndoCommand.CanExecute(null));
    }
}
