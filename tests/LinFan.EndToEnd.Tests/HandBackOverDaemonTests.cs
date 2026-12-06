// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Headless.XUnit;
using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.App.Views;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Daemon.Tests;
using LinFan.Ipc.Messages;

namespace LinFan.EndToEnd.Tests;

/// <summary>
/// What the settings take over for a while - a fan test by hand, a calibration of the ticked fans - goes back to the
/// fan's curve in the real daemon once the user leaves it: collapsing the row, another section, the tray, closing.
/// A second connection watches the daemon throughout, so it never drops manual control on its own (no client watching)
/// and the GUI's paused connection is not the only witness.
/// </summary>
public class HandBackOverDaemonTests
{
    private const string Temp = "hwmon0/temp1";
    private const string Tach = "hwmon0/fan1";
    private const string Fan = "hwmon0/pwm1";
    private const string CurveId = "quiet";

    // The settings' fan section builds heavy parts on the UI thread the GUI's connection reads on (its first layout, the
    // advanced panel, the range turning into one thumb): at the default 50 ms tick such a pause cost the connection.
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(250);

    private static FakeHardware OneFan()
    {
        var hw = new FakeHardware();
        hw.AddTempSensor(Temp, 47);
        hw.AddFanSensor(Tach, 1234);
        hw.AddFan(Fan, tachId: Tach);
        return hw;
    }

    /// <summary>The fan on a flat 30 % curve, no smoothing: what it runs at under its curve is one steady value.</summary>
    private static AppConfig OnACurve()
    {
        var curve = new CurveConfig
        {
            Id = CurveId,
            Name = "Quiet",
            SourceSensorIds = [Temp],
            SmoothingSeconds = 0,
            Points = [new CurvePoint(20, 30), new CurvePoint(90, 30)],
        };
        return AppConfig.Empty with
        {
            OnboardingCompleted = true,
            Sensors = [new SensorConfig { SensorId = Temp, Name = "CPU" }],
            Fans = [new FanConfig { FanId = Fan, Name = "CPU fan", AssignedCurveId = CurveId }],
            Curves = [curve],
            Profiles = [new Profile { Id = "p", Name = "Standard", Curves = [curve], Assignments = [new ProfileAssignment(Fan, CurveId)] }],
            ActiveProfileId = "p",
        };
    }

    private static bool OnItsCurve(IpcFan? fan, int curvePwm) =>
        fan is { ManualOverride: false, ControlState: nameof(FanControlState.Curve) } && fan.Pwm == curvePwm;

    /// <summary>
    /// Waits for the GUI's settings row and the daemon driving the fan on its curve; returns the row and the curve's PWM.
    /// </summary>
    private static (FanAssignRow Row, int CurvePwm) SettingsRowOnItsCurve(GuiOverDaemon stack, DaemonObserver daemon)
    {
        stack.PumpUntil(() => stack.Controller.Connected && stack.Controller.Editor.Fans.Any(f => f.FanId == Fan)
                              && daemon.Fan(Fan) is { ControlState: nameof(FanControlState.Curve) },
            "the fan in the settings, on its curve");
        int curvePwm = daemon.Fan(Fan)!.Pwm;
        stack.Controller.OpenSettingsCommand.Execute(null);
        stack.Controller.Settings.OpenSection(SettingsSection.Fans);
        return (stack.Controller.Editor.Fans.Single(f => f.FanId == Fan), curvePwm);
    }

    public enum Leave { Collapse, OtherSection, Tray }

    /// <summary>
    /// „Manuell steuern" in Settings › Fans › Advanced is a test for as long as it can be seen: collapsing the row, opening
    /// another section or hiding the window to the tray sends the fan back - the daemon ends its manual override and
    /// drives the curve's value again, on the fan itself.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(Leave.Collapse)]
    [InlineData(Leave.OtherSection)]
    [InlineData(Leave.Tray)]
    public async Task AFanTestByHand_EndsInTheDaemon_WhenTheUserLeavesIt(Leave leave)
    {
        FakeHardware hw = OneFan();
        await using GuiOverDaemon stack = await GuiOverDaemon.StartAsync(hw, OnACurve(), Tick);
        DaemonObserver daemon = await stack.ObserveAsync();
        MainWindow window = stack.ShowWindow();
        (FanAssignRow row, int curvePwm) = SettingsRowOnItsCurve(stack, daemon);

        row.ShowAdvanced = true;
        row.Manual.IsActive = true;
        row.Manual.Percent = 80;
        byte manual = PwmScale.ToPwm(80);
        stack.PumpUntil(() => daemon.Fan(Fan) is { ManualOverride: true } f && f.Pwm == manual,
            $"pwm {manual} on the fan, manual");

        switch (leave)
        {
            case Leave.Collapse:
                row.ShowAdvanced = false;
                break;
            case Leave.OtherSection:
                stack.Controller.Settings.OpenSection(SettingsSection.Appearance);
                break;
            case Leave.Tray:
                window.Hide(); // MainWindow tells the controller (SetWindowHidden), as the tray icon's hide does
                break;
        }

        Assert.False(row.Manual.IsActive);
        stack.PumpUntil(() => OnItsCurve(daemon.Fan(Fan), curvePwm), $"the fan back on its curve (pwm {curvePwm})");

        await stack.StopDaemonAsync();
        Assert.Contains((Fan, manual), hw.Writes);
        Assert.Equal(curvePwm, hw.Writes.Last(w => w.Fan == Fan).Pwm); // the last value the fan was given: the curve's
    }

    public enum Cancel { Tray, ControllerDisposed }

    /// <summary>
    /// „Kalibrieren" of the ticked fans (Settings › Fans) is cancelled when nobody can watch it any more - the window goes
    /// to the tray, or the app ends and its controller goes with its connection: the daemon ends the calibration as
    /// cancelled and the fan runs on its curve again. The calibration's waits only end when cancelled, so it is
    /// certainly still measuring when the GUI lets go.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(Cancel.Tray)]
    [InlineData(Cancel.ControllerDisposed)]
    public async Task ACalibrationOfTheTickedFans_IsCancelledInTheDaemon_WhenTheGuiLetsGo(Cancel cancel)
    {
        FakeHardware hw = OneFan();
        await using GuiOverDaemon stack = await GuiOverDaemon.StartAsync(hw, OnACurve(), Tick,
            calibrationDelay: (_, ct) => Task.Delay(Timeout.Infinite, ct));
        DaemonObserver daemon = await stack.ObserveAsync();
        MainWindow window = stack.ShowWindow();
        (FanAssignRow row, int curvePwm) = SettingsRowOnItsCurve(stack, daemon);
        CurveEditorController editor = stack.Controller.Editor;

        row.IsSelected = true;
        editor.CalibrateSelectedCommand.Execute(null);
        Assert.True(editor.ConfirmCalibrationCommand.CanExecute(null));
        editor.ConfirmCalibrationCommand.Execute(null);
        stack.PumpUntil(() => editor.IsCalibratingFans
                              && daemon.Fan(Fan) is { ControlState: nameof(FanControlState.Calibrating) }
                              && daemon.Last?.Calibration is { Running: true, FanId: Fan },
            "the fan calibrating");

        if (cancel == Cancel.Tray)
            window.Hide();
        else
            stack.DisposeGuiAsTheAppDoes();

        // Its waits never end on their own: a run that is over was cancelled (a second cancel clears the status).
        stack.PumpUntil(() => daemon.Last is { Calibration: null or { Running: false } }
                              && OnItsCurve(daemon.Fan(Fan), curvePwm),
            $"the calibration cancelled and the fan back on its curve (pwm {curvePwm})");

        await stack.StopDaemonAsync();
        Assert.Equal(curvePwm, hw.Writes.Last(w => w.Fan == Fan).Pwm);
    }
}
