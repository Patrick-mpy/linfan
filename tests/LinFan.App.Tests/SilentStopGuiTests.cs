// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.Tests;

/// <summary>
/// The silent stop (<c>SilentStop.Label</c>) in the GUI: the switch per fan in Settings › Lüfter (locked with its reason where the fan cannot
/// stop), the header switch per position, the floor and start-point hints, the airflow proposal and the assistant's preset.
/// </summary>
public sealed class SilentStopGuiTests
{
    private const string Sensor = "nct/temp1";
    private const string Front = "nct/pwm1";
    private const string Rear = "nct/pwm2";
    private const string TachFront = "nct/fan1";
    private const string TachRear = "nct/fan2";

    private static FanCalibration Cal(string tach, byte? stopPwm = 0, int revision = CalibrationService.CurrentRevision) => new()
    {
        StartPwm = 80,
        MinRpm = 400,
        MaxRpm = 1500,
        StopPwm = stopPwm,
        Tachometer = tach,
        Revision = revision,
    };

    private static readonly CurveConfig Quiet = new()
    {
        Id = "c1",
        Name = "Quiet",
        SourceSensorIds = [Sensor],
        Points = [new CurvePoint(30, 20), new CurvePoint(80, 100)],
    };

    private static MonitorSnapshot Snapshot(FanConfig front, FanConfig rear, string? frontTach = TachFront, string? rearTach = TachRear,
        CaseType caseType = CaseType.Tower, string profileId = "silent", bool? onboardingCompleted = true,
        int? serviceRevision = CalibrationService.CurrentRevision) => new(
        "test",
        [new SensorReading(Sensor, "CPU", SensorKind.Temperature, "°C", 50)],
        [
            new FanReading(Front, "Front", 900, 100, CanControl: true, Tachometer: frontTach),
            new FanReading(Rear, "Rear", 800, 90, CanControl: true, Tachometer: rearTach),
        ],
        new AppConfig
        {
            CaseType = caseType,
            Sensors = [new SensorConfig { SensorId = Sensor, Name = "CPU" }],
            Fans = [front, rear],
            Curves = [Quiet],
            Profiles = [new Profile { Id = profileId, Name = "Standard", Curves = [Quiet], Assignments = [new ProfileAssignment(Front, "c1"), new ProfileAssignment(Rear, "c1")] }],
            ActiveProfileId = profileId,
            OnboardingCompleted = onboardingCompleted,
        },
        Connected: true,
        CalibrationRevision: serviceRevision);

    private static FanConfig FrontFan(FanCalibration? cal = null, bool stop = false, bool pump = false, byte min = 0) => new()
    {
        FanId = Front,
        Name = "Front",
        Location = FanLocation.CaseFrontIntake,
        Calibration = cal ?? Cal(TachFront),
        StopAtZero = stop,
        IsPump = pump,
        MinPwm = pump ? (byte)77 : min,
    };

    private static FanConfig RearFan(FanCalibration? cal = null, bool stop = false) => new()
    {
        FanId = Rear,
        Name = "Rear",
        Location = FanLocation.CaseRearExhaust,
        Calibration = cal ?? Cal(TachRear),
        StopAtZero = stop,
    };

    private static CurveEditorController Editor(MonitorSnapshot snapshot)
    {
        var ctrl = new CurveEditorController(clock: new ManualClock());
        ctrl.Initialize(snapshot);
        ctrl.UpdateLive(snapshot, fresh: true);
        return ctrl;
    }

    private static FanAssignRow Row(CurveEditorController ctrl, string id) => ctrl.Fans.Single(f => f.FanId == id);

    // --- The switch per fan -----------------------------------------------------------------------

    [Fact]
    public void AFanThatCouldStop_HasAFreeSwitch_AndSavingTakesIt()
    {
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(), RearFan()));
        FanAssignRow front = Row(ctrl, Front);
        Assert.False(ctrl.HasUnsavedChanges); // building the page writes nothing back
        Assert.True(front.StopEligible);
        Assert.True(front.CanToggleStopAtZero);
        Assert.False(front.HasStopAtZeroNote);

        front.StopAtZero = true;

        Assert.True(ctrl.HasUnsavedChanges);
        Assert.True(front.ToConfig().StopAtZero);
    }

    [Theory]
    [InlineData("pump", "Eine Pumpe muss immer laufen.")]
    [InlineData("uncalibrated", "Erst kalibrieren")]
    [InlineData("outdated", "Mit einer älteren LinFan-Version kalibriert. Einmal neu kalibrieren")]
    [InlineData("neverStood", "Bei der Kalibrierung hat dieser Lüfter bei 0 % nicht ganz angehalten")]
    [InlineData("neverStarted", "Bei der Kalibrierung lief der Lüfter nie sicher an")]
    [InlineData("otherSensor", "anderen Sensor")]
    [InlineData("noSpeed", "LinFan liest für diesen Lüfter keine Drehzahl")]
    public void AFanThatCannotStop_HasALockedSwitch_WithItsReason(string why, string expected)
    {
        FanConfig front = why switch
        {
            "pump" => FrontFan(pump: true),
            "uncalibrated" => FrontFan() with { Calibration = null },
            "outdated" => FrontFan(Cal(TachFront, stopPwm: null, revision: 0)), // older calibrations never recorded a stop
            "neverStood" => FrontFan(Cal(TachFront, stopPwm: null)),
            "neverStarted" => FrontFan(Cal(TachFront) with { StartPwm = FanCalibration.NoSafeStart }), // it stood: StopPwm is there
            _ => FrontFan(),
        };
        string? tach = why switch { "otherSensor" => "nct/fan5", "noSpeed" => null, _ => TachFront };
        FanAssignRow row = Row(Editor(Snapshot(front, RearFan(), frontTach: tach)), Front);

        Assert.False(row.StopEligible);
        Assert.False(row.CanToggleStopAtZero);
        Assert.Contains(expected, row.StopAtZeroNote, StringComparison.Ordinal);
    }

    [Fact]
    public void ASwitchOnThatCannotApply_SaysSo_AndCanBeSwitchedOff()
    {
        FanAssignRow row = Row(Editor(Snapshot(FrontFan(Cal(TachFront, stopPwm: null), stop: true), RearFan())), Front);

        Assert.True(row.CanToggleStopAtZero);
        Assert.StartsWith("Gerade nicht aktiv: Bei der Kalibrierung hat dieser Lüfter", row.StopAtZeroNote, StringComparison.Ordinal);
        row.StopAtZero = false;
        Assert.False(row.CanToggleStopAtZero);
    }

    [Fact]
    public void APumpMarkingTakenBack_FreesTheSwitch_OnceTheServiceHasIt()
    {
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(pump: true), RearFan()));
        FanAssignRow front = Row(ctrl, Front);
        front.IsPump = false;
        Assert.False(front.StopEligible); // the service still runs it as a pump

        ctrl.UpdateLive(Snapshot(FrontFan(), RearFan()), fresh: true); // the save's echo

        Assert.True(front.StopEligible);
        Assert.True(front.CanToggleStopAtZero);
    }

    [Fact]
    public void AnOlderService_AsksForNoRecalibration()
    {
        // A newer GUI with a service that measures the old way (or predates revisions): a new calibration changes nothing.
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(Cal(TachFront, stopPwm: null, revision: 0)), RearFan(), serviceRevision: null));
        FanAssignRow front = Row(ctrl, Front);

        Assert.False(front.CalibrationOutdated);
        Assert.DoesNotContain("älteren LinFan-Version", front.StopAtZeroNote, StringComparison.Ordinal);
        // Without the service's revision a missing stop evidence may be an unmeasured calibration: no claim about the fan.
        Assert.Equal("Für diesen Lüfter gerade nicht möglich. Neu kalibrieren hilft oft.", front.StopAtZeroNote);
    }

    [Fact]
    public void AFanOnHardwareAuto_AsksForNoRecalibration()
    {
        // As the overview counts: only a fan the service drives - one on hardware auto is not calibrated by „Alle kalibrieren".
        FanConfig front = FrontFan(Cal(TachFront, stopPwm: null, revision: 0)) with { Hidden = true };
        CurveEditorController ctrl = Editor(Snapshot(front, RearFan()));

        Assert.False(Row(ctrl, Front).CalibrationOutdated);
    }

    [Fact]
    public void AnOutdatedCalibration_AsksForANewOne()
    {
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(Cal(TachFront, stopPwm: null, revision: 0)), RearFan()));

        Assert.True(Row(ctrl, Front).CalibrationOutdated);
        Assert.False(Row(ctrl, Rear).CalibrationOutdated);
    }

    [Fact]
    public void ARecalibrationWithTheSameStartAndSpeeds_IsTakenOver()
    {
        // Same start point and speeds as before - only the stop evidence and the revision are new.
        MonitorSnapshot before = Snapshot(FrontFan(Cal(TachFront, stopPwm: null, revision: 0)), RearFan());
        CurveEditorController ctrl = Editor(before);
        FanAssignRow front = Row(ctrl, Front);
        Assert.False(front.StopEligible);

        ctrl.UpdateLive(Snapshot(FrontFan(Cal(TachFront)), RearFan()), fresh: true);

        Assert.True(front.StopEligible);
        Assert.False(front.CalibrationOutdated);
        Assert.Equal(CalibrationService.CurrentRevision, front.ToConfig().Calibration!.Revision);
        Assert.False(ctrl.HasUnsavedChanges); // the daemon's result, no edit
    }

    [Fact]
    public void TheServicesValue_ReachesAnUntouchedRow_ButNotAMovedOne()
    {
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(), RearFan()));
        FanAssignRow front = Row(ctrl, Front);
        FanAssignRow rear = Row(ctrl, Rear);
        rear.StopAtZero = true; // the user's, unsaved

        ctrl.UpdateLive(Snapshot(FrontFan(stop: true), RearFan(stop: false)), fresh: true); // switched elsewhere: the front

        Assert.True(front.StopAtZero);
        Assert.True(rear.StopAtZero); // the next save sends the user's value, not the service's
    }

    [Fact]
    public void AMovedRow_KeepsItsDraft_ButUndoDoesNotBringBackAValueTheServiceDropped()
    {
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(stop: true), RearFan()));
        FanAssignRow front = Row(ctrl, Front);
        front.StopAtZero = false; // the user's draft

        ctrl.UpdateLive(Snapshot(FrontFan(stop: false), RearFan()), fresh: true); // switched off elsewhere too

        Assert.False(ctrl.HasUnsavedChanges); // the draft matches the service now
        ctrl.UndoCommand.Execute(null);
        Assert.False(front.StopAtZero);
    }

    /// <summary>
    /// The service takes a save at its next tick: the snapshots until then still carry the old value. They are no news -
    /// the unsaved bar must not come back for them, and the switch keeps its undo step.
    /// </summary>
    [Fact]
    public async Task ASavedSwitch_StaysSaved_WhileTheServiceStillReportsTheOldValue()
    {
        var sent = new List<AppConfig>();
        var ctrl = new CurveEditorController((config, _) => { sent.Add(config); return Task.FromResult(true); },
            clock: new ManualClock());
        MonitorSnapshot before = Snapshot(FrontFan(), RearFan());
        ctrl.Initialize(before);
        ctrl.UpdateLive(before, fresh: true);
        FanAssignRow front = Row(ctrl, Front);
        front.StopAtZero = true;

        await ctrl.SaveCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(sent).Fans.Single(f => f.FanId == Front).StopAtZero);
        Assert.False(ctrl.HasUnsavedChanges);

        ctrl.UpdateLive(before, fresh: true); // the save is not applied yet
        Assert.False(ctrl.HasUnsavedChanges);
        Assert.True(front.StopAtZero);

        ctrl.UpdateLive(Snapshot(FrontFan(stop: true), RearFan()), fresh: true); // now it is
        Assert.False(ctrl.HasUnsavedChanges);
        Assert.True(front.StopAtZero);

        ctrl.UndoCommand.Execute(null); // the switch is still a step to take back
        Assert.False(front.StopAtZero);
        Assert.True(ctrl.HasUnsavedChanges);
    }

    // --- Floor and start-point hint ---------------------------------------------------------------

    [Fact]
    public void MinBelowTheStartPoint_OffersTheStop_AndTheStopFloorsTheFanThere()
    {
        FanAssignRow front = Row(Editor(Snapshot(FrontFan(min: 40), RearFan())), Front);
        Assert.True(front.HasStartHint);
        Assert.True(front.CanAllowStop);
        Assert.Equal($"Min liegt unter dem Anlaufpunkt ({PwmScale.ToPercent(80)} %). Dort kann der Lüfter ungewollt stehen bleiben.", front.StartHintText);

        front.AllowStopCommand.Execute(null);

        Assert.True(front.StopAtZero);
        Assert.False(front.HasStartHint); // the daemon never drives it below its start point now
        Assert.True(front.HasStopFloorNote);
        Assert.Equal($"Bei 0 % hält er an, sonst läuft er mit mindestens {PwmScale.ToPercent(80)} % - so viel braucht er, um sicher anzulaufen.",
            front.StopFloorText);
    }

    [Fact]
    public void TheFloorNote_DoesNotPromiseAStop_WhileTheFanIsNotEligible()
    {
        // On, with evidence, but read from another sensor now: the daemon floors it, it never stops it.
        FanAssignRow front = Row(Editor(Snapshot(FrontFan(stop: true, min: 40), RearFan(), frontTach: "nct/fan5")), Front);

        Assert.True(front.HasStopFloorNote);
        Assert.StartsWith("Er läuft mit mindestens", front.StopFloorText, StringComparison.Ordinal);
        Assert.False(front.AllowStopCommand.CanExecute(null));
    }

    [Fact]
    public void AFanThatCannotStop_KeepsTheOldStartHint()
    {
        FanAssignRow front = Row(Editor(Snapshot(FrontFan(Cal(TachFront, stopPwm: null), min: 40), RearFan())), Front);

        Assert.True(front.HasStartHint);
        Assert.False(front.CanAllowStop);
        Assert.False(front.AllowStopCommand.CanExecute(null));
    }

    // --- The header switch per position -----------------------------------------------------------

    [Fact]
    public void TheHeaderSwitch_ShowsMixed_AndSwitchesTheSectionInOneStep()
    {
        FanConfig frontB = FrontFan() with { FanId = Rear, Name = "Front 2", Calibration = Cal(TachRear) };
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(stop: true), frontB));
        FanLocationSection section = ctrl.FanLocationSections.Single(s => s.Location == FanLocation.CaseFrontIntake);
        Assert.True(section.HasSilentStop);
        Assert.Null(section.SilentStopAll);
        Assert.Equal("Bei 0 % anhalten", section.SilentStopText); // the words for „some" are in the tooltip and the accessible name
        Assert.Contains("1 von 2", section.SilentStopTooltip, StringComparison.Ordinal);
        Assert.Contains("1 von 2", section.SilentStopName, StringComparison.Ordinal);

        section.ToggleSilentStopCommand.Execute(null);

        Assert.True(section.SilentStopAll);
        Assert.All(ctrl.Fans, f => Assert.True(f.StopAtZero));
        ctrl.UndoCommand.Execute(null);
        Assert.Null(section.SilentStopAll);
        Assert.False(Row(ctrl, Rear).StopAtZero);
    }

    [Fact]
    public void TheHeaderSwitch_LeavesFansThatCannotStop_AndHidesWithoutAny()
    {
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(Cal(TachFront, stopPwm: null)), RearFan()));
        Assert.False(ctrl.FanLocationSections.Single(s => s.Location == FanLocation.CaseFrontIntake).HasSilentStop);

        FanLocationSection rear = ctrl.FanLocationSections.Single(s => s.Location == FanLocation.CaseRearExhaust);
        rear.ToggleSilentStopCommand.Execute(null);
        Assert.True(Row(ctrl, Rear).StopAtZero);
        Assert.False(Row(ctrl, Front).StopAtZero);
    }

    // --- Airflow proposal -------------------------------------------------------------------------

    [Fact]
    public void TheAirflowProposal_SwitchesTheStopOnWithTheFansItChanges_InOneStep()
    {
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(), RearFan()));
        AirflowChangeRow change = ctrl.AirflowChanges.Single(r => r.Change.FanId == Front);
        Assert.True(change.SetsSilentStop);
        Assert.True(change.ShowSilentStop);

        ctrl.ApplyAirflowToTargetCommand.Execute(null);

        Assert.True(Row(ctrl, Front).StopAtZero);
        Assert.True(Row(ctrl, Rear).StopAtZero);
        ctrl.UndoCommand.Execute(null);
        Assert.False(Row(ctrl, Front).StopAtZero);
    }

    [Fact]
    public void TheAirflowProposal_LeavesASwitchTheUserMoved()
    {
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(stop: true), RearFan()));
        FanAssignRow front = Row(ctrl, Front);
        front.StopAtZero = false; // switched off in this session: the user's choice

        Assert.False(ctrl.AirflowChanges.Single(r => r.Change.FanId == Front).SetsSilentStop);
        ctrl.ApplyAirflowToTargetCommand.Execute(null);
        Assert.False(front.StopAtZero);
    }

    [Fact]
    public void TheAirflowProposal_SuggestsNothingInAServer()
    {
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(), RearFan(), caseType: CaseType.Server));

        Assert.DoesNotContain(ctrl.AirflowChanges, r => r.SetsSilentStop);
    }

    [Fact]
    public void TheAirflowProposal_SuggestsNothing_WhereItsCurveNeverReachesZero()
    {
        // A balanced target gets the balanced tables - no curve of it starts at 0 %, so the fan would never stop.
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(), RearFan(), profileId: "p1"));

        Assert.NotEmpty(ctrl.AirflowChanges);
        Assert.DoesNotContain(ctrl.AirflowChanges, r => r.SetsSilentStop);
    }

    [Fact]
    public void ANewProfileFromTheProposal_LeavesTheSwitches()
    {
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(), RearFan()));

        ctrl.CreateAirflowProfileCommand.Execute(null);

        Assert.All(ctrl.Fans, f => Assert.False(f.StopAtZero));
    }

    [Fact]
    public void TheAirflowProposal_LeavesASwitchTheUserMovedAndSaved()
    {
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(stop: true), RearFan()));
        Row(ctrl, Front).StopAtZero = false;
        ctrl.UpdateLive(Snapshot(FrontFan(stop: false), RearFan()), fresh: true); // the save's echo

        Assert.False(ctrl.AirflowChanges.Single(r => r.Change.FanId == Front).SetsSilentStop);
    }

    // --- The assistant ----------------------------------------------------------------------------

    private static OnboardingController Assistant(List<AppConfig> sent) => new(
        sendStartCalibration: _ => Task.CompletedTask,
        sendCancelCalibration: () => Task.CompletedTask,
        sendConfig: cfg => { sent.Add(cfg); return Task.FromResult(true); },
        onClose: () => { });

    [Fact]
    public async Task Assistant_PresetsTheStopForACaseFanItCalibrated_AndFinishSavesIt()
    {
        var sent = new List<AppConfig>();
        OnboardingController ctrl = Assistant(sent);
        ctrl.Apply(Snapshot(FrontFan(OldCal), RearFan()), fresh: true);
        OnboardingFanRow front = ctrl.Fans.Single(f => f.FanId == Front);
        front.Location = FanLocationOption.For(FanLocation.CaseFrontIntake);
        Assert.False(front.StopAtZero); // not calibrated in this run: the config's value

        front.CalibrationState = OnboardingCalibrationState.Done; // the run measured it: now it could stop
        ctrl.Apply(Snapshot(FrontFan(), RearFan()), fresh: true);
        Assert.True(front.StopAtZero);
        Assert.True(front.CanToggleStopAtZero);

        front.Location = FanLocationOption.For(FanLocation.CpuCooler); // a cooler: the suggestion follows
        Assert.False(front.StopAtZero);
        front.Location = FanLocationOption.For(FanLocation.CaseFrontIntake);
        Assert.True(front.StopAtZero);

        ctrl.CurrentStep = OnboardingStep.Airflow;
        await ctrl.FinishCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(sent).Fans.Single(f => f.FanId == Front).StopAtZero);
        // The done page says where it takes effect - only the silent profile reaches 0 %, and only while it is cool.
        Assert.Equal("Im Profil „Leise“ halten Gehäuselüfter an, wenn es kühl ist - das ist gewollt. Das änderst du unter Einstellungen › Lüfter.",
            ctrl.DoneSilentStopText);
        Assert.True(ctrl.HasDoneSilentStop);
    }

    // A calibration from before the stop evidence: the switch could not be a choice of the user's.
    private static readonly FanCalibration OldCal = Cal(TachFront, stopPwm: null, revision: 0);

    [Fact]
    public void Assistant_ShowsTheSwitch_OnlyWhereItMeansSomething()
    {
        OnboardingController ctrl = Assistant([]);
        ctrl.Apply(Snapshot(FrontFan(OldCal), RearFan(stop: true) with { Calibration = OldCal }), fresh: true);
        OnboardingFanRow front = ctrl.Fans.Single(f => f.FanId == Front);
        OnboardingFanRow rear = ctrl.Fans.Single(f => f.FanId == Rear);

        Assert.False(front.ShowsStopAtZero); // cannot stop, switch off: nothing to decide
        Assert.True(rear.ShowsStopAtZero); // cannot stop, but on: it can be switched off

        ctrl.Apply(Snapshot(FrontFan(), RearFan(stop: true) with { Calibration = OldCal }), fresh: true);
        Assert.True(front.ShowsStopAtZero); // recalibrated elsewhere: now it could stop
    }

    [Fact]
    public void Assistant_ShowsNoSwitchForAPump()
    {
        OnboardingController ctrl = Assistant([]);
        ctrl.Apply(Snapshot(FrontFan(pump: true, stop: true), RearFan()), fresh: true);

        Assert.False(ctrl.Fans.Single(f => f.FanId == Front).ShowsStopAtZero);
    }

    /// <summary>A fan the run calibrated got the stop preset - then turns out to be a pump: the preset goes at once.</summary>
    [Fact]
    public async Task Assistant_MarkingAPump_TakesThePresetStopBack_AndFinishSavesNoStop()
    {
        var sent = new List<AppConfig>();
        OnboardingController ctrl = Assistant(sent);
        ctrl.Apply(Snapshot(FrontFan(OldCal), RearFan()), fresh: true);
        OnboardingFanRow front = ctrl.Fans.Single(f => f.FanId == Front);
        front.Location = FanLocationOption.For(FanLocation.CaseFrontIntake);
        front.CalibrationState = OnboardingCalibrationState.Done;
        ctrl.Apply(Snapshot(FrontFan(), RearFan()), fresh: true);
        Assert.True(front.StopAtZero); // preset

        front.IsPump = true;

        Assert.False(front.StopAtZero); // no tick in between
        Assert.False(front.ShowsStopAtZero);
        ctrl.Apply(Snapshot(FrontFan(pump: true), RearFan()), fresh: true); // the service has it
        Assert.False(front.StopAtZero);

        ctrl.CurrentStep = OnboardingStep.Airflow;
        await ctrl.FinishCommand.ExecuteAsync(null);
        FanConfig pump = sent[^1].Fans.Single(f => f.FanId == Front);
        Assert.True(pump.IsPump);
        Assert.False(pump.StopAtZero);
        Assert.False(ctrl.HasDoneSilentStop);
    }

    [Fact]
    public void Assistant_NeverPresetsOverTheUsersSwitch()
    {
        OnboardingController ctrl = Assistant([]);
        ctrl.Apply(Snapshot(FrontFan(OldCal), RearFan()), fresh: true);
        OnboardingFanRow front = ctrl.Fans.Single(f => f.FanId == Front);
        front.Location = FanLocationOption.For(FanLocation.CaseFrontIntake);
        front.CalibrationState = OnboardingCalibrationState.Done;
        front.StopAtZero = true;
        front.StopAtZero = false; // the user says no

        ctrl.Apply(Snapshot(FrontFan(), RearFan()), fresh: true);
        front.Location = FanLocationOption.For(FanLocation.CaseRearExhaust);

        Assert.False(front.StopAtZero);
    }

    [Fact]
    public void Assistant_LeavesASwitchTheFanAlreadyHad_WhenItCalibratesAgain()
    {
        // The fan could stop before this run, the user had it off on purpose: a recalibration presets nothing.
        OnboardingController ctrl = Assistant([]);
        ctrl.Apply(Snapshot(FrontFan(stop: false), RearFan()), fresh: true);
        OnboardingFanRow front = ctrl.Fans.Single(f => f.FanId == Front);
        front.Location = FanLocationOption.For(FanLocation.CaseFrontIntake);

        front.CalibrationState = OnboardingCalibrationState.Done;
        ctrl.Apply(Snapshot(FrontFan(stop: false), RearFan()), fresh: true);

        Assert.False(front.StopAtZero);
    }

    [Fact]
    public void Assistant_PresetsNothing_ForTheDefaultTowerNobodyNamed()
    {
        OnboardingController ctrl = Assistant([]);
        ctrl.Apply(Snapshot(FrontFan(OldCal), RearFan(), onboardingCompleted: false), fresh: true);
        OnboardingFanRow front = ctrl.Fans.Single(f => f.FanId == Front);
        front.Location = FanLocationOption.For(FanLocation.CaseFrontIntake);

        front.CalibrationState = OnboardingCalibrationState.Done;
        ctrl.Apply(Snapshot(FrontFan(), RearFan(), onboardingCompleted: false), fresh: true);

        Assert.False(front.StopAtZero);
    }

    [Fact]
    public async Task Assistant_FinishKeepsTheServicesValue_ForASwitchThisRunDidNotSet()
    {
        var sent = new List<AppConfig>();
        OnboardingController ctrl = Assistant(sent);
        ctrl.Apply(Snapshot(FrontFan(), RearFan()), fresh: true);
        ctrl.Apply(Snapshot(FrontFan(), RearFan(stop: true)), fresh: true); // switched on in the settings meanwhile

        ctrl.CurrentStep = OnboardingStep.Airflow;
        await ctrl.FinishCommand.ExecuteAsync(null);

        Assert.True(Assert.Single(sent).Fans.Single(f => f.FanId == Rear).StopAtZero);
        Assert.False(ctrl.HasDoneSilentStop); // a value of the service's, no preset of this run
    }

    [Fact]
    public void Assistant_KeepsTheConfigsValue_ForAFanItDidNotCalibrate_AndLocksWithAReason()
    {
        OnboardingController ctrl = Assistant([]);
        ctrl.Apply(Snapshot(FrontFan(Cal(TachFront, stopPwm: null, revision: 0)), RearFan(stop: true)), fresh: true);
        OnboardingFanRow front = ctrl.Fans.Single(f => f.FanId == Front);
        OnboardingFanRow rear = ctrl.Fans.Single(f => f.FanId == Rear);

        Assert.True(rear.StopAtZero);
        Assert.False(front.CanToggleStopAtZero);
        Assert.True(front.CalibrationOutdated);
        Assert.True(front.ShowsOutdatedNote); // the switch is hidden, so the detail says why
        Assert.Equal("Neu kalibrieren", front.StatusText);
        Assert.Contains("Einmal neu kalibrieren", front.StopAtZeroNote, StringComparison.Ordinal);
    }

    // --- The switch in the curve editor's fan blocks ----------------------------------------------

    [Fact]
    public void TheBlockSwitch_SwitchesOnlyTheFansOfTheCurve_InOneStep()
    {
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(stop: true), RearFan() with { Location = FanLocation.CaseFrontIntake }));
        FanCheckGroup block = Assert.Single(ctrl.SelectedCurveFanGroups);
        Assert.True(block.HasSilentStop);
        Assert.Null(block.SilentStopAll);
        Assert.Contains("1 von 2", block.SilentStopTooltip, StringComparison.Ordinal);
        Assert.Contains("1 von 2", block.SilentStopName, StringComparison.Ordinal);

        block.ToggleSilentStopCommand.Execute(null);
        Assert.True(block.SilentStopAll);
        Assert.All(ctrl.Fans, f => Assert.True(f.StopAtZero));
        ctrl.UndoCommand.Execute(null);
        block = Assert.Single(ctrl.SelectedCurveFanGroups);
        Assert.Null(block.SilentStopAll);
        Assert.False(Row(ctrl, Rear).StopAtZero);

        block.Fans.Single(f => f.Fan.FanId == Front).Assigned = false; // left: the rear fan, off
        Assert.False(block.SilentStopAll);
        block.ToggleSilentStopCommand.Execute(null);
        block.ToggleSilentStopCommand.Execute(null);
        Assert.False(Row(ctrl, Rear).StopAtZero);
        Assert.True(Row(ctrl, Front).StopAtZero); // follows another curve or none: untouched

        block.Fans.Single(f => f.Fan.FanId == Rear).Assigned = false;
        Assert.False(block.HasSilentStop);
        Assert.True(block.ShowsSilentStop); // it stays in place, locked
        Assert.False(block.ToggleSilentStopCommand.CanExecute(null));
    }

    [Fact]
    public void TheBlockSwitch_StaysAway_WhenNoFanCanStop()
    {
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(Cal(TachFront, stopPwm: null)), RearFan(Cal(TachRear, stopPwm: null))));
        Assert.All(ctrl.SelectedCurveFanGroups, b => Assert.False(b.ShowsSilentStop));
    }

    [Fact]
    public void TheBlockSwitch_FollowsAFansOwnSwitch()
    {
        CurveEditorController ctrl = Editor(Snapshot(FrontFan(), RearFan() with { Location = FanLocation.CaseFrontIntake }));
        FanCheckGroup block = Assert.Single(ctrl.SelectedCurveFanGroups);
        var changed = new List<string?>();
        block.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Row(ctrl, Front).StopAtZero = true;

        Assert.Contains(nameof(FanCheckGroup.SilentStopAll), changed);
        Assert.Null(block.SilentStopAll);
    }
}
