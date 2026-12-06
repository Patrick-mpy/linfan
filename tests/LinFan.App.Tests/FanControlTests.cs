// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Ipc.Messages;

namespace LinFan.App.Tests;

/// <summary>
/// „Lüfter steuern statt ausblenden": for a controllable fan <see cref="FanConfig.Hidden"/> means LinFan does not control
/// it - its curve skips it, hardware auto runs it. Settings › Lüfter offers a switch for it (a read-only fan keeps the
/// eye), the curve editor names such a fan instead of counting it, the airflow page still counts it as moving air, and
/// the overview counts it apart.
/// </summary>
public sealed class FanControlTests
{
    private const string Sensor = "k10temp/temp1";

    private static readonly CurveConfig Quiet = new()
    {
        Id = "c1",
        Name = "Quiet",
        SourceSensorIds = [Sensor],
        Points = [new CurvePoint(30, 20), new CurvePoint(80, 100)],
    };

    /// <summary>
    /// CPU cooler on the curve, a front intake on the curve that is on hardware auto, a rear exhaust without one, and a
    /// read-only fan that is hidden.
    /// </summary>
    private static MonitorSnapshot Snapshot() => new(
        "test",
        [new SensorReading(Sensor, "Tctl", SensorKind.Temperature, "°C", 50)],
        [
            new FanReading("cpu", "CPU", 1200, 120, CanControl: true),
            new FanReading("front", "Front", 900, 100, CanControl: true),
            new FanReading("rear", "Rear", 800, 90, CanControl: true),
            new FanReading("dead", "Dead", null, 0, CanControl: false),
        ],
        new AppConfig
        {
            Sensors = [new SensorConfig { SensorId = Sensor, Name = "Tctl" }],
            Fans =
            [
                new FanConfig { FanId = "cpu", Name = "CPU", Location = FanLocation.CpuCooler },
                new FanConfig { FanId = "front", Name = "Front", Location = FanLocation.CaseFrontIntake, Hidden = true },
                new FanConfig { FanId = "rear", Name = "Rear", Location = FanLocation.CaseRearExhaust },
                new FanConfig { FanId = "dead", Name = "Dead", Location = FanLocation.CaseTopExhaust, Hidden = true },
            ],
            Curves = [Quiet],
            Profiles =
            [
                new Profile
                {
                    Id = "p1", Name = "Standard", Curves = [Quiet],
                    Assignments = [new ProfileAssignment("cpu", "c1"), new ProfileAssignment("front", "c1")],
                },
            ],
            ActiveProfileId = "p1",
        });

    private static CurveEditorController Editor()
    {
        var ctrl = new CurveEditorController(clock: new ManualClock());
        ctrl.Initialize(Snapshot());
        return ctrl;
    }

    private static FanAssignRow Fan(CurveEditorController ctrl, string id) => ctrl.Fans.Single(f => f.FanId == id);

    private static FanAssignRow Row(bool canControl = true, bool hidden = false, bool isPump = false,
                                    Func<string, Task>? sendAuto = null) =>
        new(new FanConfig { FanId = "hwmon7/pwm1", Name = "CPU", Hidden = hidden, IsPump = isPump, MinPwm = isPump ? (byte)77 : (byte)0 },
            selected: null, new ObservableCollection<CurveEditRow>(), canControl,
            sendManual: (_, _) => Task.CompletedTask, sendAuto: sendAuto);

    // --- The row ---------------------------------------------------------------------------------

    [Fact]
    public void ControllableFan_SwitchedOff_IsLeftToHardwareAuto_WithoutAdvanced()
    {
        FanAssignRow row = Row();
        Assert.False(row.IsUnmanaged);
        Assert.True(row.HasAdvanced);
        Assert.False(row.HasStateChip);
        Assert.True(row.CanToggleControl);
        Assert.Equal("Aus: Die Hardware regelt ihn selbst (Hardware-Auto).", row.ControlTooltip);
        Assert.Equal("Von LinFan steuern: CPU", row.ControlName);

        row.Visible = false;

        Assert.True(row.IsUnmanaged);
        Assert.True(row.InAirflow); // hardware auto still runs it
        Assert.False(row.HasAdvanced);
        Assert.True(row.HasStateChip);
        Assert.Equal("Hardware-Auto", row.StateChipText);
        Assert.Equal("Ein: LinFan regelt ihn.", row.ControlTooltip);
        Assert.True(row.ToConfig().Hidden); // persisted as before
    }

    [Fact]
    public void ReadOnlyFan_Hidden_IsOnlyHidden_KeepsAdvanced_AndLeavesTheAirflow()
    {
        FanAssignRow row = Row(canControl: false, hidden: true);

        Assert.False(row.IsUnmanaged);
        Assert.False(row.InAirflow);
        Assert.True(row.HasAdvanced); // the read-only note lives there
        Assert.Equal("ausgeblendet", row.StateChipText);
    }

    [Fact]
    public void SwitchingOff_ClosesAdvanced_AndEndsARunningManualTest()
    {
        var autos = new List<string>();
        FanAssignRow row = Row(sendAuto: id => { autos.Add(id); return Task.CompletedTask; });
        row.ShowAdvanced = true;
        row.Manual.IsActive = true;
        Assert.True(row.Manual.IsActive);

        row.Visible = false;

        Assert.False(row.ShowAdvanced);
        Assert.False(row.Manual.IsActive);
        Assert.Equal(["hwmon7/pwm1"], autos);
    }

    [Fact]
    public void Pump_LocksTheSwitch_On_WithTheReason()
    {
        FanAssignRow row = Row(isPump: true);

        Assert.True(row.Visible);
        Assert.False(row.CanToggleControl);
        Assert.Equal("Eine Pumpe steuert LinFan immer - die automatische Regelung des Mainboards könnte sie sonst anhalten.", row.ControlTooltip);

        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        row.IsPump = false;
        Assert.True(row.CanToggleControl);
        Assert.Contains(nameof(FanAssignRow.CanToggleControl), changed);
        Assert.Contains(nameof(FanAssignRow.ControlTooltip), changed);
    }

    [Fact]
    public void WhileItsCalibrationRuns_TheSwitchIsLocked_SoItsProgressAndCancelStay()
    {
        FanAssignRow row = Row();
        row.ApplyCalibration(new CalibrationStatus("hwmon7/pwm1", CalibrationPhase.Measuring, 128, 900,
            Running: true, Done: false, StartPwm: null, FailReason: null));

        Assert.False(row.CanToggleControl);
        Assert.Equal("Gesperrt, weil gerade eine Kalibrierung, Identifizierung oder Tacho-Kopplung läuft.", row.ControlTooltip);

        row.ApplyCalibration(new CalibrationStatus("hwmon7/pwm1", CalibrationPhase.Done, 0, 0,
            Running: false, Done: true, StartPwm: 96, FailReason: null));
        Assert.True(row.CanToggleControl);
    }

    // --- The editor ------------------------------------------------------------------------------

    [Fact]
    public void Switch_IsAnEditorEdit_WithUndo()
    {
        CurveEditorController ctrl = Editor();
        FanAssignRow front = Fan(ctrl, "front");

        front.Visible = true;
        Assert.True(ctrl.HasUnsavedChanges);
        Assert.True(ctrl.SettingsAreaDirty);

        ctrl.UndoCommand.Execute(null);
        Assert.False(front.Visible);
        Assert.False(ctrl.HasUnsavedChanges);
    }

    [Fact]
    public void ASearch_OpensTheBlockNotControlled_SoItsHitsShow()
    {
        CurveEditorController ctrl = Editor();
        FanLocationSection block = ctrl.FanLocationSections.Single(s => s.IsUnmanaged);
        Assert.False(block.IsOpen);

        ctrl.FanSearch = "Front";

        Assert.True(block.IsOpen);
        Assert.Contains(block.Rows, f => f.FanId == "front");
    }

    [Fact]
    public void ADropOnTheBlockNotControlled_ChangesNoPosition()
    {
        // The block has no position of its own: a drop that got past the view must not reset the fans to "Ohne Position".
        CurveEditorController ctrl = Editor();
        FanLocationSection block = ctrl.FanLocationSections.Single(s => s.IsUnmanaged);

        ctrl.SetFanLocations(["rear"], block);

        Assert.Equal(FanLocation.CaseRearExhaust, Fan(ctrl, "rear").Location.Value);
        Assert.False(ctrl.HasUnsavedChanges);
    }

    [Fact]
    public void Curve_NamesTheFanOnHardwareAuto_AndCountsItsTickLikeTheBlockHeaders()
    {
        CurveEditorController ctrl = Editor();
        Assert.Equal("c1", ctrl.SelectedCurve!.Id);

        // The assignment stays and can be removed in the list; the hint says that the curve skips it.
        Assert.Contains(ctrl.SelectedCurveFans, c => c.Fan.FanId == "front" && c.Assigned);
        Assert.Equal("2 Lüfter gewählt", ctrl.SelectedCurveFanCount);
        Assert.True(ctrl.HasSelectedCurveUnmanaged);
        Assert.Equal("„Front“ läuft gerade auf Hardware-Auto. Die Kurve überspringt ihn.", ctrl.SelectedCurveUnmanagedText);

        Fan(ctrl, "rear").Selected = ctrl.SelectedCurve;
        Fan(ctrl, "rear").Visible = false;
        Assert.Equal("„Front“, „Rear“ laufen gerade auf Hardware-Auto. Die Kurve überspringt sie.", ctrl.SelectedCurveUnmanagedText);

        Fan(ctrl, "front").Visible = true;
        Fan(ctrl, "rear").Selected = null;
        Assert.False(ctrl.HasSelectedCurveUnmanaged);
        Assert.Equal("", ctrl.SelectedCurveUnmanagedText);
        Assert.Equal("2 Lüfter gewählt", ctrl.SelectedCurveFanCount);
    }

    [Fact]
    public void Curve_WithOnlyFansOnHardwareAuto_IsInactive_AndSaysWhy()
    {
        CurveEditorController ctrl = Editor();
        CurveEditRow curve = ctrl.SelectedCurve!;
        Fan(ctrl, "front").MinPwm = 128; // a limit of a fan the curve skips does not shade the chart
        Assert.True(curve.IsActive);
        Assert.Null(curve.LowerLimit);

        Fan(ctrl, "cpu").Selected = null;

        Assert.False(curve.IsActive);
        Assert.Equal("Inaktiv: Die Lüfter dieser Kurve laufen gerade auf Hardware-Auto.", curve.ActivityHint);
    }

    // --- Airflow ---------------------------------------------------------------------------------

    [Fact]
    public void Airflow_FanOnHardwareAuto_StandsInTheSchema_AndCountsInTheBalance_ButGetsNoProposal()
    {
        CurveEditorController ctrl = Editor();

        List<CaseFan> fans = ctrl.AirflowZones.Concat(ctrl.AirflowTray).SelectMany(z => z.Fans).ToList();
        CaseFan front = fans.Single(f => f.FanId == "front");
        Assert.True(front.IsHardwareAuto);
        Assert.Equal("Front · Gehäuse vorn · Einlass · Hardware-Auto. Klick, um die Position zu ändern.", front.Tooltip);
        Assert.False(fans.Single(f => f.FanId == "rear").IsHardwareAuto);
        Assert.DoesNotContain(fans, f => f.FanId == "dead"); // a hidden read-only fan stays out

        // One intake (the front, on hardware auto) against one exhaust - without it there would be no intake at all.
        Assert.True(ctrl.AirflowBalance.HasCaseFans);
        Assert.Equal(50, ctrl.AirflowBalance.IntakePercent);
        Assert.DoesNotContain(ctrl.AirflowHints, h => h.Text.Contains("Kein Einlass"));

        Assert.DoesNotContain(ctrl.AirflowChanges, r => r.Change.FanId == "front");
        Assert.DoesNotContain(ctrl.AirflowUnchanged, u => u.StartsWith("Front"));
    }

    [Fact]
    public void Airflow_NoPositionHint_ForAFanOnHardwareAuto_PromisesNoDefaultCurve()
    {
        CurveEditorController ctrl = Editor();
        Fan(ctrl, "front").Location = FanLocationOption.For(FanLocation.Unspecified);

        Assert.Contains(ctrl.AirflowHints, h => h.Text == "„Front“ hat noch keine Position.");
        Assert.DoesNotContain(ctrl.AirflowHints, h => h.Text.Contains("Dead"));
    }

    [Fact]
    public void Airflow_AnUncalibratedFanOnHardwareAuto_IsNamed_ButCalibratingIsOfferedOnlyForAControlledOne()
    {
        // Its count-only weight is why the balance is an estimate; calibrating needs LinFan to control the fan.
        CurveEditorController ctrl = Editor();
        ctrl.IsConnected = true; // calibrating could start
        Fan(ctrl, "rear").Location = FanLocationOption.For(FanLocation.CpuCooler); // only the front counts now

        AirflowHintRow hint = ctrl.AirflowHints.Single(h => h.Text.Contains("nicht kalibriert", StringComparison.Ordinal));
        Assert.Equal("„Front“ ist nicht kalibriert. Die Druckbilanz ist deshalb nur nach Anzahl geschätzt.", hint.Text);
        Assert.False(hint.HasAction);

        Fan(ctrl, "rear").Location = FanLocationOption.For(FanLocation.CaseRearExhaust);
        hint = ctrl.AirflowHints.Single(h => h.Text.Contains("nicht kalibriert", StringComparison.Ordinal));
        Assert.Equal("„Rear“ kalibrieren", hint.ActionLabel); // two named, the controlled one offered
    }

    // --- Overview --------------------------------------------------------------------------------

    [Fact]
    public void OverviewTiles_CountTheFansOnHardwareAuto_AndNoCurveDrivesOnlyThem()
    {
        MonitorSnapshot snapshot = Snapshot();
        snapshot = snapshot with
        {
            Fans = [snapshot.Fans[0], snapshot.Fans[1], snapshot.Fans[3]], // cpu, front (hardware auto), dead (hidden, read-only)
            Config = snapshot.Config with
            {
                Fans = snapshot.Config.Fans.Select(f => f.FanId == "front" ? f with { AssignedCurveId = "c1" } : f).ToList(),
            },
        };

        OverviewTiles tiles = OverviewTiles.Build(snapshot, connected: true);

        Assert.Equal("1 Lüfter · dazu 1 nicht gesteuert · Verlauf: letzte 60 Sek.", tiles.FanCountText);
        Assert.Equal("Tctl", tiles.AverageDetail); // its only fan is skipped: not a curve sensor, just the sensor's name
    }
}
