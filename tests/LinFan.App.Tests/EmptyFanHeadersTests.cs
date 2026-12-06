// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Ipc.Messages;

namespace LinFan.App.Tests;

/// <summary>
/// Empty mainboard headers: the position „Nicht angeschlossen" (<see cref="FanLocation.NotConnected"/>) keeps an output out
/// of Settings › Airflow and the assistant's airflow step; the assistant sets it itself for a fan switched off that LinFan
/// drove this session without anything turning (<see cref="EmptyFanHeaders"/>) - never for a fan in the firmware's
/// zero-RPM mode, a fan without a speed reading, a pump or a fan with a position. A fan turning on such an output raises a
/// notice instead of changing the position.
/// </summary>
public sealed class EmptyFanHeadersTests
{
    private const string Sensor = "hwmon0/temp1";
    private const string Header = "hwmon0/pwm3";

    private static MonitorSnapshot Snapshot(double? headerRpm, bool hidden = true, bool isPump = false,
        FanLocation location = FanLocation.Unspecified, TachMappingStatus? coupling = null,
        CalibrationStatus? calibration = null, bool connected = true) => new(
        "test",
        [new SensorReading(Sensor, "CPU", SensorKind.Temperature, "°C", 50)],
        [
            new FanReading("hwmon0/pwm1", "Front", 900, 100, CanControl: true),
            new FanReading("hwmon0/pwm2", "Rear", 800, 90, CanControl: true),
            new FanReading(Header, "Header 3", headerRpm, 0, CanControl: true),
        ],
        new AppConfig
        {
            Sensors = [new SensorConfig { SensorId = Sensor, Name = "CPU" }],
            Fans =
            [
                new FanConfig { FanId = "hwmon0/pwm1", Name = "Front", Location = FanLocation.CaseFrontIntake },
                new FanConfig { FanId = "hwmon0/pwm2", Name = "Rear", Location = FanLocation.CaseRearExhaust },
                new FanConfig { FanId = Header, Name = "Header 3", Hidden = hidden, IsPump = isPump, Location = location },
            ],
        },
        Connected: connected,
        Calibration: calibration,
        TachMapping: coupling);

    private static TachMappingStatus NoResponse(string fanId = Header) => new(fanId, TachMappingPhase.NoResponse, Running: false);

    private static CalibrationStatus NeverTurned(string fanId = Header) =>
        new(fanId, CalibrationPhase.Done, 255, 0, Running: false, Done: false, StartPwm: null, CalibrationFailReason.NeverTurned);

    private static IEnumerable<CaseFan> FansIn(IEnumerable<CaseZone> zones, IEnumerable<CaseZone> tray) =>
        zones.Concat(tray).SelectMany(z => z.Fans);

    // --- The evidence -----------------------------------------------------------------------------

    [Fact]
    public void AFanThatOnlyReadsZero_IsNoEmptyHeader()
    {
        // Zero-RPM / fan-stop: a cool fan on hardware auto reads 0 all session - LinFan never drove it.
        var headers = new EmptyFanHeaders();
        for (int i = 0; i < 10; i++)
            headers.Observe(Snapshot(headerRpm: 0));

        Assert.False(headers.IsEmpty(Header));
    }

    [Fact]
    public void ACouplingWithoutResponse_WhileTheSpeedReadsZero_IsEvidence()
    {
        var headers = new EmptyFanHeaders();

        headers.Observe(Snapshot(headerRpm: 0, coupling: NoResponse()));

        Assert.True(headers.IsEmpty(Header));
        Assert.Equal(1, headers.Version);
    }

    [Fact]
    public void ACalibrationThatNeverTurned_WhileTheSpeedReadsZero_IsEvidence()
    {
        var headers = new EmptyFanHeaders();

        headers.Observe(Snapshot(headerRpm: 0, calibration: NeverTurned()));

        Assert.True(headers.IsEmpty(Header));
    }

    [Fact]
    public void NoResponse_ForAFanWithoutSpeedReading_IsNoEvidence()
    {
        // No speed reading at all: a fan without a tachometer (an AIO pump, a pairing the backend missed) - in doubt a fan.
        var headers = new EmptyFanHeaders();

        headers.Observe(Snapshot(headerRpm: null, coupling: NoResponse()));
        headers.Observe(Snapshot(headerRpm: null, calibration: NeverTurned()));

        Assert.False(headers.IsEmpty(Header));
    }

    [Fact]
    public void ARunningCoupling_AndADisconnectedSnapshot_AreNoEvidence()
    {
        var headers = new EmptyFanHeaders();

        headers.Observe(Snapshot(headerRpm: 0, coupling: new TachMappingStatus(Header, TachMappingPhase.NoResponse, Running: true)));
        headers.Observe(Snapshot(headerRpm: 0, coupling: NoResponse(), connected: false));

        Assert.False(headers.IsEmpty(Header));
        Assert.Equal(0, headers.Version);
    }

    [Fact]
    public void AFanThatTurns_IsNoEmptyHeader_ForTheRestOfTheSession()
    {
        var headers = new EmptyFanHeaders();
        headers.Observe(Snapshot(headerRpm: 0, coupling: NoResponse()));

        headers.Observe(Snapshot(headerRpm: 700));
        headers.Observe(Snapshot(headerRpm: 0, coupling: NoResponse()));

        Assert.False(headers.IsEmpty(Header));
        Assert.Equal(2, headers.Version);
    }

    // --- The position -----------------------------------------------------------------------------

    [Theory]
    [InlineData(CaseType.Tower)]
    [InlineData(CaseType.Server)]
    [InlineData(CaseType.Laptop)]
    [InlineData(CaseType.Open)]
    public void ThePositionMenu_OffersNotConnected_InEveryCaseType(CaseType caseType)
    {
        FanLocation? picked = null;
        List<MenuChoice> menu = PositionMenu.Build(FanLocation.NotConnected, loc => picked = loc, caseType);

        MenuChoice entry = menu.Single(m => m.Header == "Nicht angeschlossen");
        Assert.True(entry.IsCurrent);
        entry.Command!.Execute(null);
        Assert.Equal(FanLocation.NotConnected, picked);
    }

    [Fact]
    public void ThePickingSchema_HasANotConnectedZone_TheAirflowSchemaHasNone()
    {
        IReadOnlyList<CaseZone> picking = CaseSchema.Build([], CaseType.Tower, FanLocation.NotConnected, pick: _ => { });
        CaseZone zone = picking.Single(z => z.Key == FanLocation.NotConnected);
        Assert.True(zone.IsTray);
        Assert.True(zone.IsSelected);
        Assert.Equal("Nicht angeschlossen", zone.Label);

        Assert.DoesNotContain(CaseSchema.Build([], CaseType.Tower), z => z.Key == FanLocation.NotConnected);
    }

    [Fact]
    public void TheSchemaShowingTheFans_HasTheZoneWhileAFanSitsThere()
    {
        var fan = new CaseFan("h", "Header 3", FanLocation.NotConnected,
            new ManualControl("h", canControl: true, sendManual: null, sendAuto: null));

        CaseZone zone = CaseSchema.Build([fan], CaseType.Tower).Single(z => z.Key == FanLocation.NotConnected);

        Assert.Equal("h", Assert.Single(zone.Fans).FanId);
    }

    // --- Settings › Airflow -----------------------------------------------------------------------

    private static CurveEditorController Editor(MonitorSnapshot snapshot)
    {
        var ctrl = new CurveEditorController(clock: new ManualClock());
        ctrl.Initialize(snapshot);
        ctrl.UpdateLive(snapshot, fresh: true);
        return ctrl;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Settings_AnOutputMarkedNotConnected_LeavesSchemaBalanceHintsAndPositionDialog(bool hidden)
    {
        CurveEditorController ctrl = Editor(Snapshot(headerRpm: 0, hidden: hidden, location: FanLocation.NotConnected));

        Assert.DoesNotContain(FansIn(ctrl.AirflowZones, ctrl.AirflowTray), f => f.FanId == Header);
        Assert.DoesNotContain(ctrl.AirflowTray, z => z.Key == FanLocation.NotConnected);
        Assert.DoesNotContain(ctrl.AirflowHints, h => h.Text.Contains("Header 3", StringComparison.Ordinal));
        Assert.Equal(50, ctrl.AirflowBalance.IntakePercent); // front against rear only
        LocationPickController pick = ctrl.CreateLocationPick(ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1"));
        Assert.DoesNotContain(FansIn(pick.Zones, pick.Tray), f => f.FanId == Header);
        // Still listed under Settings › Lüfter, where its position menu brings it back.
        Assert.Contains(ctrl.Fans, f => f.FanId == Header);
    }

    [Fact]
    public void Settings_AFanOnHardwareAuto_WithoutPosition_StaysOnTheAirflowPage()
    {
        CurveEditorController ctrl = Editor(Snapshot(headerRpm: 0));

        Assert.Contains(FansIn(ctrl.AirflowZones, ctrl.AirflowTray), f => f.FanId == Header && f.IsHardwareAuto);
        Assert.Contains(ctrl.AirflowHints, h => h.Text.Contains("Header 3", StringComparison.Ordinal)); // no position yet
    }

    [Fact]
    public void Settings_AnotherPosition_BringsTheOutputBack()
    {
        CurveEditorController ctrl = Editor(Snapshot(headerRpm: 0, location: FanLocation.NotConnected));

        ctrl.Fans.Single(f => f.FanId == Header).Location = FanLocationOption.For(FanLocation.Unspecified);

        Assert.Contains(FansIn(ctrl.AirflowZones, ctrl.AirflowTray), f => f.FanId == Header);
    }

    [Fact]
    public void Settings_AFanTurningOnAnOutputMarkedNotConnected_RaisesANotice_AndKeepsThePosition()
    {
        CurveEditorController ctrl = Editor(Snapshot(headerRpm: 0, location: FanLocation.NotConnected));
        FanAssignRow header = ctrl.Fans.Single(f => f.FanId == Header);
        FanAssignRow? opened = null;
        ctrl.LocationDialogRequested += (_, row) => opened = row;

        ctrl.UpdateLive(Snapshot(headerRpm: 650, location: FanLocation.NotConnected), fresh: true);

        AirflowHintRow hint = Assert.Single(ctrl.AirflowHints, h => h.Text.Contains("Header 3", StringComparison.Ordinal));
        Assert.Equal("„Header 3“ dreht sich, ist aber als „Nicht angeschlossen“ markiert. Gib ihm eine Position, damit LinFan ihn im Luftstrom mitzählt.", hint.Text);
        hint.Action!.Execute(null);
        Assert.Same(header, opened);
        Assert.Equal(FanLocation.NotConnected, header.Location.Value);

        // Latched: a fan near its stop threshold does not make the notice come and go.
        ctrl.UpdateLive(Snapshot(headerRpm: 0, location: FanLocation.NotConnected), fresh: true);
        Assert.Contains(ctrl.AirflowHints, h => h.Text.Contains("Header 3", StringComparison.Ordinal));

        // A position chosen - and the mark set again: the notice waits for the fan to turn anew.
        header.Location = FanLocationOption.For(FanLocation.CaseTopExhaust);
        header.Location = FanLocationOption.For(FanLocation.NotConnected);
        Assert.DoesNotContain(ctrl.AirflowHints, h => h.Text.Contains("Header 3", StringComparison.Ordinal));
    }

    // --- The assistant ----------------------------------------------------------------------------

    private static (OnboardingController ctrl, List<AppConfig> sent) Assistant(EmptyFanHeaders headers)
    {
        var sent = new List<AppConfig>();
        var ctrl = new OnboardingController(
            sendStartCalibration: _ => Task.CompletedTask,
            sendCancelCalibration: () => Task.CompletedTask,
            sendConfig: cfg => { sent.Add(cfg); return Task.FromResult(true); },
            onClose: () => { })
        { EmptyHeaders = headers };
        return (ctrl, sent);
    }

    // The coupling of the calibration found nothing on the header; the user has not switched it off yet.
    private static (OnboardingController ctrl, List<AppConfig> sent, OnboardingFanRow header) CoupledEmptyHeader(
        FanLocation location = FanLocation.Unspecified, bool isPump = false)
    {
        var headers = new EmptyFanHeaders();
        MonitorSnapshot snapshot = Snapshot(headerRpm: 0, hidden: false, isPump: isPump, location: location, coupling: NoResponse());
        headers.Observe(snapshot);
        var (ctrl, sent) = Assistant(headers);
        ctrl.Apply(snapshot, fresh: true);
        return (ctrl, sent, ctrl.Fans.Single(f => f.FanId == Header));
    }

    [Fact]
    public async Task Assistant_SwitchingOffAnEmptyHeader_MarksItNotConnected_AndItLeavesTheAirflowStep()
    {
        var (ctrl, sent, header) = CoupledEmptyHeader();
        Assert.Equal(FanLocation.Unspecified, header.Location.Value); // LinFan drives it: no mark

        header.IsManaged = false;

        Assert.Equal(FanLocation.NotConnected, header.Location.Value);
        Assert.True(header.IsAutoMarked); // the detail explains it and names the way back
        Assert.Contains("schalte „Von LinFan steuern“ ein", header.AutoMarkedNote, StringComparison.Ordinal);
        Assert.Equal("Kein Lüfter erkannt", header.StatusText);
        Assert.Contains(FansIn(ctrl.SchemaZones, ctrl.SchemaTray), f => f.FanId == Header); // the fans step shows where it went
        ctrl.CurrentStep = OnboardingStep.Airflow;
        Assert.DoesNotContain(FansIn(ctrl.AirflowZones, ctrl.AirflowTray), f => f.FanId == Header);
        Assert.DoesNotContain(ctrl.AirflowHints, h => h.Text.Contains("Header 3", StringComparison.Ordinal));

        await ctrl.FinishCommand.ExecuteAsync(null);
        Assert.Contains(Assert.Single(sent).Fans, f => f.FanId == Header && f.Hidden && f.Location == FanLocation.NotConnected);
        // The done page names it as not connected, not as a fan hardware auto regulates.
        Assert.StartsWith("Als „Nicht angeschlossen“ markiert: „Header 3“.", ctrl.DoneNotConnectedText, StringComparison.Ordinal);
        Assert.DoesNotContain("Header 3", ctrl.DoneLeftAloneText, StringComparison.Ordinal);
    }

    /// <summary>What looked like an empty header is a pump without a speed reading: marking it takes it over and drops the mark.</summary>
    [Fact]
    public async Task Assistant_MarkingAnAutoMarkedOutputAsAPump_TakesItOver_AndDropsTheMark()
    {
        var (ctrl, sent, header) = CoupledEmptyHeader();
        header.IsManaged = false;
        Assert.True(header.IsAutoMarked);

        header.IsPump = true;

        Assert.True(header.IsManaged);
        Assert.False(header.CanToggleManaged);
        Assert.False(header.IsAutoMarked);
        Assert.Equal(FanLocation.Unspecified, header.Location.Value);

        await ctrl.FinishCommand.ExecuteAsync(null);
        FanConfig pump = sent[^1].Fans.Single(f => f.FanId == Header);
        Assert.True(pump.IsPump);
        Assert.False(pump.Hidden);
        Assert.NotEqual(FanLocation.NotConnected, pump.Location);
    }

    [Fact]
    public void Assistant_SwitchingTheFanBackOn_TakesTheMarkBack()
    {
        var (_, _, header) = CoupledEmptyHeader();
        header.IsManaged = false;

        header.IsManaged = true;

        Assert.Equal(FanLocation.Unspecified, header.Location.Value);
        Assert.False(header.IsAutoMarked);
    }

    [Fact]
    public void Assistant_AMarkTheUserReplaced_IsNotSetAgain()
    {
        var (_, _, header) = CoupledEmptyHeader();
        header.IsManaged = false;
        header.Location = FanLocationOption.For(FanLocation.Unspecified); // the user says: no, leave it without position
        Assert.False(header.IsAutoMarked);

        header.IsManaged = true;
        header.IsManaged = false;

        Assert.Equal(FanLocation.Unspecified, header.Location.Value);
    }

    [Fact]
    public void Assistant_NeverMarksAFanWithAPosition_OrAPump()
    {
        var (_, _, placed) = CoupledEmptyHeader(location: FanLocation.CaseTopExhaust);
        placed.IsManaged = false;
        Assert.Equal(FanLocation.CaseTopExhaust, placed.Location.Value);

        // A pump hidden in a hand-edited config: the assistant keeps it on, so it is never marked.
        var headers = new EmptyFanHeaders();
        MonitorSnapshot snapshot = Snapshot(headerRpm: 0, isPump: true, coupling: NoResponse());
        headers.Observe(snapshot);
        var (ctrl, _) = Assistant(headers);
        ctrl.Apply(snapshot, fresh: true);
        OnboardingFanRow pump = ctrl.Fans.Single(f => f.FanId == Header);
        Assert.True(pump.IsManaged);
        Assert.Equal(FanLocation.Unspecified, pump.Location.Value);
    }

    [Fact]
    public void Assistant_NeverMarksInALaptop()
    {
        var (ctrl, _, header) = CoupledEmptyHeader();
        ctrl.CaseType = CaseType.Laptop;

        header.IsManaged = false;

        Assert.Equal(FanLocation.Unspecified, header.Location.Value);
    }

    [Fact]
    public void Assistant_ChecksFansThatArriveAfterTheEvidence()
    {
        // The first tick carries no fans (the service still starting) - the evidence from earlier in the session is there.
        var headers = new EmptyFanHeaders();
        headers.Observe(Snapshot(headerRpm: 0, coupling: NoResponse()));
        var (ctrl, _) = Assistant(headers);
        MonitorSnapshot empty = Snapshot(headerRpm: 0) with { Fans = [], Sensors = [] };
        ctrl.Apply(empty, fresh: true);

        ctrl.Apply(Snapshot(headerRpm: 0), fresh: true);

        Assert.Equal(FanLocation.NotConnected, ctrl.Fans.Single(f => f.FanId == Header).Location.Value);
    }

    [Fact]
    public void Assistant_AFanThatOnlyReadsZero_IsNotMarked_AndStaysInTheAirflowStep()
    {
        var headers = new EmptyFanHeaders();
        MonitorSnapshot snapshot = Snapshot(headerRpm: 0, hidden: false);
        headers.Observe(snapshot);
        var (ctrl, _) = Assistant(headers);
        ctrl.Apply(snapshot, fresh: true);
        OnboardingFanRow header = ctrl.Fans.Single(f => f.FanId == Header);

        header.IsManaged = false;
        ctrl.CurrentStep = OnboardingStep.Airflow;

        Assert.Equal(FanLocation.Unspecified, header.Location.Value);
        Assert.Contains(FansIn(ctrl.AirflowZones, ctrl.AirflowTray), f => f.FanId == Header && f.IsHardwareAuto);
    }

    [Fact]
    public void Assistant_AFanSwitchedOffInTheConfig_IsMarkedOnceTheEvidenceArrives()
    {
        var headers = new EmptyFanHeaders();
        var (ctrl, _) = Assistant(headers);
        ctrl.Apply(Snapshot(headerRpm: 0), fresh: true);
        OnboardingFanRow header = ctrl.Fans.Single(f => f.FanId == Header);
        Assert.Equal(FanLocation.Unspecified, header.Location.Value);

        MonitorSnapshot found = Snapshot(headerRpm: 0, calibration: NeverTurned());
        headers.Observe(found);
        ctrl.Apply(found, fresh: true);

        Assert.Equal(FanLocation.NotConnected, header.Location.Value);
    }

    [Fact]
    public void Assistant_AFanTurningOnAnOutputMarkedNotConnected_RaisesANoticeInTheAirflowStep()
    {
        var (ctrl, _) = Assistant(new EmptyFanHeaders());
        ctrl.Apply(Snapshot(headerRpm: 0, location: FanLocation.NotConnected), fresh: true);
        ctrl.CurrentStep = OnboardingStep.Airflow;
        Assert.DoesNotContain(ctrl.AirflowHints, h => h.Text.Contains("Header 3", StringComparison.Ordinal));

        ctrl.Apply(Snapshot(headerRpm: 650, location: FanLocation.NotConnected), fresh: true);

        AirflowHintRow hint = Assert.Single(ctrl.AirflowHints, h => h.Text.Contains("Header 3", StringComparison.Ordinal));
        hint.Action!.Execute(null);
        Assert.Equal(OnboardingStep.Fans, ctrl.CurrentStep);
        Assert.Equal(Header, ctrl.SelectedFan?.FanId);
        Assert.Equal(FanLocation.NotConnected, ctrl.SelectedFan!.Location.Value);
    }

    // --- Offered only for a fan without a speed ----------------------------------------------------

    private static bool Offers(IEnumerable<MenuChoice> menu) => menu.Any(m => m.Header == "Nicht angeschlossen");

    [Fact]
    public void ThePositionMenu_LeavesNotConnectedOut_ForAFanThatTurned_UnlessItIsTheCurrentValue()
    {
        Assert.False(Offers(PositionMenu.Build(FanLocation.CaseFrontIntake, _ => { }, CaseType.Tower, offerNotConnected: false)));
        Assert.False(Offers(PositionMenu.Build(null, _ => { }, CaseType.Laptop, offerNotConnected: false)));
        MenuChoice kept = PositionMenu.Build(FanLocation.NotConnected, _ => { }, CaseType.Tower, offerNotConnected: false)
            .Single(m => m.Header == "Nicht angeschlossen");
        Assert.True(kept.IsCurrent);
    }

    [Fact]
    public void ThePickingSchema_LeavesTheZoneOut_ForAFanThatTurned_UnlessItSitsThere()
    {
        var self = new CaseFan("h", "Header 3", FanLocation.Unspecified,
            new ManualControl("h", canControl: true, sendManual: null, sendAuto: null), isSelf: true);
        Assert.DoesNotContain(CaseSchema.Build([], CaseType.Tower, FanLocation.Unspecified, self, _ => { }, offerNotConnected: false),
            z => z.Key == FanLocation.NotConnected);

        var marked = new CaseFan("h", "Header 3", FanLocation.NotConnected,
            new ManualControl("h", canControl: true, sendManual: null, sendAuto: null), isSelf: true);
        Assert.Contains(CaseSchema.Build([], CaseType.Tower, FanLocation.NotConnected, marked, _ => { }, offerNotConnected: false),
            z => z.Key == FanLocation.NotConnected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    public void Settings_AFanWithoutASpeed_IsOfferedNotConnected_InItsMenuTheBulkMenuAndTheDialog(double? rpm)
    {
        CurveEditorController ctrl = Editor(Snapshot(headerRpm: rpm, hidden: false));
        FanAssignRow header = ctrl.Fans.Single(f => f.FanId == Header);
        header.IsSelected = true;

        Assert.True(Offers(header.PositionMenu));
        Assert.True(Offers(ctrl.BulkPositionMenu));
        LocationPickController pick = ctrl.CreateLocationPick(header);
        Assert.True(Offers(pick.PositionMenu));
        Assert.Contains(pick.Tray, z => z.Key == FanLocation.NotConnected);
    }

    [Fact]
    public void Settings_AFanThatTurned_IsNotOfferedNotConnected_EvenWhenItStandsAgain()
    {
        CurveEditorController ctrl = Editor(Snapshot(headerRpm: 0, hidden: false));
        FanAssignRow header = ctrl.Fans.Single(f => f.FanId == Header);
        FanAssignRow front = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1");
        header.IsSelected = true;

        ctrl.UpdateLive(Snapshot(headerRpm: 700, hidden: false), fresh: true);
        ctrl.UpdateLive(Snapshot(headerRpm: 0, hidden: false), fresh: true); // parked at 0: it is still plugged in

        Assert.False(Offers(header.PositionMenu));
        Assert.False(Offers(front.PositionMenu));
        Assert.False(Offers(ctrl.BulkPositionMenu)); // one of the selection turned
        LocationPickController pick = ctrl.CreateLocationPick(header);
        Assert.False(Offers(pick.PositionMenu));
        Assert.DoesNotContain(pick.Tray, z => z.Key == FanLocation.NotConnected);
    }

    [Fact]
    public void Settings_AMarkedFanThatTurns_KeepsItsMarkInTheMenuAndTheDialog()
    {
        CurveEditorController ctrl = Editor(Snapshot(headerRpm: 650, hidden: false, location: FanLocation.NotConnected));
        FanAssignRow header = ctrl.Fans.Single(f => f.FanId == Header);

        Assert.True(Assert.Single(header.PositionMenu, m => m.Header == "Nicht angeschlossen").IsCurrent);
        LocationPickController pick = ctrl.CreateLocationPick(header);
        pick.Selected = FanLocation.Other;
        Assert.True(Offers(pick.PositionMenu)); // the way back to its mark
    }

    [Fact]
    public void Assistant_TheSelectedFan_IsOfferedNotConnected_UntilItTurns()
    {
        var (ctrl, _) = Assistant(new EmptyFanHeaders());
        ctrl.Apply(Snapshot(headerRpm: 0, hidden: false), fresh: true);
        ctrl.CurrentStep = OnboardingStep.Fans;
        ctrl.SelectedFan = ctrl.Fans.Single(f => f.FanId == Header);
        Assert.True(Offers(ctrl.PositionMenu));
        Assert.Contains(ctrl.SchemaTray, z => z.Key == FanLocation.NotConnected);

        ctrl.Apply(Snapshot(headerRpm: 700, hidden: false), fresh: true);

        Assert.False(Offers(ctrl.PositionMenu));
        Assert.DoesNotContain(ctrl.SchemaTray, z => z.Key == FanLocation.NotConnected);
        ctrl.SelectedFan = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1"); // turns at 900 RPM
        Assert.False(Offers(ctrl.PositionMenu));
    }
}
