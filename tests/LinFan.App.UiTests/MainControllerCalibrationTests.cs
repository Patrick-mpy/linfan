// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using LinFan.App.Controllers;
using LinFan.App.Controls;
using LinFan.App.Services;
using LinFan.App.Tests;
using LinFan.App.Views;
using LinFan.Ipc.Messages;
using Xunit;

namespace LinFan.App.UiTests;

/// <summary>
/// Die geteilte Kalibrier-Anzeige im Hauptfenster: der Dashboard-Lüfter spiegelt den laufenden Status
/// (Button-Sperre + Lauf-Indikator), und das Banner zeigt die <see cref="CalibrationCard"/> mit Kopfzeile
/// + Fortschritt. Läuft über den echten Poll-Loop + Dispatcher.
/// </summary>
public class MainControllerCalibrationTests
{
    // FanName setzt im Echtbetrieb der IpcLiveMonitor aus der Config; der Fake umgeht ihn → hier mitgeben.
    private static CalibrationStatus Running(string fanId, string? fanName = "CPU Fan") =>
        new(fanId, CalibrationPhase.Measuring, 128, 1500, Running: true, Done: false, StartPwm: null, FailReason: null, FanName: fanName);

    [AvaloniaFact]
    public void RunningCalibration_SetsMatchingFanRow_IsCalibrating()
    {
        var fake = new FakeLiveMonitor(UiTestHelpers.SampleSnapshot());
        var ctrl = UiTestHelpers.NewController(fake, pollInterval: TimeSpan.FromMilliseconds(10));
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Fans.Count > 0);
            FanRow fan = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1");
            Assert.False(fan.IsCalibrating);
            Assert.True(fan.CanCalibrate);

            fake.Current = UiTestHelpers.SampleSnapshot() with { Calibration = Running("hwmon0/pwm1") };
            UiTestHelpers.PumpUntil(() => fan.IsCalibrating);
            Assert.False(fan.CanCalibrate); // Button gesperrt, solange der Lauf läuft

            fake.Current = UiTestHelpers.SampleSnapshot(); // kein Lauf mehr → wieder frei
            UiTestHelpers.PumpUntil(() => !fan.IsCalibrating);
            Assert.True(fan.CanCalibrate);
        }
        finally { ctrl.Dispose(); }
    }

    /// <summary>
    /// A fan without a speed sensor to measure with: calibrate is locked, with the reason, in the overview and in
    /// Settings › Fans (coupling stays) - and free again once the daemon reads the fan from a detected sensor.
    /// </summary>
    [AvaloniaFact]
    public void NoSpeedSensor_LocksCalibrate_InTheOverviewAndTheSettings()
    {
        const string NoTach = "Gesperrt, weil dieser Lüfter keinen eigenen erkannten Drehzahl-Sensor zum Messen hat. Kopple zuerst einen Tacho.";
        MonitorSnapshot sample = UiTestHelpers.SampleSnapshot() with { DaemonVersion = "0.5.0+abc1234" };
        MonitorSnapshot ReadFrom(string? tachometer) =>
            sample with { Fans = sample.Fans.Select(f => f with { Tachometer = tachometer }).ToArray() };
        var fake = new FakeLiveMonitor(ReadFrom(null));
        var ctrl = UiTestHelpers.NewController(fake, pollInterval: TimeSpan.FromMilliseconds(10));
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Fans.Count > 0 && ctrl.Editor.IsReady);
            FanRow overview = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1");
            FanAssignRow settings = ctrl.Editor.Fans.Single(f => f.FanId == "hwmon0/pwm1");
            UiTestHelpers.PumpUntil(() => !overview.CanCalibrate && !settings.CanCalibrate);
            Assert.Equal(NoTach, overview.CalibrateTooltip);
            Assert.Equal(NoTach, settings.CalibrateTooltip);
            Assert.True(settings.CanCoupleSensor);

            fake.Current = ReadFrom("hwmon0/fan1");
            UiTestHelpers.PumpUntil(() => overview.CanCalibrate && settings.CanCalibrate);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void Banner_ShowsCalibrationCard_WithFriendlyHeadline()
    {
        var fake = new FakeLiveMonitor(UiTestHelpers.SampleSnapshot() with { Calibration = Running("hwmon0/pwm1") });
        var ctrl = UiTestHelpers.NewController(fake, pollInterval: TimeSpan.FromMilliseconds(10));
        var window = new MainWindow(ctrl);
        window.Show();
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Calibration is { Running: true });

            CalibrationCard card = window.Find<CalibrationCard>().Single();
            Assert.True(card.IsEffectivelyVisible);
            Assert.Equal("Kalibriere CPU Fan", card.Headline); // Anzeigename aus der Config, nicht die Hardware-Id
            Assert.True(card.ShowProgress);
            Assert.InRange(card.Progress, 49, 51); // 128/255 ≈ 50 %
        }
        finally { ctrl.Dispose(); }
    }
    /// <summary>
    /// A success's toast hides itself after a few seconds by sending <c>cancelCalibration</c>, which clears the
    /// daemon's status. A calibration started before then must not be ended by it: until the next snapshot reports the
    /// new run, the controller still holds the old success (seen live: a restart 1.4 s before the hide was cancelled).
    /// </summary>
    [AvaloniaFact]
    public void ACalibrationStartedBeforeTheSuccessHides_IsNotCancelledByTheHide()
    {
        var done = new CalibrationStatus("hwmon0/pwm1", CalibrationPhase.Done, 0, 0, Running: false, Done: true,
            StartPwm: 96, FailReason: null);
        var fake = new FakeLiveMonitor(UiTestHelpers.SampleSnapshot() with { Calibration = done });
        var clock = new ManualClock();
        var ctrl = UiTestHelpers.NewController(fake, fake, pollInterval: TimeSpan.FromMilliseconds(10), clock: clock);
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Calibration is { Done: true } && ctrl.Fans.Count > 0);
            FanRow fan = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm1");
            Assert.True(fan.CanCalibrate);

            fan.CalibrateCommand.Execute(null);
            clock.Advance(TimeSpan.FromSeconds(10));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.Equal(new[] { "hwmon0/pwm1" }, fake.CalibrateCalls);
            Assert.Equal(0, fake.CancelCalls);
        }
        finally { ctrl.Dispose(); }
    }

    /// <summary>Without a new start the success still hides itself - through the daemon, which clears its status.</summary>
    [AvaloniaFact]
    public void ASuccess_HidesItself_ByClearingTheDaemonsStatus()
    {
        var done = new CalibrationStatus("hwmon0/pwm1", CalibrationPhase.Done, 0, 0, Running: false, Done: true,
            StartPwm: 96, FailReason: null);
        var fake = new FakeLiveMonitor(UiTestHelpers.SampleSnapshot() with { Calibration = done });
        var clock = new ManualClock();
        var ctrl = UiTestHelpers.NewController(fake, fake, pollInterval: TimeSpan.FromMilliseconds(10), clock: clock);
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Calibration is { Done: true });
            clock.Advance(TimeSpan.FromSeconds(10));
            UiTestHelpers.PumpUntil(() => fake.CancelCalls == 1);
        }
        finally { ctrl.Dispose(); }
    }
}
