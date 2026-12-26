// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;
using Xunit;

namespace LinFan.App.Tests;

/// <summary>
/// <see cref="OverviewHints"/> - every rule of the overview's hint list, its order and edge cases - and the status tile
/// built from it (<see cref="OverviewStatus"/>).
/// </summary>
public sealed class OverviewHintsTests
{
    private static readonly CurveConfig Quiet = new()
    {
        Id = "c1",
        Name = "Quiet",
        SourceSensorIds = new[] { "t1" },
        Points = new[] { new CurvePoint(30, 20), new CurvePoint(80, 100) },
    };

    /// <summary>Starts at 51 (20 %), stands below: the daemon's calibration check judges it from 49 on.</summary>
    private static readonly FanCalibration Calibrated = new()
    {
        StartPwm = 51,
        MinRpm = 300,
        MaxRpm = 1800,
        Samples = [new(0, 0), new(32, 0), new(51, 300), new(96, 800), new(160, 1400), new(255, 1800)],
        Revision = CalibrationService.CurrentRevision, // current: no "recalibrate" hint unless a test asks for one
    };

    private static MonitorSnapshot Snap(
        SensorReading[]? sensors = null, FanReading[]? fans = null,
        SensorConfig[]? sensorConfigs = null, FanConfig[]? fanConfigs = null, CurveConfig[]? curves = null,
        bool dryRun = false, FailSafeState? failSafe = null, CalibrationStatus? calibration = null,
        double? failSafeTempC = null) =>
        new("ok",
            sensors ?? Array.Empty<SensorReading>(),
            fans ?? Array.Empty<FanReading>(),
            new AppConfig
            {
                Sensors = sensorConfigs ?? Array.Empty<SensorConfig>(),
                Fans = fanConfigs ?? Array.Empty<FanConfig>(),
                Curves = curves ?? Array.Empty<CurveConfig>(),
            },
            Connected: true, Calibration: calibration, DryRun: dryRun, FailSafe: failSafe, FailSafeTempC: failSafeTempC);

    private static SensorReading Temp(string id, double value, string? name = null) =>
        new(id, name ?? id, SensorKind.Temperature, "°C", value);

    private static FanReading Fan(string id, double? rpm = 1200, byte pwm = 128, bool canControl = true,
                                  bool manual = false, FanControlState? state = null, string? curveId = null) =>
        new(id, id, rpm, pwm, canControl, manual, state, curveId);

    private static FanConfig Cfg(string id, string? curve = null, bool hidden = false, FanCalibration? calibration = null) =>
        new() { FanId = id, AssignedCurveId = curve, Hidden = hidden, Calibration = calibration ?? Calibrated };

    private static IReadOnlyList<OverviewHint> Build(MonitorSnapshot snapshot, ConnectionProblem problem = ConnectionProblem.None,
                                                     params string[] nearLimit) =>
        OverviewHints.Build(snapshot, problem, nearLimit.ToHashSet());

    [Fact]
    public void NothingToSay_NoHints()
    {
        Assert.Empty(Build(Snap(new[] { Temp("t1", 45) }, new[] { Fan("f1") }, fanConfigs: new[] { Cfg("f1") })));
    }

    // --- connection, dry run, fail-safe -----------------------------------------------------------

    [Theory]
    [InlineData(ConnectionProblem.Unreachable, "Hintergrunddienst nicht erreichbar - Steuerung und Speichern sind gesperrt.")]
    // Denied, the service runs (the banner says so): not "unreachable".
    [InlineData(ConnectionProblem.AccessDenied, "Kein Zugriff auf den Hintergrunddienst - Steuerung und Speichern sind gesperrt.")]
    public void Offline_IsCritical(ConnectionProblem problem, string text)
    {
        OverviewHint hint = Assert.Single(Build(Snap(), problem));

        Assert.Equal(HintSeverity.Critical, hint.Severity);
        Assert.Equal(text, hint.Text);
        Assert.False(hint.HasAction);
    }

    [Fact]
    public void Connecting_IsNoHint() => Assert.Empty(Build(Snap(), ConnectionProblem.Connecting));

    [Fact]
    public void Offline_ShowsOnlyTheOfflineHint_TheFrozenStateCouldBeStale()
    {
        MonitorSnapshot frozen = Snap(new[] { Temp("t1", 90) }, new[] { Fan("f1", rpm: 0, pwm: 200, manual: true) },
            fanConfigs: new[] { new FanConfig { FanId = "f1" } }, failSafe: FailSafeState.OverTemperature);

        OverviewHint hint = Assert.Single(Build(frozen, ConnectionProblem.Unreachable));

        Assert.Equal("offline", hint.Key);
    }

    [Fact]
    public void UnreadableData_ShowsOnlyItsOwnHint_TheFrozenStateCouldBeStale()
    {
        MonitorSnapshot frozen = Snap(new[] { Temp("t1", 90) }, new[] { Fan("f1", rpm: 0, pwm: 200, manual: true) },
            fanConfigs: new[] { new FanConfig { FanId = "f1" } }, failSafe: FailSafeState.OverTemperature, dryRun: true);

        OverviewHint hint = Assert.Single(Build(frozen, ConnectionProblem.UnreadableData));

        Assert.Equal("unreadable", hint.Key);
        Assert.Equal(HintSeverity.Critical, hint.Severity);
        Assert.Equal("Daten des Hintergrunddienstes nicht lesbar - Steuerung und Speichern sind gesperrt.", hint.Text);
        Assert.False(hint.HasAction);
    }

    [Fact]
    public void DryRun_IsANotice_OnlyWhileConnected()
    {
        OverviewHint hint = Assert.Single(Build(Snap(dryRun: true)));
        Assert.Equal(HintSeverity.Notice, hint.Severity);
        Assert.Equal("Dry-Run - die Regelung schreibt keine Werte an die Lüfter.", hint.Text);

        // Offline the banner says the more important thing; the dry run of the frozen state does not count.
        Assert.DoesNotContain(Build(Snap(dryRun: true), ConnectionProblem.Unreachable), h => h.Text.StartsWith("Dry-Run"));
    }

    [Theory]
    [InlineData(FailSafeState.OverTemperature, "Fail-Safe aktiv - Übertemperatur: alle Lüfter auf Hardware-Auto.")]
    [InlineData(FailSafeState.Blind, "Fail-Safe aktiv - Temperaturen nicht überwachbar (ein Sensor liefert keine Werte mehr): alle Lüfter auf Hardware-Auto.")]
    [InlineData(FailSafeState.Error,
        "Fail-Safe aktiv - der Regelkreis des Dienstes ist fehlgeschlagen: alle Lüfter auf Hardware-Auto. Details im Dienst-Log.")]
    public void FailSafe_IsCritical(FailSafeState state, string text)
    {
        OverviewHint hint = Assert.Single(Build(Snap(failSafe: state)));

        Assert.Equal(HintSeverity.Critical, hint.Severity);
        Assert.Equal(text, hint.Text);
    }

    /// <summary>A dry run reports the watchdog's verdict but writes nothing - the hint must not claim hardware auto.</summary>
    [Theory]
    [InlineData(FailSafeState.OverTemperature, "Übertemperatur - im Dry-Run greift der Fail-Safe nicht ein.")]
    [InlineData(FailSafeState.Blind,
        "Temperaturen nicht überwachbar (ein Sensor liefert keine Werte mehr) - im Dry-Run greift der Fail-Safe nicht ein.")]
    [InlineData(FailSafeState.Error,
        "Der Regelkreis des Dienstes ist fehlgeschlagen - im Dry-Run greift der Fail-Safe nicht ein. Details im Dienst-Log.")]
    public void FailSafe_InADryRun_IsCritical_ButSaysNothingIsWritten(FailSafeState state, string text)
    {
        IReadOnlyList<OverviewHint> hints = Build(Snap(dryRun: true, failSafe: state));

        Assert.Equal(2, hints.Count);
        Assert.Equal("failSafe", hints[0].Key);
        Assert.Equal(HintSeverity.Critical, hints[0].Severity);
        Assert.Equal(text, hints[0].Text);
        Assert.Equal("dryRun", hints[1].Key);
    }

    [Theory]
    [InlineData(FailSafeState.None)]
    [InlineData(null)]
    public void NoFailSafe_OrNoReport_IsNoHint(FailSafeState? state) => Assert.Empty(Build(Snap(failSafe: state)));

    [Fact]
    public void DriverLock_IsANotice_ThatNamesTheFix_OnceForAllLockedFans()
    {
        FanReading Locked(string id) => new(id, id, 2100, 0, CanControl: false,
            ReadOnlyReason: FanReadOnlyReason.DriverLocked);

        OverviewHint hint = Assert.Single(Build(Snap(fans: new[] { Locked("a"), Locked("b") })));

        Assert.Equal("driverLocked", hint.Key);
        Assert.Equal(HintSeverity.Notice, hint.Severity);
        Assert.Contains("fan_control=1", hint.Text);
    }

    private static MonitorSnapshot WithDriverHint(SensorDriverProblem? problem, string? driver = null) =>
        Snap() with { SensorDriver = new SensorDriverReading(problem, driver, null) };

    /// <summary>After the assistant the card lives only in Settings › Diagnostics - the overview leads there.</summary>
    [Fact]
    public void ASensorDriverToSetUp_IsAnInfo_ThatLeadsToDiagnostics()
    {
        OverviewHint hint = Assert.Single(OverviewHints.Build(WithDriverHint(SensorDriverProblem.NotLoaded),
            ConnectionProblem.None, sensorDriverSetup: true));

        Assert.Equal(("sensorDriver", HintSeverity.Info, HintAction.OpenSensorDriver), (hint.Key, hint.Severity, hint.Action));
        Assert.False(hint.NeedsDaemon);
    }

    /// <summary>Hidden, given up or nothing on offer: the card says no setup is due.</summary>
    [Fact]
    public void ASensorDriverWithNothingToSetUp_IsNoOverviewHint() =>
        Assert.Empty(Build(WithDriverHint(SensorDriverProblem.NotLoaded)));

    [Fact]
    public void AMissingPawnIo_IsANotice_ThatLeadsToDiagnostics()
    {
        OverviewHint hint = Assert.Single(OverviewHints.Build(WithDriverHint(SensorDriverProblem.NotInstalled, "PawnIO"),
            ConnectionProblem.None, sensorDriverSetup: true));

        Assert.Equal(("sensorDriver", HintSeverity.Notice, HintAction.OpenSensorDriver), (hint.Key, hint.Severity, hint.Action));
        Assert.Equal(Localizer.Instance["Overview.HintPawnIo"], hint.Text);
    }

    /// <summary>A driver to install this GUI does not know: no line, nothing to link.</summary>
    [Fact]
    public void AnotherDriverToInstall_IsNoOverviewHint() =>
        Assert.Empty(OverviewHints.Build(WithDriverHint(SensorDriverProblem.NotInstalled, "Other"), ConnectionProblem.None,
            sensorDriverSetup: true));

    /// <summary>
    /// While the overview names the missing driver, the entries of hardware it hides are no news - "Review" would only
    /// invite deleting the curves and calibrations of fans that come back with the driver.
    /// </summary>
    [Theory]
    [InlineData(SensorDriverProblem.NotInstalled, "PawnIO")]
    [InlineData(SensorDriverProblem.NotLoaded, null)]
    public void HardwareMissing_GivesWayToTheDriverLine(SensorDriverProblem problem, string? driver)
    {
        MonitorSnapshot snapshot = WithDriverHint(problem, driver) with
        {
            HardwareChanges = [Missing("m1", fans: ["/lpc/nct6797d/0/control/0"])],
        };

        IReadOnlyList<OverviewHint> hints = OverviewHints.Build(snapshot, ConnectionProblem.None, sensorDriverSetup: true);

        Assert.Equal("sensorDriver", Assert.Single(hints).Key);
    }

    /// <summary>
    /// The driver line gone - hidden by the user, a load that gave up, a conflict LinFan only explains: the overview is the
    /// only way to the hardware dialog, so the entries are listed again.
    /// </summary>
    [Theory]
    [InlineData(SensorDriverProblem.NotInstalled, "PawnIO")]
    [InlineData(SensorDriverProblem.NotLoaded, null)]
    [InlineData(SensorDriverProblem.LoadedWithoutChip, "it87")]
    public void HardwareMissing_IsListed_WithoutTheDriverLine(SensorDriverProblem problem, string? driver)
    {
        MonitorSnapshot snapshot = WithDriverHint(problem, driver) with
        {
            HardwareChanges = [Missing("m1", fans: ["/lpc/nct6797d/0/control/0"])],
        };

        Assert.Equal("hardwareMissing", Assert.Single(OverviewHints.Build(snapshot, ConnectionProblem.None)).Key);
    }

    [Theory]
    [InlineData(SensorDriverProblem.LoadedWithoutChip)]
    [InlineData(null)]
    public void ASensorDriverHint_WithNothingToLoad_IsNoOverviewHint(SensorDriverProblem? problem) =>
        Assert.Empty(OverviewHints.Build(WithDriverHint(problem), ConnectionProblem.None, sensorDriverSetup: true));

    [Fact]
    public void ConfigSetAside_IsANotice_ThatSaysWhereTheFileWent()
    {
        OverviewHint hint = Assert.Single(Build(Snap() with
        {
            ConfigProblem = ConfigLoadProblem.SetAside,
            ConfigSetAsidePath = "/etc/linfan/config.json.invalid",
        }));

        Assert.Equal(("configProblem", HintSeverity.Notice), (hint.Key, hint.Severity));
        Assert.Equal("Die gespeicherte Konfiguration war unbrauchbar und liegt jetzt unter /etc/linfan/config.json.invalid "
                     + "- der Dienst läuft ohne Kurven, bis du LinFan neu einrichtest.", hint.Text);
    }

    [Fact]
    public void ConfigNotLoaded_WarnsThatTheNextChangeOverwritesTheFile()
    {
        OverviewHint hint = Assert.Single(Build(Snap() with { ConfigProblem = ConfigLoadProblem.NotLoaded }));

        Assert.Equal("configProblem", hint.Key);
        Assert.Contains("überschreibt die Datei", hint.Text);
    }

    [Fact]
    public void ReadOnly_ForLackOfRights_OrHardware_IsNoHint()
    {
        FanReading ReadOnly(string id, FanReadOnlyReason reason) => new(id, id, 2100, 0, CanControl: false,
            ReadOnlyReason: reason);

        Assert.Empty(Build(Snap(fans: new[]
        {
            ReadOnly("a", FanReadOnlyReason.NoWriteAccess), ReadOnly("b", FanReadOnlyReason.NoControlInterface),
        })));
    }

    // --- sensors ----------------------------------------------------------------------------------

    [Fact]
    public void HotSensor_IsANotice_AndOpensItsGroup()
    {
        IReadOnlyList<OverviewHint> hints = Build(Snap(
            new[] { Temp("t1", 85.25, "Tctl"), Temp("t2", 90, "Edge") },
            sensorConfigs: new[] { new SensorConfig { SensorId = "t1", Group = " CPU " } }));

        Assert.Equal(2, hints.Count);
        Assert.Equal("Tctl ist heiß (85.3 °C).", hints[0].Text);
        Assert.Equal(HintSeverity.Notice, hints[0].Severity);
        Assert.Equal(HintAction.ShowTemperatureGroup, hints[0].Action);
        Assert.Equal("CPU", hints[0].Target);       // trimmed group key
        Assert.Equal("", hints[1].Target);          // ungrouped
        Assert.Equal("Anzeigen", hints[0].ActionLabel);
        Assert.False(hints[0].NeedsDaemon);
    }

    [Fact]
    public void BelowTheMark_Hidden_OrUnreadable_IsNotHot()
    {
        Assert.Empty(Build(Snap(
            new[] { Temp("t1", 79.9), Temp("t2", 95), Temp("t3", double.NaN) },
            sensorConfigs: new[] { new SensorConfig { SensorId = "t2", Hidden = true } })));
    }

    [Fact]
    public void NearTheLimit_IsCritical_WithTheLimitInTheText()
    {
        IReadOnlyList<OverviewHint> hints = Build(Snap(
            new[] { Temp("t1", 85, "Edge"), Temp("t2", 91.04, "Tctl") },
            sensorConfigs: new[] { new SensorConfig { SensorId = "t2", Group = "CPU" } }, failSafeTempC: 95),
            nearLimit: "t2");

        Assert.Equal(new[] { "hot:t2", "hot:t1" }, hints.Select(h => h.Key)); // the critical one first
        Assert.Equal(HintSeverity.Critical, hints[0].Severity);
        Assert.Equal("Tctl bleibt nahe der Fail-Safe-Grenze (91.0 °C, Fail-Safe ab 95 °C).", hints[0].Text);
        Assert.Equal(HintAction.ShowTemperatureGroup, hints[0].Action);
        Assert.Equal("CPU", hints[0].Target);
        Assert.Equal(HintSeverity.Notice, hints[1].Severity);
        Assert.Equal(OverviewLevel.Critical, OverviewStatus.From(hints, "").Level);
    }

    [Fact]
    public void NearALowLimit_IsCritical_BelowTheHotMark()
    {
        OverviewHint hint = Assert.Single(Build(Snap(new[] { Temp("t1", 57, "Tctl") }, failSafeTempC: 60), nearLimit: "t1"));

        Assert.Equal(HintSeverity.Critical, hint.Severity);
    }

    [Fact]
    public void HiddenSensor_NearTheLimit_IsNamed_WithoutATileToOpen()
    {
        OverviewHint hint = Assert.Single(Build(Snap(
            new[] { Temp("t1", 92, "Tctl") },
            sensorConfigs: new[] { new SensorConfig { SensorId = "t1", Hidden = true } }, failSafeTempC: 95),
            nearLimit: "t1"));

        Assert.Equal(HintSeverity.Critical, hint.Severity);
        Assert.Equal(HintAction.None, hint.Action);
    }

    [Fact]
    public void OnlyHotSensors_AreANoticeStatus()
    {
        Assert.Equal(OverviewLevel.Notice, OverviewStatus.From(Build(Snap(new[] { Temp("t1", 88) }, failSafeTempC: 95)), "").Level);
    }

    // --- fans -------------------------------------------------------------------------------------

    [Fact]
    public void Standstill_AboveTheThreshold_IsCritical()
    {
        OverviewHint hint = Assert.Single(Build(Snap(fans: new[] { Fan("f1", rpm: 0, pwm: 128) }, fanConfigs: new[] { Cfg("f1") })));

        Assert.Equal(HintSeverity.Critical, hint.Severity);
        Assert.Equal("f1 meldet 0 RPM bei 50 % - steht der Lüfter?", hint.Text);
    }

    [Fact]
    public void Standstill_OfAPump_SpeaksOfThePump()
    {
        OverviewHint hint = Assert.Single(Build(Snap(fans: new[] { Fan("p1", rpm: 0, pwm: 255) },
            fanConfigs: new[] { Cfg("p1") with { IsPump = true } })));

        Assert.Equal("p1 meldet 0 RPM bei 100 % - steht die Pumpe?", hint.Text);
    }

    [Theory]
    [InlineData(null, (byte)128)]  // no tachometer
    [InlineData(0.0, (byte)51)]    // 20 % - not above the threshold
    [InlineData(400.0, (byte)128)] // turning
    public void NoStandstill(double? rpm, byte pwm) =>
        Assert.Empty(Build(Snap(fans: new[] { Fan("f1", rpm, pwm) }, fanConfigs: new[] { Cfg("f1") })));

    [Fact]
    public void Standstill_UsesTheCalibratedStartPoint_WhenHigher()
    {
        var late = new FanCalibration { StartPwm = 128, MinRpm = 300, MaxRpm = 1800, Revision = CalibrationService.CurrentRevision }; // starts at 50 %
        Assert.Empty(Build(Snap(fans: new[] { Fan("f1", 0, pwm: 102) }, fanConfigs: new[] { Cfg("f1", calibration: late) }))); // 40 %
        Assert.Single(Build(Snap(fans: new[] { Fan("f1", 0, pwm: 153) }, fanConfigs: new[] { Cfg("f1", calibration: late) }))); // 60 %
        Assert.Equal(50, OverviewHints.StandstillThreshold(Cfg("f1", calibration: late)));
        Assert.Equal(20, OverviewHints.StandstillThreshold(null));
    }

    [Fact]
    public void Standstill_IsSilent_WhileADeviceActionRuns_OrForReadOnlyFans()
    {
        var running = new CalibrationStatus("f2", CalibrationPhase.Measuring, 0, 0, Running: true, Done: false, StartPwm: null, FailReason: null);
        Assert.Empty(Build(Snap(fans: new[] { Fan("f1", 0, 200) }, fanConfigs: new[] { Cfg("f1") }, calibration: running)));
        Assert.Empty(Build(Snap(fans: new[] { Fan("f1", 0, 200, state: FanControlState.IdentifyThrottled) }, fanConfigs: new[] { Cfg("f1") })));
        Assert.Empty(Build(Snap(fans: new[] { Fan("f1", 0, 200, canControl: false) }, fanConfigs: new[] { Cfg("f1") })));
    }

    [Fact]
    public void Failed_IsCritical_ForHiddenFansToo()
    {
        OverviewHint hint = Assert.Single(Build(Snap(
            fans: new[] { Fan("f1", state: FanControlState.Failed) }, fanConfigs: new[] { Cfg("f1", hidden: true) })));

        Assert.Equal(HintSeverity.Critical, hint.Severity);
        Assert.StartsWith("f1: Die Steuerung ließ sich zuletzt nicht ausführen", hint.Text);
    }

    [Fact]
    public void Manual_OverridingACurve_OffersBackToTheCurve()
    {
        OverviewHint hint = Assert.Single(Build(Snap(
            new[] { Temp("t1", 40) }, new[] { Fan("f1", manual: true) },
            fanConfigs: new[] { Cfg("f1", "c1") }, curves: new[] { Quiet })));

        Assert.Equal(HintSeverity.Notice, hint.Severity);
        Assert.Equal("f1 wird manuell gesteuert und übersteuert „Quiet“.", hint.Text);
        Assert.Equal(HintAction.BackToCurve, hint.Action);
        Assert.Equal("f1", hint.Target);
        Assert.Equal("Zurück zur Kurve", hint.ActionLabel);
        Assert.True(hint.NeedsDaemon);
    }

    [Fact]
    public void Manual_WithoutACurve_OffersBackToAuto()
    {
        OverviewHint hint = Assert.Single(Build(Snap(fans: new[] { Fan("f1", manual: true) }, fanConfigs: new[] { Cfg("f1") })));

        Assert.Equal("f1 wird manuell gesteuert.", hint.Text);
        Assert.Equal("Zurück auf Auto", hint.ActionLabel);
    }

    [Fact]
    public void Uncalibrated_CountsVisibleControllableFans()
    {
        OverviewHint hint = Assert.Single(Build(Snap(
            fans: new[] { Fan("f1"), Fan("f2"), Fan("f3"), Fan("ro", canControl: false) },
            fanConfigs: new[]
            {
                new FanConfig { FanId = "f1" },
                new FanConfig { FanId = "f3", Hidden = true },
                new FanConfig { FanId = "ro" },
            })));

        Assert.Equal(HintSeverity.Info, hint.Severity);
        Assert.Equal("2 Lüfter sind noch nicht kalibriert.", hint.Text); // f1 and f2 (no config at all)
        Assert.Equal(HintAction.ShowFans, hint.Action); // calibrating lives in the fan table's rows
        Assert.Equal("Zu den Lüftern", hint.ActionLabel);
    }

    /// <summary>A dry run refuses to calibrate - the hint would lead to a locked button.</summary>
    [Fact]
    public void Uncalibrated_IsNoHint_InADryRun()
    {
        IReadOnlyList<OverviewHint> hints = Build(Snap(fans: new[] { Fan("f1") }, fanConfigs: new[] { new FanConfig { FanId = "f1" } },
            dryRun: true));

        Assert.DoesNotContain(hints, h => h.Key == "uncalibrated");
    }

    [Fact]
    public void Uncalibrated_One()
    {
        Assert.Equal("1 Lüfter ist noch nicht kalibriert.",
            Assert.Single(Build(Snap(fans: new[] { Fan("f1") }, fanConfigs: new[] { new FanConfig { FanId = "f1" } }))).Text);
    }

    /// <summary>
    /// A fan without a speed sensor to measure with is skipped by every calibration - counted, the hint would never go.
    /// The rule is the one that locks the fan's calibrate button (<see cref="DeviceActionBlock.LacksSpeedSensor"/>).
    /// </summary>
    [Fact]
    public void Uncalibrated_LeavesOutFansWithoutASpeedSensor()
    {
        MonitorSnapshot snapshot = Snap(
            sensors: new[] { new SensorReading("tach1", "tach1", SensorKind.FanRpm, "RPM", 1200) },
            fans: new[]
            {
                Fan("f1") with { Tachometer = "tach1" },
                Fan("f2", rpm: null), // no speed sensor at all
                Fan("f3", rpm: null) with { Tachometer = "gone" }, // its sensor is not detected right now
            },
            fanConfigs: new[] { new FanConfig { FanId = "f1" }, new FanConfig { FanId = "f2" }, new FanConfig { FanId = "f3" } });
        snapshot = snapshot with { DaemonVersion = "0.5.0+abc1234" }; // the lack is only known from a daemon that reports it

        Assert.Equal("1 Lüfter ist noch nicht kalibriert.", Assert.Single(Build(snapshot), h => h.Key == "uncalibrated").Text);

        MonitorSnapshot noneMeasurable = snapshot with { Fans = snapshot.Fans.Skip(1).ToList() };
        Assert.DoesNotContain(Build(noneMeasurable), h => h.Key == "uncalibrated");
    }

    // --- curves -----------------------------------------------------------------------------------

    [Fact]
    public void CurveOff_WithFans_OffersToSwitchItOn()
    {
        CurveConfig off = Quiet with { Enabled = false };
        OverviewHint one = Assert.Single(Build(Snap(new[] { Temp("t1", 40) }, new[] { Fan("f1") },
            fanConfigs: new[] { Cfg("f1", "c1") }, curves: new[] { off })));
        Assert.Equal(HintSeverity.Info, one.Severity);
        Assert.Equal("Kurve „Quiet“ ist aus - 1 Lüfter folgt ihr nicht mehr.", one.Text);
        Assert.Equal(HintAction.EnableCurve, one.Action);
        Assert.Equal("c1", one.Target);
        Assert.True(one.NeedsDaemon);

        // A fan LinFan leaves to hardware auto is skipped by the curve, on or off: switching it on would not move it.
        OverviewHint two = Assert.Single(Build(Snap(new[] { Temp("t1", 40) }, new[] { Fan("f1"), Fan("f2"), Fan("f3") },
            fanConfigs: new[] { Cfg("f1", "c1"), Cfg("f2", "c1"), Cfg("f3", "c1", hidden: true) }, curves: new[] { off })));
        Assert.Equal("Kurve „Quiet“ ist aus - 2 Lüfter folgen ihr nicht mehr.", two.Text);
        Assert.Empty(Build(Snap(new[] { Temp("t1", 40) }, new[] { Fan("f3") },
            fanConfigs: new[] { Cfg("f3", "c1", hidden: true) }, curves: new[] { off })));

        Assert.Empty(Build(Snap(new[] { Temp("t1", 40) }, curves: new[] { off }))); // off without fans: nothing runs differently
    }

    [Fact]
    public void CurveWithoutSensor_IsANotice()
    {
        CurveConfig bare = Quiet with { SourceSensorIds = Array.Empty<string>() };
        OverviewHint hint = Assert.Single(Build(Snap(fans: new[] { Fan("f1", state: FanControlState.CurveHolding, curveId: "c1") },
            fanConfigs: new[] { Cfg("f1", "c1") }, curves: new[] { bare })));

        // One hint per curve: the missing sensor explains the held value already.
        Assert.Equal(HintSeverity.Notice, hint.Severity);
        Assert.Equal("Kurve „Quiet“ hat keinen Sensor - ihre Lüfter halten den letzten Wert.", hint.Text);
        Assert.Equal(HintAction.OpenCurve, hint.Action);
        Assert.Equal("Zur Kurve", hint.ActionLabel);
    }

    [Fact]
    public void CurveHolding_AsReported_IsCritical()
    {
        OverviewHint hint = Assert.Single(Build(Snap(new[] { Temp("t1", double.NaN) },
            new[] { Fan("f1", state: FanControlState.CurveHolding, curveId: "c1") },
            fanConfigs: new[] { Cfg("f1", "c1") }, curves: new[] { Quiet })));

        Assert.Equal(HintSeverity.Critical, hint.Severity);
        Assert.Equal("Kurve „Quiet“: kein lesbarer Sensor - Lüfter halten den letzten Wert.", hint.Text);
        Assert.Equal("c1", hint.Target);
    }

    /// <summary>
    /// The same fault where the daemon handed the fans back (the curve had not driven them yet): they run safely, so a
    /// notice - but one that says the curve does not control them, not that they keep a value.
    /// </summary>
    [Theory]
    [InlineData(FanControlState.HardwareAuto)]
    [InlineData(FanControlState.FullSpeed)]
    public void CurveUnreadable_WithItsFansHandedBack_IsANotice(FanControlState state)
    {
        OverviewHint hint = Assert.Single(Build(Snap(new[] { Temp("t1", double.NaN) },
            new[] { Fan("f1", state: state, curveId: "c1") },
            fanConfigs: new[] { Cfg("f1", "c1") }, curves: new[] { Quiet })));

        Assert.Equal("curveHandedBack:c1", hint.Key);
        Assert.Equal(HintSeverity.Notice, hint.Severity);
        Assert.Equal("Kurve „Quiet“: kein lesbarer Sensor - ihre Lüfter laufen sicher weiter, aber nicht nach dieser Kurve.", hint.Text);
        Assert.Equal(HintAction.OpenCurve, hint.Action);
        Assert.Equal("c1", hint.Target);
    }

    [Fact]
    public void CurveUnreadable_OneFanHolding_OneHandedBack_IsOneCriticalHint()
    {
        OverviewHint hint = Assert.Single(Build(Snap(new[] { Temp("t1", double.NaN) },
            new[] { Fan("f1", state: FanControlState.CurveHolding, curveId: "c1"), Fan("f2", state: FanControlState.HardwareAuto, curveId: "c1") },
            fanConfigs: new[] { Cfg("f1", "c1"), Cfg("f2", "c1") }, curves: new[] { Quiet })));

        Assert.Equal(HintSeverity.Critical, hint.Severity);
    }

    [Fact]
    public void UnreadableInput_WithoutTheDaemonsReport_IsNoHint()
    {
        // The GUI does not guess: without the daemon saying "holding" there is no such hint.
        Assert.Empty(Build(Snap(new[] { Temp("t1", double.NaN) }, new[] { Fan("f1", state: FanControlState.Curve, curveId: "c1") },
            fanConfigs: new[] { Cfg("f1", "c1") }, curves: new[] { Quiet })));
    }

    [Fact]
    public void CurveWithoutFans_IsInfo()
    {
        OverviewHint hint = Assert.Single(Build(Snap(new[] { Temp("t1", 40) }, curves: new[] { Quiet })));

        Assert.Equal(HintSeverity.Info, hint.Severity);
        Assert.Equal("Kurve „Quiet“ steuert keinen Lüfter.", hint.Text);
    }

    // --- calibration check ------------------------------------------------------------------------

    private static FanReading Mismatched(string id, CalibrationMismatch mismatch, double? rpm = 1200, byte pwm = 128) =>
        Fan(id, rpm, pwm) with { CalibrationMismatch = mismatch };

    /// <summary>A fan that stands at its calibrated start point is no standstill by the threshold - only the daemon can tell.</summary>
    [Fact]
    public void Standstill_AtTheStartPoint_WhenTheDaemonSaysItStalls()
    {
        // 20 % = the calibrated start point: below it a fan is not meant to turn, at it the threshold says nothing.
        Assert.Empty(Build(Snap(fans: new[] { Fan("f1", rpm: 0, pwm: 51) }, fanConfigs: new[] { Cfg("f1") })));

        OverviewHint hint = Assert.Single(Build(Snap(fans: new[] { Mismatched("f1", CalibrationMismatch.Stalls, rpm: 0, pwm: 51) },
            fanConfigs: new[] { Cfg("f1") })));

        Assert.Equal(("standstill:f1", HintSeverity.Critical), (hint.Key, hint.Severity));
        Assert.Equal("f1 meldet 0 RPM bei 20 % - steht der Lüfter?", hint.Text);
    }

    [Fact]
    public void Standstill_OffersToRecalibrate_OrToCalibrateAnUncalibratedFan()
    {
        OverviewHint calibrated = Assert.Single(Build(Snap(fans: new[] { Fan("f1", rpm: 0, pwm: 128) }, fanConfigs: new[] { Cfg("f1") })));
        Assert.Equal(HintAction.Calibrate, calibrated.Action);
        Assert.Equal("f1", calibrated.Target);
        Assert.Equal("Neu kalibrieren", calibrated.ActionLabel);
        Assert.True(calibrated.NeedsDaemon);

        OverviewHint uncalibrated = Build(Snap(fans: new[] { Fan("f1", rpm: 0, pwm: 128) },
            fanConfigs: new[] { new FanConfig { FanId = "f1" } })).Single(h => h.Key == "standstill:f1");
        Assert.Equal("Kalibrieren", uncalibrated.ActionLabel);
    }

    [Theory]
    [InlineData(CalibrationMismatch.Slower,
        "f1 dreht deutlich langsamer, als die Kalibrierung erwarten lässt - wurde der Lüfter getauscht? Neu kalibrieren empfohlen.")]
    [InlineData(CalibrationMismatch.Faster,
        "f1 dreht deutlich schneller, als die Kalibrierung erwarten lässt - wurde der Lüfter getauscht, oder reagiert er nicht mehr auf die Einstellung (Stecker prüfen)? Neu kalibrieren empfohlen.")]
    [InlineData(CalibrationMismatch.OtherSensor,
        "f1: Die Kalibrierung wurde mit einem anderen Drehzahl-Sensor gemessen als dem aktuellen - neu kalibrieren empfohlen.")]
    public void CalibrationMismatch_IsANotice_ThatOffersToRecalibrate(CalibrationMismatch mismatch, string text)
    {
        OverviewHint hint = Assert.Single(Build(Snap(fans: new[] { Mismatched("f1", mismatch) }, fanConfigs: new[] { Cfg("f1") })));

        Assert.Equal(("calibration:f1", HintSeverity.Notice), (hint.Key, hint.Severity));
        Assert.Equal(text, hint.Text);
        Assert.Equal(HintAction.Calibrate, hint.Action);
        Assert.Equal("f1", hint.Target);
        Assert.Equal("Neu kalibrieren", hint.ActionLabel);
    }

    /// <summary>
    /// A fan whose current speed sensor is gone keeps the hint about its calibration, but no button the daemon would refuse -
    /// with a sensor it can measure with, the button is there.
    /// </summary>
    [Fact]
    public void CalibrationHint_OffersNoRecalibrate_ForAFanWithoutASpeedSensorToMeasureWith()
    {
        FanReading fan = Mismatched("f1", CalibrationMismatch.OtherSensor) with { Tachometer = "hwmon0/fan2" };
        MonitorSnapshot gone = Snap(fans: new[] { fan }, fanConfigs: new[] { Cfg("f1") }) with { DaemonVersion = "0.5.0+abc1234" };

        OverviewHint hint = Assert.Single(Build(gone));
        Assert.Equal("calibration:f1", hint.Key);
        Assert.Equal(HintAction.None, hint.Action);

        MonitorSnapshot detected = gone with
        {
            Sensors = new[] { new SensorReading("hwmon0/fan2", "Fan 2", SensorKind.FanRpm, "RPM", 1200) },
        };
        Assert.Equal(HintAction.Calibrate, Assert.Single(Build(detected)).Action);
    }

    /// <summary>Reading exactly 0 is the standstill hint's; a fan that still turns a little would otherwise go unmentioned.</summary>
    [Fact]
    public void Stalls_WhileTurningALittle_IsANotice()
    {
        OverviewHint hint = Assert.Single(Build(Snap(fans: new[] { Mismatched("f1", CalibrationMismatch.Stalls, rpm: 60, pwm: 51) },
            fanConfigs: new[] { Cfg("f1") })));

        Assert.Equal(("calibration:f1", HintSeverity.Notice), (hint.Key, hint.Severity));
        Assert.Equal("f1 dreht bei 20\u00a0% kaum, obwohl die Kalibrierung hier Drehung erwarten lässt - neu kalibrieren empfohlen.", hint.Text);
    }

    [Fact]
    public void Stalls_IsSilent_WhileADeviceActionRuns_LikeTheStandstill()
    {
        var running = new CalibrationStatus("f2", CalibrationPhase.Measuring, 0, 0, Running: true, Done: false, StartPwm: null, FailReason: null);

        Assert.Empty(Build(Snap(fans: new[] { Mismatched("f1", CalibrationMismatch.Stalls, rpm: 0, pwm: 51) },
            fanConfigs: new[] { Cfg("f1") }, calibration: running)));
    }

    /// <summary>
    /// The fan being calibrated turns at the calibration's steps: its old finding would name a step's PWM ("turns little at
    /// 31 %"). The new calibration replaces the finding anyway; another fan's notice stays.
    /// </summary>
    [Fact]
    public void CalibrationMismatch_IsSilent_ForTheFanADeviceActionDrives()
    {
        var calibratingF1 = new CalibrationStatus("f1", CalibrationPhase.Measuring, 0, 0, Running: true, Done: false, StartPwm: null, FailReason: null);
        FanReading[] fans = [Mismatched("f1", CalibrationMismatch.Stalls, rpm: 300, pwm: 80), Mismatched("f2", CalibrationMismatch.Slower)];
        FanConfig[] configs = [Cfg("f1"), Cfg("f2")];

        OverviewHint other = Assert.Single(Build(Snap(fans: fans, fanConfigs: configs, calibration: calibratingF1)));
        Assert.Equal("calibration:f2", other.Key);

        FanReading identified = Mismatched("f1", CalibrationMismatch.Slower) with { ControlState = FanControlState.Identifying };
        Assert.Empty(Build(Snap(fans: new[] { identified }, fanConfigs: new[] { Cfg("f1") })));
    }

    /// <summary>
    /// The calibration lives in the fan's row; where it cannot start - a dry run, another device action - the hint stays
    /// but offers no button that would only be refused.
    /// </summary>
    [Fact]
    public void CalibrateAction_IsNotOffered_InADryRun_OrWhileADeviceActionRuns()
    {
        var identifying = new IdentifyStatus("f2", Running: true, FailReason: null);
        MonitorSnapshot slower = Snap(fans: new[] { Mismatched("f1", CalibrationMismatch.Slower) }, fanConfigs: new[] { Cfg("f1") });
        MonitorSnapshot busy = slower with { Identify = identifying };
        MonitorSnapshot dry = Snap(fans: new[] { Mismatched("f1", CalibrationMismatch.Faster) }, fanConfigs: new[] { Cfg("f1") },
            dryRun: true);

        OverviewHint whileBusy = Assert.Single(Build(busy));
        OverviewHint inADryRun = Build(dry).Single(h => h.Key == "calibration:f1");

        Assert.False(whileBusy.HasAction);
        Assert.Equal("", whileBusy.ActionLabel);
        Assert.False(inADryRun.HasAction);
    }

    [Fact]
    public void CalibrationMismatch_IsNoHint_ForHiddenFans_OrFromAnOlderDaemon()
    {
        Assert.Empty(Build(Snap(fans: new[] { Mismatched("f1", CalibrationMismatch.Slower) },
            fanConfigs: new[] { Cfg("f1", hidden: true) })));
        Assert.Empty(Build(Snap(fans: new[] { Fan("f1") }, fanConfigs: new[] { Cfg("f1") }))); // no finding sent
    }

    // --- hardware changes -------------------------------------------------------------------------

    private static HardwareChangeReading Replaced(string key, string[]? fans = null, string[]? sensors = null,
                                                  string name = "amdgpu") =>
        new(key, HardwareChangeKind.Replaced, name, "pci:1002:73bf", name, "pci:1002:744c",
            fans ?? Array.Empty<string>(), sensors ?? Array.Empty<string>());

    private static HardwareChangeReading Missing(string key, string[]? fans = null, string[]? sensors = null) =>
        new(key, HardwareChangeKind.Missing, "nvme", "nvme:Samsung SSD 980", null, null,
            fans ?? Array.Empty<string>(), sensors ?? Array.Empty<string>());

    private static MonitorSnapshot WithChanges(params HardwareChangeReading[] changes) => Snap() with { HardwareChanges = changes };

    /// <summary>A replaced device's fans keep the old calibration - their start point is unverified (F4).</summary>
    [Fact]
    public void HardwareReplaced_WithFans_IsANotice_ThatLeadsToTheDialog()
    {
        OverviewHint hint = Assert.Single(Build(WithChanges(
            Replaced("r1", fans: new[] { "amdgpu/pwm1" }, sensors: new[] { "amdgpu/temp1" }))));

        Assert.Equal(("hardwareReplaced", HintSeverity.Notice), (hint.Key, hint.Severity));
        Assert.Equal("„amdgpu“ wurde gegen ein anderes Gerät getauscht - Anlaufpunkt ungeprüft, neu kalibrieren empfohlen.", hint.Text);
        Assert.Equal(HintAction.ReviewHardware, hint.Action);
        Assert.Equal("Ansehen …", hint.ActionLabel);
        Assert.False(hint.NeedsDaemon); // opening the dialog sends nothing
    }

    [Fact]
    public void HardwareReplaced_SensorsOnly_IsInfo()
    {
        OverviewHint hint = Assert.Single(Build(WithChanges(Replaced("r1", sensors: new[] { "nvme/temp1" }, name: "nvme"))));

        Assert.Equal(HintSeverity.Info, hint.Severity);
        Assert.Equal("„nvme“ wurde gegen ein anderes Gerät getauscht - gespeicherte Sensornamen prüfen.", hint.Text);
    }

    [Fact]
    public void HardwareReplaced_IsOneHintForAllDevices_ANoticeIfAnyHasFans()
    {
        OverviewHint hint = Assert.Single(Build(WithChanges(
            Replaced("r1", sensors: new[] { "nvme/temp1" }, name: "nvme"),
            Replaced("r2", fans: new[] { "amdgpu/pwm1" }))));

        Assert.Equal(HintSeverity.Notice, hint.Severity);
        Assert.Equal("2 Geräte wurden getauscht - Anlaufpunkte ungeprüft, neu kalibrieren empfohlen.", hint.Text);
    }

    [Fact]
    public void HardwareMissing_IsOneInfo_CountingTheEntriesOfAllDevices()
    {
        IReadOnlyList<OverviewHint> hints = Build(WithChanges(
            Missing("m1", sensors: new[] { "nvme/temp1", "nvme/temp2" }),
            Missing("m2", fans: new[] { "it87/pwm3" })));

        OverviewHint hint = Assert.Single(hints);
        Assert.Equal(("hardwareMissing", HintSeverity.Info), (hint.Key, hint.Severity));
        Assert.Equal("3 gespeicherte Einträge gehören zu Hardware, die gerade nicht erkannt wird.", hint.Text);
        Assert.Equal(HintAction.ReviewHardware, hint.Action);

        Assert.Equal("1 gespeicherter Eintrag gehört zu Hardware, die gerade nicht erkannt wird.",
            Assert.Single(Build(WithChanges(Missing("m1", sensors: new[] { "nvme/temp1" })))).Text);
    }

    [Fact]
    public void HardwareChanges_FromAnOlderDaemon_OrOfAnUnknownKind_AreNoHint()
    {
        Assert.Empty(Build(Snap() with { HardwareChanges = null }));
        Assert.Empty(Build(WithChanges(Replaced("x", fans: new[] { "f" }) with { Kind = null })));
    }

    [Fact]
    public void HardwareChanges_Offline_ShowOnlyTheOfflineHint()
    {
        OverviewHint hint = Assert.Single(Build(WithChanges(Replaced("r1", fans: new[] { "f" })), ConnectionProblem.Unreachable));

        Assert.Equal("offline", hint.Key);
    }

    /// <summary>
    /// A hint keeps its instance under its key (the row, its focus) - when its action is no longer offered, or its weight
    /// changes, the kept instance follows instead of showing a stale button.
    /// </summary>
    [Fact]
    public void Sync_KeepsTheInstance_AndFollowsActionAndSeverity()
    {
        var list = new System.Collections.ObjectModel.ObservableCollection<OverviewHint>();
        MonitorSnapshot sensorsOnly = WithChanges(Replaced("r1", sensors: new[] { "nvme/temp1" }, name: "nvme"));
        OverviewHints.Sync(list, Build(sensorsOnly));
        OverviewHint kept = Assert.Single(list);
        Assert.Equal(HintSeverity.Info, kept.Severity);

        OverviewHints.Sync(list, Build(WithChanges(Replaced("r1", fans: new[] { "f" }))));
        Assert.Same(kept, Assert.Single(list));
        Assert.Equal(HintSeverity.Notice, kept.Severity);
        Assert.True(kept.IsNotice);

        MonitorSnapshot slower = Snap(fans: new[] { Mismatched("f1", CalibrationMismatch.Slower) }, fanConfigs: new[] { Cfg("f1") });
        OverviewHints.Sync(list, Build(slower));
        OverviewHint fan = Assert.Single(list);
        Assert.True(fan.HasAction);

        OverviewHints.Sync(list, Build(slower with { DryRun = true }).Where(h => h.Key != "dryRun").ToList());
        Assert.Same(fan, Assert.Single(list));
        Assert.False(fan.HasAction);
        Assert.False(fan.NeedsDaemon);
    }

    // --- order ------------------------------------------------------------------------------------

    [Fact]
    public void HeaviestFirst_RuleOrderWithin()
    {
        IReadOnlyList<OverviewHint> hints = Build(Snap(
            new[] { Temp("t1", 85, "Tctl") },
            new[] { Fan("f1", manual: true), Fan("f2", rpm: 0, pwm: 200) },
            fanConfigs: new[] { new FanConfig { FanId = "f1" }, Cfg("f2") },
            curves: new[] { Quiet }, dryRun: true, failSafeTempC: 88), ConnectionProblem.None, nearLimit: "t1");

        Assert.Equal(new[]
        {
            HintSeverity.Critical, HintSeverity.Critical, // near the limit, then the standstill
            HintSeverity.Notice, HintSeverity.Notice,     // dry run, then manual
            HintSeverity.Info,                            // curve without fans (a dry run refuses to calibrate)
        }, hints.Select(h => h.Severity));
        Assert.StartsWith("Tctl bleibt nahe", hints[0].Text);
        Assert.StartsWith("f2 meldet 0 RPM", hints[1].Text);
        Assert.StartsWith("Dry-Run", hints[2].Text);
        Assert.StartsWith("f1 wird manuell", hints[3].Text);
    }

    // --- status tile ------------------------------------------------------------------------------

    private static OverviewHint H(HintSeverity severity, string text) => new(text, severity, text);

    private const string Running = "Dienst aktiv · Kurven steuern";

    [Fact]
    public void Status_NoHints_IsOk_WithTheServiceLine()
    {
        OverviewStatus status = OverviewStatus.From(Array.Empty<OverviewHint>(), Running);

        Assert.Equal(OverviewLevel.Ok, status.Level);
        Assert.Equal("OK", status.Headline);
        Assert.Equal(Running, status.Detail);
    }

    [Fact]
    public void Status_OnlyInfo_StaysOk()
    {
        OverviewStatus status = OverviewStatus.From(new[] { H(HintSeverity.Info, "A."), H(HintSeverity.Info, "B.") }, Running);

        Assert.Equal(OverviewLevel.Ok, status.Level);
        Assert.Equal("OK", status.Headline);
        Assert.Equal(Running, status.Detail); // the hints stand in the strip, the tile does not quote them
        Assert.Equal(0, status.AttentionCount); // no badge in the header
    }

    /// <summary>The headline counts what needs a look (notices, critical ones) - the same number as the header's badge.</summary>
    [Fact]
    public void Status_Notices_CountTheHintsThatNeedALook()
    {
        OverviewStatus one = OverviewStatus.From(new[] { H(HintSeverity.Notice, "A.") }, Running);
        Assert.Equal(OverviewLevel.Notice, one.Level);
        Assert.Equal("1 Hinweis", one.Headline);
        Assert.Equal(1, one.AttentionCount);

        OverviewStatus withInfos = OverviewStatus.From(new[]
        {
            H(HintSeverity.Notice, "A."), H(HintSeverity.Info, "B."), H(HintSeverity.Info, "C."),
        }, Running);
        Assert.Equal("1 Hinweis", withInfos.Headline); // the infos are not counted
        Assert.Equal(1, withInfos.AttentionCount);

        OverviewStatus two = OverviewStatus.From(new[] { H(HintSeverity.Notice, "A."), H(HintSeverity.Notice, "B.") }, Running);
        Assert.Equal("2 Hinweise", two.Headline);
        Assert.Equal(2, two.AttentionCount);
    }

    [Fact]
    public void Status_Critical()
    {
        OverviewStatus status = OverviewStatus.From(new[] { H(HintSeverity.Critical, "Heiß."), H(HintSeverity.Notice, "B.") }, Running);

        Assert.Equal(OverviewLevel.Critical, status.Level);
        Assert.Equal("Kritisch", status.Headline);
        Assert.Equal(2, status.AttentionCount);
        Assert.Equal("Status: Kritisch, Dienst aktiv · Kurven steuern", status.Name);
    }

    [Theory]
    [InlineData(ConnectionProblem.None, false, null, true, "Dienst aktiv · Kurven steuern")]
    [InlineData(ConnectionProblem.None, false, FailSafeState.None, true, "Dienst aktiv · Kurven steuern")]
    [InlineData(ConnectionProblem.None, false, null, false, "Dienst aktiv · keine Kurve steuert")] // connected, but nothing drives
    [InlineData(ConnectionProblem.None, true, null, true, "Dry-Run · schreibt keine Werte")]
    [InlineData(ConnectionProblem.None, false, FailSafeState.OverTemperature, false, "Fail-Safe greift ein")]
    [InlineData(ConnectionProblem.None, false, FailSafeState.PumpStopped, false, "Fail-Safe greift ein")]
    [InlineData(ConnectionProblem.None, true, FailSafeState.Blind, true, "Dry-Run · Fail-Safe greift nicht")]
    // Offline the connection wins over the flags of the frozen snapshot.
    [InlineData(ConnectionProblem.Unreachable, false, FailSafeState.OverTemperature, true, "Dienst nicht erreichbar")]
    [InlineData(ConnectionProblem.AccessDenied, true, null, true, "Kein Zugriff auf den Dienst")]
    [InlineData(ConnectionProblem.UnreadableData, false, null, true, "Daten des Dienstes unlesbar")]
    [InlineData(ConnectionProblem.Connecting, false, null, false, "Verbinde …")]
    public void ServiceLine_SaysWhatTheServiceDoes(ConnectionProblem problem, bool dryRun, FailSafeState? failSafe, bool curvesDrive,
                                                   string line) =>
        Assert.Equal(line, OverviewStatus.ServiceLine(problem, dryRun, failSafe, curvesDrive));

    // --- stability over ticks ---------------------------------------------------------------------

    [Fact]
    public void Sync_KeepsTheInstance_WhenOnlyTheValueChanges()
    {
        var list = new System.Collections.ObjectModel.ObservableCollection<OverviewHint>();
        OverviewHints.Sync(list, Build(Snap(new[] { Temp("t1", 86.0, "Tctl") })));
        OverviewHint first = Assert.Single(list);
        var changes = new List<string?>();
        first.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        int collectionChanges = 0;
        list.CollectionChanged += (_, _) => collectionChanges++;

        bool moved = OverviewHints.Sync(list, Build(Snap(new[] { Temp("t1", 86.4, "Tctl") })));

        Assert.False(moved);
        Assert.Same(first, Assert.Single(list));        // the row and its focused button stay
        Assert.Equal("Tctl ist heiß (86.4 °C).", first.Text);
        Assert.Contains(nameof(OverviewHint.Text), changes);
        Assert.Equal(0, collectionChanges);             // nothing re-added, nothing re-announced
    }

    [Fact]
    public void Sync_AddsAndRemoves_InPlace_InTheNewOrder()
    {
        var list = new System.Collections.ObjectModel.ObservableCollection<OverviewHint>();
        OverviewHints.Sync(list, Build(Snap(new[] { Temp("t1", 86.0, "A") }, curves: new[] { Quiet with { SourceSensorIds = new[] { "x" } } })));
        OverviewHint hot = list.Single(h => h.Key == "hot:t1");

        bool moved = OverviewHints.Sync(list, Build(Snap(new[] { Temp("t1", 87.0, "A"), Temp("t2", 90.0, "B") })));

        Assert.True(moved);
        Assert.Equal(new[] { "hot:t1", "hot:t2" }, list.Select(h => h.Key)); // the curve hint is gone, B is new
        Assert.Same(hot, list[0]);
    }

    [Fact]
    public void AccessibleText_SaysTheSeverity()
    {
        Assert.Equal("Kritisch: Heiß.", H(HintSeverity.Critical, "Heiß.").AccessibleText);
        Assert.Equal("Hinweis: B.", H(HintSeverity.Notice, "B.").AccessibleText);
        Assert.Equal("Info: C.", H(HintSeverity.Info, "C.").AccessibleText);
    }

    /// <summary>
    /// A stall the daemon reported stays latched; held below the line its check judges from (its stop value, a Min of 0),
    /// the fan stands on purpose - no standstill, no notice. From that line on the finding counts again.
    /// </summary>
    [Theory]
    [InlineData(0, 0, null)]
    [InlineData(5, 0, null)]
    [InlineData(48, 0, null)]
    [InlineData(48, 60, null)]
    [InlineData(49, 0, "standstill:f1")]     // the start point read back two low
    [InlineData(51, 0, "standstill:f1")]
    [InlineData(51, 60, "calibration:f1")]
    [InlineData(128, 0, "standstill:f1")]
    public void ALatchedStall_CountsOnlyFromWhereTheCheckJudges(byte pwm, double rpm, string? key)
    {
        FanReading fan = Mismatched("f1", CalibrationMismatch.Stalls, rpm: rpm, pwm: pwm);

        IReadOnlyList<OverviewHint> hints = Build(Snap(fans: new[] { fan }, fanConfigs: new[] { Cfg("f1") }));

        Assert.Equal(key, hints.SingleOrDefault()?.Key);
    }

    [Fact]
    public void ALatchedStall_WithoutASeriesToJudgeBy_IsNoStandstillAtTheStartPoint()
    {
        FanCalibration noSeries = Calibrated with { Samples = [] };

        Assert.Empty(Build(Snap(fans: new[] { Mismatched("f1", CalibrationMismatch.Stalls, rpm: 0, pwm: 51) },
            fanConfigs: new[] { Cfg("f1", calibration: noSeries) })));
    }

    // --- one fan's findings (settings › fans) ------------------------------------------------------

    /// <summary>A fan tested by hand in the settings stands: its row says what the overview says, without a button.</summary>
    [Fact]
    public void FanFindings_AreTheOverviewsHints_WithoutAnAction()
    {
        FanReading manual = Fan("f1", rpm: 0, pwm: 222, manual: true, state: FanControlState.Manual);
        MonitorSnapshot snapshot = Snap(fans: new[] { manual }, fanConfigs: new[] { Cfg("f1") });

        OverviewHint finding = Assert.Single(OverviewHints.FanFindings(snapshot, manual, Cfg("f1")));

        OverviewHint overview = Build(snapshot).Single(h => h.Key == "standstill:f1");
        Assert.Equal((overview.Key, overview.Severity, overview.Text), (finding.Key, finding.Severity, finding.Text));
        Assert.Equal("f1 meldet 0 RPM bei 87 % - steht der Lüfter?", finding.Text);
        Assert.False(finding.HasAction);
    }

    /// <summary>A reported stall at 0 RPM reads as the standstill there too, not as "barely turns".</summary>
    [Fact]
    public void FanFindings_AStallAtZeroRpm_IsTheStandstill()
    {
        FanReading stalls = Mismatched("f1", CalibrationMismatch.Stalls, rpm: 0, pwm: 51);

        OverviewHint finding = Assert.Single(OverviewHints.FanFindings(Snap(fans: new[] { stalls }), stalls, Cfg("f1")));

        Assert.Equal("standstill:f1", finding.Key);
    }

    [Fact]
    public void FanFindings_NameAFailedDecision_FirstAndEvenForAHiddenFan()
    {
        FanReading failed = Fan("f1", rpm: 0, pwm: 222, state: FanControlState.Failed);
        MonitorSnapshot snapshot = Snap(fans: new[] { failed });

        Assert.Equal(new[] { "failed:f1", "standstill:f1" }, OverviewHints.FanFindings(snapshot, failed, Cfg("f1")).Select(h => h.Key));
        Assert.Equal("failed:f1", Assert.Single(OverviewHints.FanFindings(snapshot, failed, Cfg("f1", hidden: true))).Key);
    }

    [Fact]
    public void FanFindings_FollowTheDeviceActionRules()
    {
        var calibratingF2 = new CalibrationStatus("f2", CalibrationPhase.Measuring, 0, 0, Running: true, Done: false, StartPwm: null, FailReason: null);
        FanReading standing = Fan("f1", rpm: 0, pwm: 222);
        FanReading slower = Mismatched("f1", CalibrationMismatch.Slower);
        FanReading identified = slower with { ControlState = FanControlState.Identifying };

        Assert.Empty(OverviewHints.FanFindings(Snap(fans: new[] { standing }, calibration: calibratingF2), standing, Cfg("f1")));
        Assert.Equal("calibration:f1",
            Assert.Single(OverviewHints.FanFindings(Snap(fans: new[] { slower }, calibration: calibratingF2), slower, Cfg("f1"))).Key);
        Assert.Empty(OverviewHints.FanFindings(Snap(fans: new[] { identified }), identified, Cfg("f1")));
    }

    [Fact]
    public void FanFindings_LeaveOutAFanLinFanDoesNotControl_ButNotAHiddenPump()
    {
        FanReading standing = Fan("f1", rpm: 0, pwm: 222);
        MonitorSnapshot snapshot = Snap(fans: new[] { standing });

        Assert.Empty(OverviewHints.FanFindings(snapshot, standing with { CanControl = false }, Cfg("f1")));
        Assert.Empty(OverviewHints.FanFindings(snapshot, standing, Cfg("f1", hidden: true)));
        Assert.Equal("standstill:f1",
            Assert.Single(OverviewHints.FanFindings(snapshot, standing, Cfg("f1", hidden: true) with { IsPump = true })).Key);
    }
    // --- the fan row's calibration warning -------------------------------------------------------

    [Fact]
    public void CalibrationNotice_IsTheShownFinding_ForAStallAtZeroRpmTheStandstill()
    {
        FanReading slower = Mismatched("f1", CalibrationMismatch.Slower);
        FanReading stalls = Mismatched("f1", CalibrationMismatch.Stalls, rpm: 0, pwm: 128);
        FanReading fits = Fan("f1");

        Assert.Equal(OverviewHints.FanFindings(Snap(fans: new[] { slower }), slower, Cfg("f1")).Single().Text,
            OverviewHints.CalibrationNotice(slower, OverviewHints.FanFindings(Snap(fans: new[] { slower }), slower, Cfg("f1"))));
        Assert.Equal("f1 meldet 0 RPM bei 50 % - steht der Lüfter?",
            OverviewHints.CalibrationNotice(stalls, OverviewHints.FanFindings(Snap(fans: new[] { stalls }), stalls, Cfg("f1"))));
        Assert.Equal("", OverviewHints.CalibrationNotice(fits, []));
    }

    /// <summary>
    /// No finding shown - a stall latched below where the check judges, or the standstill held back while another fan is
    /// calibrated: the warning still says what the daemon found.
    /// </summary>
    [Fact]
    public void CalibrationNotice_WithoutAShownFinding_SaysWhatTheDaemonFound()
    {
        FanReading stallsAtStop = Mismatched("f1", CalibrationMismatch.Stalls, rpm: 0, pwm: 5);
        FanReading other = Mismatched("f1", CalibrationMismatch.OtherSensor);

        Assert.Equal("f1 ist zuvor bei einer Einstellung stehen geblieben, bei der er laut Kalibrierung drehen sollte - neu kalibrieren empfohlen.",
            OverviewHints.CalibrationNotice(stallsAtStop, []));
        Assert.Equal("f1: Die Kalibrierung wurde mit einem anderen Drehzahl-Sensor gemessen als dem aktuellen - neu kalibrieren empfohlen.",
            OverviewHints.CalibrationNotice(other, []));
    }

    /// <summary>A pump whose speed no longer fits its calibration is asked about as a pump - "was the pump replaced?".</summary>
    [Fact]
    public void ACalibrationMismatch_OfAPump_CallsItAPump()
    {
        FanReading slower = Mismatched("p1", CalibrationMismatch.Slower);
        FanReading faster = Mismatched("p1", CalibrationMismatch.Faster);
        FanReading stalled = Mismatched("p1", CalibrationMismatch.Stalls, rpm: 0, pwm: 5);
        FanConfig pump = Cfg("p1") with { IsPump = true };

        Assert.Contains("wurde die Pumpe getauscht?",
            OverviewHints.FanFindings(Snap(fans: new[] { slower }), slower, pump).Single().Text);
        Assert.Contains("wurde die Pumpe getauscht, oder reagiert sie nicht mehr",
            OverviewHints.FanFindings(Snap(fans: new[] { faster }), faster, pump).Single().Text);
        Assert.Contains("wurde der Lüfter getauscht?",
            OverviewHints.FanFindings(Snap(fans: new[] { slower }), slower, Cfg("p1")).Single().Text);
        // The row's warning without a shown finding: the same words.
        Assert.Contains("wurde die Pumpe getauscht?", OverviewHints.CalibrationNotice(slower, [], pump: true));
        Assert.Contains("bei der sie laut Kalibrierung drehen sollte", OverviewHints.CalibrationNotice(stalled, [], pump: true));
    }

    // --- silent stop --------------------------------------------------------------------------------

    /// <summary>A fan the curve stops on purpose stands at its stop value: no standstill, also with a stall latched before.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(CalibrationMismatch.Stalls)]
    public void AFanTheCurveStops_IsNoStandstill(CalibrationMismatch? latched)
    {
        FanReading stopped = Fan("f1", rpm: 0, pwm: 5, state: FanControlState.Stopped) with { CalibrationMismatch = latched };
        MonitorSnapshot snapshot = Snap(fans: new[] { stopped }, fanConfigs: new[] { Cfg("f1", "c1") }, curves: new[] { Quiet },
            sensors: new[] { Temp("t1", 35) });

        Assert.Empty(Build(snapshot));
        Assert.Empty(OverviewHints.FanFindings(snapshot, stopped, Cfg("f1", "c1")));
    }

    /// <summary>
    /// The kick tick's snapshot pairs the kick's PWM, far above the start point, with the speed read before it (0): no
    /// standstill by the threshold while the fan starts. A stall the daemon reported still counts, and so does a failed
    /// restart.
    /// </summary>
    [Fact]
    public void AFanStartingFromAStop_IsNoStandstill_UnlessTheDaemonFoundAStall()
    {
        FanReading kicked = Fan("f1", rpm: 0, pwm: 140, state: FanControlState.Curve) with { SilentStop = SilentStopPhase.Starting };
        FanReading stalled = kicked with { CalibrationMismatch = CalibrationMismatch.Stalls };
        FanReading failed = kicked with { SilentStop = SilentStopPhase.RestartFailed, Pwm = 255 };

        Assert.Empty(Build(Snap(fans: new[] { kicked }, fanConfigs: new[] { Cfg("f1") })));
        Assert.Equal("standstill:f1", Assert.Single(Build(Snap(fans: new[] { stalled }, fanConfigs: new[] { Cfg("f1") }))).Key);
        OverviewHint restart = Assert.Single(Build(Snap(fans: new[] { failed }, fanConfigs: new[] { Cfg("f1") })));
        Assert.Equal(("restartFailed:f1", HintSeverity.Critical), (restart.Key, restart.Severity));
    }

    /// <summary>
    /// A kick did not start the fan: one hint for it, in place of the standstill - critical while the fan still stands,
    /// a notice once it turns (the daemon reports it until the config changes).
    /// </summary>
    [Fact]
    public void AFailedRestart_IsOneHint_CriticalWhileTheFanStands()
    {
        FanReading standing = Fan("f1", rpm: 0, pwm: 255, state: FanControlState.Curve) with { SilentStop = SilentStopPhase.RestartFailed };
        FanReading turning = standing with { Rpm = 1600 };

        OverviewHint hint = Assert.Single(Build(Snap(fans: new[] { standing }, fanConfigs: new[] { Cfg("f1") })));
        Assert.Equal(("restartFailed:f1", HintSeverity.Critical), (hint.Key, hint.Severity));
        Assert.Equal("f1 ist nach dem Anhalten nicht wieder angelaufen, deshalb hat LinFan ihn auf volle Drehzahl gesetzt, bis er "
            + "dreht. Bis du ihn neu kalibrierst, hält er bei 0 % nicht mehr an - nach einem Neustart des Computers versucht LinFan es "
            + "erneut. Lüfter und Kabel prüfen, dann neu kalibrieren.", hint.Text);
        Assert.Equal(HintAction.ShowFans, hint.Action);

        OverviewHint later = Assert.Single(Build(Snap(fans: new[] { turning }, fanConfigs: new[] { Cfg("f1") })));
        Assert.Equal(("restartFailed:f1", HintSeverity.Notice), (later.Key, later.Severity));
    }

    /// <summary>
    /// A failed restart stays reported whoever drives the fan: standing at a manual value or during a device action is no
    /// sign the fan is broken - only a notice then.
    /// </summary>
    [Fact]
    public void AFailedRestart_IsOnlyANotice_WhileSomethingElseSetsTheSpeed()
    {
        FanReading manual = Fan("f1", rpm: 0, pwm: 20, manual: true, state: FanControlState.Manual) with { SilentStop = SilentStopPhase.RestartFailed };
        FanReading other = Fan("f2", rpm: 0, pwm: 255, state: FanControlState.Curve) with { SilentStop = SilentStopPhase.RestartFailed };
        var calibratingF3 = new CalibrationStatus("f3", CalibrationPhase.Measuring, 0, 0, Running: true, Done: false, StartPwm: null, FailReason: null);

        Assert.Equal(HintSeverity.Notice,
            Build(Snap(fans: new[] { manual }, fanConfigs: new[] { Cfg("f1") })).Single(h => h.Key == "restartFailed:f1").Severity);
        Assert.Equal(HintSeverity.Notice,
            Build(Snap(fans: new[] { other }, fanConfigs: new[] { Cfg("f2") }, calibration: calibratingF3))
                .Single(h => h.Key == "restartFailed:f2").Severity);
    }

    [Fact]
    public void AFailedRestart_IsAFinding_InTheFansRowWithoutAButton()
    {
        FanReading standing = Fan("f1", rpm: 0, pwm: 255) with { SilentStop = SilentStopPhase.RestartFailed };

        OverviewHint finding = Assert.Single(OverviewHints.FanFindings(Snap(fans: new[] { standing }), standing, Cfg("f1")));

        Assert.Equal("restartFailed:f1", finding.Key);
        Assert.False(finding.HasAction);
    }

    // --- outdated calibrations ----------------------------------------------------------------------

    private static FanConfig Outdated(string id, int revision = 0) =>
        Cfg(id, calibration: Calibrated with { Revision = revision });

    private static IReadOnlyList<OverviewHint> BuildAt(MonitorSnapshot snapshot, int? current, int? dismissed = null) =>
        OverviewHints.Build(snapshot, ConnectionProblem.None, dismissedCalibrationRevision: dismissed,
            currentCalibrationRevision: current);

    [Fact]
    public void OutdatedCalibrations_AreOneInfoHint_ToTheFans_ThatCanBeHidden()
    {
        MonitorSnapshot snapshot = Snap(fans: new[] { Fan("f1"), Fan("f2") }, fanConfigs: new[] { Outdated("f1"), Outdated("f2") });

        OverviewHint hint = Assert.Single(BuildAt(snapshot, current: 1));

        Assert.Equal((OverviewHints.CalibrationOutdatedKey, HintSeverity.Info), (hint.Key, hint.Severity));
        Assert.Equal("Neu: Lüfter können bei 0\u00a0% ganz anhalten. Ob 2 deiner Lüfter das können, prüft eine neue Kalibrierung. "
            + "Bis dahin läuft alles wie bisher.", hint.Text);
        Assert.Equal((HintAction.RecalibrateOutdated, "Jetzt kalibrieren …"), (hint.Action, hint.ActionLabel));
        Assert.False(hint.NeedsDaemon); // it only opens the question
        Assert.Equal(["f1", "f2"], OverviewHints.OutdatedCalibrationFanIds(snapshot, 1)); // the fans the question names
        Assert.False(hint.HasSecondAction); // not the assistant: its finish replaces profiles and curves
        Assert.True(hint.CanDismiss);
        Assert.True(hint.HasExtraControls);
    }

    /// <summary>The service's revision decides: one that does not report it (older) gets no hint at all.</summary>
    [Fact]
    public void OutdatedCalibrations_NeedTheServicesRevision()
    {
        MonitorSnapshot snapshot = Snap(fans: new[] { Fan("f1") }, fanConfigs: new[] { Outdated("f1") });

        Assert.Empty(BuildAt(snapshot, current: null));
        Assert.Empty(BuildAt(snapshot, current: 0)); // an older service stamps revision 0 itself
    }

    [Fact]
    public void OutdatedCalibrations_CountOnlyFansANewCalibrationCouldReplace()
    {
        FanConfig pump = Outdated("pump") with { IsPump = true };
        FanConfig leftAlone = Outdated("auto") with { Hidden = true };
        FanReading[] fans = [Fan("f1"), Fan("ro", canControl: false), Fan("pump"), Fan("auto"), Fan("new")];
        FanConfig[] configs = [Outdated("f1"), Outdated("ro"), pump, leftAlone, Outdated("new", CalibrationService.CurrentRevision)];

        Assert.Equal(1, OverviewHints.OutdatedCalibrations(Snap(fans: fans, fanConfigs: configs), CalibrationService.CurrentRevision));
        Assert.Equal("Neu: Lüfter können bei 0\u00a0% ganz anhalten. Ob 1 deiner Lüfter das kann, prüft eine neue Kalibrierung. "
            + "Bis dahin läuft alles wie bisher.", BuildAt(Snap(fans: fans, fanConfigs: configs), current: 1).Single(h => h.Key == "calibrationOutdated").Text);
        Assert.Equal(0, OverviewHints.OutdatedCalibrations(Snap(fans: fans, fanConfigs: configs, dryRun: true), CalibrationService.CurrentRevision));
        Assert.Equal(0, OverviewHints.OutdatedCalibrations(Snap(fans: new[] { Fan("new") }, fanConfigs: new[] { configs[^1] }),
            CalibrationService.CurrentRevision));
    }

    /// <summary>Hidden for the revision the user saw; a later revision brings it back.</summary>
    [Fact]
    public void OutdatedCalibrations_StayHidden_UntilTheRevisionPassesTheHiddenOne()
    {
        MonitorSnapshot snapshot = Snap(fans: new[] { Fan("f1") }, fanConfigs: new[] { Outdated("f1", revision: 1) });

        Assert.Empty(BuildAt(snapshot, current: 1, dismissed: 1));
        Assert.Equal(OverviewHints.CalibrationOutdatedKey, Assert.Single(BuildAt(snapshot, current: 2, dismissed: 1)).Key);
        Assert.Single(BuildAt(snapshot, current: 2));
    }

    // --- while a calibration runs -----------------------------------------------------------------

    private static CalibrationStatus Calibration(bool running) => new("f1",
        running ? LinFan.Ipc.Messages.CalibrationPhase.Measuring : LinFan.Ipc.Messages.CalibrationPhase.Failed, 100, 800,
        Running: running, Done: false, StartPwm: null, FailReason: null);

    /// <summary>
    /// The hints to calibrate stay away while a calibration runs - by the service's status, by a fan it still hands back,
    /// or by this GUI's run between two fans - and come back by themselves once it failed or was cancelled. Identification
    /// and coupling leave them (short actions, they would only flicker).
    /// </summary>
    [Fact]
    public void TheHintsToCalibrate_WaitWhileACalibrationRuns()
    {
        FanReading[] fans = [Fan("f1"), Fan("f2")];
        FanConfig[] configs = [new FanConfig { FanId = "f1" }, Outdated("f2")];
        IReadOnlyList<string> Keys(MonitorSnapshot snapshot, bool calibrating = false) =>
            OverviewHints.Build(snapshot, ConnectionProblem.None, currentCalibrationRevision: 1, calibrating: calibrating)
                .Select(h => h.Key).ToList();
        string[] both = ["uncalibrated", OverviewHints.CalibrationOutdatedKey];

        Assert.Equal(both, Keys(Snap(fans: fans, fanConfigs: configs)));
        Assert.Empty(Keys(Snap(fans: fans, fanConfigs: configs, calibration: Calibration(running: true))));
        Assert.Empty(Keys(Snap(fans: [Fan("f1", state: FanControlState.Calibrating), Fan("f2")], fanConfigs: configs)));
        Assert.Empty(Keys(Snap(fans: fans, fanConfigs: configs), calibrating: true));

        Assert.Equal(both, Keys(Snap(fans: fans, fanConfigs: configs, calibration: Calibration(running: false))));
        Assert.Equal(both, Keys(Snap(fans: [Fan("f1", state: FanControlState.Identifying), Fan("f2")], fanConfigs: configs)));
        Assert.Equal(both, Keys(Snap(fans: [Fan("f1", state: FanControlState.Coupling), Fan("f2")], fanConfigs: configs)));
    }

    // --- a source of a multi-sensor curve without a value, a fan output that is gone ---------------------------------

    private static readonly CurveConfig Mixed = Quiet with { Id = "c2", Name = "Mixed", SourceSensorIds = new[] { "t1", "t2", "t3" } };

    [Fact]
    public void ASourceOfSeveralWithoutAValue_IsNamedWithTheCount()
    {
        OverviewHint hint = Assert.Single(Build(Snap(
            new[] { Temp("t1", 45), Temp("t2", double.NaN) }, // t3 is not reported at all
            new[] { Fan("f1") }, fanConfigs: new[] { Cfg("f1", "c2") }, curves: new[] { Mixed })));

        Assert.Equal(("curvePartial:c2", HintSeverity.Notice, HintAction.OpenCurve), (hint.Key, hint.Severity, hint.Action));
        Assert.StartsWith("Kurve „Mixed“: 2 ihrer 3 Sensoren liefern keinen Messwert („t2“, „t3“)", hint.Text); // t3: its id
    }

    [Fact]
    public void OneSourceOfSeveralWithoutAValue_SaysOneOf()
    {
        OverviewHint hint = Assert.Single(Build(Snap(
            new[] { Temp("t1", 45), Temp("t2", double.NaN), Temp("t3", 50) },
            new[] { Fan("f1") }, fanConfigs: new[] { Cfg("f1", "c2") }, curves: new[] { Mixed })));

        Assert.StartsWith("Kurve „Mixed“: Sensor „t2“ liefert keinen Messwert", hint.Text);
    }

    [Fact]
    public void AFanTheLossHandedToTheFirmware_IsStillAPartialLoss_NotNoReadableSensor()
    {
        IReadOnlyList<OverviewHint> hints = Build(Snap(
            new[] { Temp("t1", 45), Temp("t2", double.NaN), Temp("t3", 50) },
            new[] { Fan("f1", state: FanControlState.HardwareAuto, curveId: "c2") },
            fanConfigs: new[] { Cfg("f1", "c2") }, curves: new[] { Mixed }));

        Assert.Equal(new[] { "curvePartial:c2" }, hints.Select(h => h.Key));
    }

    [Fact]
    public void EverySourceWithoutAValue_IsNotAPartialLoss()
    {
        IReadOnlyList<OverviewHint> hints = Build(Snap(
            new[] { Temp("t1", double.NaN), Temp("t2", double.NaN), Temp("t3", double.NaN) },
            new[] { Fan("f1", state: FanControlState.CurveHolding, curveId: "c2") },
            fanConfigs: new[] { Cfg("f1", "c2") }, curves: new[] { Mixed }));

        Assert.Equal(new[] { "curveHolding:c2" }, hints.Select(h => h.Key));
    }

    [Fact]
    public void APumpThatIsGone_AndAlreadyLatched_HasOnlyTheLatchedNotice()
    {
        FanReading gone = Fan("p1", rpm: null) with { Gone = true };
        MonitorSnapshot snapshot = Snap(new[] { Temp("t1", 45) }, new[] { gone }, fanConfigs: new[] { Cfg("p1", "c1") with { IsPump = true } })
            with
        { LatchedPumps = ["p1"] };

        List<string> keys = Build(snapshot).Select(h => h.Key).ToList();
        Assert.Contains("pumpLatched:p1", keys);
        Assert.DoesNotContain("gone:p1", keys);
    }

    [Fact]
    public void AFanOutputThatIsGone_GetsAHint_UnlessItsFailureSaysItAlready()
    {
        FanReading gone = Fan("f1", rpm: null) with { Gone = true };

        OverviewHint hint = Assert.Single(Build(Snap(new[] { Temp("t1", 45) }, new[] { gone },
            fanConfigs: new[] { Cfg("f1") })));
        Assert.Equal(("gone:f1", HintSeverity.Notice), (hint.Key, hint.Severity));
        Assert.StartsWith("„f1“ wird gerade nicht erkannt", hint.Text);

        Assert.DoesNotContain(Build(Snap(new[] { Temp("t1", 45) }, new[] { gone with { ControlState = FanControlState.Failed } },
            fanConfigs: new[] { Cfg("f1") })), h => h.Key == "gone:f1");
        Assert.Empty(Build(Snap(new[] { Temp("t1", 45) }, new[] { gone },
            fanConfigs: new[] { Cfg("f1", hidden: true) })));
    }

    [Fact]
    public void ThePartialLoss_IsTheServicesFinding_WhereItReportsOne()
    {
        MonitorSnapshot AllReading(CurveInput? reported) => Snap(
            new[] { Temp("t1", 45), Temp("t2", 50), Temp("t3", 50) }, new[] { Fan("f1") },
            fanConfigs: new[] { Cfg("f1", "c2") }, curves: new[] { Mixed })
            with
        { CurveInputs = reported is null ? new Dictionary<string, CurveInput>() : new Dictionary<string, CurveInput> { ["c2"] = reported } };

        OverviewHint hint = Assert.Single(Build(AllReading(new CurveInput(60, ["t2"]))));

        Assert.StartsWith("Kurve „Mixed“: Sensor „t2“ liefert keinen Messwert", hint.Text);
        Assert.Empty(Build(AllReading(new CurveInput(50, []))));
        Assert.Empty(Build(AllReading(null))); // not evaluated: from the readings
    }

    [Theory]
    [InlineData(FanOutputMode.Dc,
        "f1 läuft jetzt im DC-Modus, wurde aber im PWM-Modus kalibriert - wurde die BIOS-Einstellung geändert? Neu kalibrieren empfohlen.")]
    [InlineData(FanOutputMode.Pwm,
        "f1 läuft jetzt im PWM-Modus, wurde aber im DC-Modus kalibriert - wurde die BIOS-Einstellung geändert? Neu kalibrieren empfohlen.")]
    public void AnotherOutputMode_IsANotice_ThatOffersToRecalibrate(FanOutputMode now, string text)
    {
        FanReading fan = Mismatched("f1", CalibrationMismatch.OutputMode) with { OutputMode = now };

        OverviewHint hint = Assert.Single(Build(Snap(fans: new[] { fan }, fanConfigs: new[] { Cfg("f1") })));

        Assert.Equal(("calibration:f1", HintSeverity.Notice, HintAction.Calibrate), (hint.Key, hint.Severity, hint.Action));
        Assert.Equal(text, hint.Text);
        Assert.Equal("Neu kalibrieren", hint.ActionLabel);
        Assert.Equal(text, OverviewHints.CalibrationNotice(fan, [])); // the fan row's warning says the same
    }
}
