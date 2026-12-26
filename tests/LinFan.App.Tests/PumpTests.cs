// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using LinFan.App.Controllers;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;
using Xunit;

namespace LinFan.App.Tests;

/// <summary>
/// The water-pump marking in the GUI: the IPC mapping both ways (un-marking must reach the daemon as an explicit
/// false), the overview's hints for a stopped, latched or unwatched pump, the settings row's switch, floor and
/// speed-sensor pin, and the hardware dialog's warning before a pump's entry is removed.
/// </summary>
public sealed class PumpTests
{
    // --- IPC mapping ------------------------------------------------------------------------------

    private static AppConfig ConfigWith(bool isPump) => new()
    {
        Fans = new[] { new FanConfig { FanId = "hwmon2/pwm1", IsPump = isPump } },
    };

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ToIpc_AlwaysSendsIsPumpExplicitly_SoUnmarkingReachesTheDaemon(bool isPump, bool withDaemonOwned)
    {
        IpcFanAssignment fan = Assert.Single(IpcLiveMonitor.ToIpcConfig(ConfigWith(isPump), withDaemonOwned).Fans);

        Assert.Equal(isPump, fan.IsPump); // never null: the daemon would keep its own value then
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(null, false)] // a daemon that predates the field
    public void FromIpc_ReadsIsPump(bool? sent, bool read)
    {
        var wire = new IpcConfig(Array.Empty<IpcCurve>(), new[] { new IpcFanAssignment("f1", "", 0, 255, IsPump: sent) },
            Array.Empty<IpcSensorName>(), Array.Empty<IpcProfile>(), ActiveProfileId: null);

        Assert.Equal(read, Assert.Single(IpcLiveMonitor.Convert(Snapshot(config: wire)).Config.Fans).IsPump);
    }

    [Fact]
    public void TheMarkingSurvivesTheRoundTrip_AndTheExportPath()
    {
        foreach (bool withDaemonOwned in new[] { false, true })
        {
            IpcConfig wire = IpcLiveMonitor.ToIpcConfig(ConfigWith(true), withDaemonOwned);
            Assert.True(Assert.Single(IpcLiveMonitor.Convert(Snapshot(config: wire)).Config.Fans).IsPump);
        }
    }

    [Fact]
    public void UnwatchedPumps_AreReadAsAList_NullWhenNoneOrNotReported()
    {
        Assert.Equal(new[] { "p1", "p2" }, IpcLiveMonitor.Convert(Snapshot(unwatched: new[] { "p1", "p2" })).UnwatchedPumps);
        Assert.Null(IpcLiveMonitor.Convert(Snapshot(unwatched: Array.Empty<string>())).UnwatchedPumps);
        Assert.Null(IpcLiveMonitor.Convert(Snapshot(unwatched: null)).UnwatchedPumps);
    }

    [Fact]
    public void LatchedPumps_AreReadAsAList_NullWhenNoneOrNotReported()
    {
        Assert.Equal(new[] { "p1", "p2" }, IpcLiveMonitor.Convert(Snapshot(latched: new[] { "p1", "p2" })).LatchedPumps);
        Assert.Null(IpcLiveMonitor.Convert(Snapshot(latched: Array.Empty<string>())).LatchedPumps);
        Assert.Null(IpcLiveMonitor.Convert(Snapshot(latched: null)).LatchedPumps);
    }

    [Fact]
    public async Task Acknowledging_SendsTheCommandWithTheFanId()
    {
        var client = new RecordingIpcClient();
        await using IpcLiveMonitor monitor = await RecordingIpcClient.ConnectedMonitorAsync(client);

        await monitor.SendAcknowledgePumpStopAsync("hwmon7/pwm1");

        IpcCommand sent = Assert.Single(client.Sent);
        Assert.Equal((IpcCommand.AcknowledgePumpStop, "hwmon7/pwm1"), (sent.Command, sent.Target));
    }

    private static IpcSnapshot Snapshot(IpcConfig? config = null, IReadOnlyList<string>? unwatched = null,
                                        IReadOnlyList<string>? latched = null) =>
        new(DaemonStatus.Active, DryRun: false, 40, Array.Empty<IpcSensor>(), Array.Empty<IpcFan>(),
            Config: config, UnwatchedPumps: unwatched, LatchedPumps: latched);

    // --- overview hints ---------------------------------------------------------------------------

    private static MonitorSnapshot Snap(bool dryRun = false, FailSafeState? failSafe = null,
                                        IReadOnlyList<string>? unwatched = null, bool pumpHidden = false,
                                        IReadOnlyList<string>? latched = null) =>
        new("ok", Array.Empty<SensorReading>(),
            new[] { new FanReading("p1", "Pump", 1200, 255, CanControl: true) },
            new AppConfig
            {
                Fans = new[]
                {
                    new FanConfig
                    {
                        FanId = "p1", IsPump = true, Hidden = pumpHidden,
                        Calibration = new FanCalibration { StartPwm = 51, MinRpm = 300, MaxRpm = 1800 },
                    },
                },
            },
            Connected: true, DryRun: dryRun, FailSafe: failSafe, UnwatchedPumps: unwatched, LatchedPumps: latched);

    [Fact]
    public void PumpStopped_IsCritical_AndSaysAllFansRunAtFullSpeed()
    {
        OverviewHint hint = Assert.Single(OverviewHints.Build(Snap(failSafe: FailSafeState.PumpStopped), ConnectionProblem.None));

        Assert.Equal("failSafe", hint.Key);
        Assert.Equal(HintSeverity.Critical, hint.Severity);
        Assert.Equal("Pumpe steht - alle Lüfter laufen auf voller Drehzahl, bis sie wieder dreht.", hint.Text);
    }

    [Fact]
    public void PumpStopped_InADryRun_OnlyReports_AndWritesNothing()
    {
        IReadOnlyList<OverviewHint> hints = OverviewHints.Build(
            Snap(dryRun: true, failSafe: FailSafeState.PumpStopped), ConnectionProblem.None);

        Assert.Equal(new[] { "failSafe", "dryRun" }, hints.Select(h => h.Key));
        Assert.Equal(HintSeverity.Critical, hints[0].Severity);
        Assert.Equal("Eine Pumpe steht - im Dry-Run meldet der Fail-Safe das nur und schreibt nichts.", hints[0].Text);
    }

    [Fact]
    public void AnUnwatchedPump_GetsAnInfoHint_ThatLeadsToTheFansSettings()
    {
        OverviewHint hint = Assert.Single(OverviewHints.Build(Snap(unwatched: new[] { "p1" }), ConnectionProblem.None));

        Assert.Equal("pumpUnwatched:p1", hint.Key);
        Assert.Equal(HintSeverity.Info, hint.Severity);
        Assert.Equal("Pumpe „Pump“ wird nicht überwacht - Drehzahl-Sensor fest zuordnen.", hint.Text);
        Assert.Equal(HintAction.OpenFanSettings, hint.Action);
        Assert.Equal("p1", hint.Target);
        Assert.False(hint.NeedsDaemon); // opening the settings works offline as well
    }

    [Fact]
    public void AnUnwatchedPump_IsReportedHidden_AndOncePerPump()
    {
        MonitorSnapshot snap = Snap(unwatched: new[] { "p1", "p1" }, pumpHidden: true);

        Assert.Single(OverviewHints.Build(snap, ConnectionProblem.None), h => h.Key == "pumpUnwatched:p1");
    }

    [Fact]
    public void AnUnwatchedPump_IsNotListedOffline_TheFrozenStateCouldBeStale()
    {
        OverviewHint hint = Assert.Single(OverviewHints.Build(Snap(unwatched: new[] { "p1" }), ConnectionProblem.Unreachable));

        Assert.Equal("offline", hint.Key);
    }

    [Fact]
    public void NoUnwatchedPumps_NoHint()
    {
        Assert.Empty(OverviewHints.Build(Snap(unwatched: null), ConnectionProblem.None));
    }

    [Fact]
    public void ALatchedPump_GetsAWarning_ThatAcknowledgesTheStop()
    {
        OverviewHint hint = Assert.Single(OverviewHints.Build(Snap(latched: new[] { "p1" }), ConnectionProblem.None));

        Assert.Equal("pumpLatched:p1", hint.Key);
        Assert.Equal(HintSeverity.Notice, hint.Severity);
        Assert.Equal("Pumpe „Pump“ ist stehen geblieben und läuft seitdem auf 100 %. Prüf ihren Anschluss. Mit "
                     + "„Bestätigen“ kehrt sie zu ihrer Kurve zurück.", hint.Text);
        Assert.Equal(HintAction.AcknowledgePumpStop, hint.Action);
        Assert.Equal("p1", hint.Target);
        Assert.Equal("Bestätigen", hint.ActionLabel);
        Assert.True(hint.NeedsDaemon); // the command goes to the daemon: locked while offline
    }

    [Fact]
    public void ALatchedPump_InADryRun_IsOnlyReported()
    {
        OverviewHint hint = OverviewHints.Build(Snap(dryRun: true, latched: new[] { "p1" }), ConnectionProblem.None)
            .Single(h => h.Key == "pumpLatched:p1");

        Assert.Equal("Pumpe „Pump“ ist stehen geblieben. Im Dry-Run hält LinFan sie nicht auf 100 %, es meldet das nur. "
                     + "„Bestätigen“ beendet die Meldung.", hint.Text);
        Assert.Equal(HintAction.AcknowledgePumpStop, hint.Action);
    }

    [Fact]
    public void EveryLatchedPump_GetsItsOwnHint_HiddenOnesIncluded_AndOnce()
    {
        // "p9" is not in the live list: the hint names it by its id.
        MonitorSnapshot snap = Snap(latched: new[] { "p1", "p9", "p1" }, pumpHidden: true);

        IReadOnlyList<OverviewHint> hints = OverviewHints.Build(snap, ConnectionProblem.None);

        Assert.Equal(new[] { "pumpLatched:p1", "pumpLatched:p9" }, hints.Select(h => h.Key));
        Assert.Contains("„p9“", hints[1].Text);
    }

    [Fact]
    public void NoLatchedPumps_NoHint()
    {
        Assert.Empty(OverviewHints.Build(Snap(latched: null), ConnectionProblem.None));
        Assert.Empty(OverviewHints.Build(Snap(latched: Array.Empty<string>()), ConnectionProblem.None));
    }

    [Fact]
    public void ALatchedPump_IsNotListedOffline_TheFrozenStateCouldBeStale()
    {
        OverviewHint hint = Assert.Single(OverviewHints.Build(Snap(latched: new[] { "p1" }), ConnectionProblem.Unreachable));

        Assert.Equal("offline", hint.Key);
    }

    /// <summary>
    /// A pump held at full speed after it stood is no fail-safe of the machine (the other fans run their curves): its own
    /// label in the warning tone, pointing to „Bestätigen“ - not the red „Fail-Safe“, not hardware auto.
    /// </summary>
    [Fact]
    public void TheFanTable_ShowsALatchedPump_AsFullSpeedAfterAStandstill_NotAsAFailSafe()
    {
        MonitorSnapshot snap = Snap(latched: new[] { "p1" });
        FanReading fan = new("p1", "Pump", 3000, 255, CanControl: true, ControlState: FanControlState.FailSafe);

        FanControl control = FanControlResolver.Resolve(fan, snap, connected: true);

        Assert.Equal(FanControlState.FailSafe, control.State);
        Assert.Equal("Volle Drehzahl (nach Stillstand)", control.Label);
        Assert.Equal(ControlTone.Warning, control.Tone);
        Assert.Equal("Diese Pumpe ist stehen geblieben und läuft seitdem auf voller Drehzahl. Prüf ihren Anschluss - mit "
                     + "„Bestätigen“ in der Übersicht kehrt sie zu ihrer Kurve zurück.", control.Tooltip);
    }

    [Fact]
    public void ALatchedPump_InADryRun_IsNotClaimedToRunAtFullSpeed()
    {
        MonitorSnapshot snap = Snap(dryRun: true, latched: new[] { "p1" });
        FanReading fan = new("p1", "Pump", 3000, 128, CanControl: true, ControlState: FanControlState.FailSafe);

        FanControl control = FanControlResolver.Resolve(fan, snap, connected: true);

        Assert.Equal("Stillstand (Dry-Run)", control.Label);
        Assert.Equal(ControlTone.Warning, control.Tone);
        Assert.Contains("Im Dry-Run hält LinFan sie nicht auf voller Drehzahl", control.Tooltip);
    }

    [Theory]
    [InlineData(FailSafeState.OverTemperature)]
    [InlineData(FailSafeState.PumpStopped)]
    public void ALatchedPump_UnderAFailSafeOfTheMachine_KeepsTheRedLabel(FailSafeState failSafe)
    {
        MonitorSnapshot snap = Snap(failSafe: failSafe, latched: new[] { "p1" });
        FanReading fan = new("p1", "Pump", 3000, 255, CanControl: true, ControlState: FanControlState.FailSafe);

        FanControl control = FanControlResolver.Resolve(fan, snap, connected: true);

        Assert.Equal("Fail-Safe", control.Label);
        Assert.Equal(ControlTone.Danger, control.Tone);
        Assert.DoesNotContain("Kurve zurück", control.Tooltip); // the machine's fail-safe holds it after an acknowledgement
    }

    [Fact]
    public void ANotLatchedFan_InAFailSafe_KeepsTheRedLabel_WhileAPumpIsLatched()
    {
        MonitorSnapshot snap = Snap(latched: new[] { "p1" });
        FanReading fan = new("f2", "Case Fan", 1200, 255, CanControl: true, ControlState: FanControlState.FailSafe);

        Assert.Equal("Fail-Safe", FanControlResolver.Resolve(fan, snap, connected: true).Label);
    }

    [Fact]
    public void TheFanTable_ExplainsAPumpStopFailSafe_AsFullSpeed_NotHardwareAuto()
    {
        MonitorSnapshot snap = Snap(failSafe: FailSafeState.PumpStopped);
        FanReading fan = new("p1", "Pump", 0, 255, CanControl: true, ControlState: FanControlState.FailSafe);

        FanControl control = FanControlResolver.Resolve(fan, snap, connected: true);

        Assert.Contains("Pumpe", control.Tooltip);
        Assert.DoesNotContain("Hardware-Auto", control.Tooltip);
    }

    // --- the settings row -------------------------------------------------------------------------

    private static FanAssignRow Row(bool isPump = false, byte minPwm = 0, string? rpmSource = null, string? calTach = null,
                                    bool canControl = true, List<(string FanId, string? SensorId)>? sets = null,
                                    Func<FanAssignRow, string, string>? tachOwner = null) =>
        new(new FanConfig
        {
            FanId = "hwmon7/pwm1",
            Name = "Pump",
            IsPump = isPump,
            MinPwm = minPwm,
            RpmSource = rpmSource,
            Calibration = calTach is null ? null : new FanCalibration { StartPwm = 90, Tachometer = calTach },
        },
            selected: null, new ObservableCollection<CurveEditRow>(), canControl,
            sendSetTach: sets is null ? null : (id, sensor) => { sets.Add((id, sensor)); return Task.CompletedTask; },
            availableTachSensors: new ObservableCollection<TachSensorOption>
            {
                new(null, "Automatisch (Hardware)"),
                new("hwmon7/fan1", "Fan 1"),
            })
        {
            TachOwner = tachOwner,
        };

    [Fact]
    public void ThePumpsRow_SpeaksOfThePump_InMinsTooltipAndTheCalibrationBlock()
    {
        FanAssignRow row = Row();
        Assert.Equal("Untergrenze: der Lüfter wird nie unter diese Leistung geregelt (Anlaufpunkt).", row.MinTooltip);
        Assert.Equal("Ab wann der Lüfter anläuft und welcher Sensor seine Drehzahl misst.", row.CalibrationDesc);

        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        row.IsPump = true;

        Assert.Contains(nameof(FanAssignRow.MinTooltip), changed);
        Assert.Contains(nameof(FanAssignRow.CalibrationDesc), changed);
        Assert.Equal("Untergrenze: die Pumpe wird nie unter diese Leistung geregelt (mindestens 30 %).", row.MinTooltip);
        Assert.Equal("Ab wann die Pumpe anläuft und welcher Sensor ihre Drehzahl misst.", row.CalibrationDesc);
    }

    /// <summary>Max, calibrate and couple say pump on a pump's row - none of them calls it a fan.</summary>
    [Fact]
    public void ThePumpsRow_SpeaksOfThePump_InMaxCalibrateAndCoupleTooltips()
    {
        FanAssignRow row = Row();
        Assert.Contains("der Lüfter", row.MaxTooltip);
        Assert.Contains("der Lüfter", row.CalibrateTooltip);
        Assert.Contains("dieses Lüfters", row.CoupleSensorTooltip);

        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        row.IsPump = true;

        Assert.Contains(nameof(FanAssignRow.MaxTooltip), changed);
        Assert.Contains(nameof(FanAssignRow.CalibrateTooltip), changed);
        Assert.Contains(nameof(FanAssignRow.CoupleSensorTooltip), changed);
        Assert.Equal("Obergrenze: die Pumpe wird nie über diese Leistung geregelt.", row.MaxTooltip);
        Assert.StartsWith("Findet heraus, ab welcher Leistung die Pumpe", row.CalibrateTooltip, StringComparison.Ordinal);
        Assert.StartsWith("Sucht den Drehzahl-Sensor dieser Pumpe", row.CoupleSensorTooltip, StringComparison.Ordinal);
    }

    [Fact]
    public void TheOverviewsPumpRow_SpeaksOfThePump_InTheCalibrateTooltip()
    {
        var row = new FanRow("p1", "Pump");
        Assert.Contains("der Lüfter", row.CalibrateTooltip);

        row.IsPump = true;

        Assert.StartsWith("Findet heraus, ab welcher Leistung die Pumpe", row.CalibrateTooltip, StringComparison.Ordinal);
    }

    /// <summary>
    /// "Off" hands a curve's fans to hardware auto - never a pump, which runs at full speed: the label beside a curve that
    /// is off and its switch's tooltip say so where a pump follows the curve.
    /// </summary>
    [Fact]
    public void ACurveDrivingAPump_SaysThePumpRunsAtFullSpeedWhenOff()
    {
        var fans = new ObservableCollection<FanAssignRow>();
        var curve = new CurveEditRow("c1", "Kurve", [], SensorAggregation.Max, 0m, new ObservableCollection<SensorOption>(), fans: fans);
        var curves = new ObservableCollection<CurveEditRow> { curve };
        var fan = new FanAssignRow(new FanConfig { FanId = "f1" }, curve, curves, canControl: true);
        var pump = new FanAssignRow(new FanConfig { FanId = "p1", IsPump = true }, curve, curves, canControl: true);

        fans.Add(fan);
        Assert.Equal("aus → Hardware-Auto", curve.OffLabel);
        Assert.Equal(Localizer.Instance["MainWindow.CurveToggleTooltip"], curve.ToggleTooltip);

        fans.Add(pump);
        curve.NotifyActiveChanged();
        Assert.Equal("aus → Hardware-Auto, Pumpen auf voller Drehzahl", curve.OffLabel);
        Assert.Equal(Localizer.Instance["Overview.LoopToggleTooltipPump"], curve.ToggleTooltip);

        fan.Selected = null;
        curve.NotifyActiveChanged();
        Assert.Equal("aus → volle Drehzahl", curve.OffLabel);
    }

    [Fact]
    public void DeviceIndex_MarksAndUnmarks_AndALostSelectionKeepsTheMarking()
    {
        FanAssignRow row = Row();
        Assert.Equal(0, row.DeviceIndex);
        Assert.Equal(Localizer.Instance["FanAssignRow.DeviceFanDesc"], row.DeviceDesc);
        Assert.Equal(Localizer.Instance["FanAssignRow.PowerRangeDesc"], row.PowerRangeDesc);

        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        row.DeviceIndex = 1;
        Assert.True(row.IsPump);
        Assert.Equal(PumpProtection.MinPwm, row.MinPwm);
        Assert.Equal(Localizer.Instance["FanAssignRow.DevicePumpDesc"], row.DeviceDesc);
        Assert.Equal(Localizer.Instance["FanAssignRow.PowerRangePumpDesc"], row.PowerRangeDesc);
        Assert.Contains(nameof(FanAssignRow.DeviceIndex), changed);
        Assert.Contains(nameof(FanAssignRow.DeviceDesc), changed);
        Assert.Contains(nameof(FanAssignRow.PowerRangeDesc), changed);

        row.DeviceIndex = -1; // a list without a selection is no pick
        Assert.True(row.IsPump);

        row.DeviceIndex = 0;
        Assert.False(row.IsPump);
        Assert.Equal(0, row.MinPwm);
    }

    private static MonitorSnapshot TwoFans(bool pumpSaved) => new("Verbunden", Array.Empty<SensorReading>(),
        new[]
        {
            new FanReading("hwmon2/pwm1", "Pump", 2000, 200, CanControl: true),
            new FanReading("hwmon2/pwm2", "Front", 900, 100, CanControl: true),
        },
        new AppConfig
        {
            Fans = new[]
            {
                new FanConfig { FanId = "hwmon2/pwm1", IsPump = pumpSaved, MinPwm = pumpSaved ? PumpProtection.MinPwm : (byte)0 },
                new FanConfig { FanId = "hwmon2/pwm2" },
            },
        },
        Connected: true);

    private static (CurveEditorController Editor, FanAssignRow Pump, FanAssignRow Front) Editor(bool pumpSaved)
    {
        var editor = new CurveEditorController { IsConnected = true };
        editor.Initialize(TwoFans(pumpSaved));
        editor.UpdateLive(TwoFans(pumpSaved), fresh: true);
        return (editor, editor.Fans.Single(f => f.FanId == "hwmon2/pwm1"), editor.Fans.Single(f => f.FanId == "hwmon2/pwm2"));
    }

    [Fact]
    public void AnUnsavedMarking_LocksEveryFansDeviceActions_UntilTheServiceReportsIt()
    {
        var (editor, pump, front) = Editor(pumpSaved: false);
        Assert.True(pump.CanCalibrate);

        pump.IsPump = true; // marked, not saved: the service would still calibrate it down to PWM 0

        Assert.True(editor.HasUnsavedPumpMarking);
        Assert.False(pump.CanCalibrate);
        Assert.False(front.CanIdentify); // an identification throttles every other fan - the pump too
        Assert.False(front.CanCoupleSensor);
        Assert.True(pump.Manual.EngageBlocked);
        Assert.Equal(Localizer.Instance["FanSections.BlockedPumpUnsaved"], pump.CalibrateTooltip);
        Assert.True(pump.CanTogglePump); // the marking itself stays free, it can be taken back

        editor.UpdateLive(TwoFans(pumpSaved: true), fresh: true); // the save arrived

        Assert.False(editor.HasUnsavedPumpMarking);
        Assert.True(pump.CanCalibrate);
        Assert.True(front.CanIdentify);
        Assert.False(pump.Manual.EngageBlocked);
    }

    [Fact]
    public void DiscardingTheMarking_UnlocksAgain()
    {
        var (editor, pump, front) = Editor(pumpSaved: false);
        pump.IsPump = true;
        Assert.False(front.CanIdentify);

        editor.RevertCommand.Execute(null);

        Assert.False(pump.IsPump);
        Assert.False(editor.HasUnsavedPumpMarking);
        Assert.True(front.CanIdentify);
    }

    [Fact]
    public void UnmarkingASavedPump_LocksNothing_TheServiceStillProtectsIt()
    {
        var (editor, pump, front) = Editor(pumpSaved: true);

        pump.IsPump = false;

        Assert.False(editor.HasUnsavedPumpMarking);
        Assert.True(pump.CanCalibrate);
        Assert.True(front.CanIdentify);
    }

    [Fact]
    public void AMarkingMadeElsewhere_IsTakenOver_SoTheNextSaveKeepsIt()
    {
        var (editor, pump, front) = Editor(pumpSaved: false);

        editor.UpdateLive(TwoFans(pumpSaved: true), fresh: true); // config.json edited, a reload, another GUI

        Assert.True(pump.IsPump);
        Assert.Equal(PumpProtection.MinPwm, pump.MinPwm);
        Assert.False(editor.HasUnsavedChanges); // the service's marking, no edit of the user's
        Assert.False(editor.HasUnsavedPumpMarking);
        Assert.True(front.CanIdentify);

        front.Name = "Front"; // any other edit: what it saves still marks the pump
        Assert.True(pump.ToConfig().IsPump);
    }

    [Fact]
    public void AMarkingWaitingToBeSaved_IsNotOverwrittenByTheService()
    {
        var (editor, pump, _) = Editor(pumpSaved: true);
        pump.IsPump = false; // the user un-marks it, not saved yet

        editor.UpdateLive(TwoFans(pumpSaved: true), fresh: true);

        Assert.False(pump.IsPump);
        Assert.True(editor.HasUnsavedChanges);
    }

    [Fact]
    public void MarkingAPump_RaisesMinToTheFloor_AndKeepsItThere()
    {
        FanAssignRow row = Row(minPwm: 20);
        Assert.Equal(0, row.MinFloorPercent);

        row.IsPump = true;

        Assert.Equal(PumpProtection.MinPwm, row.MinPwm);
        Assert.Equal(30, row.MinPercent);
        Assert.Equal(30, row.MinFloorPercent);

        row.MinPercent = 5; // typed below the floor
        Assert.Equal(PumpProtection.MinPwm, row.MinPwm);

        row.MinPercent = 50;
        Assert.Equal(PwmScale.ToPwm(50), row.MinPwm);
    }

    [Fact]
    public void AMarkedPumpHigherThanTheFloor_KeepsItsMin()
    {
        FanAssignRow row = Row(minPwm: 120);

        row.IsPump = true;

        Assert.Equal(120, row.MinPwm);
    }

    [Fact]
    public void ToConfig_CarriesTheMarking_AndUnmarkingIsAnExplicitFalse()
    {
        FanAssignRow row = Row(isPump: true, minPwm: PumpProtection.MinPwm);
        Assert.True(row.ToConfig().IsPump);

        row.IsPump = false;

        FanConfig saved = row.ToConfig();
        Assert.False(saved.IsPump);
        Assert.False(Assert.Single(IpcLiveMonitor.ToIpcConfig(new AppConfig { Fans = new[] { saved } }).Fans).IsPump);
    }

    [Fact]
    public void ApplyConfig_RestoresTheMarkingAndTheMin_ForDiscardAndUndo()
    {
        FanAssignRow row = Row(minPwm: 10);
        row.IsPump = true;

        row.ApplyConfig(new FanConfig { FanId = "hwmon7/pwm1", IsPump = false, MinPwm = 10 });

        Assert.False(row.IsPump);
        Assert.Equal(10, row.MinPwm);
    }

    [Fact]
    public void ANotMarkedFan_HasNoPumpWarning()
    {
        Assert.False(Row().PumpUnwatched);
    }

    [Fact]
    public void AMarkedPumpWithoutOwnCoupling_IsUnwatched_EvenWithTheBackendsPairing()
    {
        FanAssignRow row = Row(isPump: true, minPwm: PumpProtection.MinPwm);

        row.ApplyDaemonTachometer("hwmon7/fan1"); // the backend's pairing does not count

        Assert.True(row.PumpUnwatched);
    }

    [Fact]
    public void AnOwnCoupling_OrACalibrationsSensor_WatchesThePump()
    {
        Assert.False(Row(isPump: true, minPwm: 77, rpmSource: "hwmon7/fan1").PumpUnwatched);
        Assert.False(Row(isPump: true, minPwm: 77, calTach: "hwmon7/fan1").PumpUnwatched);
    }

    [Fact]
    public void AReadOnlyChannel_IsNeverWarnedAbout()
    {
        Assert.False(Row(isPump: true, canControl: false).PumpUnwatched);
    }

    [Fact]
    public void PinningThePairedSensor_SendsItThroughTheTachAssignment_AndEndsTheWarning()
    {
        var sets = new List<(string, string?)>();
        FanAssignRow row = Row(isPump: true, minPwm: PumpProtection.MinPwm, sets: sets);
        row.ApplyDaemonTachometer("hwmon7/fan1");
        row.SetLive(1200, 128);
        Assert.True(row.CanPinPumpTach);
        Assert.Contains("Fan 1", row.PumpPinLabel);
        Assert.Contains("1200", row.PumpPinLabel); // the user confirms with the live speed in sight

        row.PinPumpTachCommand.Execute(null);

        Assert.Equal(("hwmon7/pwm1", "hwmon7/fan1"), Assert.Single(sets));
        Assert.False(row.PumpUnwatched);
        Assert.False(row.CanPinPumpTach);
    }

    [Fact]
    public void WithoutAPairedSensor_NothingCanBePinned()
    {
        FanAssignRow row = Row(isPump: true, minPwm: PumpProtection.MinPwm);

        Assert.True(row.PumpUnwatched);
        Assert.False(row.CanPinPumpTach);
        Assert.False(row.PinPumpTachCommand.CanExecute(null));
    }

    [Fact]
    public void ASensorAnotherFanHolds_CannotBePinned()
    {
        FanAssignRow row = Row(isPump: true, minPwm: PumpProtection.MinPwm, tachOwner: (_, _) => "Front");
        row.ApplyDaemonTachometer("hwmon7/fan1");

        Assert.False(row.CanPinPumpTach);
    }

    [Fact]
    public void TheWarningFollowsTheSwitch()
    {
        FanAssignRow row = Row();
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        row.IsPump = true;

        Assert.Contains(nameof(FanAssignRow.PumpUnwatched), changed);
        Assert.True(row.PumpUnwatched);
    }

    // --- un-marking gives back the Min marking raised -------------------------------------------

    [Fact]
    public void Unmarking_RestoresTheMinMarkingRaisedToTheFloor()
    {
        FanAssignRow row = Row(minPwm: 20);
        row.IsPump = true;
        Assert.Equal(PumpProtection.MinPwm, row.MinPwm);

        row.MinPercent = 5; // refused below the floor - Min stays as marking left it
        row.IsPump = false;

        Assert.Equal(20, row.MinPwm);
        Assert.Equal(0, row.MinFloorPercent);
    }

    [Fact]
    public void Unmarking_KeepsAMinChangedWhileMarked()
    {
        FanAssignRow row = Row(minPwm: 20);
        row.IsPump = true;
        row.MinPercent = 50;

        row.IsPump = false;

        Assert.Equal(PwmScale.ToPwm(50), row.MinPwm);
    }

    [Fact]
    public void Unmarking_KeepsAMinTheDaemonChangedWhileMarked()
    {
        FanAssignRow row = Row(minPwm: 20);
        row.IsPump = true;
        row.ApplyDaemonMinPwm(90); // a calibration's start point

        row.IsPump = false;

        Assert.Equal(90, row.MinPwm);
    }

    [Fact]
    public void Unmarking_ARowLoadedAsAPump_KeepsItsMin()
    {
        FanAssignRow row = Row(isPump: true, minPwm: PumpProtection.MinPwm);

        row.IsPump = false;

        Assert.Equal(PumpProtection.MinPwm, row.MinPwm);
    }

    [Fact]
    public void Unmarking_APumpMarkingDidNotRaise_KeepsItsMin()
    {
        FanAssignRow row = Row(minPwm: 120);
        row.IsPump = true;

        row.IsPump = false;

        Assert.Equal(120, row.MinPwm);
    }

    [Fact]
    public void ARestoredState_HasNoMinToGiveBack()
    {
        FanAssignRow row = Row(minPwm: 20);
        row.IsPump = true;

        // Discard, undo and redo restore an exact state: from there on the row is as if loaded with it.
        row.ApplyConfig(new FanConfig { FanId = "hwmon7/pwm1", IsPump = true, MinPwm = PumpProtection.MinPwm });
        row.IsPump = false;

        Assert.Equal(PumpProtection.MinPwm, row.MinPwm);
    }

    // --- the switch is locked like the device actions --------------------------------------------

    [Theory]
    [InlineData(false, true, "FanSections.BlockedOffline")]
    [InlineData(true, true, "FanSections.BlockedBusy")]
    public void TheSwitch_IsLocked_WhileTheServiceIsOfflineOrBusy_WithTheReason(bool connected, bool busy, string reasonKey)
    {
        FanAssignRow row = Row();
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.True(row.CanTogglePump);
        Assert.Null(row.PumpSwitchTooltip);

        row.BlockPumpSwitch(DeviceActionBlock.Reason(
            connected ? ConnectionProblem.None : ConnectionProblem.Unreachable, dryRun: false, busy));

        Assert.False(row.CanTogglePump);
        Assert.Equal(LinFan.App.Localization.Localizer.Instance[reasonKey], row.PumpSwitchTooltip);
        Assert.Contains(nameof(FanAssignRow.CanTogglePump), changed);
        Assert.Contains(nameof(FanAssignRow.PumpSwitchTooltip), changed);

        row.BlockPumpSwitch("");

        Assert.True(row.CanTogglePump);
        Assert.Null(row.PumpSwitchTooltip);
    }

    [Fact]
    public void TheSwitch_StaysFree_InADryRun_WhileTheDeviceActionsAreLocked()
    {
        var config = new AppConfig { Fans = new[] { new FanConfig { FanId = "nct/pwm1", Name = "Pumpe" } } };
        MonitorSnapshot Snapshot(bool dryRun) => new(
            "test", Array.Empty<SensorReading>(), new[] { new FanReading("nct/pwm1", "Pumpe", 900, 120, true) }, config,
            Connected: true, DryRun: dryRun);
        var editor = new CurveEditorController((_, _) => Task.FromResult(true)) { IsConnected = true };
        editor.Initialize(Snapshot(dryRun: false));
        FanAssignRow row = Assert.Single(editor.Fans);

        editor.UpdateLive(Snapshot(dryRun: true), fresh: true);

        Assert.False(row.CanIdentify);
        Assert.True(row.CanTogglePump);
        Assert.Null(row.PumpSwitchTooltip);

        editor.IsConnected = false; // offline locks it
        Assert.False(row.CanTogglePump);
    }

    [Fact]
    public void TheSwitch_IsLocked_WhileThisFanCalibrates()
    {
        FanAssignRow row = Row();
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        row.ApplyCalibration(new CalibrationStatus("hwmon7/pwm1", CalibrationPhase.Measuring, 128, 900, Running: true,
            Done: false, StartPwm: null, FailReason: null));

        Assert.False(row.CanTogglePump);
        Assert.Equal(LinFan.App.Localization.Localizer.Instance["FanSections.BlockedBusy"], row.PumpSwitchTooltip);
        Assert.Contains(nameof(FanAssignRow.CanTogglePump), changed);
    }

    // --- the hardware dialog warns before a pump's entry goes ------------------------------------

    private static readonly HardwareChangeReading GpuReplaced = new("Replaced:gpu", HardwareChangeKind.Replaced,
        "amdgpu", "pci:1002:73bf:1002:0e3a", "amdgpu", "pci:1002:744c:1da2:e471",
        new[] { "amdgpu/pwm1", "amdgpu/pwm2" }, Array.Empty<string>());

    private static readonly HardwareChangeReading PumpMissing = new("Missing:aqua", HardwareChangeKind.Missing,
        "d5next", null, null, null, new[] { "d5next/pwm1" }, Array.Empty<string>());

    private static MonitorSnapshot Changed(IReadOnlyList<string> pumps, params HardwareChangeReading[] changes) => new(
        "ok", Array.Empty<SensorReading>(),
        new[]
        {
            new FanReading("amdgpu/pwm1", "GPU-Pumpe", 1200, 100, CanControl: true),
            new FanReading("amdgpu/pwm2", "GPU-Lüfter", 1200, 100, CanControl: true),
        },
        new AppConfig
        {
            Fans = new[]
            {
                new FanConfig { FanId = "amdgpu/pwm1", IsPump = pumps.Contains("amdgpu/pwm1") },
                new FanConfig { FanId = "amdgpu/pwm2", IsPump = pumps.Contains("amdgpu/pwm2") },
                new FanConfig { FanId = "d5next/pwm1", Name = "D5", IsPump = pumps.Contains("d5next/pwm1") },
            },
        },
        Connected: true, HardwareChanges: changes);

    private static (HardwareChangeController Controller, List<HardwareConfirmRequest> Asked) Dialog(MonitorSnapshot snapshot)
    {
        var asked = new List<HardwareConfirmRequest>();
        var controller = new HardwareChangeController((_, _) => Task.FromResult(true), _ => Task.FromResult(true),
            _ => Task.FromResult(true), () => { }, () => false, _ => null);
        controller.ConfirmationRequested += (_, request) => asked.Add(request);
        controller.Apply(snapshot, fresh: true);
        return (controller, asked);
    }

    [Fact]
    public void SettingUpAPumpAsANewDevice_WarnsThatItLosesItsProtection_OnTheCardAndInTheConfirmation()
    {
        var (controller, asked) = Dialog(Changed(new[] { "amdgpu/pwm1" }, GpuReplaced));
        HardwareChangeCard card = Assert.Single(controller.Cards);

        const string warning = "Pumpe „GPU-Pumpe“ verliert ohne ihren Eintrag den Pumpen-Schutz: Sie geht an Hardware-Auto, "
                               + "und dessen Kurve kann sie anhalten. Richtest du sie neu ein, markier sie wieder als Pumpe.";
        Assert.True(card.HasPumpWarning);
        Assert.Equal(warning, card.PumpWarning);

        card.ForgetCommand.Execute(null);

        Assert.EndsWith("\n\n" + warning, Assert.Single(asked).Message);
    }

    [Fact]
    public void RemovingAMissingPumpsEntry_WarnsAsWell()
    {
        var (controller, _) = Dialog(Changed(new[] { "d5next/pwm1" }, PumpMissing));

        Assert.Contains("„D5“", Assert.Single(controller.Cards).PumpWarning); // not detected: its configured name
    }

    [Fact]
    public void SeveralPumps_AreCounted()
    {
        var (controller, _) = Dialog(Changed(new[] { "amdgpu/pwm1", "amdgpu/pwm2" }, GpuReplaced));

        Assert.StartsWith("2 Pumpen verlieren ohne ihre Einträge den Pumpen-Schutz", Assert.Single(controller.Cards).PumpWarning);
    }

    [Fact]
    public void WithoutAPump_NoWarning_NeitherOnTheCardNorInTheConfirmation()
    {
        var (controller, asked) = Dialog(Changed(Array.Empty<string>(), GpuReplaced));
        HardwareChangeCard card = Assert.Single(controller.Cards);

        card.ForgetCommand.Execute(null);

        Assert.False(card.HasPumpWarning);
        Assert.DoesNotContain("Pumpe", Assert.Single(asked).Message);
    }

    [Fact]
    public void UnmarkingThePump_TakesTheWarningAway()
    {
        var (controller, _) = Dialog(Changed(new[] { "amdgpu/pwm1" }, GpuReplaced));

        controller.Apply(Changed(Array.Empty<string>(), GpuReplaced), fresh: true);

        Assert.False(Assert.Single(controller.Cards).HasPumpWarning);
    }
}
