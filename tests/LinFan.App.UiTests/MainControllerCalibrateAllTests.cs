// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Headless.XUnit;
using LinFan.App.Controllers;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Ipc.Messages;
using Xunit;

namespace LinFan.App.UiTests;

/// <summary>„Alle kalibrieren" and „Abschnitt kalibrieren" in Settings › Lüfter, and the entry of the overview's notice.</summary>
public class MainControllerCalibrateAllTests
{
    // Two intakes and an exhaust with a speed sensor, one more intake without (the daemon reports its version, so the lack is known).
    // aCanStop: a's calibration saw it stand below its start point, read from the speed sensor it has (it may stop at 0 %).
    private static MonitorSnapshot Snapshot(bool dryRun = false, CalibrationStatus? calibration = null, bool aCanStop = false,
                                            IReadOnlyList<Profile>? profiles = null)
    {
        FanConfig Fan(string id, FanLocation location) => new()
        {
            FanId = id,
            Name = id,
            Location = location,
            Calibration = id == "a" && aCanStop
                ? new FanCalibration { StartPwm = 60, StopPwm = 30, MinRpm = 400, MaxRpm = 1800, Tachometer = "t1", Revision = 1 }
                : new FanCalibration { StartPwm = 60, MinRpm = 400, MaxRpm = 1800, Revision = id is "a" or "b" or "d" ? 0 : 1 },
        };
        var config = new AppConfig
        {
            Fans =
            [
                Fan("a", FanLocation.CaseFrontIntake), Fan("b", FanLocation.CaseFrontIntake),
                Fan("c", FanLocation.CaseRearExhaust), Fan("d", FanLocation.CaseFrontIntake),
            ],
            Profiles = profiles ?? [],
            ActiveProfileId = profiles?.FirstOrDefault()?.Id,
        };
        FanReading Reading(string id, string? tach) => new(id, id, 800, 100, CanControl: true, Tachometer: tach);
        return new MonitorSnapshot(
            "Verbunden",
            [new SensorReading("t1", "tach", SensorKind.FanRpm, "RPM", 800)],
            [Reading("a", "t1"), Reading("b", "t1"), Reading("c", "t1"), Reading("d", null)],
            config, Connected: true, DryRun: dryRun, Calibration: calibration, DaemonVersion: "0.5.0+abc", CalibrationRevision: 1);
    }

    private static CalibrationStatus Done(string id) =>
        new(id, CalibrationPhase.Done, 0, 0, Running: false, Done: true, StartPwm: 90, FailReason: null);

    private static MainController Start(FakeLiveMonitor fake)
    {
        MainController ctrl = UiTestHelpers.NewController(fake, fake, pollInterval: TimeSpan.FromMilliseconds(10));
        UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady && ctrl.Editor.Fans.Count == 4);
        return ctrl;
    }

    [AvaloniaFact]
    public void Entry_OpensSettingsFans_AsksForTheOutdatedFansOnly_AndOnlyAsks()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Hints.Any(h => h.Key == OverviewHints.CalibrationOutdatedKey));
            ctrl.ShowFansAndCalibrateOutdated();

            Assert.True(ctrl.IsSettingsOpen);
            Assert.Equal(SettingsSection.Fans, ctrl.Settings.SelectedSection);
            Assert.True(ctrl.Editor.HasCalibrationRequest);
            // a and b are outdated and measurable; d is outdated but has no speed sensor, c is current - as the notice counts them
            Assert.Equal(2, OverviewHints.OutdatedCalibrations(Snapshot(), 1));
            Assert.Equal("2 Lüfter kalibrieren?", ctrl.Editor.CalibrationRequestTitle);
            Assert.False(ctrl.Editor.HasCalibrationRequestSkipped);
            Assert.Empty(fake.CalibrateCalls); // nothing runs before the user confirms
            Assert.True(ctrl.Editor.ConfirmCalibrationCommand.CanExecute(null));
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);
            Assert.Equal(["a"], fake.CalibrateCalls);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void Entry_WhileLocked_ShowsTheReason_AndCannotStart()
    {
        var fake = new FakeLiveMonitor(Snapshot(dryRun: true));
        MainController ctrl = Start(fake);
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Editor.Fans[0].DeviceActionsBlocked);
            ctrl.ShowFansAndCalibrateOutdated();

            Assert.True(ctrl.Editor.HasCalibrationRequestBlocked);
            Assert.False(ctrl.Editor.ConfirmCalibrationCommand.CanExecute(null));
            Assert.Empty(fake.CalibrateCalls);

            // The buttons are locked like the rows' „Kalibrieren“, with the reason as their tooltip.
            ctrl.Editor.DismissCalibrationRequestCommand.Execute(null);
            ctrl.Editor.Fans.Single(f => f.FanId == "a").IsSelected = true;
            Assert.False(ctrl.Editor.CanCalibrateAll);
            Assert.False(ctrl.Editor.CalibrateAllCommand.CanExecute(null));
            Assert.False(ctrl.Editor.CalibrateSelectedCommand.CanExecute(null));
            Assert.Equal(ctrl.Editor.Fans[0].CalibrateTooltip, ctrl.Editor.CalibrateAllTooltip);
            Assert.Equal(ctrl.Editor.CalibrateAllTooltip, ctrl.Editor.CalibrateSelectedTooltip);
        }
        finally { ctrl.Dispose(); }
    }

    /// <summary>
    /// A pump marked in the editor that the service does not run as one yet locks „Alle kalibrieren“ and the bulk bar's
    /// „Kalibrieren“ like every other device action, with that reason; the saved marking frees them again.
    /// </summary>
    [AvaloniaFact]
    public void AnUnsavedPumpMarking_LocksCalibrateAll_UntilTheServiceHasIt()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.Fans.Single(f => f.FanId == "c").IsSelected = true;
            Assert.True(ctrl.Editor.CalibrateAllCommand.CanExecute(null));
            Assert.True(ctrl.Editor.CalibrateSelectedCommand.CanExecute(null));
            bool notified = false;
            ctrl.Editor.CalibrateAllCommand.CanExecuteChanged += (_, _) => notified = true;

            ctrl.Editor.Fans.Single(f => f.FanId == "a").IsPump = true;
            UiTestHelpers.PumpUntil(() => ctrl.Editor.HasUnsavedPumpMarking && !ctrl.Editor.CanCalibrateAll);

            Assert.True(notified);
            Assert.False(ctrl.Editor.CalibrateAllCommand.CanExecute(null));
            Assert.False(ctrl.Editor.CalibrateSelectedCommand.CanExecute(null));
            Assert.Equal(DeviceActionBlock.Reason(ConnectionProblem.None, dryRun: false, busy: false, unsavedPump: true),
                ctrl.Editor.CalibrateAllTooltip);

            fake.Current = Snapshot() with
            {
                Config = Snapshot().Config with
                {
                    Fans = Snapshot().Config.Fans.Select(f => f.FanId == "a" ? f with { IsPump = true } : f).ToList(),
                },
            };
            UiTestHelpers.PumpUntil(() => !ctrl.Editor.HasUnsavedPumpMarking);
            Assert.True(ctrl.Editor.CalibrateAllCommand.CanExecute(null));
            Assert.True(ctrl.Editor.CalibrateSelectedCommand.CanExecute(null));
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void Confirm_CalibratesTheControlledFansWithASpeedSensor_OneAfterTheOther()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.RequestCalibrateAll();
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);

            Assert.False(ctrl.Editor.HasCalibrationRequest);
            Assert.True(ctrl.Editor.IsCalibratingFans);
            Assert.Equal(["a"], fake.CalibrateCalls);

            fake.Current = Snapshot(calibration: Done("a"));
            UiTestHelpers.PumpUntil(() => fake.CalibrateCalls.Count == 2);
            fake.Current = Snapshot(calibration: Done("b"));
            UiTestHelpers.PumpUntil(() => fake.CalibrateCalls.Count == 3);
            fake.Current = Snapshot(calibration: Done("c"));
            UiTestHelpers.PumpUntil(() => !ctrl.Editor.IsCalibratingFans);

            Assert.Equal(["a", "b", "c"], fake.CalibrateCalls); // d has no speed sensor
        }
        finally { ctrl.Dispose(); }
    }

    private static CalibrationStatus Measuring(string id) =>
        new(id, CalibrationPhase.Measuring, 40, 800, Running: true, Done: false, StartPwm: null, FailReason: null);

    // The names a controller raised since the last call - a computed getter reads right without them, the bindings do not.
    private static Func<List<string?>> Raised(System.ComponentModel.INotifyPropertyChanged source)
    {
        var names = new List<string?>();
        source.PropertyChanged += (_, e) => names.Add(e.PropertyName);
        return () =>
        {
            var seen = names.ToList();
            names.Clear();
            return seen;
        };
    }

    [AvaloniaFact]
    public void TheCalibrationToast_StepsAsideOnSettingsFans_WhileABulkRunReportsTheFan_WhoseBannerStaysInView()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            Func<List<string?>> main = Raised(ctrl);
            Func<List<string?>> editor = Raised(ctrl.Editor);

            ctrl.SelectedTabIndex = 2;
            ctrl.Settings.OpenSection(SettingsSection.Fans);
            fake.Current = Snapshot(calibration: Measuring("c")); // one fan from its own row: no banner shows it
            UiTestHelpers.PumpUntil(() => ctrl.Calibration is not null);
            Assert.False(ctrl.Editor.IsCalibratingFans);
            Assert.True(ctrl.ShowsCalibrationToast);

            fake.Current = Snapshot();
            UiTestHelpers.PumpUntil(() => ctrl.Calibration is null);
            Assert.False(ctrl.Editor.KeepsBulkAreaInView); // nothing ticked, nothing running
            main();
            editor();
            ctrl.Editor.RequestCalibrateAll();
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);
            Assert.Contains(nameof(CurveEditorController.KeepsBulkAreaInView), editor());
            Assert.Contains(nameof(MainController.ShowsCalibrationToast), main());
            fake.Current = Snapshot(calibration: Measuring("a"));
            UiTestHelpers.PumpUntil(() => ctrl.Calibration is not null);
            Assert.True(ctrl.Editor.IsCalibratingFans);
            Assert.False(ctrl.ShowsCalibrationToast); // the run's banner shows it, the toast would cover the bulk bar
            // ...and stays in view while the list scrolls, ticked fans or not - else no progress would be in sight
            Assert.False(ctrl.Editor.HasFanSelection);
            Assert.True(ctrl.Editor.KeepsBulkAreaInView);

            main();
            ctrl.Settings.OpenSection(SettingsSection.Program);
            Assert.True(ctrl.ShowsCalibrationToast);
            Assert.Contains(nameof(MainController.ShowsCalibrationToast), main());
            ctrl.Settings.OpenSection(SettingsSection.Fans);
            Assert.False(ctrl.ShowsCalibrationToast);
            ctrl.SelectedTabIndex = 0; // the overview has no banner for it
            Assert.True(ctrl.ShowsCalibrationToast);
            Assert.Contains(nameof(MainController.ShowsCalibrationToast), main());
            ctrl.SelectedTabIndex = 2;

            // The end: the result banner reports the last fan, so its status does not pop up as a toast beside it
            fake.Current = Snapshot(calibration: Done("a"));
            UiTestHelpers.PumpUntil(() => fake.CalibrateCalls.Count == 2);
            fake.Current = Snapshot(calibration: Done("b"));
            UiTestHelpers.PumpUntil(() => fake.CalibrateCalls.Count == 3);
            fake.Current = Snapshot(calibration: Done("c"));
            UiTestHelpers.PumpUntil(() => !ctrl.Editor.IsCalibratingFans && ctrl.Editor.HasCalibrationResult);
            Assert.Equal("c", ctrl.Calibration?.FanId);
            Assert.False(ctrl.ShowsCalibrationToast);
            Assert.False(ctrl.Editor.KeepsBulkAreaInView);
            main();
            ctrl.Editor.DismissCalibrationResultCommand.Execute(null);
            Assert.Contains(nameof(MainController.ShowsCalibrationToast), main());
            Assert.True(ctrl.ShowsCalibrationToast == ctrl.Calibration is not null);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void TheToastsX_DuringARun_EndsTheWholeRun_AndSaysSo()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            Assert.Equal(Localizer.Instance["MainWindow.Close"], ctrl.CalibrationToastDismissTip);
            ctrl.Editor.RequestCalibrateAll();
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);
            fake.Current = Snapshot(calibration: Measuring("a"));
            UiTestHelpers.PumpUntil(() => ctrl.Calibration is not null);
            Assert.Equal(Localizer.Instance["FanSections.CalibrateStop"], ctrl.CalibrationToastDismissTip);

            ctrl.CancelCalibrationCommand.Execute(null); // the overview's toast, say
            UiTestHelpers.PumpUntil(() => !ctrl.Editor.IsCalibratingFans);

            Assert.Equal(["a"], fake.CalibrateCalls); // not "skip a, start b"
            Assert.True(fake.CancelCalls >= 1);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void TickedFans_AreCalibratedFromTheBulkBar_WithTheSkippedOnesNamed()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            Assert.False(ctrl.Editor.CalibrateSelectedCommand.CanExecute(null)); // nothing ticked

            // The header check of the front position ticks a, b and d.
            ctrl.Editor.FanLocationSections.Single(s => s.Location == FanLocation.CaseFrontIntake).ToggleSelectAllCommand.Execute(null);
            Assert.True(ctrl.Editor.CalibrateSelectedCommand.CanExecute(null));
            ctrl.Editor.CalibrateSelectedCommand.Execute(null);
            Assert.Equal("2 Lüfter kalibrieren?", ctrl.Editor.CalibrationRequestTitle);
            Assert.Equal("„d“ hat keinen Drehzahl-Sensor und wird übersprungen.", ctrl.Editor.CalibrationRequestSkipped);

            ctrl.Editor.DismissCalibrationRequestCommand.Execute(null);
            ctrl.Editor.FanLocationSections.Single(s => s.Location == FanLocation.CaseFrontIntake).ToggleSelectAllCommand.Execute(null); // clear
            ctrl.Editor.Fans.Single(f => f.FanId == "c").IsSelected = true;
            ctrl.Editor.CalibrateSelectedCommand.Execute(null);
            Assert.Equal("„c“ kalibrieren?", ctrl.Editor.CalibrationRequestTitle);
            Assert.False(ctrl.Editor.HasCalibrationRequestSkipped);

            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);
            Assert.Equal(["c"], fake.CalibrateCalls);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void ANotControlledFan_IsNotCalibrated()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.Fans.Single(f => f.FanId == "c").Visible = false; // left to hardware auto
            ctrl.Editor.RequestCalibrateAll();

            Assert.Equal("2 Lüfter kalibrieren?", ctrl.Editor.CalibrationRequestTitle);
            Assert.DoesNotContain(ctrl.Editor.FanLocationSections, s => !s.IsUnmanaged && s.Location == FanLocation.CaseRearExhaust);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void Dismiss_StartsNothing()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.ShowFansAndCalibrateOutdated();
            ctrl.Editor.DismissCalibrationRequestCommand.Execute(null);

            Assert.False(ctrl.Editor.HasCalibrationRequest);
            Assert.Empty(fake.CalibrateCalls);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void StopAndARowsOwnCancel_BothEndTheWholeRun()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.RequestCalibrateAll();
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);
            Assert.True(ctrl.Editor.IsCalibratingFans);

            ctrl.Editor.Fans.Single(f => f.FanId == "a").CancelCalibrationCommand.Execute(null);
            UiTestHelpers.PumpUntil(() => !ctrl.Editor.IsCalibratingFans);

            Assert.True(fake.CancelCalls >= 1);
            Assert.Equal(["a"], fake.CalibrateCalls); // the next fan did not start
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void WhileTheRunGoes_OtherDeviceActionsAreLocked()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.RequestCalibrateAll();
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);

            Assert.False(ctrl.Editor.Fans.Single(f => f.FanId == "b").CanCalibrate);
            Assert.False(ctrl.Editor.CanCalibrateAll);
            Assert.False(ctrl.Editor.CalibrateAllCommand.CanExecute(null));
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void StopButton_EndsTheRun_AndSendsTheCancel()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.RequestCalibrateAll();
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);

            ctrl.Editor.StopCalibrationRunCommand.Execute(null);
            UiTestHelpers.PumpUntil(() => !ctrl.Editor.IsCalibratingFans);

            Assert.True(fake.CancelCalls >= 1);
            Assert.Equal(["a"], fake.CalibrateCalls);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void ClosingTheController_MidRun_SendsTheCancel()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        ctrl.Editor.RequestCalibrateAll();
        ctrl.Editor.ConfirmCalibrationCommand.Execute(null);

        ctrl.Dispose();
        UiTestHelpers.PumpUntil(() => fake.CancelCalls >= 1);

        Assert.True(fake.CancelCalls >= 1); // the daemon must not measure on unattended
    }

    [AvaloniaFact]
    public void AFanSwitchedToHardwareAutoMidRun_IsDropped_AndTheRunGoesOn()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.RequestCalibrateAll();
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);
            Assert.Equal(["a"], fake.CalibrateCalls);

            ctrl.Editor.Fans.Single(f => f.FanId == "a").Visible = false;
            UiTestHelpers.PumpUntil(() => fake.CalibrateCalls.Count == 2);

            Assert.Equal(["a", "b"], fake.CalibrateCalls);
            Assert.True(fake.CancelCalls >= 1); // a's measurement was cancelled
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void Confirm_AfterAFanLeftTheScope_CalibratesOnlyTheRest()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.RequestCalibrateAll();
            ctrl.Editor.Fans.Single(f => f.FanId == "a").Visible = false; // after the question

            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);

            Assert.Equal(["b"], fake.CalibrateCalls);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void ARequest_WhileARunGoes_IsIgnored()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.RequestCalibrateAll();
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);

            ctrl.Editor.RequestCalibrateAll();
            ctrl.Editor.Fans.Single(f => f.FanId == "b").IsSelected = true;
            Assert.False(ctrl.Editor.CalibrateSelectedCommand.CanExecute(null));

            Assert.False(ctrl.Editor.HasCalibrationRequest);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void TheOverviewsAutoHide_OfTheLastFansSuccess_DoesNotCancelTheNextFan()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        var clock = new LinFan.App.Tests.ManualClock();
        MainController ctrl = UiTestHelpers.NewController(fake, fake, pollInterval: TimeSpan.FromMilliseconds(10), clock: clock);
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady && ctrl.Editor.Fans.Count == 4);
            ctrl.Editor.RequestCalibrateAll();
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);

            fake.Current = Snapshot(calibration: Done("a"));
            UiTestHelpers.PumpUntil(() => fake.CalibrateCalls.Count == 2); // b started while a's success was shown
            clock.Advance(TimeSpan.FromSeconds(10));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.Equal(0, fake.CancelCalls);
            Assert.True(ctrl.Editor.IsCalibratingFans);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void HidingTheWindow_MidRun_EndsItAndSendsTheCancel()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.RequestCalibrateAll();
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);

            ctrl.SetWindowHidden(true);
            UiTestHelpers.PumpUntil(() => !ctrl.Editor.IsCalibratingFans);

            Assert.True(fake.CancelCalls >= 1);
            Assert.Equal(["a"], fake.CalibrateCalls);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void AfterARun_TheResultStays_UntilItIsClosed()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.RequestCalibrate(["a", "b"]);
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);
            fake.Current = Snapshot(calibration: Done("a"));
            UiTestHelpers.PumpUntil(() => fake.CalibrateCalls.Count == 2);
            fake.Current = Snapshot(calibration: new CalibrationStatus("b", CalibrationPhase.Failed, 0, 0, Running: false, Done: false,
                StartPwm: null, FailReason: CalibrationFailReason.OverTemperature, OverTempC: 95, OverLimitC: 90));
            UiTestHelpers.PumpUntil(() => !ctrl.Editor.IsCalibratingFans);

            Assert.True(ctrl.Editor.HasCalibrationResult);
            Assert.Equal("Kalibrierung fertig: 1 von 2 Lüftern gemessen.", ctrl.Editor.CalibrationResultLines[0]);
            Assert.Contains(ctrl.Editor.CalibrationResultLines, l => l.StartsWith("„b“ ließ sich nicht messen:", StringComparison.Ordinal));
            Assert.Contains(ctrl.Editor.CalibrationResultLines, l => l.Contains("bei 0\u00a0%", StringComparison.Ordinal)); // can stop, or not

            ctrl.Editor.DismissCalibrationResultCommand.Execute(null);
            Assert.False(ctrl.Editor.HasCalibrationResult);
        }
        finally { ctrl.Dispose(); }
    }

    /// <summary>
    /// The line about the silent stop names the silent profile as an example - and leaves the example out where there is
    /// no such profile or it has no name, instead of naming an empty one.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(null, "Er kann bei 0\u00a0% anhalten - einschalten mit „Bei 0 % anhalten“ über seinem Abschnitt. Er hält nur an, wo seine Kurve 0\u00a0% vorgibt.")]
    [InlineData(" ", "Er kann bei 0\u00a0% anhalten - einschalten mit „Bei 0 % anhalten“ über seinem Abschnitt. Er hält nur an, wo seine Kurve 0\u00a0% vorgibt.")]
    [InlineData("Leise", "Er kann bei 0\u00a0% anhalten - einschalten mit „Bei 0 % anhalten“ über seinem Abschnitt. Er hält nur an, wo seine Kurve 0\u00a0% vorgibt (z. B. im Profil „Leise“).")]
    public void TheResult_NamesTheSilentProfile_OnlyWhereThereIsOne(string? silentProfileName, string expected)
    {
        IReadOnlyList<Profile>? profiles = silentProfileName is null ? null : [new Profile { Id = "silent", Name = silentProfileName }];
        var fake = new FakeLiveMonitor(Snapshot(profiles: profiles));
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.RequestCalibrate(["a"]);
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);
            fake.Current = Snapshot(calibration: Done("a"), aCanStop: true, profiles: profiles);
            UiTestHelpers.PumpUntil(() => !ctrl.Editor.IsCalibratingFans);
            // The row takes the stored calibration a tick after the result: until then "none can stop".
            UiTestHelpers.PumpUntil(() => ctrl.Editor.CalibrationResultLines.Count == 2
                && ctrl.Editor.CalibrationResultLines[1].StartsWith("Er kann", StringComparison.Ordinal));

            Assert.Equal("Kalibrierung fertig: „a“ ist gemessen.", ctrl.Editor.CalibrationResultLines[0]); // one fan: no "1 of 1"
            Assert.Equal(expected, ctrl.Editor.CalibrationResultLines[1]);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void ThePumpIsNamedInTheQuestion_WhenOneIsInTheRun()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.RequestCalibrate(["a"]);
            Assert.StartsWith("Der Lüfter bleibt kurz stehen", ctrl.Editor.CalibrationRequestText, StringComparison.Ordinal);
            ctrl.Editor.RequestCalibrate(["a", "c"]);
            Assert.Equal("2 Lüfter kalibrieren?", ctrl.Editor.CalibrationRequestTitle);
            Assert.StartsWith("Die Lüfter werden nacheinander gemessen", ctrl.Editor.CalibrationRequestText, StringComparison.Ordinal);

            ctrl.Editor.Fans.Single(f => f.FanId == "b").IsPump = true;
            ctrl.Editor.RequestCalibrate(["a", "b"]);
            Assert.Equal("2 Lüfter und Pumpen kalibrieren?", ctrl.Editor.CalibrationRequestTitle);
            Assert.StartsWith("Sie werden nacheinander gemessen: Jeder Lüfter", ctrl.Editor.CalibrationRequestText, StringComparison.Ordinal);

            // One pump: named, and what its run does - it never stops.
            ctrl.Editor.RequestCalibrate(["b"]);
            Assert.Equal("„b“ kalibrieren?", ctrl.Editor.CalibrationRequestTitle);
            Assert.StartsWith("Die Pumpe startet mit voller Leistung", ctrl.Editor.CalibrationRequestText, StringComparison.Ordinal);

            ctrl.Editor.Fans.Single(f => f.FanId == "c").IsPump = true;
            ctrl.Editor.RequestCalibrate(["b", "c"]);
            Assert.Equal("2 Pumpen kalibrieren?", ctrl.Editor.CalibrationRequestTitle);
            Assert.StartsWith("Die Pumpen werden nacheinander", ctrl.Editor.CalibrationRequestText, StringComparison.Ordinal);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void AStoppedRun_ReportsWhatCameOutSoFar()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.RequestCalibrateAll();
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);
            fake.Current = Snapshot(calibration: Done("a"));
            UiTestHelpers.PumpUntil(() => fake.CalibrateCalls.Count == 2);

            ctrl.Editor.StopCalibrationRunCommand.Execute(null);
            UiTestHelpers.PumpUntil(() => !ctrl.Editor.IsCalibratingFans);

            Assert.Equal("Kalibrierung abgebrochen: 1 von 3 Lüftern gemessen.", ctrl.Editor.CalibrationResultLines[0]);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void AFanMarkedAsPumpMidRun_IsNotStartedUntilTheServiceKnowsIt()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.RequestCalibrate(["a", "b"]);
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);

            ctrl.Editor.Fans.Single(f => f.FanId == "b").IsPump = true; // unsaved: the service would run it out at PWM 0
            fake.Current = Snapshot(calibration: Done("a"));
            UiTestHelpers.PumpUntil(() => !ctrl.Editor.IsCalibratingFans);

            Assert.Equal(["a"], fake.CalibrateCalls);
        }
        finally { ctrl.Dispose(); }
    }

    /// <summary>
    /// While „calibrate all" runs, the notice to recalibrate stays away - also between two fans, when the service reports
    /// none running - and so does the note in the diagnostics that it was hidden. Both come back when the run ends.
    /// </summary>
    [AvaloniaFact]
    public void TheHintsToCalibrate_WaitForTheWholeRun_AlsoBetweenTwoFans()
    {
        string path = Path.Combine(Path.GetTempPath(), "linfan-uitests", $"ui-{Guid.NewGuid():N}.json");
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = UiTestHelpers.NewController(fake, fake, pollInterval: TimeSpan.FromMilliseconds(10),
            settings: new SettingsController(new UiSettingsStore(path)));
        UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady && ctrl.Editor.Fans.Count == 4);
        try
        {
            bool AnyCalibrateHint() => ctrl.Hints.Any(h => h.Key is OverviewHints.CalibrationOutdatedKey or "uncalibrated");
            UiTestHelpers.PumpUntil(AnyCalibrateHint);

            ctrl.Editor.RequestCalibrateAll();
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);
            Assert.False(AnyCalibrateHint()); // at once, not with the next tick - the service reports nothing yet

            fake.Current = Snapshot(calibration: Done("a")); // between a and b: the service runs no calibration
            UiTestHelpers.PumpUntil(() => fake.CalibrateCalls.Count == 2);
            UiTestHelpers.PumpUntil(() => false, 100);
            Assert.False(AnyCalibrateHint());

            ctrl.Editor.StopCalibrationRunCommand.Execute(null);
            UiTestHelpers.PumpUntil(() => !ctrl.Editor.IsCalibratingFans);
            UiTestHelpers.PumpUntil(AnyCalibrateHint);

            // Hidden by the user: the diagnostics' way back waits for the run as well.
            OverviewHint outdated = ctrl.Hints.Single(h => h.Key == OverviewHints.CalibrationOutdatedKey);
            outdated.DismissCommand!.Execute(null);
            Assert.True(ctrl.CalibrationHintHidden);
            ctrl.Editor.RequestCalibrateAll();
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);
            Assert.False(ctrl.CalibrationHintHidden);
        }
        finally { ctrl.Dispose(); }
    }

    /// <summary>
    /// The question names what the run leaves out: picked fans without a speed sensor, and picked fans LinFan does not
    /// control - by name, not as a count. „Alle kalibrieren" names no fan LinFan leaves alone: it says it only takes the
    /// controlled ones.
    /// </summary>
    [AvaloniaFact]
    public void TheQuestion_NamesTheTickedFansItLeavesOut()
    {
        var fake = new FakeLiveMonitor(Snapshot());
        MainController ctrl = Start(fake);
        try
        {
            ctrl.Editor.Fans.Single(f => f.FanId == "b").Visible = false; // left to hardware auto
            foreach (string id in new[] { "a", "b", "d" })
                ctrl.Editor.Fans.Single(f => f.FanId == id).IsSelected = true;
            ctrl.Editor.CalibrateSelectedCommand.Execute(null);

            Assert.Equal("„a“ kalibrieren?", ctrl.Editor.CalibrationRequestTitle);
            Assert.Equal("„d“ hat keinen Drehzahl-Sensor und wird übersprungen. „b“ wird übersprungen: LinFan steuert dieses Gerät nicht - schalte zuerst „Von LinFan steuern“ ein.",
                ctrl.Editor.CalibrationRequestSkipped);

            ctrl.Editor.Fans.Single(f => f.FanId == "c").Visible = false;
            ctrl.Editor.RequestCalibrate(["a", "b", "c"]);
            Assert.Equal("Übersprungen, weil LinFan sie nicht steuert: „b“, „c“.", ctrl.Editor.CalibrationRequestSkipped);

            ctrl.Editor.RequestCalibrateAll();
            Assert.Equal("„d“ hat keinen Drehzahl-Sensor und wird übersprungen.", ctrl.Editor.CalibrationRequestSkipped);

            // A rename while the question is open: it names the fan as it is called now.
            ctrl.Editor.Fans.Single(f => f.FanId == "d").Name = "Seite";
            UiTestHelpers.PumpUntil(() => ctrl.Editor.CalibrationRequestSkipped.StartsWith("„Seite“", StringComparison.Ordinal));
        }
        finally { ctrl.Dispose(); }
    }

    /// <summary>A run of pumps only says pumps, and the line about stopping at 0 % - a fan's matter - stays away.</summary>
    [AvaloniaFact]
    public void TheResult_OfPumps_CountsPumps_AndSaysNothingAboutStopping()
    {
        MonitorSnapshot Pumps(CalibrationStatus? calibration = null)
        {
            MonitorSnapshot s = Snapshot(calibration: calibration);
            return s with
            {
                Config = s.Config with { Fans = s.Config.Fans.Select(f => f.FanId is "a" or "b" ? f with { IsPump = true } : f).ToList() },
            };
        }
        var fake = new FakeLiveMonitor(Pumps());
        MainController ctrl = Start(fake);
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Editor.Fans.Single(f => f.FanId == "b").IsPump);
            ctrl.Editor.RequestCalibrate(["a", "b"]);
            ctrl.Editor.ConfirmCalibrationCommand.Execute(null);
            Assert.Equal($"Kalibrierung: „{ctrl.Editor.Fans.Single(f => f.FanId == "a").DisplayName}“ (1 von 2)", ctrl.Editor.CalibrationRunTitle);
            fake.Current = Pumps(Done("a"));
            UiTestHelpers.PumpUntil(() => fake.CalibrateCalls.Count == 2);
            fake.Current = Pumps(Done("b"));
            UiTestHelpers.PumpUntil(() => !ctrl.Editor.IsCalibratingFans);

            Assert.Equal(["Kalibrierung fertig: 2 von 2 Pumpen gemessen."], ctrl.Editor.CalibrationResultLines);
        }
        finally { ctrl.Dispose(); }
    }
}
