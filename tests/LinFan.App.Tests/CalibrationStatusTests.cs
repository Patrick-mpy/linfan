// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Ipc.Messages;
using Xunit;

namespace LinFan.App.Tests;

/// <summary>
/// Anzeige-abgeleitete Felder von <see cref="CalibrationStatus"/> für die geteilte Kalibrier-Karte
/// (Kopfzeile / Detailzeile / Fortschritt / Sichtbarkeit des Balkens).
/// </summary>
public sealed class CalibrationStatusTests
{
    private static CalibrationStatus Running(int pwm = 128, string? name = "CPU Fan") =>
        new("hwmon7/pwm1", CalibrationPhase.Measuring, pwm, 1500, Running: true, Done: false, StartPwm: null, FailReason: null, FanName: name);

    [Fact]
    public void DisplayName_PrefersFanName_FallsBackToId()
    {
        Assert.Equal("CPU Fan", Running(name: "CPU Fan").DisplayName);
        Assert.Equal("hwmon7/pwm1", Running(name: null).DisplayName);
    }

    /// <summary>
    /// The name comes from the <b>live fan list</b> (where the daemon has already resolved it: own name,
    /// else hardware label) - not from the config. A fan that was never saved carries no name there, so the
    /// message used to show the raw hardware id ("Calibrating /lpc/…/control/5").
    /// </summary>
    [Fact]
    public void Convert_TakesFanName_FromLiveFanList_NotFromConfig()
    {
        var snapshot = new IpcSnapshot(
            DaemonStatus.Active, DryRun: false, 40.0,
            Array.Empty<IpcSensor>(),
            new[] { new IpcFan("/lpc/nct6797d/0/control/5", "Nuvoton NCT6797D Fan #6", 1123, 0, "Manual", true) },
            Config: new IpcConfig(
                Array.Empty<IpcCurve>(),
                // Config entry without an own name - exactly the case after calibration or coupling.
                new[] { new IpcFanAssignment("/lpc/nct6797d/0/control/5", "", 0, 255, null) },
                Array.Empty<IpcSensorName>(),
                Array.Empty<IpcProfile>(),
                ActiveProfileId: null),
            Calibration: new IpcCalibration("/lpc/nct6797d/0/control/5", CalibrationPhase.Measuring,
                                            0, 1123, Running: true, Done: false, StartPwm: null, FailReason: null));

        MonitorSnapshot converted = IpcLiveMonitor.Convert(snapshot);

        Assert.Equal("Nuvoton NCT6797D Fan #6", converted.Calibration!.DisplayName);
    }

    [Fact]
    public void Running_Headline_NamesFan_DetailHasPhasePwmRpm_ProgressShown()
    {
        CalibrationStatus s = Running(pwm: 128);

        Assert.Equal("Kalibriere CPU Fan", s.Headline);
        Assert.Contains("Messe bei 50 % Leistung", s.Detail);
        Assert.Contains("pwm 128", s.Detail);
        Assert.Contains("1500", s.Detail);
        Assert.InRange(s.Progress, 49, 51); // 128/255 ≈ 50 %
        Assert.True(s.ShowProgress);
    }

    /// <summary>
    /// While the run searches the start point, its PWM and speed are the ramp step it left behind - the fan meanwhile runs
    /// out and starts again, so the live speed differs (seen live: "pwm 96 · 429 RPM" next to 381 RPM falling). The line
    /// names the search instead; the progress stays on the step.
    /// </summary>
    [Fact]
    public void SearchingTheStart_DetailNamesTheSearch_NotTheStepItLeft_ProgressStays()
    {
        CalibrationStatus s = Running(pwm: 96) with { SearchingStart = true };

        Assert.Equal("Suche den Anlaufpunkt …", s.Detail);
        Assert.DoesNotContain("pwm", s.Detail);
        Assert.InRange(s.Progress, 37, 38); // 96/255
    }

    /// <summary>A pump's ramp walks down from full speed: the config's pump mark lets its bar run forward too.</summary>
    [Fact]
    public void Convert_MarksAPumpsCalibration_SoItsProgressRunsForward()
    {
        static IpcSnapshot With(bool? pump) => new(
            DaemonStatus.Active, DryRun: false, 40.0, Array.Empty<IpcSensor>(), Array.Empty<IpcFan>(),
            Config: new IpcConfig(
                Array.Empty<IpcCurve>(),
                new[] { new IpcFanAssignment("hwmon7/pwm2", "", 0, 255, null, IsPump: pump) },
                Array.Empty<IpcSensorName>(),
                Array.Empty<IpcProfile>(),
                ActiveProfileId: null),
            Calibration: new IpcCalibration("hwmon7/pwm2", CalibrationPhase.Measuring, 255, 3000, Running: true, Done: false,
                StartPwm: null, FailReason: null));

        CalibrationStatus pump = IpcLiveMonitor.Convert(With(true)).Calibration!;
        Assert.True(pump.Pump);
        Assert.Equal(0, pump.Progress); // full speed is where a pump's ramp starts
        Assert.False(IpcLiveMonitor.Convert(With(false)).Calibration!.Pump);
        Assert.False(IpcLiveMonitor.Convert(With(null)).Calibration!.Pump);
        Assert.Equal(100, IpcLiveMonitor.Convert(With(null)).Calibration!.Progress);
    }

    [Fact]
    public void Convert_TakesTheStartSearch_AnOlderDaemonsNullAsNone()
    {
        static IpcSnapshot With(bool? searching) => new(
            DaemonStatus.Active, DryRun: false, 40.0, Array.Empty<IpcSensor>(), Array.Empty<IpcFan>(),
            Calibration: new IpcCalibration("hwmon7/pwm1", CalibrationPhase.Measuring, 96, 429, Running: true, Done: false,
                StartPwm: null, FailReason: null, SearchingStart: searching));

        Assert.True(IpcLiveMonitor.Convert(With(true)).Calibration!.SearchingStart);
        Assert.False(IpcLiveMonitor.Convert(With(false)).Calibration!.SearchingStart);
        Assert.False(IpcLiveMonitor.Convert(With(null)).Calibration!.SearchingStart);
    }

    [Fact]
    public void Done_Headline_ShowsStartPercent_NoDetail_NoProgressBar()
    {
        var s = new CalibrationStatus("hwmon7/pwm1", CalibrationPhase.Done, 0, 0,
            Running: false, Done: true, StartPwm: 96, FailReason: null, FanName: "CPU Fan");

        Assert.Equal("Kalibrierung fertig. Der Lüfter läuft ab 38\u00a0% an.", s.Headline); // 96/255 ≈ 38 %, no raw PWM value
        Assert.Equal("", s.Detail);     // Detail nur während des Laufs
        Assert.False(s.ShowProgress);   // Balken nur während des Laufs
    }

    [Fact]
    public void Done_Headline_OfAPump_SaysPump()
    {
        var s = new CalibrationStatus("hwmon7/pwm2", CalibrationPhase.Done, 0, 0,
            Running: false, Done: true, StartPwm: 96, FailReason: null, FanName: "Pump", Pump: true);

        Assert.Equal("Kalibrierung fertig. Die Pumpe dreht ab 38\u00a0%.", s.Headline); // no break before the %
    }

    [Fact]
    public void Done_Irregular_NamesTheStart_AndAsksToCheckTheSensor()
    {
        var s = new CalibrationStatus("hwmon7/pwm1", CalibrationPhase.Done, 0, 0,
            Running: false, Done: true, StartPwm: 64, FailReason: null, FanName: "Front", Irregular: true);

        Assert.Equal("Kalibrierung fertig. Der Lüfter läuft ab 25\u00a0% an, seine Drehzahl fiel aber trotz steigender PWM - "
            + "Sensor und Anschluss prüfen.", s.Headline);
    }

    [Fact]
    public void Failed_NeverTurned_AsksWhetherTheFanIsConnected()
    {
        var s = new CalibrationStatus("hwmon7/pwm1", CalibrationPhase.Failed, 0, 0,
            Running: false, Done: false, StartPwm: null, FailReason: CalibrationFailReason.NeverTurned);

        Assert.Contains("ist er angeschlossen", s.Headline);
        Assert.Contains("Nichts gespeichert", s.Headline);
    }

    /// <summary>A cancel says so once - not „Kalibrierung abgebrochen: Abgebrochen".</summary>
    [Fact]
    public void Canceled_SaysItOnce()
    {
        var s = new CalibrationStatus("hwmon7/pwm1", CalibrationPhase.Failed, 0, 0,
            Running: false, Done: false, StartPwm: null, FailReason: CalibrationFailReason.Canceled);

        Assert.Equal("Kalibrierung abgebrochen.", s.Headline);
    }

    [Fact]
    public void Failed_NoSpeedResponse_SaysNothingWasSaved()
    {
        var s = new CalibrationStatus("hwmon7/pwm1", CalibrationPhase.Failed, 0, 0,
            Running: false, Done: false, StartPwm: null, FailReason: CalibrationFailReason.NoSpeedResponse);

        Assert.Contains("folgt dem Lüfter aber nicht", s.Headline);
        Assert.Contains("Nichts gespeichert", s.Headline);
    }

    [Fact]
    public void Done_WithoutAStartPoint_SaysSo_InsteadOfFullSpeedAsTheStart()
    {
        var s = new CalibrationStatus("hwmon7/pwm1", CalibrationPhase.Done, 0, 0,
            Running: false, Done: true, StartPwm: FanCalibration.NoSafeStart, FailReason: null, FanName: "CPU Fan");

        Assert.Equal("Kalibrierung fertig. Einen sicheren Anlaufpunkt hat LinFan nicht gefunden.", s.Headline);
    }

    [Fact]
    public void Error_Headline_ShowsError_NoProgressBar()
    {
        var s = new CalibrationStatus("hwmon7/pwm1", CalibrationPhase.Failed, 0, 0,
            Running: false, Done: false, StartPwm: null, FailReason: CalibrationFailReason.OverTemperature,
            OverTempC: 95, OverLimitC: 90, FanName: "CPU Fan");

        Assert.Contains("Übertemperatur", s.Headline);
        Assert.False(s.ShowProgress);
    }
}
