// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.App.Views;
using LinFan.Core.Models;
using LinFan.Ipc.Messages;

namespace LinFan.App.UiTests;

/// <summary>
/// The assistant's pump switch („This is a water pump“) in the selected fan's card: shown at a fan LinFan can drive, its
/// move reaches the controller (which saves it at once) - not only a switch that renders.
/// </summary>
public class OnboardingPumpSwitchUiTests
{
    private static (OnboardingController Ctrl, OnboardingWindow Window, List<AppConfig> Sent) OnTheFansStep(
        AppConfig? config = null, bool sendSucceeds = true)
    {
        var sent = new List<AppConfig>();
        var ctrl = new OnboardingController(
            sendStartCalibration: _ => Task.CompletedTask,
            sendCancelCalibration: () => Task.CompletedTask,
            sendConfig: cfg => { sent.Add(cfg); return Task.FromResult(sendSucceeds); },
            onClose: () => { });
        var window = new OnboardingWindow { DataContext = ctrl };
        window.Show();
        ctrl.Apply(new MonitorSnapshot(
            "test",
            [new SensorReading("temp1", "CPU", SensorKind.Temperature, "°C", 50)],
            [new FanReading("f1", "Case Fan", 900, 100, CanControl: true), new FanReading("f2", "GPU", 800, 90, CanControl: false)],
            config ?? AppConfig.Empty,
            Connected: true), fresh: true);
        ctrl.CurrentStep = OnboardingStep.Fans;
        ctrl.SelectedFan = ctrl.Fans[0];
        Dispatcher.UIThread.RunJobs();
        return (ctrl, window, sent);
    }

    private static ToggleSwitch PumpSwitch(OnboardingWindow window) =>
        Assert.Single(window.Find<ToggleSwitch>(), t => t.Name == "PumpSwitch");

    [AvaloniaFact]
    public void TheSwitch_MarksTheSelectedFan_AndTheMarkingGoesOutAtOnce()
    {
        var (ctrl, window, sent) = OnTheFansStep();
        ToggleSwitch pump = PumpSwitch(window);
        Assert.True(pump.IsEffectivelyVisible);
        Assert.True(pump.IsEffectivelyEnabled);
        Assert.False(pump.IsChecked);

        pump.IsChecked = true;
        Dispatcher.UIThread.RunJobs();

        Assert.True(ctrl.Fans[0].IsPump);
        Assert.True(Assert.Single(sent).Fans.Single(f => f.FanId == "f1").IsPump);
        ToggleSwitch control = Assert.Single(window.Find<ToggleSwitch>(), t => t.Name == "ControlSwitch");
        Assert.False(control.IsEffectivelyEnabled); // a pump stays with LinFan
    }

    /// <summary>
    /// The calibration card's pump notes come and go with the switch (the hint to mark a pump, then the lock while the
    /// marking is on its way): the switch must not move under the pointer, or a second click hits the switch that slid
    /// in under it („Controlled by LinFan“ - a pump on hardware auto).
    /// </summary>
    [AvaloniaFact]
    public void TheSwitch_StaysUnderThePointer_WhileItsNotesComeAndGo()
    {
        var (ctrl, window, _) = OnTheFansStep();
        ToggleSwitch pump = PumpSwitch(window);
        Point Where() => pump.TranslatePoint(default, window)!.Value;
        Point before = Where();
        Assert.True(ctrl.ShowCalibrationPumpHint);

        pump.IsChecked = true; // the hint and the duration line go, the lock note comes
        Dispatcher.UIThread.RunJobs();
        Assert.True(ctrl.HasPumpLockNote);
        Assert.Equal(before, Where());

        ctrl.Apply(new MonitorSnapshot( // the service took it: the lock note goes, the duration line comes back
            "test",
            [new SensorReading("temp1", "CPU", SensorKind.Temperature, "°C", 50)],
            [new FanReading("f1", "Case Fan", 900, 100, CanControl: true), new FanReading("f2", "GPU", 800, 90, CanControl: false)],
            AppConfig.Empty with { Fans = [new FanConfig { FanId = "f1", IsPump = true }] },
            Connected: true), fresh: true);
        Dispatcher.UIThread.RunJobs();
        Assert.False(ctrl.HasPumpLockNote);
        Assert.True(ctrl.ShowCalibrationDuration);
        Assert.Equal(before, Where());

        pump.IsChecked = false; // the hint comes back
        Dispatcher.UIThread.RunJobs();
        Assert.True(ctrl.ShowCalibrationPumpHint);
        Assert.Equal(before, Where());
    }

    /// <summary>
    /// After a run the notes' slot is gone (no empty band under the result) and comes back only with the lock note. Marking
    /// a pump then moves the switches down while the lock holds: what slides under the pointer must not be a switch a second
    /// click could move - it is „Controlled by LinFan“, locked for a pump.
    /// </summary>
    [AvaloniaFact]
    public void AfterARun_TheNotesSlotIsGone_AndMarkingAPump_SlidesOnlyALockedSwitchUnderThePointer()
    {
        var (ctrl, window, _) = OnTheFansStep();
        Task run = ctrl.CalibrateAllCommand.ExecuteAsync(null);
        UiTestHelpers.PumpUntil(() => ctrl.IsCalibrating);
        ctrl.Apply(Snapshot(AppConfig.Empty, new CalibrationStatus("f1", CalibrationPhase.Done, 0, 0, Running: false, Done: true,
            StartPwm: 80, FailReason: null)), fresh: true);
        UiTestHelpers.PumpUntil(() => run.IsCompleted);
        ctrl.SelectedFan = ctrl.Fans[0];
        Dispatcher.UIThread.RunJobs();
        Panel slot = Assert.Single(window.Find<Panel>(), p => p.Name == "CalibrationPumpNotes");
        Assert.Equal(OnboardingCalibrationCard.Finished, ctrl.CalibrationCard);
        Assert.False(slot.IsVisible);

        ToggleSwitch pump = PumpSwitch(window);
        Point pointer = pump.TranslatePoint(new Point(pump.Bounds.Width / 2, pump.Bounds.Height / 2), window)!.Value;
        pump.IsChecked = true;
        Dispatcher.UIThread.RunJobs();

        Assert.True(ctrl.ShowsPumpLockPending);
        Assert.True(slot.IsEffectivelyVisible);
        ToggleSwitch? under = (window.InputHitTest(pointer) as Visual)?.FindAncestorOfType<ToggleSwitch>(includeSelf: true);
        Assert.True(under is null || !under.IsEffectivelyEnabled, $"{under?.Name} is enabled under the pointer");

        ctrl.Apply(Snapshot(AppConfig.Empty with { Fans = [new FanConfig { FanId = "f1", IsPump = true }] }), fresh: true);
        Dispatcher.UIThread.RunJobs();
        Assert.False(ctrl.HasPumpLockNote);
        Assert.False(slot.IsVisible);
        Assert.Equal(pointer, pump.TranslatePoint(new Point(pump.Bounds.Width / 2, pump.Bounds.Height / 2), window));
    }

    private static MonitorSnapshot Snapshot(AppConfig config, CalibrationStatus? calibration = null) => new(
        "test",
        [new SensorReading("temp1", "CPU", SensorKind.Temperature, "°C", 50)],
        [new FanReading("f1", "Case Fan", 900, 100, CanControl: true), new FanReading("f2", "GPU", 800, 90, CanControl: false)],
        config,
        Connected: true,
        Calibration: calibration);

    [AvaloniaFact]
    public void AFanLinFanCanOnlyRead_HasNoSwitch()
    {
        var (ctrl, window, _) = OnTheFansStep();
        ctrl.SelectedFan = ctrl.Fans[1];
        Dispatcher.UIThread.RunJobs();

        Assert.False(PumpSwitch(window).IsEffectivelyVisible);
    }

    /// <summary>
    /// An un-marking that could not be sent (the send fails inside the switch's own write) leaves the switch as the row
    /// holds it - off, and free to move again; Finish carries it.
    /// </summary>
    [AvaloniaFact]
    public void AnUnmarkingThatCouldNotBeSent_ShowsWhatTheRowHolds()
    {
        AppConfig pump = AppConfig.Empty with { Fans = [new FanConfig { FanId = "f1", IsPump = true }] };
        var (ctrl, window, sent) = OnTheFansStep(pump, sendSucceeds: false);
        ToggleSwitch pumpSwitch = PumpSwitch(window);
        Assert.True(pumpSwitch.IsChecked);

        pumpSwitch.IsChecked = false;
        Dispatcher.UIThread.RunJobs();

        Assert.Single(sent);
        Assert.False(ctrl.Fans[0].IsPump);
        Assert.False(pumpSwitch.IsChecked);
        Assert.True(pumpSwitch.IsEffectivelyEnabled);
    }
}
