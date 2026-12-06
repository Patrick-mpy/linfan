// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LinFan.App.Controllers;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.App.Views;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;

namespace LinFan.App.UiTests;

/// <summary>
/// A fan row of the overview in the real window: what its manual controls say while a calibration measures the fan, and
/// what its „Gesteuert von" chip reads while the silent stop stands the fan still or starts it again.
/// </summary>
public class OverviewFanRowUiTests
{
    private const string FanId = "hwmon0/pwm1";

    private static (MainController Ctrl, FakeLiveMonitor Monitor, MainWindow Window) Show(MonitorSnapshot snapshot)
    {
        var monitor = new FakeLiveMonitor(snapshot);
        var ctrl = UiTestHelpers.NewController(monitor, pollInterval: TimeSpan.FromMilliseconds(10));
        var window = new MainWindow(ctrl) { Height = 1200 };
        window.Show();
        return (ctrl, monitor, window);
    }

    /// <summary>The sample, with the daemon reporting <paramref name="fan"/> for its fan.</summary>
    private static MonitorSnapshot With(FanReading fan) => UiTestHelpers.SampleSnapshot() with { Fans = [fan] };

    private static FanReading OnTheCurve(double rpm = 1200, byte pwm = 120) =>
        new(FanId, "CPU Fan", rpm, pwm, CanControl: true, ControlState: FanControlState.Curve, ControlCurveId: "c1");

    private static T InRow<T>(MainWindow window, FanRow row) where T : Control =>
        window.Find<T>().Single(c => c.DataContext == row && c.IsEffectivelyVisible);

    /// <summary>
    /// While a calibration measures the fan the overview's manual slider holds still - its value would do nothing until the
    /// run ends - and its tooltip says why on the disabled control. The switch stays free to let go while manual is on,
    /// and once the daemon has ended the manual value it is locked with the same reason.
    /// </summary>
    [AvaloniaFact]
    public void TheManualSlider_IsLockedWithItsReason_WhileACalibrationMeasuresTheFan()
    {
        FanReading manual = OnTheCurve() with { ManualOverride = true, ControlState = FanControlState.Manual, ControlCurveId = null };
        var (ctrl, monitor, window) = Show(With(manual));
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Fans.Count == 1 && ctrl.Fans[0].IsManual);
            FanRow fan = ctrl.Fans.Single();
            fan.ToggleExpandedCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Slider slider = InRow<Slider>(window, fan);
            ToggleSwitch toggle = InRow<ToggleSwitch>(window, fan);
            Assert.True(slider.IsEffectivelyEnabled);
            Assert.Equal(Localizer.Instance["MainWindow.ManualPowerTooltip"], ToolTip.GetTip(slider));

            // The run starts and the manual value is still reported - as from a service up to 0.5.0, which kept it through
            // a calibration (today's ends it when the run starts, the next step).
            var calibrating = new CalibrationStatus(FanId, CalibrationPhase.Measuring, 128, 900, Running: true, Done: false,
                StartPwm: null, FailReason: null);
            monitor.Current = With(manual) with { Calibration = calibrating };
            UiTestHelpers.PumpUntil(() => fan.IsCalibrating);

            string busy = Localizer.Instance["MainWindow.ManualBusyTooltip"];
            Assert.False(slider.IsEffectivelyEnabled);
            Assert.Equal(busy, ToolTip.GetTip(slider));
            Assert.True(ToolTip.GetShowOnDisabled(slider));
            Assert.True(toggle.IsEffectivelyEnabled); // letting go stays possible
            Assert.Equal(busy, ToolTip.GetTip(toggle));

            // The daemon has ended the manual value and drives the fan for the run.
            monitor.Current = With(OnTheCurve(pwm: 128) with { ControlState = FanControlState.Calibrating, ControlCurveId = null })
                with
            { Calibration = calibrating };
            UiTestHelpers.PumpUntil(() => !fan.IsManual);

            Assert.False(slider.IsEffectivelyEnabled);
            Assert.Equal(busy, ToolTip.GetTip(slider));
            Assert.False(toggle.IsEffectivelyEnabled);
            Assert.Equal(busy, ToolTip.GetTip(toggle));
            Assert.True(ToolTip.GetShowOnDisabled(toggle));
        }
        finally { ctrl.Dispose(); }
    }

    /// <summary>
    /// A pump's manual slider on the overview stops at its floor, like the one in the settings: dragged to 0 it shows 30 %
    /// and sends pwm 77 - the daemon never writes a pump lower, so a lower slider would show a value it does not get. A fan
    /// that is no pump still goes down to 0.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheManualSlider_OfAPump_StopsAtItsFloor(bool isPump)
    {
        MonitorSnapshot sample = With(OnTheCurve() with
        {
            ManualOverride = true,
            ControlState = FanControlState.Manual,
            ControlCurveId = null,
        });
        Assert.Contains(sample.Config.Fans, f => f.FanId == FanId);
        MonitorSnapshot snapshot = sample with
        {
            Config = sample.Config with
            {
                Fans = sample.Config.Fans.Select(f => f.FanId == FanId ? f with { IsPump = isPump, MinPwm = 77 } : f).ToArray(),
            },
        };
        var (ctrl, monitor, window) = Show(snapshot);
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Fans.Count == 1 && ctrl.Fans[0].IsManual && ctrl.Fans[0].IsPump == isPump);
            FanRow fan = ctrl.Fans.Single();
            fan.ManualThrottle = TimeSpan.Zero;
            fan.ToggleExpandedCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Slider slider = InRow<Slider>(window, fan);

            slider.Value = 0;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(isPump ? PumpProtection.MinPwm : 0, PwmScale.ToPwm(fan.SliderPercent));
            Assert.Equal(isPump ? 30 : 0, (int)Math.Round(slider.Value));
            byte sent = isPump ? PumpProtection.MinPwm : (byte)0;
            UiTestHelpers.PumpUntil(() => monitor.ManualCalls.Count > 0 && monitor.ManualCalls[^1] == (FanId, sent));
        }
        finally { ctrl.Dispose(); }
    }

    /// <summary>
    /// The silent stop on the overview's row: a fan its curve stands still reads „Quiet (steht)"; a fan the curve's kick
    /// starts again, or one at full speed after a failed restart, keeps the curve's own chip - the daemon still reports its
    /// curve there. Only the failed restart is a hint, and a fan being started is no standstill.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(FanControlState.Stopped, null, "Quiet (steht)", null)]
    [InlineData(FanControlState.Curve, SilentStopPhase.Starting, "Quiet", null)]
    [InlineData(FanControlState.Curve, SilentStopPhase.RestartFailed, "Quiet", "restartFailed:" + FanId)]
    public void TheRowsChip_DuringASilentStop_ReadsWhatTheCurveDoes(
        FanControlState state, SilentStopPhase? phase, string chip, string? hint)
    {
        FanReading reading = OnTheCurve(rpm: 0, pwm: state == FanControlState.Stopped ? (byte)0 : (byte)255)
            with
        { ControlState = state, SilentStop = phase };
        var (ctrl, _, window) = Show(With(reading));
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Fans.Count == 1 && ctrl.Fans[0].ControlLabel == chip);
            FanRow fan = ctrl.Fans.Single();
            Dispatcher.UIThread.RunJobs();

            Button chipButton = window.Find<Button>().Single(b => b.DataContext == fan && b.Classes.Contains("controlChip"));
            Assert.True(chipButton.IsEffectivelyVisible); // a chip that opens the curve, not the plain text
            Assert.Equal(chip, UiTestHelpers.ButtonLabel(chipButton));
            Assert.DoesNotContain(ctrl.Hints, h => h.Key == $"standstill:{FanId}");
            if (hint is null)
                Assert.DoesNotContain(ctrl.Hints, h => h.Key.StartsWith("restartFailed:", StringComparison.Ordinal));
            else
                Assert.Contains(ctrl.Hints, h => h.Key == hint);
        }
        finally { ctrl.Dispose(); }
    }
}
