// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;
using Xunit;

namespace LinFan.App.Tests;

public sealed class OnboardingControllerTests
{
    // ---------------------------------------------------------------------------
    // Hilfsmethoden
    // ---------------------------------------------------------------------------

    private static MonitorSnapshot MakeSnapshot(
        IReadOnlyList<SensorReading>? sensors = null,
        IReadOnlyList<FanReading>? fans = null,
        AppConfig? config = null,
        CalibrationStatus? calibration = null,
        TachMappingStatus? tachMapping = null) =>
        new(
            "test",
            sensors ?? DefaultSensors(),
            fans ?? DefaultFans(),
            config ?? AppConfig.Empty,
            Connected: true,
            Calibration: calibration,
            TachMapping: tachMapping);

    private static SensorReading[] DefaultSensors() =>
    [
        new("hwmon0/temp1", "CPU Package", SensorKind.Temperature, "°C", 55.0),
        new("hwmon0/temp2", "GPU Temp", SensorKind.Temperature, "°C", 62.0),
        new("hwmon0/fan1", "Fan1 RPM", SensorKind.FanRpm, "RPM", 1200),
    ];

    private static FanReading[] DefaultFans() =>
    [
        new("hwmon0/pwm1", "CPU Fan", 1200, 128, CanControl: true),
        new("hwmon0/pwm2", "Case Fan", 900, 100, CanControl: true),
        new("hwmon0/pwm3", "Read-Only Fan", 600, 80, CanControl: false),
    ];

    private static (OnboardingController ctrl, List<AppConfig> sent) MakeController(
        Action? onClose = null)
    {
        var sent = new List<AppConfig>();
        var ctrl = new OnboardingController(
            sendStartCalibration: _ => Task.CompletedTask,
            sendCancelCalibration: () => Task.CompletedTask,
            sendConfig: cfg => { sent.Add(cfg); return Task.FromResult(true); },
            onClose: onClose ?? (() => { }));
        return (ctrl, sent);
    }

    // ---------------------------------------------------------------------------
    // Primär-Sensor-Heuristik (statische Methode)
    // ---------------------------------------------------------------------------

    [Fact]
    public void SelectPrimarySensorId_CpuNameMatch_ReturnsCpuSensor()
    {
        var sensors = new[]
        {
            new SensorOption("gpu/temp1", "GPU Temperature"),
            new SensorOption("cpu/temp1", "cpu package"),   // ← Match
        };
        var readings = new[]
        {
            new SensorReading("gpu/temp1", "GPU Temperature", SensorKind.Temperature, "°C", 80),
            new SensorReading("cpu/temp1", "cpu package", SensorKind.Temperature, "°C", 50),
        };

        string? id = OnboardingController.SelectPrimarySensorId(sensors, readings);

        Assert.Equal("cpu/temp1", id);
    }

    [Fact]
    public void SelectPrimarySensorId_TctlIdMatch_ReturnsTctlSensor()
    {
        var sensors = new[]
        {
            new SensorOption("hwmon6/temp1", "Tctl"),   // Id enthält kein Schlüsselwort, aber Name passt
            new SensorOption("hwmon7/temp1", "GPU Die"),
        };
        var readings = new[]
        {
            new SensorReading("hwmon6/temp1", "Tctl", SensorKind.Temperature, "°C", 60),
            new SensorReading("hwmon7/temp1", "GPU Die", SensorKind.Temperature, "°C", 75),
        };

        string? id = OnboardingController.SelectPrimarySensorId(sensors, readings);

        Assert.Equal("hwmon6/temp1", id); // "Tctl" matcht /tctl/i
    }

    [Fact]
    public void SelectPrimarySensorId_NoCpuMatch_ReturnsHottestSensor()
    {
        var sensors = new[]
        {
            new SensorOption("s1", "NVMe Temp"),
            new SensorOption("s2", "Motherboard"),
            new SensorOption("s3", "GPU Hot Spot"),
        };
        var readings = new[]
        {
            new SensorReading("s1", "NVMe Temp", SensorKind.Temperature, "°C", 40),
            new SensorReading("s2", "Motherboard", SensorKind.Temperature, "°C", 85), // heißester
            new SensorReading("s3", "GPU Hot Spot", SensorKind.Temperature, "°C", 72),
        };

        string? id = OnboardingController.SelectPrimarySensorId(sensors, readings);

        Assert.Equal("s2", id);
    }

    [Fact]
    public void SelectPrimarySensorId_NoCpuNoReadings_ReturnsFirst()
    {
        var sensors = new[]
        {
            new SensorOption("s1", "NVMe Temp"),
            new SensorOption("s2", "Motherboard"),
        };

        string? id = OnboardingController.SelectPrimarySensorId(sensors, Array.Empty<SensorReading>());

        Assert.Equal("s1", id);
    }

    [Fact]
    public void SelectPrimarySensorId_EmptyList_ReturnsNull()
    {
        string? id = OnboardingController.SelectPrimarySensorId(
            Array.Empty<SensorOption>(),
            Array.Empty<SensorReading>());

        Assert.Null(id);
    }

    [Theory]
    [InlineData("tctl")]
    [InlineData("Tdie")]
    [InlineData("CPU Package")]
    [InlineData("core 0")]
    public void SelectPrimarySensorId_VariousCpuKeywords_Match(string name)
    {
        var sensors = new[]
        {
            new SensorOption("s0", "GPU Temp"),
            new SensorOption("s1", name),
        };
        var readings = Array.Empty<SensorReading>();

        string? id = OnboardingController.SelectPrimarySensorId(sensors, readings);

        Assert.Equal("s1", id);
    }

    // ---------------------------------------------------------------------------
    // Apply: Lüfter/Sensor-Befüllung beim ersten Aufruf
    // ---------------------------------------------------------------------------

    [Fact]
    public void Apply_FirstCall_PopulatesControllableFansOnly()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);

        // Nur steuerbare Lüfter
        Assert.Equal(2, ctrl.ControllableFans.Count);
        Assert.All(ctrl.ControllableFans, f => Assert.NotEmpty(f.FanId));
        Assert.DoesNotContain(ctrl.ControllableFans, f => f.FanId == "hwmon0/pwm3");
    }

    [Fact]
    public void Apply_FirstCall_PopulatesAllFans_IncludingReadOnly()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);

        // Positions-Liste umfasst ALLE Lüfter (auch read-only), die Kalibrier-Liste nur steuerbare.
        Assert.Equal(3, ctrl.Fans.Count);
        Assert.Equal(2, ctrl.ControllableFans.Count);
        Assert.Contains(ctrl.Fans, f => f.FanId == "hwmon0/pwm3");
    }

    [Fact]
    public async Task FanRow_Identify_FlowsThroughControllerDelegate_OnlyForControllable()
    {
        var calls = new List<string>();
        var ctrl = new OnboardingController(
            sendStartCalibration: _ => Task.CompletedTask,
            sendCancelCalibration: () => Task.CompletedTask,
            sendConfig: _ => Task.FromResult(true),
            onClose: () => { },
            sendIdentify: id => { calls.Add(id); return Task.CompletedTask; });
        ctrl.Apply(MakeSnapshot(), fresh: true);

        OnboardingFanRow controllable = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1");
        OnboardingFanRow readOnly = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm3");
        Assert.True(controllable.CanControl);
        Assert.False(readOnly.CanControl);

        await controllable.IdentifyCommand.ExecuteAsync(null);
        await readOnly.IdentifyCommand.ExecuteAsync(null); // read-only → kein Befehl

        Assert.Equal(new[] { "hwmon0/pwm1" }, calls);
    }

    [Fact]
    public void Apply_DefaultHidesSensorsWithoutOutput()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(sensors:
        [
            new("hwmon0/temp1", "CPU Package", SensorKind.Temperature, "°C", 55.0),
            new("hwmon0/temp9", "Dead Sensor", SensorKind.Temperature, "°C", double.NaN),
        ]), fresh: true);

        Assert.True(ctrl.TemperatureSensors.Single(s => s.Id == "hwmon0/temp1").Visible);
        Assert.False(ctrl.TemperatureSensors.Single(s => s.Id == "hwmon0/temp9").Visible);
    }

    [Fact]
    public void Apply_RespectsConfiguredSensorVisibility_OverNaNDefault()
    {
        var (ctrl, _) = MakeController();
        // Bereits konfiguriert (Rückkehrer): explizite Sichtbarkeit schlägt die NaN-Default-Heuristik.
        var config = new AppConfig
        {
            Sensors = [new SensorConfig { SensorId = "hwmon0/temp9", Name = "Dead Sensor", Hidden = false }],
        };
        ctrl.Apply(MakeSnapshot(
            sensors: [new("hwmon0/temp9", "Dead Sensor", SensorKind.Temperature, "°C", double.NaN)],
            config: config), fresh: true);

        Assert.True(ctrl.TemperatureSensors.Single(s => s.Id == "hwmon0/temp9").Visible);
    }

    [Fact]
    public void Apply_FirstCall_PopulatesTemperatureSensorsOnly()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);

        // Keine FanRpm-Sensoren
        Assert.Equal(2, ctrl.TemperatureSensors.Count);
    }

    [Fact]
    public void Apply_FirstCall_SetsSelectedPrimarySensor_ByCpuHeuristic()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true); // "CPU Package" matcht /cpu/i

        Assert.NotNull(ctrl.SelectedPrimarySensor);
        Assert.Equal("hwmon0/temp1", ctrl.SelectedPrimarySensor!.Id);
    }

    // ---------------------------------------------------------------------------
    // Finish: baut Config mit 3 Profilen + OnboardingCompleted = true
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Finish_BuildsThreeProfiles_AndSetsOnboardingCompleted()
    {
        bool closeCalled = false;
        var (ctrl, sent) = MakeController(onClose: () => closeCalled = true);

        var fans = new[] { new FanConfig { FanId = "hwmon0/pwm1", Name = "CPU Fan" } };
        var snapshot = MakeSnapshot(
            config: new AppConfig { Fans = fans });
        ctrl.Apply(snapshot, fresh: true);

        // Primärsensor ist nach Apply gesetzt
        Assert.NotNull(ctrl.SelectedPrimarySensor);

        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        Assert.True(cfg.OnboardingCompleted);
        Assert.Equal(3, cfg.Profiles.Count);
        Assert.Contains(cfg.Profiles, p => p.Id == "silent");
        Assert.Contains(cfg.Profiles, p => p.Id == "balanced");
        Assert.Contains(cfg.Profiles, p => p.Id == "performance");

        // Finish no longer closes - it navigates to the Done receipt page; Close ends the wizard.
        Assert.False(closeCalled);
        Assert.Equal(OnboardingStep.Done, ctrl.CurrentStep);

        ctrl.CloseCommand.Execute(null);
        Assert.True(closeCalled);
    }

    // --- Fan names: an own name typed in the devices step, „Lüfter N" for an empty field ------------------------------

    [Fact]
    public async Task Finish_SavesTheTypedName_AndLüfterNForAnEmptyField()
    {
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(config: new AppConfig
        {
            Fans =
            [
                new FanConfig { FanId = "hwmon0/pwm2", Name = "Heck" },                // an own name is prefilled
                new FanConfig { FanId = "hidden", Name = "Lüfter 1", Hidden = true }, // no row, but its name is taken
            ],
        }), fresh: true);
        OnboardingFanRow cpu = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1");
        OnboardingFanRow back = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm2");
        OnboardingFanRow readOnly = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm3");
        Assert.Equal(("", "Lüfter 2"), (cpu.Name, cpu.DefaultName));
        Assert.Equal("Heck", back.Name);

        cpu.Name = "  CPU-Kühler ";
        readOnly.Name = " ";
        await ctrl.FinishCommand.ExecuteAsync(null);

        Dictionary<string, string> names = Assert.Single(sent).Fans.ToDictionary(f => f.FanId, f => f.Name);
        Assert.Equal("CPU-Kühler", names["hwmon0/pwm1"]);
        Assert.Equal("Heck", names["hwmon0/pwm2"]);
        Assert.Equal("Lüfter 2", names["hwmon0/pwm3"]); // the lowest number „CPU-Kühler" left free
        Assert.Equal("Lüfter 1", names["hidden"]);
    }

    // A hidden fan has no row, but takes its number all the same - the settings and the overview count it.
    [Fact]
    public void AFanOnHardwareAutoWithoutAName_KeepsItsNumber()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(config: new AppConfig
        {
            Fans = [new FanConfig { FanId = "hwmon0/pwm1", Name = "", Hidden = true }],
        }), fresh: true);

        // Left to hardware auto, it stays in the list - with the number the settings give it.
        Assert.Equal(new[] { "Lüfter 1", "Lüfter 2", "Lüfter 3" }, ctrl.Fans.Select(f => f.DisplayName));
        Assert.False(ctrl.Fans[0].IsManaged);
    }

    [Fact]
    public void TypingANameThatAPlaceholderShowed_MovesThatPlaceholderOn()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        Assert.Equal(new[] { "Lüfter 1", "Lüfter 2", "Lüfter 3" }, ctrl.Fans.Select(f => f.DisplayName));

        ctrl.Fans[2].Name = "Lüfter 1";

        Assert.Equal(new[] { "Lüfter 2", "Lüfter 3", "Lüfter 1" }, ctrl.Fans.Select(f => f.DisplayName));
    }

    [Fact]
    public async Task Finish_UsesSelectedProfileId()
    {
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(config: new AppConfig
        {
            Fans = [new FanConfig { FanId = "f1", Name = "Fan" }],
        }), fresh: true);

        ctrl.SelectedProfileId = "performance";

        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        Assert.Equal("performance", cfg.ActiveProfileId);
    }

    [Fact]
    public async Task Finish_ProfileServiceApply_MaterializesAssignments()
    {
        var (ctrl, sent) = MakeController();
        var fan = new FanConfig { FanId = "f1", Name = "Fan" };
        ctrl.Apply(MakeSnapshot(
            fans: [new FanReading("f1", "Fan", 1200, 128, CanControl: true)],
            config: new AppConfig { Fans = [fan] }), fresh: true);

        ctrl.SelectedProfileId = "silent";
        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        // ProfileService.Apply setzt AssignedCurveId aus dem Profil
        FanConfig sentFan = Assert.Single(cfg.Fans);
        Assert.Equal("silent-curve", sentFan.AssignedCurveId);
    }

    [Fact]
    public async Task Finish_WritesChosenFanLocation()
    {
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(
            fans: [new FanReading("f1", "Case Fan", 900, 100, CanControl: true)]), fresh: true);

        ctrl.Fans.Single(f => f.FanId == "f1").Location = FanLocationOption.For(FanLocation.CaseRearExhaust);
        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        Assert.Equal(FanLocation.CaseRearExhaust, cfg.Fans.Single(f => f.FanId == "f1").Location);
    }

    [Fact]
    public async Task Finish_WritesSensorVisibility()
    {
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true); // temp1 (CPU) + temp2 (GPU), beide mit Messwert → sichtbar

        ctrl.TemperatureSensors.Single(s => s.Id == "hwmon0/temp2").Visible = false;
        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        Assert.True(cfg.Sensors.Single(s => s.SensorId == "hwmon0/temp2").Hidden);
        Assert.False(cfg.Sensors.Single(s => s.SensorId == "hwmon0/temp1").Hidden);
    }

    [Fact]
    public async Task Finish_WithoutCalibration_PersistsAllFans_AssignsCurvesToControllableOnly()
    {
        // Übersprungene Kalibrierung → persistierte Config ohne Lüfter. Finish nimmt trotzdem alle
        // entdeckten Lüfter aus der Live-Discovery auf (Positionen!), ordnet die Profilkurve aber nur den
        // steuerbaren zu - read-only Kanäle bleiben ohne Zuordnung.
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(config: AppConfig.Empty), fresh: true); // DefaultFans: pwm1+pwm2 steuerbar, pwm3 read-only

        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        Assert.Equal(3, cfg.Fans.Count); // alle persistiert
        Assert.False(string.IsNullOrEmpty(cfg.Fans.Single(f => f.FanId == "hwmon0/pwm1").AssignedCurveId));
        Assert.False(string.IsNullOrEmpty(cfg.Fans.Single(f => f.FanId == "hwmon0/pwm2").AssignedCurveId));
        Assert.True(string.IsNullOrEmpty(cfg.Fans.Single(f => f.FanId == "hwmon0/pwm3").AssignedCurveId));
    }

    [Fact]
    public async Task Finish_PreservesExistingFanCalibrationAndPwmLimits()
    {
        var (ctrl, sent) = MakeController();
        var existing = new FanConfig { FanId = "f1", Name = "CPU Fan", MinPwm = 42, MaxPwm = 230 };
        ctrl.Apply(MakeSnapshot(
            fans: [new FanReading("f1", "CPU Fan", 1200, 128, CanControl: true)],
            config: new AppConfig { Fans = [existing] }), fresh: true);

        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        FanConfig fan = cfg.Fans.Single(f => f.FanId == "f1");
        Assert.Equal(42, fan.MinPwm);
        Assert.Equal(230, fan.MaxPwm);
    }

    // ---------------------------------------------------------------------------
    // Airflow mode in the profile step: positions → role-based profiles (fallback = primary sensor)
    // ---------------------------------------------------------------------------

    [Fact]
    public void ThePressureBalance_CountsAFanOnHardwareAuto()
    {
        // The rear fan is left to hardware auto (its switch off), but it still runs: it is the exhaust of the balance.
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(
            fans:
            [
                new FanReading("front", "Front", 900, 100, CanControl: true),
                new FanReading("rear", "Rear", 800, 90, CanControl: true),
            ],
            config: new AppConfig
            {
                Fans = [new FanConfig { FanId = "rear", Name = "Rear", Location = FanLocation.CaseRearExhaust, Hidden = true }],
            }), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "front").Location = FanLocationOption.For(FanLocation.CaseFrontIntake);

        ctrl.CurrentStep = OnboardingStep.Airflow;

        Assert.False(ctrl.Fans.Single(f => f.FanId == "rear").IsManaged);
        Assert.True(ctrl.AirflowBalance.HasCaseFans);
        Assert.DoesNotContain("Nur Einlass", ctrl.AirflowBalance.VerdictText, StringComparison.Ordinal);
        Assert.DoesNotContain(ctrl.AirflowRoles, t => t.FansText.Contains("Rear", StringComparison.Ordinal)); // no curve for it
        Assert.Contains(ctrl.AirflowZones.SelectMany(z => z.Fans), f => f.FanId == "rear" && f.IsHardwareAuto);
    }

    [Fact]
    public void EnterAirflow_WithRoleLocation_EnablesAirflowMode_AndFillsTheStep()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Location = FanLocationOption.For(FanLocation.CpuCooler);

        ctrl.CurrentStep = OnboardingStep.Airflow;

        Assert.True(ctrl.UseAirflowProfiles);
        // A CPU cooler is no case fan: no balance, and a notice says why - with the way back to the fans.
        Assert.False(ctrl.AirflowBalance.HasCaseFans);
        AirflowHintRow noCaseFans = Assert.Single(ctrl.AirflowHints, h => h.Text.Contains("Gehäuselüfter", StringComparison.Ordinal));
        noCaseFans.Action!.Execute(null);
        Assert.Equal(OnboardingStep.Fans, ctrl.CurrentStep);
        ctrl.CurrentStep = OnboardingStep.Airflow;
        // Role curves only for the fans LinFan drives (pwm1, pwm2) - the read-only pwm3 gets none.
        Assert.Equal(new[] { "CPU / Radiator", "Standard" }, ctrl.AirflowRoles.Select(t => t.Title));
        Assert.DoesNotContain(ctrl.AirflowRoles, t => t.FansText.Contains("pwm3", StringComparison.Ordinal));
        Assert.Contains(ctrl.AirflowZones, z => z.Key == FanLocation.CpuCooler && z.Fans.Single().FanId == "hwmon0/pwm1");
    }

    [Fact]
    public void EnterAirflow_WithoutRoleLocations_StaysInFallbackMode()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true); // all locations Unspecified

        ctrl.CurrentStep = OnboardingStep.Airflow;

        Assert.False(ctrl.UseAirflowProfiles);
        Assert.Empty(ctrl.AirflowRoles);
        Assert.Equal("Noch hat kein Lüfter eine Position. Dann richten sich alle Lüfter nach einem Sensor.", ctrl.AirflowIntro);
    }

    [Fact]
    public void AFanInTheAirflowSchema_LeadsBackToTheFansStep_WithItSelected()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        OnboardingFanRow pwm2 = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm2");
        pwm2.Location = FanLocationOption.For(FanLocation.CaseRearExhaust);
        ctrl.CurrentStep = OnboardingStep.Airflow;

        ctrl.AirflowZones.Single(z => z.Key == FanLocation.CaseRearExhaust).Fans.Single().Open!.Execute(null);

        Assert.Equal(OnboardingStep.Fans, ctrl.CurrentStep);
        Assert.Same(pwm2, ctrl.SelectedFan);
    }

    [Fact]
    public void TheProfileSwitch_ShowsTheRoleCurvesOfItsVariant()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Location = FanLocationOption.For(FanLocation.CpuCooler);
        ctrl.CurrentStep = OnboardingStep.Airflow;
        double[] balanced = ctrl.AirflowRoles[0].Samples;

        ctrl.SelectedProfile = ctrl.ProfileOptions.Single(p => p.Id == "performance");

        Assert.NotEqual(balanced, ctrl.AirflowRoles[0].Samples);
        Assert.Equal(ctrl.ProfileOptions.Single(p => p.Id == "performance").Description, ctrl.SelectedProfileDescription);
    }

    private static SensorReading[] TwoCpuSensors() =>
    [
        new("hwmon0/temp1", "CPU Package", SensorKind.Temperature, "°C", 55.0),
        new("hwmon0/temp3", "k10temp Tctl", SensorKind.Temperature, "°C", 65.0),
    ];

    [Fact]
    public async Task TheAggregationChoice_ReachesTheRoleCurves_AndTheFinishedProfiles()
    {
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(sensors: TwoCpuSensors()), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Location = FanLocationOption.For(FanLocation.CpuCooler);
        ctrl.CurrentStep = OnboardingStep.Airflow;

        Assert.Equal(AirflowAggregation.Automatic, ctrl.SelectedAirflowAggregation.Value); // no profile to follow yet
        Assert.Equal("Mittelwert aus CPU Package, k10temp Tctl", ctrl.AirflowRoles[0].Detail);

        ctrl.SelectedAirflowAggregation = AirflowAggregationOption.For(AirflowAggregation.Maximum);
        Assert.Equal("Höchster von CPU Package, k10temp Tctl", ctrl.AirflowRoles[0].Detail);
        ctrl.SelectedProfile = ctrl.ProfileOptions.Single(p => p.Id == "performance");
        Assert.Equal(AirflowAggregation.Maximum, ctrl.SelectedAirflowAggregation.Value); // a pick holds for the run

        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        Assert.Equal(3, cfg.Profiles.Count);
        Assert.All(cfg.Profiles, p => Assert.All(p.Curves, c => Assert.Equal(SensorAggregation.Max, c.Aggregation)));
    }

    [Fact]
    public void TheAggregationChoice_FollowsTheExistingProfileOfTheChosenId_UntilPicked()
    {
        var (ctrl, _) = MakeController();
        var cpu = new CurveConfig
        {
            Id = AirflowTuneService.CpuCurveId,
            Name = "CPU",
            Aggregation = SensorAggregation.Max,
            SourceSensorIds = ["hwmon0/temp1", "hwmon0/temp3"],
            Points = [new CurvePoint(30, 20), new CurvePoint(80, 100)],
        };
        ctrl.Apply(MakeSnapshot(sensors: TwoCpuSensors(), config: new AppConfig
        {
            Profiles = [new Profile { Id = "balanced", Name = "Ausgewogen", Curves = [cpu], Assignments = [] }],
        }), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Location = FanLocationOption.For(FanLocation.CpuCooler);
        ctrl.CurrentStep = OnboardingStep.Airflow;

        Assert.Equal(AirflowAggregation.Maximum, ctrl.SelectedAirflowAggregation.Value);
        Assert.Equal("Höchster von CPU Package, k10temp Tctl", ctrl.AirflowRoles[0].Detail);

        ctrl.SelectedProfile = ctrl.ProfileOptions.Single(p => p.Id == "silent"); // none of that id yet
        Assert.Equal(AirflowAggregation.Automatic, ctrl.SelectedAirflowAggregation.Value);
        Assert.Equal("Mittelwert aus CPU Package, k10temp Tctl", ctrl.AirflowRoles[0].Detail);
    }

    [Fact]
    public async Task Finish_AirflowMode_BuildsThreeAirflowProfiles_AssignsByRole()
    {
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Location = FanLocationOption.For(FanLocation.CpuCooler);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm2").Location = FanLocationOption.For(FanLocation.CaseRearExhaust);

        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        Assert.Equal(new[] { "silent", "balanced", "performance" }, cfg.Profiles.Select(p => p.Id));
        Assert.All(cfg.Profiles, p =>
        {
            Assert.Contains(p.Curves, c => c.Id == "airflow-cpu");
            Assert.Contains(p.Curves, c => c.Id == "airflow-exhaust");
            Assert.Equal("airflow-cpu", p.Assignments.Single(a => a.FanId == "hwmon0/pwm1").CurveId);
            Assert.Equal("airflow-exhaust", p.Assignments.Single(a => a.FanId == "hwmon0/pwm2").CurveId);
            // read-only pwm3 gets no assignment in any profile
            Assert.DoesNotContain(p.Assignments, a => a.FanId == "hwmon0/pwm3");
        });
        // ProfileService.Apply materialized the balanced default into the fans.
        Assert.Equal("airflow-cpu", cfg.Fans.Single(f => f.FanId == "hwmon0/pwm1").AssignedCurveId);
        Assert.Equal("airflow-exhaust", cfg.Fans.Single(f => f.FanId == "hwmon0/pwm2").AssignedCurveId);
        Assert.Null(cfg.Fans.Single(f => f.FanId == "hwmon0/pwm3").AssignedCurveId);
    }

    [Fact]
    public async Task Finish_AirflowMode_DoesNotRequirePrimarySensor()
    {
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Location = FanLocationOption.For(FanLocation.CpuCooler);
        ctrl.SelectedPrimarySensor = null;

        await ctrl.FinishCommand.ExecuteAsync(null);

        Assert.Single(sent); // sent despite missing primary sensor - sources come from the heuristic
    }

    [Fact]
    public async Task Finish_AirflowMode_AllSensorsHidden_BlocksWithMessage()
    {
        // With every temperature sensor hidden the role curves would get empty source lists and
        // silently regulate nothing - Finish must block like the fallback branch does.
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Location = FanLocationOption.For(FanLocation.CpuCooler);
        foreach (SensorOption sensor in ctrl.TemperatureSensors)
            sensor.Visible = false;

        await ctrl.FinishCommand.ExecuteAsync(null);

        Assert.Empty(sent);
        Assert.False(string.IsNullOrEmpty(ctrl.StatusMessage));
        Assert.NotEqual(OnboardingStep.Done, ctrl.CurrentStep);
    }

    [Fact]
    public void CanFinish_TracksModeAndSensor()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);

        Assert.True(ctrl.CanFinish); // fallback mode with auto-picked primary sensor

        ctrl.SelectedPrimarySensor = null;
        Assert.False(ctrl.CanFinish); // fallback mode without sensor

        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Location = FanLocationOption.For(FanLocation.CpuCooler);
        ctrl.CurrentStep = OnboardingStep.Airflow; // gate re-evaluates on step entry
        Assert.True(ctrl.CanFinish); // airflow mode needs no sensor
    }

    // ---------------------------------------------------------------------------
    // Skip: sendet nur OnboardingCompleted = true, keine Profiländerung
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Skip_SendsOnlyOnboardingCompleted_NoProfileChange()
    {
        bool closeCalled = false;
        var (ctrl, sent) = MakeController(onClose: () => closeCalled = true);

        var originalFans = new[] { new FanConfig { FanId = "f1", Name = "Fan", AssignedCurveId = "old-curve" } };
        var snapshot = MakeSnapshot(config: new AppConfig
        {
            Fans = originalFans,
            ActiveProfileId = "someprofile",
        });
        ctrl.Apply(snapshot, fresh: true);

        await ctrl.SkipCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        Assert.True(cfg.OnboardingCompleted);
        // Keine neuen Profile, aktives Profil unverändert
        Assert.Empty(cfg.Profiles);
        Assert.Equal("someprofile", cfg.ActiveProfileId);
        // Lüfter-Zuordnung unverändert
        Assert.Equal("old-curve", cfg.Fans[0].AssignedCurveId);
        Assert.True(closeCalled);
    }

    [Fact]
    public async Task Skip_IsIdempotent_SendsOnlyOnce()
    {
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);

        await ctrl.SkipCommand.ExecuteAsync(null);
        await ctrl.SkipCommand.ExecuteAsync(null); // zweiter Aufruf

        Assert.Single(sent); // nur einmal gesendet
    }

    [Fact]
    public async Task Skip_BeforeFirstApply_DoesNotCrash()
    {
        var (ctrl, sent) = MakeController();

        // Kein Apply → _cachedSnapshot ist null
        await ctrl.SkipCommand.ExecuteAsync(null);

        Assert.Empty(sent); // nichts gesendet, kein Absturz
    }

    // ---------------------------------------------------------------------------
    // Schritt-Navigation
    // ---------------------------------------------------------------------------

    [Fact]
    public void Next_AdvancesStepSequentially()
    {
        var (ctrl, _) = MakeController();
        Assert.Equal(OnboardingStep.Welcome, ctrl.CurrentStep);

        ctrl.NextCommand.Execute(null);
        Assert.Equal(OnboardingStep.Fans, ctrl.CurrentStep);

        ctrl.NextCommand.Execute(null);
        Assert.Equal(OnboardingStep.Airflow, ctrl.CurrentStep);

        // Done is a receipt page reachable only via a successful Finish - Next stops here.
        ctrl.NextCommand.Execute(null);
        Assert.Equal(OnboardingStep.Airflow, ctrl.CurrentStep);
    }

    [Fact]
    public void Back_GoesBackFromFans()
    {
        var (ctrl, _) = MakeController();
        ctrl.NextCommand.Execute(null); // → Fans

        ctrl.BackCommand.Execute(null);

        Assert.Equal(OnboardingStep.Welcome, ctrl.CurrentStep);
    }

    [Fact]
    public async Task Done_IsReachedOnlyThroughFinish_AndBackLeadsToAirflow()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        Assert.False(ctrl.Steps.Single(s => s.Step == OnboardingStep.Done).IsEnabled);
        ctrl.GoToStepCommand.Execute(OnboardingStep.Done);
        Assert.Equal(OnboardingStep.Welcome, ctrl.CurrentStep);

        await ctrl.FinishCommand.ExecuteAsync(null);
        Assert.Equal(OnboardingStep.Done, ctrl.CurrentStep);

        ctrl.BackCommand.Execute(null);
        Assert.Equal(OnboardingStep.Airflow, ctrl.CurrentStep);
        // A draft again: done only through another „Fertigstellen" - a change must not end unsaved behind the summary.
        Assert.False(ctrl.Steps.Single(s => s.Step == OnboardingStep.Done).IsEnabled);
        ctrl.Steps.Single(s => s.Step == OnboardingStep.Fans).Go.Execute(OnboardingStep.Fans);
        Assert.Equal(OnboardingStep.Fans, ctrl.CurrentStep);
    }

    [Fact]
    public async Task BackFromDone_AChangeAndFinishAgain_SendsItAndUpdatesTheSummary()
    {
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        await ctrl.FinishCommand.ExecuteAsync(null);
        ctrl.BackCommand.Execute(null);

        ctrl.SelectedProfile = ctrl.ProfileOptions.Single(p => p.Id == "silent");
        await ctrl.FinishCommand.ExecuteAsync(null);

        Assert.Equal(2, sent.Count);
        Assert.Equal("silent", sent[1].ActiveProfileId);
        Assert.Equal(OnboardingStep.Done, ctrl.CurrentStep);
        Assert.Equal("Leise", ctrl.DoneTiles[3].Value);
    }

    [Fact]
    public void ALanguageSwitch_KeepsTheChosenProfile_AndRelabelsItInPlace()
    {
        var (ctrl, _) = MakeController();
        ProfileOption silent = ctrl.ProfileOptions.Single(p => p.Id == "silent");
        ctrl.SelectedProfile = silent;
        try
        {
            Localizer.Instance.SetLanguage(LanguageChoice.English);

            Assert.Same(silent, ctrl.ProfileOptions[0]); // the same items - a replaced list would reselect
            Assert.Equal("Silent", silent.DisplayName);
            Assert.Equal("silent", ctrl.SelectedProfileId);
        }
        finally
        {
            Localizer.Instance.SetLanguage(LanguageChoice.German);
        }
    }

    [Fact]
    public async Task TheHintActions_LeadBackToTheFans_WithTheFanSelected_OrStartTheCalibration()
    {
        var starts = new List<string>();
        var ctrl = new OnboardingController(id => { starts.Add(id); return Task.CompletedTask; }, () => Task.CompletedTask,
            _ => Task.FromResult(true), () => { });
        ctrl.Apply(MakeSnapshot(), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Location = FanLocationOption.For(FanLocation.CaseFrontIntake);
        ctrl.CurrentStep = OnboardingStep.Airflow;

        AirflowHintRow noPosition = ctrl.AirflowHints.First(h => h.ActionLabel == "Position setzen");
        noPosition.Action!.Execute(null);
        Assert.Equal(OnboardingStep.Fans, ctrl.CurrentStep);
        Assert.Equal("hwmon0/pwm2", ctrl.SelectedFan?.FanId);

        ctrl.CurrentStep = OnboardingStep.Airflow;
        AirflowHintRow calibrate = ctrl.AirflowHints.Single(h => h.ActionLabel == "Kalibrieren");
        calibrate.Action!.Execute(null);
        Assert.Equal(OnboardingStep.Fans, ctrl.CurrentStep);
        Assert.True(ctrl.IsCalibrating);
        Assert.Equal(new[] { "hwmon0/pwm1" }, starts);
        await ctrl.StopCalibrationCommand.ExecuteAsync(null); // no run left to time out after the test
    }

    [Fact]
    public async Task CalibrateInAnAirflowNotice_MeasuresOnlyTheFansNotCalibratedYet()
    {
        var starts = new List<string>();
        var ctrl = new OnboardingController(id => { lock (starts) starts.Add(id); return Task.CompletedTask; }, () => Task.CompletedTask,
            _ => Task.FromResult(true), () => { });
        FanReading[] fans = DefaultFans();
        ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Location = FanLocationOption.For(FanLocation.CaseFrontIntake);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm2").Location = FanLocationOption.For(FanLocation.CaseRearExhaust);
        // A first run calibrates pwm1, then is stopped before pwm2.
        Task first = ctrl.CalibrateAllCommand.ExecuteAsync(null);
        ctrl.Apply(MakeSnapshot(fans: fans, calibration: new CalibrationStatus("hwmon0/pwm1", CalibrationPhase.Done, 0, 0,
            Running: false, Done: true, StartPwm: 80, FailReason: null)), fresh: true);
        Assert.True(SpinWait.SpinUntil(() => Count(starts) == 2, 2000));
        await ctrl.StopCalibrationCommand.ExecuteAsync(null);
        await first;
        lock (starts) starts.Clear();
        ctrl.CurrentStep = OnboardingStep.Airflow;

        ctrl.AirflowHints.Single(h => h.ActionLabel == "Kalibrieren").Action!.Execute(null);

        Assert.Equal(OnboardingStep.Fans, ctrl.CurrentStep);
        Assert.Equal(new[] { "hwmon0/pwm2" }, Snap(starts)); // pwm1 is calibrated already
        Assert.Equal(1, ctrl.CalibrationFanCount);
        Assert.Equal(OnboardingCalibrationState.Done, ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").CalibrationState);
        await ctrl.StopCalibrationCommand.ExecuteAsync(null); // no run left to time out after the test
    }

    [Fact]
    public void TheFirstSnapshot_ReleasesCalibrate_ForTheButton()
    {
        // The button follows CanExecuteChanged, not CanExecute: the event must come once the fan rows exist.
        var (ctrl, _) = MakeController();
        bool released = false;
        ctrl.CalibrateAllCommand.CanExecuteChanged += (_, _) => released |= ctrl.CalibrateAllCommand.CanExecute(null);

        ctrl.Apply(MakeSnapshot(), fresh: true);

        Assert.True(released);
    }

    [Fact]
    public void WithEveryFanOnHardwareAuto_CalibrateIsLocked()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        Assert.True(ctrl.CalibrateAllCommand.CanExecute(null));

        foreach (OnboardingFanRow fan in ctrl.ControllableFans)
            fan.IsManaged = false;

        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null));
    }

    // ---------------------------------------------------------------------------
    // Latch: Finish + anschließendes Fenster-Schließen (OnClosing→Skip)
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Finish_ThenSkipOnClose_DoesNotResendProfilelessConfig()
    {
        bool closeCalled = false;
        var (ctrl, sent) = MakeController(onClose: () => closeCalled = true);
        ctrl.Apply(MakeSnapshot(config: new AppConfig { Fans = [new FanConfig { FanId = "f1", Name = "Fan" }] }), fresh: true);

        await ctrl.FinishCommand.ExecuteAsync(null);
        // Das Schließen des Fensters (X auf der Done-Seite) ruft OnClosing → SkipCommand; der Latch muss
        // das Senden unterdrücken, sonst überschriebe eine profillose Config die gesendeten Profile -
        // aber der Wizard muss trotzdem sauber schließen (Localizer-Abo lösen, Besitzer zurücksetzen).
        await ctrl.SkipCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);  // nur EINE Sendung (Finish)
        Assert.Equal(3, cfg.Profiles.Count);  // und es ist die Profil-Config, nicht profillos
        Assert.True(closeCalled);             // Fenster-X auf Done schließt trotzdem
    }

    [Fact]
    public async Task Finish_PopulatesDoneSummary()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true); // 2 controllable fans (pwm1, pwm2) + 1 read-only, no calibration run
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Location = FanLocationOption.For(FanLocation.CpuCooler);

        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm2").IsManaged = false;

        await ctrl.FinishCommand.ExecuteAsync(null);

        Assert.Equal(OnboardingStep.Done, ctrl.CurrentStep);
        // Nothing calibrated of the one fan LinFan drives; one position of 3 fans; the case; the profile.
        Assert.Equal(new[] { "0 / 1", "1 / 3", "Tower", "Ausgewogen" }, ctrl.DoneTiles.Select(t => t.Value));
        Assert.Equal("LinFan regelt deine Lüfter ab jetzt mit dem Profil „Ausgewogen“, eine Kurve je Rolle.", ctrl.DoneLead);
        Assert.Contains("„Lüfter 2“", ctrl.DoneLeftAloneText, StringComparison.Ordinal);
        ctrl.DoneTiles[3].Go.Execute(null);
        Assert.Equal(OnboardingStep.Airflow, ctrl.CurrentStep);
    }

    // ---------------------------------------------------------------------------
    // Kalibrier-Fortschritt: zeigt den Anzeigenamen, nicht die Hardware-Id
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task CalibrateAll_DoneMessage_ShowsFanDisplayName_NotHardwareId()
    {
        var (ctrl, _) = MakeController();
        // Without an own name the fan is „Lüfter 1" - the message names it so, not by its hardware id.
        var fans = new[] { new FanReading("hwmon8/pwm1", "thinkpad pwm1", 0, 0, CanControl: true) };
        ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);

        // Kalibrierung starten - blockiert bei „warte auf Done", bis wir unten einen Done-Snapshot einspielen.
        Task calTask = ctrl.CalibrateAllCommand.ExecuteAsync(null);

        var done = new CalibrationStatus("hwmon8/pwm1", CalibrationPhase.Done, 0, 0, Running: false, Done: true, StartPwm: 96, FailReason: null);
        ctrl.Apply(MakeSnapshot(fans: fans, calibration: done), fresh: true);

        await calTask;

        Assert.Contains("Lüfter 1", ctrl.CalibrationProgress);
        Assert.DoesNotContain("hwmon8/pwm1", ctrl.CalibrationProgress);
    }

    [Fact]
    public async Task CalibrateAll_ErrorMessage_ShowsFanDisplayName_NotHardwareId()
    {
        var (ctrl, _) = MakeController();
        var fans = new[] { new FanReading("hwmon8/pwm1", "thinkpad pwm1", 0, 0, CanControl: true) };
        ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);

        Task calTask = ctrl.CalibrateAllCommand.ExecuteAsync(null);

        var failed = new CalibrationStatus("hwmon8/pwm1", CalibrationPhase.Failed, 0, 0, Running: false, Done: false, StartPwm: null,
            FailReason: CalibrationFailReason.OverTemperature, OverTempC: 95, OverLimitC: 90);
        ctrl.Apply(MakeSnapshot(fans: fans, calibration: failed), fresh: true);

        await calTask;

        Assert.Contains("Lüfter 1", ctrl.CalibrationProgress);
        Assert.DoesNotContain("hwmon8/pwm1", ctrl.CalibrationProgress);
    }

    // ---------------------------------------------------------------------------
    // Kalibrier-Fortschritt: strukturierte Anzeige (Index/Name/Balken + Pro-Lüfter-Status)
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task CalibrateAll_TracksPerFanAndOverallProgress()
    {
        var (ctrl, _) = MakeController();
        var fans = new[] { new FanReading("hwmon8/pwm1", "thinkpad pwm1", 0, 0, CanControl: true) };
        ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);

        Task calTask = ctrl.CalibrateAllCommand.ExecuteAsync(null);

        // Sequenz-Kopf ist sofort (vor dem ersten Snapshot) gesetzt.
        Assert.Equal(1, ctrl.CalibrationFanCount);
        Assert.Equal(1, ctrl.CalibrationFanIndex);
        Assert.StartsWith("„Lüfter 1“ wird gerade gemessen", ctrl.CalibrationQuestion, StringComparison.Ordinal);
        Assert.Equal("Kalibrierung: „Lüfter 1“", ctrl.CalibrationTitle); // one device: named, no "1 of 1"
        Assert.Same(ctrl.ControllableFans[0], ctrl.SelectedFan); // the selection follows the fan being measured
        Assert.Equal(OnboardingCalibrationState.Running, ctrl.ControllableFans[0].CalibrationState);

        // Laufender Tick bei halber Rampe (pwm 128/255 ≈ 50 %) → Gesamtfortschritt ~50 %.
        var running = new CalibrationStatus("hwmon8/pwm1", CalibrationPhase.Measuring, 128, 300, Running: true, Done: false, StartPwm: null, FailReason: null);
        ctrl.Apply(MakeSnapshot(fans: fans, calibration: running), fresh: true);
        Assert.InRange(ctrl.CalibrationOverallProgress, 49, 51);

        // The start search names itself instead of the step it left behind; the progress stays.
        ctrl.Apply(MakeSnapshot(fans: fans, calibration: running with { SearchingStart = true }), fresh: true);
        Assert.Equal("Suche den Anlaufpunkt …", ctrl.CalibrationProgress);
        Assert.InRange(ctrl.CalibrationOverallProgress, 49, 51);

        // Abschluss → Lüfter „Done", Gesamtfortschritt 100 %.
        var done = new CalibrationStatus("hwmon8/pwm1", CalibrationPhase.Done, 0, 0, Running: false, Done: true, StartPwm: 96, FailReason: null);
        ctrl.Apply(MakeSnapshot(fans: fans, calibration: done), fresh: true);
        await calTask;

        Assert.Equal(OnboardingCalibrationState.Done, ctrl.ControllableFans[0].CalibrationState);
        Assert.Equal(100, ctrl.CalibrationOverallProgress);
        Assert.False(ctrl.IsCalibrating);
    }

    /// <summary>"This takes a few minutes" stands only where a calibration can start or runs - not beside a locked button.</summary>
    [Fact]
    public async Task CalibrationDuration_ShowsOnlyWhileACalibrationCanStartOrRuns()
    {
        var (readOnly, _) = MakeController();
        readOnly.Apply(MakeSnapshot(fans: [new FanReading("f1", "A", 900, 100, CanControl: false)]), fresh: true);
        Assert.False(readOnly.ShowCalibrationDuration); // no fan LinFan can drive (also a driver that locks fan control)

        var (ctrl, _) = MakeController();
        var fans = new[] { new FanReading("f1", "A", 900, 100, CanControl: true) };
        ctrl.Apply(MakeSnapshot(fans: fans) with { DryRun = true }, fresh: true);
        Assert.False(ctrl.ShowCalibrationDuration);
        ctrl.Apply(MakeSnapshot(fans: fans) with { Connected = false }, fresh: true);
        Assert.False(ctrl.ShowCalibrationDuration);

        ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);
        Assert.True(ctrl.ShowCalibrationDuration);
        ctrl.ControllableFans[0].IsManaged = false; // left to hardware auto: nothing to calibrate
        Assert.False(ctrl.ShowCalibrationDuration);
        ctrl.ControllableFans[0].IsManaged = true;

        Task calTask = ctrl.CalibrateAllCommand.ExecuteAsync(null);
        var running = new CalibrationStatus("f1", CalibrationPhase.Measuring, 128, 300, Running: true, Done: false, StartPwm: null, FailReason: null);
        ctrl.Apply(MakeSnapshot(fans: fans, calibration: running), fresh: true);
        Assert.True(ctrl.ShowCalibrationDuration); // the service is busy with it, the run shows anyway

        var done = new CalibrationStatus("f1", CalibrationPhase.Done, 0, 0, Running: false, Done: true, StartPwm: 96, FailReason: null);
        ctrl.Apply(MakeSnapshot(fans: fans, calibration: done), fresh: true);
        await calTask;
        Assert.False(ctrl.ShowCalibrationDuration); // the finished card says what came out
    }

    /// <summary>A pump's run starts at full power and slows down, it never stops - the card does not say it stops.</summary>
    [Fact]
    public async Task CalibrationQuestion_ForAPump_SaysItSlowsDownAndNeverStops()
    {
        var (ctrl, _) = MakeController();
        var fans = new[] { new FanReading("p1", "Pump", 2000, 255, CanControl: true) };
        var config = AppConfig.Empty with { Fans = [new FanConfig { FanId = "p1", IsPump = true }] };
        ctrl.Apply(MakeSnapshot(fans: fans, config: config), fresh: true);

        Task calTask = ctrl.CalibrateAllCommand.ExecuteAsync(null);

        Assert.StartsWith("„Lüfter 1“ wird gerade gemessen: Die Pumpe startet mit voller Leistung", ctrl.CalibrationQuestion,
            StringComparison.Ordinal);
        Assert.DoesNotContain("stehen und läuft dann hoch", ctrl.CalibrationQuestion, StringComparison.Ordinal);
        Assert.DoesNotContain(" er", ctrl.CalibrationQuestion, StringComparison.Ordinal); // „sie“, die Pumpe

        await ctrl.StopCalibrationCommand.ExecuteAsync(null);
        await calTask;
    }

    [Fact]
    public async Task CalibrateAll_MultipleFans_AdvancesThroughSequence()
    {
        // Recording-Start: nach dem zweiten Start ist _waitingForFanId garantiert auf f2 gesetzt → der nächste
        // Done-Snapshot greift deterministisch (die Schleife läuft nach jedem Done asynchron weiter).
        var startCount = 0;
        var ctrl = new OnboardingController(
            sendStartCalibration: _ => { Interlocked.Increment(ref startCount); return Task.CompletedTask; },
            sendCancelCalibration: () => Task.CompletedTask,
            sendConfig: _ => Task.FromResult(true),
            onClose: () => { });

        var fans = new[]
        {
            new FanReading("f1", "Fan A", 0, 0, CanControl: true),
            new FanReading("f2", "Fan B", 0, 0, CanControl: true),
        };
        ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);

        Task calTask = ctrl.CalibrateAllCommand.ExecuteAsync(null);

        Assert.Equal(2, ctrl.CalibrationFanCount);
        Assert.Equal(1, ctrl.CalibrationFanIndex);
        Assert.StartsWith("„Lüfter 1“ wird gerade gemessen", ctrl.CalibrationQuestion, StringComparison.Ordinal);
        Assert.Equal(OnboardingCalibrationState.Running, ctrl.ControllableFans[0].CalibrationState);

        // Fan A fertig → Sequenz rückt (asynchron) auf Fan B vor.
        ctrl.Apply(MakeSnapshot(fans: fans, calibration: new CalibrationStatus("f1", CalibrationPhase.Done, 0, 0, false, true, 96, null)), fresh: true);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref startCount) == 2, 2000), "Start für Fan B kam nicht");

        Assert.Equal(2, ctrl.CalibrationFanIndex);
        Assert.StartsWith("„Lüfter 2“ wird gerade gemessen", ctrl.CalibrationQuestion, StringComparison.Ordinal);
        Assert.Equal(OnboardingCalibrationState.Done, ctrl.ControllableFans[0].CalibrationState);
        Assert.Equal(OnboardingCalibrationState.Running, ctrl.ControllableFans[1].CalibrationState);

        // Fan B fertig → Sequenz endet.
        ctrl.Apply(MakeSnapshot(fans: fans, calibration: new CalibrationStatus("f2", CalibrationPhase.Done, 0, 0, false, true, 80, null)), fresh: true);
        await calTask;

        Assert.Equal(OnboardingCalibrationState.Done, ctrl.ControllableFans[1].CalibrationState);
        Assert.False(ctrl.IsCalibrating);
        Assert.Equal(100, ctrl.CalibrationOverallProgress);
    }

    [Fact]
    public async Task CalibrateAll_Error_MarksFanFailed()
    {
        var (ctrl, _) = MakeController();
        var fans = new[] { new FanReading("hwmon8/pwm1", "thinkpad pwm1", 0, 0, CanControl: true) };
        ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);

        Task calTask = ctrl.CalibrateAllCommand.ExecuteAsync(null);
        var failed = new CalibrationStatus("hwmon8/pwm1", CalibrationPhase.Failed, 0, 0, Running: false, Done: false, StartPwm: null,
            FailReason: CalibrationFailReason.OverTemperature, OverTempC: 95, OverLimitC: 90);
        ctrl.Apply(MakeSnapshot(fans: fans, calibration: failed), fresh: true);
        await calTask;

        Assert.Equal(OnboardingCalibrationState.Failed, ctrl.ControllableFans[0].CalibrationState);
    }

    [Fact]
    public void CalibrationCard_RecommendsTheRunBeforeIt()
    {
        var (ctrl, _) = MakeController();
        Assert.Equal("Kalibrierung (empfohlen)", ctrl.CalibrationTitle);
        Assert.Equal(OnboardingCalibrationCard.Idle, ctrl.CalibrationCard);
        Assert.True(ctrl.CanStartCalibration);
        Assert.Equal("", ctrl.CalibrationQuestion);
    }

    // ---------------------------------------------------------------------------
    // Profil-Auswahl: SelectedProfile (UI-Bindung) hält SelectedProfileId synchron
    // ---------------------------------------------------------------------------

    [Fact]
    public void SelectedProfile_DefaultsToBalanced()
    {
        var (ctrl, _) = MakeController();
        Assert.Equal("balanced", ctrl.SelectedProfile?.Id);
    }

    [Fact]
    public void SelectedProfile_Set_SyncsSelectedProfileId()
    {
        var (ctrl, _) = MakeController();
        ProfileOption perf = ctrl.ProfileOptions.Single(p => p.Id == "performance");

        ctrl.SelectedProfile = perf;

        Assert.Equal("performance", ctrl.SelectedProfileId);
    }

    // ---------------------------------------------------------------------------
    // Live-Werte und Sperren
    // ---------------------------------------------------------------------------

    /// <summary>The assistant opened because the daemon set the config aside: the welcome page says where it went.</summary>
    [Fact]
    public void Apply_ConfigSetAside_ShowsWhereItWent_ForTheAssistantsLifetime()
    {
        var (ctrl, _) = MakeController();
        Assert.False(ctrl.HasConfigSetAsideNote);
        Assert.Null(ctrl.ConfigSetAsideNote);

        ctrl.Apply(MakeSnapshot() with
        {
            ConfigProblem = ConfigLoadProblem.SetAside,
            ConfigSetAsidePath = "/etc/linfan/config.json.invalid",
        }, fresh: true);
        Assert.Contains("/etc/linfan/config.json.invalid", ctrl.ConfigSetAsideNote);

        ctrl.Apply(MakeSnapshot(), fresh: true); // a calibration saved meanwhile: the daemon dropped the report
        Assert.True(ctrl.HasConfigSetAsideNote);
    }

    /// <summary>A dry-run daemon refuses calibration and identification: the assistant does not wait for results.</summary>
    [Fact]
    public void Apply_DryRun_LocksCalibrationAndIdentify()
    {
        var (ctrl, _) = MakeController();

        ctrl.Apply(MakeSnapshot() with { DryRun = true }, fresh: true);

        Assert.True(ctrl.IsDryRun);
        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null));
        OnboardingFanRow fan = ctrl.ControllableFans.First(f => f.FanId == "hwmon0/pwm1");
        Assert.False(fan.IdentifyCommand.CanExecute(null));
        Assert.StartsWith("Im Dry-Run nicht möglich", fan.IdentifyTooltip);

        ctrl.Apply(MakeSnapshot(), fresh: true);
        Assert.True(ctrl.CalibrateAllCommand.CanExecute(null));
        Assert.True(fan.IdentifyCommand.CanExecute(null));
    }

    /// <summary>Offline the daemon drops the commands - the sequence would wait 60 s per fan for nothing.</summary>
    [Fact]
    public void Apply_Offline_LocksCalibrationAndIdentify()
    {
        var (ctrl, _) = MakeController();

        ctrl.Apply(MakeSnapshot() with { Connected = false }, fresh: true);

        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null));
        OnboardingFanRow fan = ctrl.ControllableFans.First(f => f.FanId == "hwmon0/pwm1");
        Assert.False(fan.IdentifyCommand.CanExecute(null));
        Assert.Equal("Gesperrt, weil der Hintergrunddienst nicht erreichbar ist.", fan.IdentifyTooltip);
    }

    [Fact]
    public void Apply_DriverLockedFans_NameTheFix()
    {
        var (ctrl, _) = MakeController();
        Assert.False(ctrl.DriverLocked);

        ctrl.Apply(MakeSnapshot(fans: new FanReading[]
        {
            new("thinkpad/pwm1", "Fan", 2100, 0, CanControl: false, ReadOnlyReason: FanReadOnlyReason.DriverLocked),
        }), fresh: true);

        Assert.True(ctrl.DriverLocked);
        Assert.False(ctrl.HasControllableFans);
    }

    [Fact]
    public void Apply_FeedsTheLiveRpm()
    {
        var (ctrl, _) = MakeController();

        ctrl.Apply(MakeSnapshot(), fresh: true); // CPU Fan @ 1200 RPM (steuerbar)

        OnboardingFanRow fan = ctrl.ControllableFans.First(f => f.FanId == "hwmon0/pwm1");
        Assert.Equal("1200 RPM", fan.Live.LiveRpm);
    }

    [Theory]
    [InlineData(FanControlState.Curve, 50.0)]
    [InlineData(FanControlState.HardwareAuto, null)] // the reported PWM is not what the fan runs at
    public void Apply_FeedsTheDaemonDrivenPower(FanControlState state, double? expected)
    {
        var (ctrl, _) = MakeController();

        ctrl.Apply(MakeSnapshot(fans: [new FanReading("hwmon0/pwm1", "CPU Fan", 1200, 128, true, ControlState: state)]), fresh: true);

        Assert.Equal(expected, ctrl.ControllableFans.Single().Live.LivePercent);
    }


    // --- Event-Leak-Regression (2026-07-05 Review): der Assistent wird pro Durchlauf neu erzeugt,
    //     das Localizer-Abo muss beim Schließen (Skip/Finish) wieder gelöst werden. ------------------

    [Fact]
    public void Construction_SubscribesToLocalizer()
    {
        int before = LocalizerProbe.SubscriberCount();
        MakeController();
        Assert.Equal(before + 1, LocalizerProbe.SubscriberCount());
    }

    [Fact]
    public async Task Skip_UnsubscribesFromLocalizer()
    {
        int before = LocalizerProbe.SubscriberCount();
        (OnboardingController ctrl, _) = MakeController();
        Assert.Equal(before + 1, LocalizerProbe.SubscriberCount());

        await ctrl.SkipCommand.ExecuteAsync(null);

        Assert.Equal(before, LocalizerProbe.SubscriberCount());
    }

    [Fact]
    public async Task Finish_UnsubscribesFromLocalizer()
    {
        int before = LocalizerProbe.SubscriberCount();
        (OnboardingController ctrl, _) = MakeController();

        await ctrl.FinishCommand.ExecuteAsync(null); // ohne Snapshot: CloseWizard-Frühpfad

        Assert.Equal(before, LocalizerProbe.SubscriberCount());
    }

    [Fact]
    public async Task Repeated_CreateSkip_DoesNotAccumulateLocalizerHandlers()
    {
        int before = LocalizerProbe.SubscriberCount();

        for (int i = 0; i < 5; i++)
        {
            (OnboardingController ctrl, _) = MakeController();
            await ctrl.SkipCommand.ExecuteAsync(null);
        }

        Assert.Equal(before, LocalizerProbe.SubscriberCount());
    }

    // ---------------------------------------------------------------------------
    // Hidden devices: primary-sensor combo/heuristic filter + hidden fans stay out of the wizard
    // ---------------------------------------------------------------------------

    [Fact]
    public void SelectPrimarySensorId_SkipsHiddenSensors()
    {
        var sensors = new[]
        {
            new SensorOption("cpu/temp1", "cpu package", visible: false), // hidden CPU match
            new SensorOption("mb/temp1", "Motherboard"),
        };
        var readings = new[]
        {
            new SensorReading("cpu/temp1", "cpu package", SensorKind.Temperature, "°C", 70),
            new SensorReading("mb/temp1", "Motherboard", SensorKind.Temperature, "°C", 40),
        };

        Assert.Equal("mb/temp1", OnboardingController.SelectPrimarySensorId(sensors, readings));
    }

    [Fact]
    public void SelectPrimarySensorId_AllHidden_FallsBackToAll()
    {
        var sensors = new[]
        {
            new SensorOption("cpu/temp1", "cpu package", visible: false),
            new SensorOption("mb/temp1", "Motherboard", visible: false),
        };

        // Everything hidden → fall back so Finish cannot dead-end without a primary sensor.
        Assert.Equal("cpu/temp1", OnboardingController.SelectPrimarySensorId(sensors, Array.Empty<SensorReading>()));
    }

    [Fact]
    public void Apply_ExcludesHiddenSensor_FromPrimarySensorChoices()
    {
        (OnboardingController ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(config: new AppConfig
        {
            Sensors = new[] { new SensorConfig { SensorId = "hwmon0/temp2", Name = "GPU Temp", Hidden = true } },
        }), fresh: true);

        Assert.Equal(2, ctrl.TemperatureSensors.Count); // visibility checkbox list keeps everything
        Assert.Equal("hwmon0/temp1", Assert.Single(ctrl.PrimarySensorChoices).Id);
    }

    [Fact]
    public void SensorVisibilityToggle_UpdatesPrimarySensorChoices_Live()
    {
        (OnboardingController ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        Assert.Equal(2, ctrl.PrimarySensorChoices.Count);

        SensorOption gpu = ctrl.TemperatureSensors.First(s => s.Id == "hwmon0/temp2");
        gpu.Visible = false;
        Assert.Equal("hwmon0/temp1", Assert.Single(ctrl.PrimarySensorChoices).Id);

        gpu.Visible = true; // re-inserted at its original position, not appended
        Assert.Equal(new[] { "hwmon0/temp1", "hwmon0/temp2" }, ctrl.PrimarySensorChoices.Select(s => s.Id));
    }

    [Fact]
    public void HidingSelectedPrimarySensor_KeepsItInChoices_UntilReplaced()
    {
        (OnboardingController ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);

        SensorOption cpu = ctrl.TemperatureSensors.First(s => s.Id == "hwmon0/temp1");
        SensorOption gpu = ctrl.TemperatureSensors.First(s => s.Id == "hwmon0/temp2");
        ctrl.SelectedPrimarySensor = gpu;

        gpu.Visible = false; // hidden but selected → stays offered (and selected)
        Assert.Contains(gpu, ctrl.PrimarySensorChoices);
        Assert.Same(gpu, ctrl.SelectedPrimarySensor);

        ctrl.SelectedPrimarySensor = cpu; // replacing the selection drops the hidden sensor
        Assert.DoesNotContain(gpu, ctrl.PrimarySensorChoices);
    }

    [Fact]
    public void PrimarySensorMenu_ListsTheChoices_UnderTheirGroups_WithLiveValues()
    {
        (OnboardingController ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(config: new AppConfig
        {
            Sensors = new[]
            {
                new SensorConfig { SensorId = "hwmon0/temp1", Name = "CPU Package", Group = "CPU" },
                new SensorConfig { SensorId = "hwmon0/temp2", Name = "GPU Temp", Group = "GPU" },
            },
        }), fresh: true);

        ctrl.RefreshPrimarySensorMenu();

        Assert.Equal(new[] { "CPU", "CPU Package", "GPU", "GPU Temp" }, ctrl.PrimarySensorMenu.Select(m => m.Header));
        Assert.Equal(new[] { false, true, false, true }, ctrl.PrimarySensorMenu.Select(m => m.IsEnabled)); // headings are disabled
        MenuChoice cpu = ctrl.PrimarySensorMenu[1];
        Assert.True(cpu.IsCurrent); // the heuristic picked the CPU sensor
        Assert.Equal("55.0 °C", cpu.Detail);
    }

    [Fact]
    public void PrimarySensorMenu_Pick_SelectsTheSensor_AndLeavesHiddenOnesOut()
    {
        (OnboardingController ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        SensorOption gpu = ctrl.TemperatureSensors.First(s => s.Id == "hwmon0/temp2");

        ctrl.RefreshPrimarySensorMenu();
        ctrl.PrimarySensorMenu.Single(m => m.Header == "GPU Temp").Command!.Execute(null);

        Assert.Same(gpu, ctrl.SelectedPrimarySensor);
        Assert.Equal("Primärer Temperatursensor: GPU Temp", ctrl.PrimarySensorChipName);

        ctrl.TemperatureSensors.First(s => s.Id == "hwmon0/temp1").Visible = false;
        ctrl.RefreshPrimarySensorMenu();
        Assert.DoesNotContain(ctrl.PrimarySensorMenu, m => m.Header == "CPU Package");
    }

    [Fact]
    public void Apply_KeepsTheSensorLiveValues_Current()
    {
        (OnboardingController ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);

        ctrl.Apply(MakeSnapshot(sensors:
        [
            new("hwmon0/temp1", "CPU Package", SensorKind.Temperature, "°C", 71.5),
            new("hwmon0/temp2", "GPU Temp", SensorKind.Temperature, "°C", double.NaN),
        ]), fresh: true);

        Assert.Equal("71.5 °C", ctrl.TemperatureSensors.First(s => s.Id == "hwmon0/temp1").LiveValue);
        Assert.Equal("n/a", ctrl.TemperatureSensors.First(s => s.Id == "hwmon0/temp2").LiveValue);
    }

    [Fact]
    public async Task Finish_KeepsTheCaseTypeOfTheConfig()
    {
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(config: new AppConfig { CaseType = CaseType.Server }), fresh: true);

        Assert.Equal(CaseType.Server, ctrl.CaseType);
        await ctrl.FinishCommand.ExecuteAsync(null);

        Assert.Equal(CaseType.Server, Assert.Single(sent).CaseType);
    }

    [Fact]
    public async Task TheWelcomeChoiceAndAClickInTheSchema_SetCaseTypeAndPosition_ForFinish()
    {
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        OnboardingFanRow row = ctrl.Fans.First(f => f.FanId == "hwmon0/pwm2");
        ctrl.SelectedFan = row;

        Assert.Equal(new[] { "Tower", "Server / Rack", "Laptop", "Offener Aufbau" }, ctrl.CaseTypeOptions.Select(o => o.Display));
        ctrl.SelectedCaseTypeOption = ctrl.CaseTypeOptions.Single(o => o.Display == "Server / Rack");
        Assert.Equal(CaseType.Server, ctrl.CaseType);
        ctrl.SchemaZones.Single(z => z.Key == FanLocation.FanWall).Pick!.Execute(null);

        Assert.Equal(FanLocation.FanWall, row.Location.Value);
        Assert.True(ctrl.SchemaZones.Single(z => z.Key == FanLocation.FanWall).IsSelected);
        await ctrl.FinishCommand.ExecuteAsync(null);
        AppConfig cfg = Assert.Single(sent);
        Assert.Equal(CaseType.Server, cfg.CaseType);
        Assert.Equal(FanLocation.FanWall, cfg.Fans.Single(f => f.FanId == "hwmon0/pwm2").Location);
    }

    // ---------------------------------------------------------------------------
    // Laptop: what each fan cools instead of the schema, the airflow step is the profile
    // ---------------------------------------------------------------------------

    private static OnboardingController LaptopController(List<AppConfig>? sent = null, params FanReading[] fans)
    {
        var ctrl = new OnboardingController(_ => Task.CompletedTask, () => Task.CompletedTask,
            cfg => { sent?.Add(cfg); return Task.FromResult(true); }, () => { });
        ctrl.Apply(MakeSnapshot(fans: fans.Length > 0 ? fans : DefaultFans(), config: AppConfig.Empty with { CaseType = CaseType.Laptop }), fresh: true);
        return ctrl;
    }

    [Theory]
    [InlineData(null, CaseType.Tower, CaseType.Laptop)]   // first run: the firmware's suggestion
    [InlineData(false, CaseType.Tower, CaseType.Laptop)]
    [InlineData(true, CaseType.Tower, CaseType.Tower)]    // assistant ran before: the saved tower stands
    [InlineData(null, CaseType.Server, CaseType.Server)]  // a type chosen in the settings stands
    public void TheFirmwaresCaseType_IsTheFirstChoice_OnlyOnAFirstRun(bool? completed, CaseType saved, CaseType expected)
    {
        var (ctrl, _) = MakeController();
        MonitorSnapshot snapshot = MakeSnapshot(config: AppConfig.Empty with { OnboardingCompleted = completed, CaseType = saved });
        ctrl.Apply(snapshot with { SuggestedCaseType = CaseType.Laptop }, fresh: true);

        Assert.Equal(expected, ctrl.CaseType);
    }

    [Fact]
    public void InALaptop_TheCoolsSwitch_WritesCpuGpuOrBoth_AndThereIsNoDirection()
    {
        OnboardingController ctrl = LaptopController();
        OnboardingFanRow row = ctrl.Fans.First(f => f.FanId == "hwmon0/pwm1");
        Assert.True(ctrl.IsLaptop);
        Assert.Equal(2, ctrl.SelectedCoolsIndex); // no position reads as both

        ctrl.SelectedCoolsIndex = 0;
        Assert.Equal(FanLocation.CpuCooler, row.Location.Value);
        ctrl.SelectedCoolsIndex = 1;
        Assert.Equal(FanLocation.GpuCooler, row.Location.Value);
        ctrl.SelectedCoolsIndex = 2;
        Assert.Equal(FanLocation.Other, row.Location.Value);
        Assert.Equal("CPU & GPU", ctrl.SelectedLocationLabel);

        row.Location = FanLocationOption.For(FanLocation.CaseTopIntake); // set in the settings: flippable, but not here
        Assert.False(ctrl.SelectedCanFlip);
        Assert.Equal(2, ctrl.SelectedCoolsIndex);
    }

    [Fact]
    public async Task InALaptop_AFanWithoutPosition_GetsTheProfiles_AndIsSavedAsBoth()
    {
        var sent = new List<AppConfig>();
        OnboardingController ctrl = LaptopController(sent, new FanReading("thinkpad/pwm1", "Fan", 2000, 128, CanControl: true));

        ctrl.CurrentStep = OnboardingStep.Airflow;

        Assert.True(ctrl.UseAirflowProfiles); // „Beides" is a choice in a laptop, not a missing position
        Assert.Equal("Profil", ctrl.AirflowTitle);
        Assert.Equal("2 · Profil", ctrl.Steps.Single(s => s.Step == OnboardingStep.Airflow).Label);
        Assert.DoesNotContain(ctrl.AirflowHints, h => h.ActionLabel == "Position setzen");
        await ctrl.FinishCommand.ExecuteAsync(null);
        Assert.Equal(FanLocation.Other, Assert.Single(sent).Fans.Single().Location);
    }

    [Theory]
    [InlineData(FanLocation.Psu)]            // left from a tower run: would get no curve at all
    [InlineData(FanLocation.Radiator)]       // would get the CPU curve
    [InlineData(FanLocation.CaseTopIntake)]  // a vent from the settings: would get the intake curve
    public async Task InALaptop_AnyOtherPosition_IsWhatTheSwitchShows_Both(FanLocation location)
    {
        var sent = new List<AppConfig>();
        OnboardingController ctrl = LaptopController(sent, new FanReading("thinkpad/pwm1", "Fan", 2000, 128, CanControl: true));
        ctrl.Fans.Single().Location = FanLocationOption.For(location);
        Assert.Equal(2, ctrl.SelectedCoolsIndex);

        ctrl.CurrentStep = OnboardingStep.Airflow;
        Assert.Equal(new[] { "CPU & GPU" }, ctrl.AirflowRoles.Select(t => t.Title));
        await ctrl.FinishCommand.ExecuteAsync(null);

        Assert.Equal(FanLocation.Other, Assert.Single(sent).Fans.Single().Location);
    }

    [Fact]
    public void ACaseTypePicked_BeforeTheFirstSnapshot_Stands()
    {
        var (ctrl, _) = MakeController();
        ctrl.SelectedCaseTypeOption = ctrl.CaseTypeOptions.Single(o => o.Value == CaseType.Server);

        MonitorSnapshot snapshot = MakeSnapshot(config: AppConfig.Empty with { OnboardingCompleted = null });
        ctrl.Apply(snapshot with { SuggestedCaseType = CaseType.Laptop }, fresh: true);

        Assert.Equal(CaseType.Server, ctrl.CaseType);
    }

    [Fact]
    public void CalibrateSelected_ForAFanLeftAlone_SaysWhy()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        string? seen = null;
        ctrl.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(OnboardingController.CalibrateSelectedTooltip)) seen = ctrl.CalibrateSelectedTooltip; };

        ctrl.SelectedFan!.IsManaged = false;

        Assert.Equal("LinFan steuert diesen Lüfter nicht. Schalte „Von LinFan steuern“ ein, um ihn zu kalibrieren.", seen);
    }

    [Fact]
    public void SwitchingToLaptop_RenamesTheStep_AndBackToTower_TheGateNeedsPositionsAgain()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        Assert.Equal("2 · Airflow & Profil", ctrl.Steps.Single(s => s.Step == OnboardingStep.Airflow).Label);

        ctrl.SelectedCaseTypeOption = ctrl.CaseTypeOptions.Single(o => o.Value == CaseType.Laptop);
        Assert.Equal("2 · Profil", ctrl.Steps.Single(s => s.Step == OnboardingStep.Airflow).Label);
        Assert.Equal("Drei Schritte: Lüfter, Profil, Fertig.", ctrl.WelcomeStepsText);

        ctrl.SelectedCaseTypeOption = ctrl.CaseTypeOptions.Single(o => o.Value == CaseType.Tower);
        ctrl.CurrentStep = OnboardingStep.Airflow;
        Assert.False(ctrl.UseAirflowProfiles); // no fan has a position
    }

    [Fact]
    public void TheCalibrationText_ForOneFan_DoesNotTalkOfTellingThemApart()
    {
        OnboardingController single = LaptopController(null, new FanReading("thinkpad/pwm1", "Fan", 2000, 128, CanControl: true));
        Assert.Equal("Misst, ab wann der Lüfter anläuft und wie schnell er höchstens dreht.", single.CalibrationText);

        OnboardingController laptop = LaptopController();
        Assert.Equal("Misst die Lüfter nacheinander. Dabei hörst du, welcher welcher ist.", laptop.CalibrationText);

        laptop.Fans.Single(f => f.FanId == "hwmon0/pwm2").IsManaged = false;
        Assert.Equal("Misst, ab wann der Lüfter anläuft und wie schnell er höchstens dreht.", laptop.CalibrationText);
    }

    [Fact]
    public async Task CalibrateSelected_MeasuresThatFanAlone()
    {
        var starts = new List<string>();
        var ctrl = new OnboardingController(id => { lock (starts) starts.Add(id); return Task.CompletedTask; }, () => Task.CompletedTask,
            _ => Task.FromResult(true), () => { });
        bool released = false;
        ctrl.CalibrateSelectedCommand.CanExecuteChanged += (_, _) => released |= ctrl.CalibrateSelectedCommand.CanExecute(null);
        ctrl.Apply(MakeSnapshot(), fresh: true);
        Assert.True(released);
        Assert.Equal("Kalibrieren", ctrl.CalibrateSelectedLabel);
        ctrl.SelectedFan = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm2");

        Task run = ctrl.CalibrateSelectedCommand.ExecuteAsync(null);

        Assert.True(SpinWait.SpinUntil(() => Count(starts) > 0, 2000));
        Assert.Equal(1, ctrl.CalibrationFanCount);
        Assert.False(ctrl.CalibrateSelectedCommand.CanExecute(null)); // not twice at once
        await ctrl.StopCalibrationCommand.ExecuteAsync(null);
        await run;
        Assert.Equal(new[] { "hwmon0/pwm2" }, Snap(starts).Distinct());
    }

    [Fact]
    public void CalibrateSelected_IsLocked_ForAFanLeftToHardwareAuto()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        ctrl.SelectedFan!.IsManaged = false;
        Assert.False(ctrl.CalibrateSelectedCommand.CanExecute(null));
    }

    [Fact]
    public void ThePositionMenuAndTheDirectionSwitch_ActOnTheSelectedFan()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        OnboardingFanRow row = ctrl.Fans.First(f => f.FanId == "hwmon0/pwm1");
        Assert.Same(row, ctrl.SelectedFan); // the first fan is selected from the start
        Assert.False(ctrl.SelectedCanFlip);

        ctrl.PositionMenu.Single(m => m.Header == "Vorn" && m.Command is not null && m.AutomationName.Contains("Einlass")).Command!.Execute(null);
        Assert.Equal(FanLocation.CaseFrontIntake, row.Location.Value);
        Assert.True(ctrl.SelectedCanFlip);
        Assert.Equal("Gehäuse vorn · Einlass", ctrl.SelectedLocationLabel);

        row.DirectionIndex = 1;
        Assert.Equal(FanLocation.CaseFrontExhaust, row.Location.Value);
        // A click on the zone it sits in keeps the switched direction.
        ctrl.SchemaZones.Single(z => z.Key == FanLocation.CaseFrontIntake).Pick!.Execute(null);
        Assert.Equal(FanLocation.CaseFrontExhaust, row.Location.Value);
    }

    [Fact]
    public void Apply_InitialPrimarySelection_IgnoresHiddenCpuSensor()
    {
        (OnboardingController ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(config: new AppConfig
        {
            Sensors = new[] { new SensorConfig { SensorId = "hwmon0/temp1", Name = "CPU Package", Hidden = true } },
        }), fresh: true);

        Assert.Equal("hwmon0/temp2", ctrl.SelectedPrimarySensor?.Id);
    }

    [Fact]
    public void Apply_ListsAFanOnHardwareAutoSwitchedOff_AndLeavesAHiddenReadOnlyFanOut()
    {
        (OnboardingController ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(config: new AppConfig
        {
            Fans =
            [
                new FanConfig { FanId = "hwmon0/pwm2", Name = "Case Fan", Hidden = true },
                new FanConfig { FanId = "hwmon0/pwm3", Name = "Ro", Hidden = true },
            ],
        }), fresh: true);

        OnboardingFanRow left = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm2");
        Assert.False(left.IsManaged);
        Assert.Equal(OnboardingFanStatus.LeftAlone, left.Status);
        Assert.Equal("Hardware-Auto", left.StatusText);
        Assert.Equal(2, ctrl.ControllableFans.Count);
        Assert.DoesNotContain(ctrl.Fans, f => f.FanId == "hwmon0/pwm3"); // hidden read-only: display only, stays out
    }

    [Fact]
    public async Task SwitchingAFanOff_LeavesItToHardwareAuto_WithoutACurve()
    {
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm2");

        fan.IsManaged = false;
        Assert.False(fan.IdentifyCommand.CanExecute(null));
        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        Assert.True(cfg.Fans.Single(f => f.FanId == "hwmon0/pwm2").Hidden);
        Assert.False(cfg.Fans.Single(f => f.FanId == "hwmon0/pwm1").Hidden);
        Assert.All(cfg.Profiles, p => Assert.DoesNotContain(p.Assignments, a => a.FanId == "hwmon0/pwm2" && a.CurveId is not null));
    }

    [Fact]
    public void APump_StaysControlled_ItsSwitchLocked()
    {
        (OnboardingController ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(config: new AppConfig
        {
            Fans = [new FanConfig { FanId = "hwmon0/pwm2", Name = "Pump", IsPump = true, Hidden = true }],
        }), fresh: true);

        OnboardingFanRow pump = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm2");
        Assert.True(pump.IsManaged);
        Assert.False(pump.CanToggleManaged);
        Assert.Equal("Eine Pumpe steuert LinFan immer - die automatische Regelung des Mainboards könnte sie sonst anhalten.", pump.ControlTooltip);
    }

    // --- The pump switch: saved at once, every device action waits for the service --------------------

    private const string Pump = "hwmon0/pwm2";

    // The service's config of a first install: one fan known with its name, no entry for the pump yet, no profiles.
    private static AppConfig FirstRunConfig() => new()
    {
        Fans = [new FanConfig { FanId = "hwmon0/pwm1", Name = "CPU", Location = FanLocation.CpuCooler, MinPwm = 60 }],
        Sensors = [new SensorConfig { SensorId = "hwmon0/temp1", Name = "CPU Package" }],
        OnboardingCompleted = false,
    };

    // A snapshot whose config reports the given fans as pumps (the service took the marking over).
    private static MonitorSnapshot WithPumps(AppConfig config, params string[] pumps) => MakeSnapshot(config: config with
    {
        Fans = [.. config.Fans.Where(f => !pumps.Contains(f.FanId)),
            .. pumps.Select(id => (config.Fans.FirstOrDefault(f => f.FanId == id) ?? new FanConfig { FanId = id }) with { IsPump = true, Hidden = false })],
    });

    [Fact]
    public void MarkingAPump_SendsTheServicesConfig_WithOnlyThatMarking()
    {
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        AppConfig config = FirstRunConfig();
        ctrl.Apply(MakeSnapshot(config: config), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Name = "Renamed"; // a draft change: Finish saves it, not the marking

        ctrl.Fans.Single(f => f.FanId == Pump).IsPump = true;

        AppConfig saved = Assert.Single(sent);
        Assert.Equal(config with { Fans = saved.Fans }, saved); // the rest is the service's config, OnboardingCompleted too
        Assert.False(saved.OnboardingCompleted);
        Assert.Equal(2, saved.Fans.Count);
        Assert.Same(config.Fans[0], saved.Fans[0]); // the name typed meanwhile stays a draft
        Assert.Equal(new FanConfig { FanId = Pump, IsPump = true, Hidden = false }, saved.Fans[1]); // the missing entry, created
    }

    [Fact]
    public void MarkingASecondPump_BeforeTheFirstCameBack_SendsBoth()
    {
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        ctrl.Apply(MakeSnapshot(config: FirstRunConfig()), fresh: true);

        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").IsPump = true;
        ctrl.Fans.Single(f => f.FanId == Pump).IsPump = true; // no snapshot in between: the service holds only the newest save

        Assert.Equal(2, sent.Count);
        Assert.All(["hwmon0/pwm1", Pump], id => Assert.True(sent[1].Fans.Single(f => f.FanId == id).IsPump));
    }

    [Fact]
    public void AnUnsavedPumpMarking_LocksEveryDeviceAction_UntilTheServiceHasIt()
    {
        (OnboardingController ctrl, _) = MakeController();
        AppConfig config = FirstRunConfig();
        ctrl.Apply(MakeSnapshot(config: config), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Location = FanLocationOption.For(FanLocation.CaseFrontIntake);
        ctrl.SelectedFan = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1");
        Assert.True(ctrl.CalibrateAllCommand.CanExecute(null));

        ctrl.Fans.Single(f => f.FanId == Pump).IsPump = true; // no tick in between: the lock comes with the click

        string reason = Localizer.Instance["Onboarding.BlockedPumpPending"];
        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null));
        Assert.False(ctrl.CalibrateSelectedCommand.CanExecute(null));
        Assert.Equal(reason, ctrl.CalibrateTooltip);
        Assert.All(ctrl.ControllableFans, f =>
        {
            Assert.False(f.IdentifyCommand.CanExecute(null));
            Assert.Equal(reason, f.IdentifyTooltip);
        });
        ctrl.CurrentStep = OnboardingStep.Airflow;
        Assert.DoesNotContain(ctrl.AirflowHints, h => h.ActionLabel == "Kalibrieren"); // the notice offers no calibration
        ctrl.Apply(MakeSnapshot(config: config), fresh: true); // a tick before the service took it: still locked
        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null));

        ctrl.Apply(WithPumps(config, Pump), fresh: true);

        Assert.True(ctrl.CalibrateAllCommand.CanExecute(null));
        Assert.True(ctrl.CalibrateSelectedCommand.CanExecute(null));
        Assert.All(ctrl.ControllableFans, f => Assert.True(f.IdentifyCommand.CanExecute(null)));
        Assert.Contains(ctrl.AirflowHints, h => h.ActionLabel == "Kalibrieren");
    }

    [Fact]
    public async Task ACalibration_DoesNotStart_WhileAPumpMarkingIsUnsaved_EvenCalledDirectly()
    {
        var starts = new List<string>();
        var tachStarts = new List<string>();
        var ctrl = new OnboardingController(id => { lock (starts) starts.Add(id); return Task.CompletedTask; }, () => Task.CompletedTask,
            _ => Task.FromResult(true), () => { },
            sendStartTachMapping: id => { lock (tachStarts) tachStarts.Add(id); return Task.CompletedTask; },
            sendCancelTachMapping: () => Task.CompletedTask);
        ctrl.Apply(MakeSnapshot(config: FirstRunConfig()), fresh: true);
        ctrl.SelectedFan = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1");
        ctrl.Fans.Single(f => f.FanId == Pump).IsPump = true;

        // ExecuteAsync does not ask CanExecute: the run itself has to refuse.
        await ctrl.CalibrateAllCommand.ExecuteAsync(null);
        await ctrl.CalibrateSelectedCommand.ExecuteAsync(null);

        Assert.False(ctrl.IsCalibrating);
        Assert.Empty(Snap(starts));
        Assert.Empty(Snap(tachStarts)); // no coupling either: it throttles every other output, the pump too
    }

    [Fact]
    public async Task ThePumpSwitch_IsLockedWhileADeviceActionRunsOrOffline_NotInADryRun()
    {
        var cancel = new TaskCompletionSource();
        var ctrl = new OnboardingController(_ => Task.CompletedTask, () => cancel.Task, _ => Task.FromResult(true), () => { });
        ctrl.Apply(MakeSnapshot(), fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);
        Assert.True(fan.CanTogglePump);

        ctrl.Apply(MakeSnapshot() with { Connected = false }, fresh: true);
        Assert.False(fan.CanTogglePump);
        Assert.Equal(Localizer.Instance["FanSections.BlockedOffline"], fan.PumpTooltip);

        ctrl.Apply(MakeSnapshot() with { DryRun = true }, fresh: true);
        Assert.True(fan.CanTogglePump); // a setting, no device action
        Assert.Equal(Localizer.Instance["Onboarding.PumpTooltip"], fan.PumpTooltip);

        ctrl.Apply(MakeSnapshot() with { Identify = new IdentifyStatus("hwmon0/pwm1", Running: true, FailReason: null) }, fresh: true);
        Assert.False(fan.CanTogglePump); // another window identifies a fan
        Assert.Equal(Localizer.Instance["FanSections.BlockedBusy"], fan.PumpTooltip);
        ctrl.Apply(MakeSnapshot(), fresh: true);
        Assert.True(fan.CanTogglePump);

        Task run = ctrl.CalibrateAllCommand.ExecuteAsync(null);
        Assert.False(fan.CanTogglePump); // from the click on, not from the next tick
        Assert.Equal(Localizer.Instance["Onboarding.PumpSwitchCalibrating"], fan.PumpTooltip); // the way out: cancel, mark, again

        Task stop = ctrl.StopCalibrationCommand.ExecuteAsync(null); // its cancel is still on its way
        Assert.True(SpinWait.SpinUntil(() => !ctrl.IsCalibrating, 2000));
        Assert.False(fan.CanTogglePump);
        Assert.Equal(Localizer.Instance["FanSections.BlockedBusy"], fan.PumpTooltip); // stopping: nothing to cancel any more
        cancel.SetResult();
        await stop;
        await run;
        Assert.True(fan.CanTogglePump);
    }

    [Fact]
    public async Task DuringTheAssistantsCalibration_AMarkedPump_IsNotToldToSwitchItOn_AndIdentifyStaysLocked()
    {
        var cancel = new TaskCompletionSource();
        var ctrl = new OnboardingController(_ => Task.CompletedTask, () => cancel.Task, _ => Task.FromResult(true), () => { });
        AppConfig config = FirstRunConfig();
        ctrl.Apply(WithPumps(config, Pump), fresh: true);
        OnboardingFanRow pump = ctrl.Fans.Single(f => f.FanId == Pump);
        OnboardingFanRow other = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1");

        Task run = ctrl.CalibrateAllCommand.ExecuteAsync(null);
        ctrl.Apply(WithPumps(config, Pump), fresh: true); // between two of its steps: the service reports no busy action

        Assert.Equal(Localizer.Instance["FanSections.BlockedBusy"], pump.PumpTooltip); // it is on already
        Assert.Equal(Localizer.Instance["Onboarding.PumpSwitchCalibrating"], other.PumpTooltip);
        Assert.All(ctrl.ControllableFans, f => Assert.False(f.IdentifyCommand.CanExecute(null)));
        Assert.Equal(Localizer.Instance["FanSections.BlockedBusy"], other.IdentifyTooltip);

        Task stop = ctrl.StopCalibrationCommand.ExecuteAsync(null);
        cancel.SetResult();
        await stop;
        await run;
        ctrl.Apply(WithPumps(config, Pump), fresh: true);
        Assert.True(other.IdentifyCommand.CanExecute(null));
    }

    [Fact]
    public async Task SkipAndFinish_RightAfterTheMarking_SaveItToo()
    {
        (OnboardingController skipping, List<AppConfig> skipSent) = MakeController();
        skipping.Apply(MakeSnapshot(config: FirstRunConfig()), fresh: true);
        skipping.Fans.Single(f => f.FanId == Pump).IsPump = true;

        await skipping.SkipCommand.ExecuteAsync(null); // its echo has not come back yet

        AppConfig skipped = skipSent[^1];
        Assert.True(skipped.OnboardingCompleted);
        Assert.Contains(skipped.Fans, f => f.FanId == Pump && f.IsPump && !f.Hidden);

        (OnboardingController finishing, List<AppConfig> finishSent) = MakeController();
        finishing.Apply(MakeSnapshot(config: FirstRunConfig()), fresh: true);
        finishing.Fans.Single(f => f.FanId == Pump).IsPump = true;

        await finishing.FinishCommand.ExecuteAsync(null);

        FanConfig pump = finishSent[^1].Fans.Single(f => f.FanId == Pump);
        Assert.True(finishSent[^1].OnboardingCompleted);
        Assert.True(pump.IsPump);
        Assert.False(pump.Hidden);
    }

    [Fact]
    public async Task AMarkingMadeElsewhere_IsTakenOver_AndFinishKeepsIt()
    {
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        AppConfig config = FirstRunConfig();
        ctrl.Apply(MakeSnapshot(config: config), fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);

        ctrl.Apply(WithPumps(config, Pump), fresh: true); // marked in the settings, or in the file

        Assert.True(fan.IsPump);
        Assert.False(fan.PumpMarkingUnsaved);
        Assert.True(ctrl.CalibrateAllCommand.CanExecute(null));
        Assert.Empty(sent); // the service's own value: nothing to send back

        await ctrl.FinishCommand.ExecuteAsync(null);

        Assert.True(Assert.Single(sent).Fans.Single(f => f.FanId == Pump).IsPump);
    }

    [Fact]
    public async Task MarkingAFanOnHardwareAuto_TakesItOver_AndNeitherHidesNorStopsIt()
    {
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        MonitorSnapshot before = MakeSnapshot(config: FirstRunConfig() with
        {
            Fans = [.. FirstRunConfig().Fans, new FanConfig { FanId = Pump, Hidden = true, StopAtZero = true }],
        });
        ctrl.Apply(before, fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);
        Assert.False(fan.IsManaged);
        Assert.True(fan.StopAtZero);
        fan.CalibrationState = OnboardingCalibrationState.Done; // a fan's result from before

        fan.IsPump = true;

        Assert.True(fan.IsManaged);
        Assert.False(fan.CanToggleManaged); // LinFan always controls a pump
        Assert.False(fan.StopAtZero);
        Assert.False(fan.ShowsStopAtZero);
        Assert.Equal(OnboardingCalibrationState.Pending, fan.CalibrationState); // a pump is measured differently
        FanConfig marked = Assert.Single(sent).Fans.Single(f => f.FanId == Pump);
        Assert.False(marked.Hidden);
        Assert.False(marked.StopAtZero); // the save itself: a pump never stops
        ctrl.Apply(before, fresh: false); // a tick before the echo: the service's config still says stop
        Assert.False(fan.StopAtZero);

        await ctrl.FinishCommand.ExecuteAsync(null);

        FanConfig pump = sent[^1].Fans.Single(f => f.FanId == Pump);
        Assert.True(pump.IsPump);
        Assert.False(pump.Hidden);
        Assert.False(pump.StopAtZero);
        Assert.Contains(sent[^1].Profiles, p => p.Assignments.Any(a => a.FanId == Pump && a.CurveId is not null));
    }

    [Fact]
    public void UnmarkingAPump_SendsItAtOnce_LocksNoDeviceAction_OnlyItsOwnSwitch()
    {
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        MonitorSnapshot marked = WithPumps(FirstRunConfig(), Pump);
        ctrl.Apply(marked, fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);
        Assert.True(fan.IsPump);

        fan.IsPump = false;

        Assert.False(Assert.Single(sent).Fans.Single(f => f.FanId == Pump).IsPump);
        Assert.False(fan.PumpMarkingUnsaved); // the service protects it until the save arrives
        Assert.Equal("", ctrl.DeviceActionsBlockedReason);
        Assert.True(ctrl.CalibrateAllCommand.CanExecute(null));
        // Marking it again before the service has the un-marking could land between the two saves: the switch waits.
        Assert.False(fan.CanTogglePump);
        Assert.Equal(Localizer.Instance["Onboarding.PumpSwitchSaving"], fan.PumpTooltip);
        Assert.True(ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").CanTogglePump); // the other fans' switches stay free
        ctrl.Apply(marked, fresh: false); // the same snapshot again: no echo
        Assert.False(fan.CanTogglePump);

        ctrl.Apply(MakeSnapshot(config: FirstRunConfig()), fresh: true); // the service reports it

        Assert.True(fan.CanTogglePump);
        Assert.False(fan.IsPump);
        Assert.Equal(Localizer.Instance["Onboarding.PumpTooltip"], fan.PumpTooltip);
    }

    [Fact]
    public void MarkingAgain_AfterTheUnmarkingCameBack_LocksUntilTheServiceHasIt_AndTheOldEchoDoesNotUnmarkIt()
    {
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        AppConfig config = FirstRunConfig();
        ctrl.Apply(WithPumps(config, Pump), fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);
        fan.IsPump = false;
        MonitorSnapshot unmarked = MakeSnapshot(config: config);
        ctrl.Apply(unmarked, fresh: true);
        Assert.True(fan.CanTogglePump);

        fan.IsPump = true;

        Assert.True(sent[^1].Fans.Single(f => f.FanId == Pump).IsPump);
        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null));
        Assert.Equal(Localizer.Instance["Onboarding.BlockedPumpPending"], ctrl.DeviceActionsBlockedReason);
        ctrl.Apply(unmarked, fresh: false); // the un-marking's echo, applied again
        ctrl.Apply(MakeSnapshot(config: config), fresh: true); // and a tick before the service took the marking
        Assert.True(fan.IsPump); // no un-marking of itself
        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null));

        ctrl.Apply(WithPumps(config, Pump), fresh: true);

        Assert.True(fan.IsPump);
        Assert.True(ctrl.CalibrateAllCommand.CanExecute(null));
    }

    /// <summary>
    /// The race the switch's own lock closes, here past it (the property set directly): a pump un-marked and marked again
    /// before the service took the un-marking over. Its echo comes after the marking - the row must not follow it, and
    /// every device action waits for the marking's own echo; Skip and Finish in that window carry the marking.
    /// </summary>
    private static (OnboardingController Ctrl, List<AppConfig> Sent, OnboardingFanRow Fan, AppConfig Config) MarkedAgainBeforeTheUnmarkingsEcho(
        Func<int, bool>? sendSucceeds = null)
    {
        var sent = new List<AppConfig>();
        var ctrl = new OnboardingController(_ => Task.CompletedTask, () => Task.CompletedTask,
            cfg => { sent.Add(cfg); return Task.FromResult(sendSucceeds?.Invoke(sent.Count) ?? true); }, () => { });
        AppConfig config = FirstRunConfig();
        MonitorSnapshot marked = WithPumps(config, Pump);
        ctrl.Apply(marked, fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);
        fan.IsPump = false; // save 1
        Assert.False(fan.CanTogglePump); // the switch refuses what follows
        fan.IsPump = true; // save 2, before the service reported save 1
        ctrl.Apply(marked, fresh: false); // the poll applies the last snapshot again: still marked, from before both
        ctrl.Apply(MakeSnapshot(config: config), fresh: true); // the service took save 1 over
        return (ctrl, sent, fan, config);
    }

    [Fact]
    public void MarkedAgainBeforeTheUnmarkingCameBack_StaysMarkedAndLocked_UntilTheMarkingsEcho()
    {
        (OnboardingController ctrl, List<AppConfig> sent, OnboardingFanRow fan, AppConfig config) = MarkedAgainBeforeTheUnmarkingsEcho();

        Assert.Equal(2, sent.Count);
        Assert.True(sent[1].Fans.Single(f => f.FanId == Pump).IsPump);
        Assert.True(fan.IsPump);
        Assert.True(fan.PumpMarkingUnsaved);
        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null));
        Assert.All(ctrl.ControllableFans, f => Assert.False(f.IdentifyCommand.CanExecute(null)));
        Assert.Equal(2, sent.Count); // following nothing, sending nothing

        ctrl.Apply(WithPumps(config, Pump), fresh: true); // save 2 arrives: no earlier marking is out, so it is save 2's

        Assert.True(fan.IsPump);
        Assert.True(ctrl.CalibrateAllCommand.CanExecute(null));
        Assert.True(fan.CanTogglePump);
    }

    [Fact]
    public void MarkingAPump_LocksItsOwnSwitch_UntilTheService_ReportsTheMarking()
    {
        (OnboardingController ctrl, _) = MakeController();
        AppConfig config = FirstRunConfig();
        ctrl.Apply(MakeSnapshot(config: config), fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);

        fan.IsPump = true;

        Assert.False(fan.CanTogglePump);
        Assert.Equal(Localizer.Instance["Onboarding.PumpSwitchSaving"], fan.PumpTooltip);
        Assert.True(ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").CanTogglePump);
        ctrl.Apply(MakeSnapshot(config: config), fresh: true); // a tick before the service took it
        Assert.False(fan.CanTogglePump);

        ctrl.Apply(WithPumps(config, Pump), fresh: true);

        Assert.True(fan.CanTogglePump);
        Assert.True(fan.IsPump);
    }

    [Fact]
    public void AMarkingThatDoesNotComeBack_FreesItsSwitch_OnceOverdue_SoItCanBeSentAgain()
    {
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        AppConfig config = FirstRunConfig();
        ctrl.Apply(MakeSnapshot(config: config), fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);
        fan.IsPump = true;

        for (int tick = 0; tick < OnboardingFanRow.EchoTicks; tick++)
            ctrl.Apply(MakeSnapshot(config: config), fresh: true);

        Assert.True(fan.CanTogglePump);
        Assert.Equal(Localizer.Instance["Onboarding.PumpSaveFailed"], ctrl.DeviceActionsBlockedReason);
        fan.IsPump = false;
        fan.IsPump = true; // blocked by nothing: the earlier marking is overdue, not on its way
        Assert.Equal(3, sent.Count);
        Assert.True(sent[^1].Fans.Single(f => f.FanId == Pump).IsPump);
    }

    [Fact]
    public void AFailedMarking_FreesItsSwitch_AtOnce()
    {
        var ctrl = new OnboardingController(_ => Task.CompletedTask, () => Task.CompletedTask, _ => Task.FromResult(false), () => { });
        ctrl.Apply(MakeSnapshot(config: FirstRunConfig()), fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);

        fan.IsPump = true;

        Assert.True(fan.CanTogglePump);
        Assert.Equal(Localizer.Instance["Onboarding.PumpSaveFailed"], ctrl.DeviceActionsBlockedReason);
    }

    /// <summary>
    /// The mirror of <see cref="MarkedAgainBeforeTheUnmarkingsEcho"/>, past the switch's lock: marked, un-marked and marked
    /// again before the service reported anything. The marking's echo and then the un-marking's come in - the row stays
    /// marked, and every device action waits.
    /// </summary>
    [Theory]
    [InlineData("echo")]
    [InlineData("skip")]
    [InlineData("finish")]
    public async Task MarkedUnmarkedAndMarkedAgain_TheEarlierMovesEchoes_DoNotUnmarkTheRow(string then)
    {
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        AppConfig config = FirstRunConfig();
        ctrl.Apply(MakeSnapshot(config: config), fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);
        fan.IsPump = true;
        fan.IsPump = false;
        fan.IsPump = true;

        ctrl.Apply(WithPumps(config, Pump), fresh: true); // save 1
        ctrl.Apply(MakeSnapshot(config: config), fresh: true); // save 2 - save 3 still to come

        Assert.True(fan.IsPump);
        Assert.True(fan.PumpMarkingUnsaved);
        Assert.False(fan.CanTogglePump);
        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null));
        Assert.All(ctrl.ControllableFans, f => Assert.False(f.IdentifyCommand.CanExecute(null)));
        if (then == "echo")
        {
            // Save 3 - indistinguishable from save 1's echo, so it holds until it stood for EchoTicks fresh ticks.
            ctrl.Apply(WithPumps(config, Pump), fresh: true);
            Assert.True(fan.PumpMarkingUnsaved);
            for (int tick = 3; tick < OnboardingFanRow.EchoTicks; tick++)
                ctrl.Apply(WithPumps(config, Pump), fresh: true);
            Assert.True(fan.IsPump);
            Assert.False(fan.PumpMarkingUnsaved);
            Assert.True(ctrl.CalibrateAllCommand.CanExecute(null));
            return;
        }

        if (then == "finish")
            await ctrl.FinishCommand.ExecuteAsync(null);
        else
            await ctrl.SkipCommand.ExecuteAsync(null);

        Assert.True(sent[^1].OnboardingCompleted);
        Assert.True(sent[^1].Fans.Single(f => f.FanId == Pump).IsPump);
    }

    [Fact]
    public async Task SkipAfterAFinish_StillSends_AMarkingWhoseOwnSaveFailed()
    {
        var sent = new List<AppConfig>();
        bool failNext = false;
        var ctrl = new OnboardingController(_ => Task.CompletedTask, () => Task.CompletedTask,
            cfg => { sent.Add(cfg); return Task.FromResult(!failNext); }, () => { });
        AppConfig config = FirstRunConfig();
        ctrl.Apply(MakeSnapshot(config: config), fresh: true);
        await ctrl.FinishCommand.ExecuteAsync(null);
        ctrl.BackCommand.Execute(null);
        int finishSends = sent.Count;

        failNext = true;
        ctrl.Fans.Single(f => f.FanId == Pump).IsPump = true; // its own save fails
        failNext = false;
        await ctrl.SkipCommand.ExecuteAsync(null);

        Assert.Equal(finishSends + 2, sent.Count);
        Assert.True(sent[^1].Fans.Single(f => f.FanId == Pump).IsPump);
        // Built on the finish, not on the snapshot from before it: nothing of the finish is taken back.
        Assert.True(sent[^1].OnboardingCompleted);
        Assert.Equal(sent[finishSends - 1].Profiles, sent[^1].Profiles);
        Assert.NotEmpty(sent[^1].Profiles);
    }

    [Fact]
    public async Task ClosingRightAfterAFinish_WithAMarkingStillOnItsWay_SendsNothingMore()
    {
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        ctrl.Apply(MakeSnapshot(config: FirstRunConfig()), fresh: true);
        ctrl.Fans.Single(f => f.FanId == Pump).IsPump = true; // its echo has not come back
        await ctrl.FinishCommand.ExecuteAsync(null);
        int afterFinish = sent.Count;
        Assert.True(sent[^1].Fans.Single(f => f.FanId == Pump).IsPump); // the finish carried it

        await ctrl.SkipCommand.ExecuteAsync(null); // the window's X on the done page, before the next tick

        Assert.Equal(afterFinish, sent.Count);
    }

    [Fact]
    public async Task Skip_WhileTheServiceIsOffline_SendsNothing()
    {
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        ctrl.Apply(MakeSnapshot(config: FirstRunConfig()), fresh: true);
        ctrl.Apply(MakeSnapshot(config: FirstRunConfig()) with { Connected = false, Config = AppConfig.Empty }, fresh: true);

        await ctrl.SkipCommand.ExecuteAsync(null);

        Assert.Empty(sent);
    }

    [Fact]
    public async Task AMarkingRightAfterAFinish_BuildsOnTheFinish_NotOnTheSnapshotFromBeforeIt()
    {
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        AppConfig config = FirstRunConfig();
        ctrl.Apply(MakeSnapshot(config: config), fresh: true);
        await ctrl.FinishCommand.ExecuteAsync(null);
        AppConfig finished = sent[^1];
        ctrl.BackCommand.Execute(null);

        ctrl.Fans.Single(f => f.FanId == Pump).IsPump = true; // before the service reported the finish

        Assert.True(sent[^1].OnboardingCompleted);
        Assert.Equal(finished.Profiles, sent[^1].Profiles);
        Assert.True(sent[^1].Fans.Single(f => f.FanId == Pump).IsPump);

        for (int tick = 0; tick < OnboardingFanRow.EchoTicks; tick++)
            ctrl.Apply(MakeSnapshot(config: finished), fresh: true); // the service has it by now
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").IsPump = true;
        Assert.Same(finished.Profiles, sent[^1].Profiles); // built on the service's config again
    }

    [Fact]
    public async Task SkipAfterAFinish_SendsNothing_WhenNoMarkingIsMissing()
    {
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        AppConfig config = FirstRunConfig();
        ctrl.Apply(MakeSnapshot(config: config), fresh: true);
        await ctrl.FinishCommand.ExecuteAsync(null);
        ctrl.BackCommand.Execute(null);
        ctrl.Fans.Single(f => f.FanId == Pump).IsPump = true;
        ctrl.Apply(WithPumps(config, Pump), fresh: true);
        int before = sent.Count;

        await ctrl.SkipCommand.ExecuteAsync(null);

        Assert.Equal(before, sent.Count);
    }

    [Fact]
    public async Task MarkedAgainBeforeTheUnmarkingCameBack_ACalibrationDoesNotStart_EvenWhileTheServiceStillReportsThePump()
    {
        var starts = new List<string>();
        var ctrl = new OnboardingController(id => { lock (starts) starts.Add(id); return Task.CompletedTask; }, () => Task.CompletedTask,
            _ => Task.FromResult(true), () => { });
        MonitorSnapshot marked = WithPumps(FirstRunConfig(), Pump);
        ctrl.Apply(marked, fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);
        fan.IsPump = false;
        fan.IsPump = true;
        ctrl.Apply(marked, fresh: true); // a fresh tick that still reports the pump: save 1 may land in the next

        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null));
        await ctrl.CalibrateAllCommand.ExecuteAsync(null); // ExecuteAsync does not ask CanExecute
        Assert.False(ctrl.IsCalibrating);
        Assert.Empty(Snap(starts));
    }

    [Fact]
    public async Task MarkedAgainBeforeTheUnmarkingCameBack_SkipSendsTheMarking()
    {
        (OnboardingController ctrl, List<AppConfig> sent, _, _) = MarkedAgainBeforeTheUnmarkingsEcho();

        await ctrl.SkipCommand.ExecuteAsync(null);

        Assert.True(sent[^1].OnboardingCompleted);
        Assert.True(sent[^1].Fans.Single(f => f.FanId == Pump).IsPump);
    }

    [Fact]
    public async Task MarkedAgainBeforeTheUnmarkingCameBack_FinishSendsTheMarking()
    {
        (OnboardingController ctrl, List<AppConfig> sent, _, _) = MarkedAgainBeforeTheUnmarkingsEcho();

        await ctrl.FinishCommand.ExecuteAsync(null);

        FanConfig pump = sent[^1].Fans.Single(f => f.FanId == Pump);
        Assert.True(sent[^1].OnboardingCompleted);
        Assert.True(pump.IsPump);
        Assert.False(pump.Hidden);
    }

    [Fact]
    public void MarkedAgainBeforeTheUnmarkingCameBack_AFailedMarking_KeepsTheLock_AndSaysSo()
    {
        (OnboardingController ctrl, _, OnboardingFanRow fan, _) = MarkedAgainBeforeTheUnmarkingsEcho(sendSucceeds: n => n != 2);

        string failed = Localizer.Instance["Onboarding.PumpSaveFailed"];
        Assert.True(fan.IsPump);
        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null));
        Assert.Equal(failed, ctrl.StatusMessage);
        Assert.Equal(failed, ctrl.DeviceActionsBlockedReason); // the lock names the way to retry
    }

    [Fact]
    public void MarkingAndUnmarkingAtOnce_AStaleEchoOfTheMarking_DoesNotMarkTheRow()
    {
        (OnboardingController ctrl, _) = MakeController();
        AppConfig config = FirstRunConfig();
        ctrl.Apply(MakeSnapshot(config: config), fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);
        fan.IsPump = true;
        fan.IsPump = false; // before the service reported the marking

        ctrl.Apply(WithPumps(config, Pump), fresh: true); // the service took the marking, the un-marking follows next tick

        Assert.False(fan.IsPump);
        Assert.False(fan.CanTogglePump); // the un-marking is on its way: no marking in between
        Assert.True(ctrl.CalibrateAllCommand.CanExecute(null)); // the service protects the fan meanwhile

        ctrl.Apply(MakeSnapshot(config: config), fresh: true);

        Assert.False(fan.IsPump);
        Assert.True(fan.CanTogglePump);
    }

    [Fact]
    public void AMoveBackWithoutAnyEcho_SettlesAfterTheEchoTicks_ThenTheRowFollowsTheServiceAgain()
    {
        (OnboardingController ctrl, _) = MakeController();
        AppConfig config = FirstRunConfig();
        MonitorSnapshot unmarked = MakeSnapshot(config: config);
        ctrl.Apply(unmarked, fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);
        fan.IsPump = true;
        fan.IsPump = false; // the service kept only the newest save: it never reports the marking

        for (int i = 0; i < OnboardingFanRow.EchoTicks; i++)
            ctrl.Apply(MakeSnapshot(config: config), fresh: true);
        ctrl.Apply(WithPumps(config, Pump), fresh: true); // marked elsewhere (the settings)

        Assert.True(fan.IsPump);
        Assert.False(fan.PumpMarkingUnsaved);
    }

    [Fact]
    public void AMarkingWithoutAnEcho_SaysAfterTheEchoTicksThatItWasNotSaved_AndStaysLocked()
    {
        (OnboardingController ctrl, _) = MakeController();
        AppConfig config = FirstRunConfig();
        MonitorSnapshot unmarked = MakeSnapshot(config: config);
        ctrl.Apply(unmarked, fresh: true);
        ctrl.Fans.Single(f => f.FanId == Pump).IsPump = true;
        string pending = Localizer.Instance["Onboarding.BlockedPumpPending"];
        Assert.Equal(pending, ctrl.DeviceActionsBlockedReason);

        for (int i = 0; i < OnboardingFanRow.EchoTicks - 1; i++)
        {
            ctrl.Apply(MakeSnapshot(config: config), fresh: true);
            ctrl.Apply(unmarked, fresh: false); // the same tick again counts nothing
        }
        Assert.Equal(pending, ctrl.DeviceActionsBlockedReason);

        ctrl.Apply(MakeSnapshot(config: config), fresh: true);

        string failed = Localizer.Instance["Onboarding.PumpSaveFailed"];
        Assert.Equal(failed, ctrl.DeviceActionsBlockedReason);
        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null)); // the lock stays

        ctrl.Apply(WithPumps(config, Pump), fresh: true); // late after all

        Assert.True(ctrl.CalibrateAllCommand.CanExecute(null));
        Assert.Equal("", ctrl.DeviceActionsBlockedReason);
    }

    [Fact]
    public void AcrossAReconnect_AnUnmarkingGivesWayToTheServicesMarking_AMarkingStaysLocked()
    {
        (OnboardingController ctrl, _) = MakeController();
        AppConfig config = FirstRunConfig() with
        {
            Fans = [.. FirstRunConfig().Fans, new FanConfig { FanId = Pump, IsPump = true }],
        };
        ctrl.Apply(MakeSnapshot(config: config), fresh: true);
        OnboardingFanRow pump = ctrl.Fans.Single(f => f.FanId == Pump);
        OnboardingFanRow other = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1");
        pump.IsPump = false;
        other.IsPump = true;

        ctrl.Apply(MakeSnapshot(config: config) with { Connected = false }, fresh: true);
        ctrl.Apply(MakeSnapshot(config: config), fresh: true); // a new run of the service: neither save arrived

        Assert.True(pump.IsPump); // the service's marking again, the safe side
        Assert.True(pump.CanTogglePump);
        Assert.True(other.IsPump);
        Assert.True(other.PumpMarkingUnsaved);
        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null));
    }

    [Fact]
    public async Task AnUnmarkingThatCouldNotBeSent_StaysOff_FreesTheSwitch_AndFinishCarriesIt()
    {
        bool ok = false;
        var sent = new List<AppConfig>();
        var ctrl = new OnboardingController(_ => Task.CompletedTask, () => Task.CompletedTask,
            cfg => { sent.Add(cfg); return Task.FromResult(ok); }, () => { });
        MonitorSnapshot marked = WithPumps(FirstRunConfig(), Pump);
        ctrl.Apply(marked, fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);

        fan.IsPump = false;

        Assert.False(fan.IsPump); // the user's move stays
        Assert.True(fan.CanTogglePump); // nothing of it is on its way
        Assert.Equal("", ctrl.StatusMessage); // „calibrating stays locked" would not be true
        Assert.True(ctrl.CalibrateAllCommand.CanExecute(null)); // the service still protects the fan
        for (int i = 0; i < OnboardingFanRow.EchoTicks + 1; i++)
            ctrl.Apply(marked, fresh: true);
        Assert.False(fan.IsPump);

        ok = true;
        await ctrl.FinishCommand.ExecuteAsync(null);

        Assert.False(sent[^1].Fans.Single(f => f.FanId == Pump).IsPump);
    }

    [Fact]
    public void AMarkingThatCouldNotBeSent_KeepsTheLock_AndSaysHowToRetry()
    {
        bool ok = false;
        var ctrl = new OnboardingController(_ => Task.CompletedTask, () => Task.CompletedTask, _ => Task.FromResult(ok), () => { });
        AppConfig config = FirstRunConfig();
        ctrl.Apply(MakeSnapshot(config: config), fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);

        fan.IsPump = true;
        ctrl.Apply(MakeSnapshot(config: config), fresh: true);

        string failed = Localizer.Instance["Onboarding.PumpSaveFailed"];
        Assert.Equal(failed, ctrl.StatusMessage);
        Assert.Equal(failed, ctrl.CalibrateTooltip);
        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null));

        ok = true;
        fan.IsPump = false;
        fan.IsPump = true; // the retry the status names

        Assert.Equal("", ctrl.StatusMessage);
        Assert.Equal(Localizer.Instance["Onboarding.BlockedPumpPending"], ctrl.CalibrateTooltip);
        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null)); // until the service has it
        ctrl.Apply(WithPumps(config, Pump), fresh: true);
        Assert.True(ctrl.CalibrateAllCommand.CanExecute(null));
    }

    [Fact]
    public void ThePumpLock_IsRelabelled_WhenTheLanguageChanges()
    {
        (OnboardingController ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(config: FirstRunConfig()), fresh: true);
        OnboardingFanRow fan = ctrl.Fans.Single(f => f.FanId == Pump);
        fan.IsPump = true;
        try
        {
            Localizer.Instance.SetLanguage(LanguageChoice.English);

            string pending = Localizer.Instance["Onboarding.BlockedPumpPending"];
            Assert.StartsWith("One moment", pending);
            Assert.Equal(pending, ctrl.CalibrateTooltip);
            Assert.Equal(pending, fan.IdentifyTooltip);
        }
        finally
        {
            Localizer.Instance.SetLanguage(LanguageChoice.German);
        }
        Assert.Equal(Localizer.Instance["Onboarding.BlockedPumpPending"], ctrl.CalibrateTooltip);
    }

    /// <summary>
    /// The assistant and the settings offer the switch in every build: at every fan LinFan can drive, in a laptop too -
    /// never at a fan it can only read.
    /// </summary>
    [Fact]
    public void ThePumpSwitch_IsOfferedAtEveryControllableFan_InATowerAndALaptop_NotAtAReadOnlyOne()
    {
        (OnboardingController tower, _) = MakeController();
        tower.Apply(MakeSnapshot(), fresh: true);
        Assert.All(tower.ControllableFans, f => Assert.True(f.CanTogglePump));
        Assert.False(tower.Fans.Single(f => f.FanId == "hwmon0/pwm3").CanTogglePump); // read-only

        OnboardingController laptop = LaptopController();
        Assert.All(laptop.ControllableFans, f => Assert.True(f.CanTogglePump));
    }

    [Fact]
    public void TheCalibrationCard_AsksToMarkAPumpFirst_UntilOneIsMarked()
    {
        (OnboardingController ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        Assert.True(ctrl.ShowCalibrationPumpHint);
        Assert.Equal("Misst die Lüfter nacheinander. Dabei siehst du, welcher wo sitzt.", ctrl.CalibrationText);

        ctrl.Fans.Single(f => f.FanId == Pump).IsPump = true;

        Assert.False(ctrl.ShowCalibrationPumpHint);
    }

    [Fact]
    public void TheCalibrationCard_DoesNotAskToMarkAPump_InALaptop_OrWithAPumpMarkedAlready()
    {
        Assert.False(LaptopController().ShowCalibrationPumpHint);

        (OnboardingController ctrl, _) = MakeController();
        ctrl.Apply(WithPumps(FirstRunConfig(), Pump), fresh: true); // marked in the settings, or by an earlier run
        Assert.False(ctrl.ShowCalibrationPumpHint);
    }

    [Fact]
    public void ThePumpLock_IsSpelledOutInTheCalibrationCard_WhileItHolds()
    {
        (OnboardingController ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(config: FirstRunConfig()), fresh: true);
        Assert.False(ctrl.HasPumpLockNote);

        ctrl.Fans.Single(f => f.FanId == Pump).IsPump = true;

        Assert.True(ctrl.HasPumpLockNote);
        Assert.Equal(ctrl.DeviceActionsBlockedReason, ctrl.PumpLockNote);

        ctrl.Apply(WithPumps(FirstRunConfig(), Pump), fresh: true);
        Assert.False(ctrl.HasPumpLockNote);
    }

    /// <summary>
    /// Before the first run the pump notes' slot keeps its height (the switch must not move under the pointer while they
    /// come and go); after a run it is gone - no empty band under the result - and comes back only while the lock note shows.
    /// </summary>
    [Fact]
    public async Task ThePumpNotesSlot_AfterARun_IsThereOnlyWhileANoteShows()
    {
        var calStarts = new List<string>();
        var ctrl = new OnboardingController(
            sendStartCalibration: id => { lock (calStarts) calStarts.Add(id); return Task.CompletedTask; },
            sendCancelCalibration: () => Task.CompletedTask,
            sendConfig: _ => Task.FromResult(true),
            onClose: () => { });
        var fans = new[] { new FanReading("f1", "A", 0, 0, CanControl: true) };
        ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);
        Assert.True(ctrl.ShowsPumpNoteSlot); // before the first run: kept, notes or not

        Task calTask = ctrl.CalibrateAllCommand.ExecuteAsync(null);
        Assert.True(SpinWait.SpinUntil(() => Count(calStarts) == 1, 2000));
        ctrl.Apply(MakeSnapshot(fans: fans, calibration: new CalibrationStatus("f1", CalibrationPhase.Done, 0, 0, Running: false,
            Done: true, StartPwm: 80, FailReason: null)), fresh: true);
        await calTask;
        Assert.Equal(OnboardingCalibrationCard.Finished, ctrl.CalibrationCard);
        Assert.False(ctrl.ShowsPumpNoteSlot);

        ctrl.Fans[0].IsPump = true; // the marking's lock: its note shows
        Assert.True(ctrl.ShowsPumpLockPending);
        Assert.True(ctrl.ShowsPumpNoteSlot);

        ctrl.Apply(MakeSnapshot(fans: fans, config: new AppConfig { Fans = [new FanConfig { FanId = "f1", IsPump = true }] }),
            fresh: true);
        Assert.False(ctrl.HasPumpLockNote);
        Assert.False(ctrl.ShowsPumpNoteSlot);
    }

    [Fact]
    public async Task Finish_KeepsHiddenFanConfig_NoDataLoss()
    {
        var hidden = new FanConfig
        {
            FanId = "hwmon0/pwm2",
            Name = "Ghost",
            Hidden = true,
            Location = FanLocation.CaseFrontIntake,
            MinPwm = 30,
            MaxPwm = 200,
            Calibration = new FanCalibration { StartPwm = 40, MinRpm = 500, MaxRpm = 1800 },
        };
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        ctrl.Apply(MakeSnapshot(config: new AppConfig { Fans = new[] { hidden } }), fresh: true);

        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig result = Assert.Single(sent);
        FanConfig kept = result.Fans.Single(f => f.FanId == "hwmon0/pwm2");
        Assert.True(kept.Hidden);
        Assert.Equal("Ghost", kept.Name);
        Assert.Equal(FanLocation.CaseFrontIntake, kept.Location);
        Assert.Equal((byte)30, kept.MinPwm);
        Assert.Equal((byte)200, kept.MaxPwm);
        Assert.Equal((byte)40, kept.Calibration?.StartPwm);
    }

    [Fact]
    public async Task Finish_NullsDanglingCurveId_OnHiddenFan()
    {
        var hidden = new FanConfig
        {
            FanId = "hwmon0/pwm2",
            Name = "Ghost",
            Hidden = true,
            AssignedCurveId = "old-curve",
        };
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        ctrl.Apply(MakeSnapshot(config: new AppConfig { Fans = new[] { hidden } }), fresh: true);

        await ctrl.FinishCommand.ExecuteAsync(null);

        // Finish replaces the whole curve set → "old-curve" no longer exists. The persisted config
        // must not keep the dangling reference: null = hardware auto, a regular state. (The
        // ControlLoop additionally treats dangling ids like null at runtime - defense in depth.)
        AppConfig result = Assert.Single(sent);
        Assert.Null(result.Fans.Single(f => f.FanId == "hwmon0/pwm2").AssignedCurveId);
    }

    [Fact]
    public async Task Finish_KeepsConfigOfUndiscoveredSensor()
    {
        // A config entry whose sensor is missing from the current discovery (unplugged, EIO) has no
        // wizard row - Finish must carry it over verbatim instead of dropping name/group/visibility.
        var gone = new SensorConfig { SensorId = "gone/temp1", Name = "USB Probe", Group = "Extern", Hidden = true };
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        ctrl.Apply(MakeSnapshot(config: new AppConfig { Sensors = new[] { gone } }), fresh: true);

        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig result = Assert.Single(sent);
        SensorConfig kept = result.Sensors.Single(s => s.SensorId == "gone/temp1");
        Assert.Equal("USB Probe", kept.Name);
        Assert.Equal("Extern", kept.Group);
        Assert.True(kept.Hidden);
    }

    [Fact]
    public async Task WindowClose_DuringFinishSend_DoesNotSendProfilelessConfig()
    {
        // Closing the window while Finish's send is in flight runs OnClosing→Skip. The latch must
        // already be set, otherwise Skip races a profile-less config against the profile config.
        var sent = new List<AppConfig>();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool closeCalled = false;
        var ctrl = new OnboardingController(
            sendStartCalibration: _ => Task.CompletedTask,
            sendCancelCalibration: () => Task.CompletedTask,
            sendConfig: cfg => { sent.Add(cfg); return gate.Task; },
            onClose: () => closeCalled = true);
        ctrl.Apply(MakeSnapshot(config: new AppConfig { Fans = [new FanConfig { FanId = "f1", Name = "Fan" }] }), fresh: true);

        Task finish = ctrl.FinishCommand.ExecuteAsync(null); // blocks on the in-flight send
        await ctrl.SkipCommand.ExecuteAsync(null);           // window-X while sending

        gate.SetResult(true);
        await finish;

        AppConfig cfg = Assert.Single(sent);   // only Finish's config went out
        Assert.Equal(3, cfg.Profiles.Count);
        Assert.True(closeCalled);              // and the wizard still tore down
    }

    [Fact]
    public async Task Finish_SendFails_ReArmsLatch_SoSkipStillSends()
    {
        var results = new Queue<bool>([false, true]);
        var sent = new List<AppConfig>();
        var ctrl = new OnboardingController(
            sendStartCalibration: _ => Task.CompletedTask,
            sendCancelCalibration: () => Task.CompletedTask,
            sendConfig: cfg => { sent.Add(cfg); return Task.FromResult(results.Dequeue()); },
            onClose: () => { });
        ctrl.Apply(MakeSnapshot(config: new AppConfig { Fans = [new FanConfig { FanId = "f1", Name = "Fan" }] }), fresh: true);

        await ctrl.FinishCommand.ExecuteAsync(null); // save fails → stays on the profile step
        Assert.NotEqual(OnboardingStep.Done, ctrl.CurrentStep);
        Assert.False(string.IsNullOrEmpty(ctrl.StatusMessage));

        await ctrl.SkipCommand.ExecuteAsync(null);   // latch was re-armed → Skip can still persist

        Assert.Equal(2, sent.Count);
        Assert.True(sent[^1].OnboardingCompleted);
    }

    // ---------------------------------------------------------------------------
    // Sequenz „koppeln → kalibrieren" (Tacho-Kopplung als Vorstufe pro Lüfter)
    // ---------------------------------------------------------------------------

    private sealed record CouplingHarness(
        OnboardingController Ctrl, List<string> TachStarts, List<string> CalStarts, List<int> TachCancels);

    private static CouplingHarness MakeCouplingController()
    {
        var tachStarts = new List<string>();
        var calStarts = new List<string>();
        var tachCancels = new List<int>();
        var ctrl = new OnboardingController(
            sendStartCalibration: id => { lock (calStarts) calStarts.Add(id); return Task.CompletedTask; },
            sendCancelCalibration: () => Task.CompletedTask,
            sendConfig: _ => Task.FromResult(true),
            onClose: () => { },
            sendStartTachMapping: id => { lock (tachStarts) tachStarts.Add(id); return Task.CompletedTask; },
            sendCancelTachMapping: () => { lock (tachCancels) tachCancels.Add(1); return Task.CompletedTask; });
        return new CouplingHarness(ctrl, tachStarts, calStarts, tachCancels);
    }

    private static int Count<T>(List<T> list) { lock (list) return list.Count; }
    private static T[] Snap<T>(List<T> list) { lock (list) return list.ToArray(); }

    private static TachMappingStatus Matched(string fanId) =>
        new(fanId, TachMappingPhase.Matched, Running: false, MatchedTachId: fanId + "-tach", RiseRpm: 800);

    private static TachMappingStatus NoResponse(string fanId) =>
        new(fanId, TachMappingPhase.NoResponse, Running: false);

    private static TachMappingStatus Ambiguous(string fanId) =>
        new(fanId, TachMappingPhase.Ambiguous, Running: false);

    private static TachMappingStatus TachFailed(string fanId) =>
        new(fanId, TachMappingPhase.Failed, Running: false,
            FailReason: TachMappingFailReason.OverTemperature, OverTempC: 95, OverLimitC: 90);

    private static CalibrationStatus CalDone(string fanId) =>
        new(fanId, CalibrationPhase.Done, 0, 0, Running: false, Done: true, StartPwm: 96, FailReason: null);

    /// <summary>Ein Lüfter ohne Live-Drehzahl (Rpm 0) → kein brauchbarer Tacho; nicht-eindeutige Kopplung überspringt.</summary>
    private static FanReading[] OneFan() =>
        [new("f1", "Fan A", 0, 0, CanControl: true)];

    /// <summary>Ein Lüfter, der bereits eine positive Live-Drehzahl liefert → ein brauchbarer Tacho ist vorhanden.</summary>
    private static FanReading[] OneFanWithTacho(double rpm = 1500) =>
        [new("f1", "Fan A", rpm, 0, CanControl: true)];

    [Fact]
    public async Task Coupling_Matched_ThenCalibratesFan()
    {
        CouplingHarness h = MakeCouplingController();
        FanReading[] fans = OneFan();
        h.Ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);

        Task calTask = h.Ctrl.CalibrateAllCommand.ExecuteAsync(null);

        // Phase 1: Kopplung gestartet, Lüfter im Coupling-Zustand (noch nicht kalibriert).
        Assert.True(SpinWait.SpinUntil(() => Count(h.TachStarts) == 1, 2000), "StartTachMapping kam nicht");
        Assert.Equal(OnboardingCalibrationState.Coupling, h.Ctrl.ControllableFans[0].CalibrationState);
        Assert.Empty(Snap(h.CalStarts));

        // Matched → weiter zur Kalibrierung (nutzt den gekoppelten Tacho).
        h.Ctrl.Apply(MakeSnapshot(fans: fans, tachMapping: Matched("f1")), fresh: true);
        Assert.True(SpinWait.SpinUntil(() => Count(h.CalStarts) == 1, 2000), "StartCalibration nach Matched kam nicht");
        Assert.Equal(OnboardingCalibrationState.Running, h.Ctrl.ControllableFans[0].CalibrationState);

        // Kalibrierung fertig → Sequenz endet.
        h.Ctrl.Apply(MakeSnapshot(fans: fans, calibration: CalDone("f1")), fresh: true);
        await calTask;

        Assert.Equal(OnboardingCalibrationState.Done, h.Ctrl.ControllableFans[0].CalibrationState);
        Assert.Equal(new[] { "f1" }, Snap(h.TachStarts));
        Assert.Equal(new[] { "f1" }, Snap(h.CalStarts));
        Assert.False(h.Ctrl.IsCalibrating);
    }

    [Fact]
    public async Task Coupling_NoResponse_SkipsCalibration_MarksNoTacho()
    {
        CouplingHarness h = MakeCouplingController();
        FanReading[] fans = OneFan();
        h.Ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);

        Task calTask = h.Ctrl.CalibrateAllCommand.ExecuteAsync(null);
        Assert.True(SpinWait.SpinUntil(() => Count(h.TachStarts) == 1, 2000));

        h.Ctrl.Apply(MakeSnapshot(fans: fans, tachMapping: NoResponse("f1")), fresh: true);
        await calTask;

        Assert.Equal(OnboardingCalibrationState.NoTacho, h.Ctrl.ControllableFans[0].CalibrationState);
        Assert.Empty(Snap(h.CalStarts));       // keine Kalibrierung ohne Tacho
        Assert.Equal(1, Count(h.TachCancels));  // Abschluss-Status quittiert
        Assert.False(h.Ctrl.IsCalibrating);
    }

    [Fact]
    public async Task Coupling_Ambiguous_SkipsCalibration_MarksAmbiguous()
    {
        CouplingHarness h = MakeCouplingController();
        FanReading[] fans = OneFan();
        h.Ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);

        Task calTask = h.Ctrl.CalibrateAllCommand.ExecuteAsync(null);
        Assert.True(SpinWait.SpinUntil(() => Count(h.TachStarts) == 1, 2000));

        h.Ctrl.Apply(MakeSnapshot(fans: fans, tachMapping: Ambiguous("f1")), fresh: true);
        await calTask;

        Assert.Equal(OnboardingCalibrationState.Ambiguous, h.Ctrl.ControllableFans[0].CalibrationState);
        Assert.Empty(Snap(h.CalStarts));
        Assert.False(h.Ctrl.IsCalibrating);
    }

    [Fact]
    public async Task Coupling_Ambiguous_WithLiveTacho_CalibratesWithExisting()
    {
        CouplingHarness h = MakeCouplingController();
        FanReading[] fans = OneFanWithTacho(1500); // dreht messbar → brauchbarer Tacho vorhanden
        h.Ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);

        Task calTask = h.Ctrl.CalibrateAllCommand.ExecuteAsync(null);
        Assert.True(SpinWait.SpinUntil(() => Count(h.TachStarts) == 1, 2000));

        // Mehrdeutig (z. B. zwei Tacho-Kanäle für denselben Lüfter), aber der Lüfter dreht messbar →
        // statt überspringen mit dem vorhandenen Tacho kalibrieren.
        h.Ctrl.Apply(MakeSnapshot(fans: fans, tachMapping: Ambiguous("f1")), fresh: true);
        Assert.True(SpinWait.SpinUntil(() => Count(h.CalStarts) == 1, 2000),
            "StartCalibration nach mehrdeutig + Live-Tacho kam nicht");
        Assert.Equal(OnboardingCalibrationState.Running, h.Ctrl.ControllableFans[0].CalibrationState);
        Assert.Equal(1, Count(h.TachCancels)); // Ergebnis quittiert, dann kalibriert

        h.Ctrl.Apply(MakeSnapshot(fans: fans, calibration: CalDone("f1")), fresh: true);
        await calTask;

        Assert.Equal(OnboardingCalibrationState.Done, h.Ctrl.ControllableFans[0].CalibrationState);
        Assert.Equal(new[] { "f1" }, Snap(h.CalStarts));
        Assert.False(h.Ctrl.IsCalibrating);
    }

    [Fact]
    public async Task Coupling_NoResponse_WithLiveTacho_CalibratesWithExisting()
    {
        CouplingHarness h = MakeCouplingController();
        FanReading[] fans = OneFanWithTacho(1500);
        h.Ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);

        Task calTask = h.Ctrl.CalibrateAllCommand.ExecuteAsync(null);
        Assert.True(SpinWait.SpinUntil(() => Count(h.TachStarts) == 1, 2000));

        h.Ctrl.Apply(MakeSnapshot(fans: fans, tachMapping: NoResponse("f1")), fresh: true);
        Assert.True(SpinWait.SpinUntil(() => Count(h.CalStarts) == 1, 2000),
            "StartCalibration nach kein-Signal + Live-Tacho kam nicht");

        h.Ctrl.Apply(MakeSnapshot(fans: fans, calibration: CalDone("f1")), fresh: true);
        await calTask;

        Assert.Equal(OnboardingCalibrationState.Done, h.Ctrl.ControllableFans[0].CalibrationState);
        Assert.Equal(new[] { "f1" }, Snap(h.CalStarts));
        Assert.False(h.Ctrl.IsCalibrating);
    }

    [Fact]
    public async Task AFanSwitchedOffWhileItIsCoupled_IsDropped_TheCouplingReleased()
    {
        CouplingHarness h = MakeCouplingController();
        h.Ctrl.Apply(MakeSnapshot(fans: OneFan()), fresh: true);

        Task calTask = h.Ctrl.CalibrateAllCommand.ExecuteAsync(null);
        Assert.True(SpinWait.SpinUntil(() => Count(h.TachStarts) == 1, 2000));
        h.Ctrl.Fans[0].IsManaged = false;
        await calTask;

        Assert.Empty(Snap(h.CalStarts));
        Assert.Equal(1, Count(h.TachCancels)); // the coordinator is free again
        Assert.Equal(OnboardingCalibrationState.Pending, h.Ctrl.Fans[0].CalibrationState);
        Assert.Equal(OnboardingCalibrationCard.NothingMeasured, h.Ctrl.CalibrationCard);
    }

    [Fact]
    public async Task AFanSwitchedOffWhileItsCouplingIsAcknowledged_GetsNoCalibration()
    {
        var calStarts = new List<string>();
        OnboardingController? ctrl = null;
        ctrl = new OnboardingController(
            sendStartCalibration: id => { lock (calStarts) calStarts.Add(id); return Task.CompletedTask; },
            sendCancelCalibration: () => Task.CompletedTask,
            sendConfig: _ => Task.FromResult(true),
            onClose: () => { },
            sendStartTachMapping: _ => Task.CompletedTask,
            // The user switches the fan off exactly while the unclear coupling is acknowledged.
            sendCancelTachMapping: () => { ctrl!.Fans[0].IsManaged = false; return Task.CompletedTask; });
        FanReading[] fans = OneFanWithTacho(1500);
        ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);

        Task calTask = ctrl.CalibrateAllCommand.ExecuteAsync(null);
        ctrl.Apply(MakeSnapshot(fans: fans, tachMapping: NoResponse("f1")), fresh: true);
        await calTask;

        Assert.Empty(Snap(calStarts));
        Assert.Equal(OnboardingCalibrationState.Pending, ctrl.Fans[0].CalibrationState);
    }

    [Fact]
    public async Task WhileTheStopSendsItsCancels_NoNewRunCanStart()
    {
        var cancelSent = new TaskCompletionSource();
        var ctrl = new OnboardingController(
            sendStartCalibration: _ => Task.CompletedTask,
            sendCancelCalibration: () => cancelSent.Task,
            sendConfig: _ => Task.FromResult(true),
            onClose: () => { });
        ctrl.Apply(MakeSnapshot(fans: OneFan()), fresh: true);
        Task calTask = ctrl.CalibrateAllCommand.ExecuteAsync(null);

        Task stop = ctrl.StopCalibrationCommand.ExecuteAsync(null);
        await calTask; // the sequence ends itself ...
        Assert.False(ctrl.IsCalibrating);
        Assert.False(ctrl.CalibrateAllCommand.CanExecute(null)); // ... but its cancels are not out yet

        cancelSent.SetResult();
        await stop;
        Assert.True(ctrl.CalibrateAllCommand.CanExecute(null));
        Assert.Equal(OnboardingCalibrationCard.Stopped, ctrl.CalibrationCard);
    }

    [Fact]
    public async Task Finish_NeverLeavesAPumpToHardwareAuto()
    {
        (OnboardingController ctrl, List<AppConfig> sent) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        // Marked a pump in the settings while the assistant was open - its switch here was still free.
        ctrl.Apply(MakeSnapshot(config: new AppConfig { Fans = [new FanConfig { FanId = "hwmon0/pwm2", Name = "Pump", IsPump = true }] }), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm2").IsManaged = false;

        await ctrl.FinishCommand.ExecuteAsync(null);

        Assert.False(Assert.Single(sent).Fans.Single(f => f.FanId == "hwmon0/pwm2").Hidden);
    }

    [Fact]
    public async Task Coupling_Failed_SkipsCalibration_MarksFailed()
    {
        CouplingHarness h = MakeCouplingController();
        FanReading[] fans = OneFan();
        h.Ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);

        Task calTask = h.Ctrl.CalibrateAllCommand.ExecuteAsync(null);
        Assert.True(SpinWait.SpinUntil(() => Count(h.TachStarts) == 1, 2000));

        h.Ctrl.Apply(MakeSnapshot(fans: fans, tachMapping: TachFailed("f1")), fresh: true);
        await calTask;

        Assert.Equal(OnboardingCalibrationState.Failed, h.Ctrl.ControllableFans[0].CalibrationState);
        Assert.Empty(Snap(h.CalStarts));
        Assert.Contains("Übertemperatur", h.Ctrl.CalibrationProgress); // Fehlergrund aus IpcStatusText
        Assert.False(h.Ctrl.IsCalibrating);
    }

    [Fact]
    public async Task Coupling_MixedResults_CalibratesMatched_SkipsNoResponse()
    {
        CouplingHarness h = MakeCouplingController();
        FanReading[] fans =
        [
            new("f1", "Fan A", 0, 0, CanControl: true),
            new("f2", "Fan B", 0, 0, CanControl: true),
        ];
        h.Ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);

        Task calTask = h.Ctrl.CalibrateAllCommand.ExecuteAsync(null);

        // Fan A: Matched → kalibrieren → fertig.
        Assert.True(SpinWait.SpinUntil(() => Count(h.TachStarts) == 1, 2000));
        h.Ctrl.Apply(MakeSnapshot(fans: fans, tachMapping: Matched("f1")), fresh: true);
        Assert.True(SpinWait.SpinUntil(() => Count(h.CalStarts) == 1, 2000));
        h.Ctrl.Apply(MakeSnapshot(fans: fans, calibration: CalDone("f1")), fresh: true);

        // Fan B: kein Tacho → Kalibrierung übersprungen, Sequenz endet.
        Assert.True(SpinWait.SpinUntil(() => Count(h.TachStarts) == 2, 2000), "Kopplung für Fan B kam nicht");
        h.Ctrl.Apply(MakeSnapshot(fans: fans, tachMapping: NoResponse("f2")), fresh: true);
        await calTask;

        Assert.Equal(OnboardingCalibrationState.Done, h.Ctrl.ControllableFans[0].CalibrationState);
        Assert.Equal(OnboardingCalibrationState.NoTacho, h.Ctrl.ControllableFans[1].CalibrationState);
        Assert.Equal(new[] { "f1", "f2" }, Snap(h.TachStarts)); // beide gekoppelt
        Assert.Equal(new[] { "f1" }, Snap(h.CalStarts));        // nur der mit Tacho kalibriert
        Assert.False(h.Ctrl.IsCalibrating);
    }

    [Fact]
    public async Task StopDuringCoupling_EndsTheSequence_CancelsTachMapping_NeverCalibrates()
    {
        CouplingHarness h = MakeCouplingController();
        FanReading[] fans = OneFan();
        h.Ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);
        h.Ctrl.NextCommand.Execute(null); // → fans step

        Task calTask = h.Ctrl.CalibrateAllCommand.ExecuteAsync(null);
        Assert.True(SpinWait.SpinUntil(() => Count(h.TachStarts) == 1, 2000));
        // The steps are locked while it runs - „Abbrechen" in the card is the way out.
        Assert.False(h.Ctrl.BackCommand.CanExecute(null));
        Assert.False(h.Ctrl.NextCommand.CanExecute(null));
        Assert.All(h.Ctrl.Steps, s => Assert.False(s.IsEnabled));

        await h.Ctrl.StopCalibrationCommand.ExecuteAsync(null);
        await calTask;

        Assert.Empty(Snap(h.CalStarts));       // nie kalibriert
        Assert.True(Count(h.TachCancels) >= 1); // Kopplung abgebrochen
        Assert.False(h.Ctrl.IsCalibrating);
        Assert.Equal(OnboardingCalibrationCard.Stopped, h.Ctrl.CalibrationCard);
        Assert.Equal("„Lüfter 1“ ist nicht kalibriert. Kalibrieren kannst du später unter Einstellungen › Lüfter.",
            h.Ctrl.CalibrationText);
        Assert.Equal(OnboardingCalibrationState.Pending, h.Ctrl.ControllableFans[0].CalibrationState);
        Assert.True(h.Ctrl.BackCommand.CanExecute(null));
        Assert.Equal(OnboardingStep.Fans, h.Ctrl.CurrentStep);
    }

    [Fact]
    public async Task SwitchingTheMeasuredFanOff_DropsIt_AndTheSequenceGoesOn()
    {
        var calStarts = new List<string>();
        int calCancels = 0;
        var ctrl = new OnboardingController(
            sendStartCalibration: id => { lock (calStarts) calStarts.Add(id); return Task.CompletedTask; },
            sendCancelCalibration: () => { Interlocked.Increment(ref calCancels); return Task.CompletedTask; },
            sendConfig: _ => Task.FromResult(true),
            onClose: () => { });
        var fans = new[] { new FanReading("f1", "A", 0, 0, CanControl: true), new FanReading("f2", "B", 0, 0, CanControl: true) };
        ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);

        Task calTask = ctrl.CalibrateAllCommand.ExecuteAsync(null);
        Assert.True(SpinWait.SpinUntil(() => Count(calStarts) == 1, 2000));
        OnboardingFanRow first = ctrl.Fans[0];
        Assert.Contains("„Lüfter 1“ wird gerade gemessen", ctrl.CalibrationQuestion, StringComparison.Ordinal);

        first.IsManaged = false; // hardware auto - LinFan lets it go
        Assert.True(SpinWait.SpinUntil(() => Count(calStarts) == 2, 2000));
        Assert.Equal(1, Volatile.Read(ref calCancels));
        Assert.Same(ctrl.Fans[1], ctrl.SelectedFan);

        ctrl.Apply(MakeSnapshot(fans: fans, calibration: new CalibrationStatus("f2", CalibrationPhase.Done, 0, 0, Running: false,
            Done: true, StartPwm: 80, FailReason: null)), fresh: true);
        await calTask;

        Assert.Equal(OnboardingCalibrationState.Pending, first.CalibrationState);
        Assert.Equal(OnboardingCalibrationState.Done, ctrl.Fans[1].CalibrationState);
        Assert.Equal(OnboardingCalibrationCard.Finished, ctrl.CalibrationCard);
        Assert.Equal("Kalibrierung fertig", ctrl.CalibrationTitle); // only the fans LinFan drives: one, so no "1 of 1"
        Assert.True(ctrl.CanRecalibrate);
    }

    [Fact]
    public async Task NoTachDelegate_FallsBackToDirectCalibration()
    {
        // Ohne verdrahteten Kopplungs-Pfad bleibt das Alt-Verhalten: direkt kalibrieren (kein Koppeln).
        var (ctrl, _) = MakeController();
        FanReading[] fans = OneFan();
        ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);

        Task calTask = ctrl.CalibrateAllCommand.ExecuteAsync(null);
        Assert.Equal(OnboardingCalibrationState.Running, ctrl.ControllableFans[0].CalibrationState); // sofort kalibrieren

        ctrl.Apply(MakeSnapshot(fans: fans, calibration: CalDone("f1")), fresh: true);
        await calTask;

        Assert.Equal(OnboardingCalibrationState.Done, ctrl.ControllableFans[0].CalibrationState);
    }

    // ---------------------------------------------------------------------------
    // Step indicator
    // ---------------------------------------------------------------------------

    [Fact]
    public void ShowStepper_HiddenOnWelcomeOnly()
    {
        var (ctrl, _) = MakeController();
        var changed = new List<string?>();
        ctrl.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.False(ctrl.ShowStepper); // the welcome page is not one of the three steps

        ctrl.NextCommand.Execute(null);

        Assert.True(ctrl.ShowStepper);
        Assert.Contains(nameof(OnboardingController.ShowStepper), changed);
        Assert.Equal(
            new[] { "1 · Lüfter", "2 · Airflow & Profil", "3 · Fertig" },
            ctrl.Steps.Select(s => s.Label));
        // The steps are the navigation: airflow at any time, done only once saved.
        Assert.Equal(new[] { false, true, false }, ctrl.Steps.Select(s => s.IsEnabled));
        Assert.Equal("Erst mit „Fertigstellen“.", ctrl.Steps[2].Tooltip);
    }

    [Theory]
    [InlineData(OnboardingStep.Welcome, "---")]
    [InlineData(OnboardingStep.Fans, "C--")]
    [InlineData(OnboardingStep.Airflow, "DC-")]
    [InlineData(OnboardingStep.Done, "DDC")]
    public void Steps_MarkDoneAndCurrent_PerStep(OnboardingStep step, string expected)
    {
        var (ctrl, _) = MakeController();

        ctrl.CurrentStep = step;

        // D = done, C = current, - = still ahead; never both done and current.
        string actual = string.Concat(ctrl.Steps.Select(s =>
            s.IsDone && s.IsCurrent ? '!' : s.IsDone ? 'D' : s.IsCurrent ? 'C' : '-'));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Steps_FollowBackNavigation()
    {
        var (ctrl, _) = MakeController();
        ctrl.CurrentStep = OnboardingStep.Airflow;

        ctrl.BackCommand.Execute(null);

        Assert.Equal(new[] { false, false, false }, ctrl.Steps.Select(s => s.IsDone));
        Assert.Equal(new[] { true, false, false }, ctrl.Steps.Select(s => s.IsCurrent));
    }

    // ---------------------------------------------------------------------------
    // Sensor groups (the primary-sensor menu's headings, persisted by Finish)
    // ---------------------------------------------------------------------------

    private static SensorReading Temp(string id, string name, double value = 40) =>
        new(id, name, SensorKind.Temperature, "°C", value);

    private static IEnumerable<string> GroupNames(OnboardingController ctrl) =>
        ctrl.TemperatureSensorGroups.Select(g => g.Name);

    private static IEnumerable<string> Members(OnboardingController ctrl, string group) =>
        ctrl.TemperatureSensorGroups.Single(g => g.Name == group).Sensors.Select(s => s.Id);

    [Fact]
    public void SensorGroups_SuggestedByClassifier_InCategoryOrder()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(sensors:
        [
            Temp("nvme@nvme0/temp1", "Composite"),
            Temp("iwlwifi_1/temp1", "WLAN"),
            Temp("k10temp/temp1", "Tctl"),
            Temp("nct6798/temp2", "SYSTIN"),
            Temp("amdgpu@0000:03:00.0/temp1", "edge"),
            Temp("k10temp/temp3", "Tccd1"),
            new("k10temp/fan1", "Fan", SensorKind.FanRpm, "RPM", 900), // not a temperature: no row
        ]), fresh: true);

        // SensorCategory declaration order, not discovery order; within a group discovery order.
        Assert.Equal(new[] { "CPU", "GPU", "Speicher", "Mainboard", "Sonstige" }, GroupNames(ctrl));
        Assert.Equal(new[] { "k10temp/temp1", "k10temp/temp3" }, Members(ctrl, "CPU"));
        Assert.Equal(new[] { "iwlwifi_1/temp1" }, Members(ctrl, "Sonstige"));
        // The group rows are the wizard's sensor rows - one visibility for both.
        Assert.Same(ctrl.TemperatureSensors.Single(s => s.Id == "k10temp/temp1"),
                    ctrl.TemperatureSensorGroups[0].Sensors[0]);
    }

    [Fact]
    public void SensorGroups_ExistingGroupWins_OverSuggestion()
    {
        // Re-run of the wizard: a sensor that already has a group stays in it, even if the classifier
        // would put it elsewhere; the configured list orders the groups.
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(
            sensors: [Temp("k10temp/temp1", "Tctl"), Temp("k10temp/temp3", "Tccd1"), Temp("nvme@nvme0/temp1", "SSD")],
            config: new AppConfig
            {
                Sensors = [new SensorConfig { SensorId = "k10temp/temp3", Name = "Tccd1", Group = "Prozessor" }],
                SensorGroups = ["Prozessor"],
            }), fresh: true);

        Assert.Equal(new[] { "Prozessor", "CPU", "Speicher" }, GroupNames(ctrl));
        Assert.Equal(new[] { "k10temp/temp3" }, Members(ctrl, "Prozessor"));
        Assert.Equal(new[] { "k10temp/temp1" }, Members(ctrl, "CPU"));
    }

    [Fact]
    public void SensorGroups_SuggestionJoinsExistingGroup_CaseInsensitively()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(
            sensors: [Temp("k10temp/temp1", "Tctl"), Temp("k10temp/temp3", "Tccd1")],
            config: new AppConfig
            {
                Sensors = [new SensorConfig { SensorId = "k10temp/temp1", Name = "Tctl", Group = "cpu" }],
                SensorGroups = ["cpu"],
            }), fresh: true);

        OnboardingSensorGroup group = Assert.Single(ctrl.TemperatureSensorGroups);
        Assert.Equal("cpu", group.Name); // the configured spelling names the group
        Assert.Equal(new[] { "k10temp/temp1", "k10temp/temp3" }, group.Sensors.Select(s => s.Id));
    }


    [Fact]
    public void SensorGroups_UnrecognizedDriver_GoesToOther()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true); // hwmon0/temp1, hwmon0/temp2 - no recognizable chip

        OnboardingSensorGroup group = Assert.Single(ctrl.TemperatureSensorGroups);
        Assert.Equal("Sonstige", group.Name);
        Assert.Equal(2, group.Sensors.Count);
    }


    [Fact]
    public void SensorGroups_LanguageSwitch_RenamesSuggestions()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(sensors:
            [Temp("k10temp/temp1", "Tctl"), Temp("amdgpu/temp1", "edge"), Temp("nvme@nvme0/temp1", "SSD")]), fresh: true);
        ctrl.CurrentStep = OnboardingStep.Fans;
        try
        {
            Localizer.Instance.SetLanguage(LanguageChoice.English);

            // CPU and GPU stay as they are in every language - the airflow analysis matches those words.
            Assert.Equal(new[] { "CPU", "GPU", "Storage" }, GroupNames(ctrl));
            Assert.Equal("1 · Fans", ctrl.Steps.Single(s => s.IsCurrent).Label);
        }
        finally
        {
            Localizer.Instance.SetLanguage(LanguageChoice.German);
        }
        Assert.Equal(new[] { "CPU", "GPU", "Speicher" }, GroupNames(ctrl));
    }

    [Fact]
    public async Task Finish_WritesSuggestedGroups_OnlyForUngroupedSensors()
    {
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(
            sensors: [Temp("k10temp/temp1", "Tctl"), Temp("k10temp/temp3", "Tccd1"), Temp("iwlwifi_1/temp1", "WLAN")],
            config: new AppConfig
            {
                Sensors = [new SensorConfig { SensorId = "k10temp/temp3", Name = "Tccd1", Group = "Prozessor" }],
                SensorGroups = ["Prozessor"],
            }), fresh: true);

        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        Assert.Equal("Prozessor", cfg.Sensors.Single(s => s.SensorId == "k10temp/temp3").Group); // untouched
        Assert.Equal("CPU", cfg.Sensors.Single(s => s.SensorId == "k10temp/temp1").Group);
        Assert.Equal("Sonstige", cfg.Sensors.Single(s => s.SensorId == "iwlwifi_1/temp1").Group);
    }

    [Fact]
    public async Task Finish_MergesSensorGroups_WithoutReordering()
    {
        // Configured entries keep their place (also unused ones and ones a suggestion reuses), groups sensors
        // carry without the list naming them follow alphabetically, then the new suggestions in category order.
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(
            sensors:
            [
                Temp("nvme@nvme0/temp1", "SSD"),
                Temp("amdgpu@0000:03:00.0/temp1", "edge"),
                Temp("k10temp/temp1", "Tctl"),
                Temp("usb/temp1", "Probe B"),
                Temp("usb/temp2", "Probe A"),
            ],
            config: new AppConfig
            {
                Sensors =
                [
                    new SensorConfig { SensorId = "usb/temp1", Name = "Probe B", Group = "Zubehör" },
                    new SensorConfig { SensorId = "usb/temp2", Name = "Probe A", Group = "Extern" },
                ],
                SensorGroups = ["Zeta", "gpu", "Alpha"],
            }), fresh: true);

        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        Assert.Equal(new[] { "Zeta", "gpu", "Alpha", "Extern", "Zubehör", "CPU", "Speicher" }, cfg.SensorGroups);
        Assert.Equal("gpu", cfg.Sensors.Single(s => s.SensorId == "amdgpu@0000:03:00.0/temp1").Group);
        // The display shows the groups in the same order (only the ones with sensors).
        Assert.Equal(new[] { "gpu", "Extern", "Zubehör", "CPU", "Speicher" }, GroupNames(ctrl));
    }

    [Fact]
    public async Task Finish_GroupListStaysWithinLimit()
    {
        // A full list must not get the config refused: the new name is dropped from the list, the sensor
        // still carries it (a group the list lacks still exists).
        string[] full = Enumerable.Range(1, ConfigLimits.MaxSensorGroups).Select(i => $"G{i}").ToArray();
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(
            sensors: [Temp("k10temp/temp1", "Tctl")],
            config: new AppConfig { SensorGroups = full }), fresh: true);

        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        Assert.Equal(full, cfg.SensorGroups);
        Assert.Equal("CPU", Assert.Single(cfg.Sensors).Group);
        Assert.Null(ConfigLimits.Check(cfg));
    }

    // Windows (LibreHardwareMonitor) ids of an AMD CPU: both classify as CPU, only Tctl says so in its name.
    private const string WinTctl = "/amdcpu/0/temperature/2";
    private const string WinSoc = "/amdcpu/0/temperature/3";

    [Fact]
    public async Task Finish_AirflowMode_GroupOnlySensor_StaysOutWhenOthersMatchByName()
    {
        // Name before group: the suggested group "CPU" also lands on the SoC sensor, but the CPU curve averages
        // its sources - the SoC runs far below Tctl and would pull the curve down. With a sensor that names the
        // CPU, the group-only SoC stays out.
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(sensors:
            [Temp(WinTctl, "AMD Ryzen 7 5800X Core (Tctl/Tdie)", 70), Temp(WinSoc, "AMD Ryzen 7 5800X SoC", 45)]), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Location = FanLocationOption.For(FanLocation.CpuCooler);

        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        Assert.Equal("CPU", cfg.Sensors.Single(s => s.SensorId == WinSoc).Group); // still suggested and saved
        Assert.Equal(new[] { WinTctl }, cfg.Curves.Single(c => c.Id == "airflow-cpu").SourceSensorIds);
    }

    // The same with a daemon that sends the hardware labels: the sensors are saved without own names, so the analysis has
    // to get the labels - otherwise both would match by group only.
    [Fact]
    public async Task Finish_AirflowMode_SensorsWithoutOwnNames_AreMatchedByTheirLabels()
    {
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(sensors:
        [
            Temp(WinTctl, "AMD Ryzen 7 5800X Core (Tctl/Tdie)", 70) with { Label = "AMD Ryzen 7 5800X Core (Tctl/Tdie)" },
            Temp(WinSoc, "AMD Ryzen 7 5800X SoC", 45) with { Label = "AMD Ryzen 7 5800X SoC" },
        ]), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Location = FanLocationOption.For(FanLocation.CpuCooler);

        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        Assert.All(cfg.Sensors, s => Assert.Equal("", s.Name)); // the labels are no own names
        Assert.Equal(new[] { WinTctl }, cfg.Curves.Single(c => c.Id == "airflow-cpu").SourceSensorIds);
    }

    [Fact]
    public async Task Finish_AirflowMode_SuggestedGroup_IsFallbackWithoutNameMatch()
    {
        // No sensor names the CPU: then the suggested group decides - in the preview and in what Finish saves.
        // Without it the curve would fall back to the first sensor, the SSD.
        var (ctrl, sent) = MakeController();
        ctrl.Apply(MakeSnapshot(sensors:
            [Temp("nvme@nvme0/temp1", "Composite", 38), Temp(WinSoc, "AMD Ryzen 7 5800X SoC", 45)]), fresh: true);
        ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1").Location = FanLocationOption.For(FanLocation.CpuCooler);

        await ctrl.FinishCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent);
        Assert.Equal(new[] { WinSoc }, cfg.Curves.Single(c => c.Id == "airflow-cpu").SourceSensorIds);
    }

    [Fact]
    public async Task Skip_WritesNoGroups()
    {
        var (ctrl, sent) = MakeController();
        var config = new AppConfig
        {
            Sensors = [new SensorConfig { SensorId = "k10temp/temp1", Name = "Tctl" }],
            SensorGroups = ["Zeta"],
        };
        ctrl.Apply(MakeSnapshot(sensors: [Temp("k10temp/temp1", "Tctl"), Temp("nvme@nvme0/temp1", "SSD")], config: config), fresh: true);
        Assert.NotEmpty(ctrl.TemperatureSensorGroups); // suggestions were shown …

        await ctrl.SkipCommand.ExecuteAsync(null);

        AppConfig cfg = Assert.Single(sent); // … but Skip only marks the wizard as done
        Assert.Equal(new[] { "Zeta" }, cfg.SensorGroups);
        Assert.Null(Assert.Single(cfg.Sensors).Group);
        Assert.Equal(config with { OnboardingCompleted = true }, cfg);
    }

    // ---------------------------------------------------------------------------
    // Hardware that appears while the welcome page shows (a sensor driver loaded there)
    // ---------------------------------------------------------------------------

    private static FanReading[] WithMainboardFan() =>
        [.. DefaultFans(), new FanReading("nct6798/pwm2", "SYS_FAN1", 800, 90, CanControl: true)];

    [Fact]
    public void OnTheWelcomePage_FansThatAppear_AreListed()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        Assert.Equal(3, ctrl.Fans.Count);

        ctrl.Apply(MakeSnapshot(fans: WithMainboardFan(),
            sensors: [.. DefaultSensors(), Temp("nct6798/temp1", "SYSTIN")]), fresh: true);

        Assert.Equal(OnboardingStep.Welcome, ctrl.CurrentStep);
        Assert.Contains(ctrl.Fans, f => f.FanId == "nct6798/pwm2");
        Assert.Contains(ctrl.ControllableFans, f => f.FanId == "nct6798/pwm2");
        Assert.Contains(ctrl.TemperatureSensors, s => s.Id == "nct6798/temp1");
    }

    [Fact]
    public void PastTheWelcomePage_TheListsStay_SoNoDraftIsLost()
    {
        var (ctrl, _) = MakeController();
        ctrl.Apply(MakeSnapshot(), fresh: true);
        ctrl.CurrentStep = OnboardingStep.Fans;
        ctrl.Fans[0].Name = "Front";
        ctrl.CurrentStep = OnboardingStep.Welcome; // back again: the draft is there

        ctrl.Apply(MakeSnapshot(fans: WithMainboardFan()), fresh: true);

        Assert.Equal(3, ctrl.Fans.Count);
        Assert.Equal("Front", ctrl.Fans[0].Name);
    }

    // Runs the assistant's calibration over fans f1 and f2 (f1 fails, f2 is measured) in the given service config.
    private static async Task<OnboardingController> CalibrateTwo(AppConfig config)
    {
        int starts = 0;
        var ctrl = new OnboardingController(
            sendStartCalibration: _ => { Interlocked.Increment(ref starts); return Task.CompletedTask; },
            sendCancelCalibration: () => Task.CompletedTask,
            sendConfig: _ => Task.FromResult(true),
            onClose: () => { });
        var fans = new[]
        {
            new FanReading("f1", "nct6798 pwm1", 0, 0, CanControl: true),
            new FanReading("f2", "nct6798 pwm2", 0, 0, CanControl: true),
        };
        ctrl.Apply(MakeSnapshot(fans: fans, config: config), fresh: true);
        Task run = ctrl.CalibrateAllCommand.ExecuteAsync(null);
        ctrl.Apply(MakeSnapshot(fans: fans, config: config, calibration: new CalibrationStatus("f1", CalibrationPhase.Failed, 0, 0,
            Running: false, Done: false, StartPwm: null, FailReason: CalibrationFailReason.NoSpeedResponse)), fresh: true);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref starts) == 2, 2000));
        ctrl.Apply(MakeSnapshot(fans: fans, config: config,
            calibration: new CalibrationStatus("f2", CalibrationPhase.Done, 0, 0, false, true, 96, null)), fresh: true);
        await run;
        return ctrl;
    }

    /// <summary>
    /// The calibration card names a fan by its „Lüfter N" - after a switch to English that is „Fan N", also in the text the
    /// card already shows (the binding is told after the rows took their new names, not before).
    /// </summary>
    [Fact]
    public async Task TheCalibrationCard_NamesTheFansInTheNewLanguage_AfterASwitch()
    {
        OnboardingController ctrl = await CalibrateTwo(AppConfig.Empty);
        Assert.Contains("„Lüfter 1“", ctrl.CalibrationText);

        string? notified = null;
        ctrl.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OnboardingController.CalibrationText))
                notified = ctrl.CalibrationText;
        };
        try
        {
            Localizer.Instance.SetLanguage(LanguageChoice.English);

            Assert.NotNull(notified);
            Assert.Contains("“Fan 1”", notified);
            Assert.DoesNotContain("Lüfter", notified);
            Assert.Equal("Calibration done: 1 of 2 fans", ctrl.CalibrationTitle);
        }
        finally
        {
            Localizer.Instance.SetLanguage(LanguageChoice.German);
        }
    }

    /// <summary>A marked pump is counted as a pump on the card, not as a fan.</summary>
    [Theory]
    [InlineData(new[] { "f2" }, "Kalibrierung fertig: 1 von 2 Lüftern und Pumpen")]
    [InlineData(new[] { "f1", "f2" }, "Kalibrierung fertig: 1 von 2 Pumpen")]
    [InlineData(new string[0], "Kalibrierung fertig: 1 von 2 Lüftern")]
    public async Task TheFinishedTitle_CountsPumpsAsPumps(string[] pumps, string expected)
    {
        AppConfig config = AppConfig.Empty with
        {
            Fans = pumps.Select(id => new FanConfig { FanId = id, IsPump = true }).ToList(),
        };
        OnboardingController ctrl = await CalibrateTwo(config);

        Assert.Equal(expected, ctrl.CalibrationTitle);
    }

    /// <summary>One fan calibrated on its own: the title is about that run, not about all fans LinFan drives.</summary>
    [Fact]
    public async Task ASingleCalibration_IsNotCountedAgainstAllFans()
    {
        OnboardingController ctrl = await CalibrateOneOfTwo(new CalibrationStatus("f1", CalibrationPhase.Done, 0, 0,
            Running: false, Done: true, StartPwm: 80, FailReason: null));

        Assert.Equal(OnboardingCalibrationCard.Finished, ctrl.CalibrationCard);
        Assert.Equal("Kalibrierung fertig", ctrl.CalibrationTitle);

        ctrl.Fans.Single(f => f.FanId == "f1").IsManaged = false; // left to the hardware afterwards: it was measured all the same
        Assert.Equal(OnboardingCalibrationCard.Finished, ctrl.CalibrationCard);
        Assert.Equal("Kalibrierung fertig", ctrl.CalibrationTitle);
        Assert.Equal(Localizer.Instance["OnboardingCtrl.CalibrationFinishedText"], ctrl.CalibrationText);
    }

    /// <summary>A run that measured nothing does not end as „fertig" under a green check mark.</summary>
    [Fact]
    public async Task ACalibrationWithoutAnyResult_SaysSo()
    {
        OnboardingController ctrl = await CalibrateOneOfTwo(new CalibrationStatus("f1", CalibrationPhase.Failed, 0, 0,
            Running: false, Done: false, StartPwm: null, FailReason: CalibrationFailReason.NoSpeedResponse));

        Assert.Equal(OnboardingCalibrationCard.NothingMeasured, ctrl.CalibrationCard);
        Assert.Equal("Kalibrierung ohne Ergebnis", ctrl.CalibrationTitle);
        Assert.Contains("„Lüfter 1“", ctrl.CalibrationText, StringComparison.Ordinal);
        Assert.DoesNotContain("„Lüfter 2“", ctrl.CalibrationText, StringComparison.Ordinal);
    }

    private static async Task<OnboardingController> CalibrateOneOfTwo(CalibrationStatus end)
    {
        int starts = 0;
        var ctrl = new OnboardingController(
            sendStartCalibration: _ => { Interlocked.Increment(ref starts); return Task.CompletedTask; },
            sendCancelCalibration: () => Task.CompletedTask,
            sendConfig: _ => Task.FromResult(true),
            onClose: () => { });
        var fans = new[] { new FanReading("f1", "A", 0, 0, CanControl: true), new FanReading("f2", "B", 0, 0, CanControl: true) };
        ctrl.Apply(MakeSnapshot(fans: fans), fresh: true);
        ctrl.SelectedFan = ctrl.Fans[0];
        Task run = ctrl.CalibrateSelectedCommand.ExecuteAsync(null);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref starts) == 1, 2000));
        ctrl.Apply(MakeSnapshot(fans: fans, calibration: end), fresh: true);
        await run;
        return ctrl;
    }
}
