// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LinFan.App.Controllers;
using LinFan.App.Controls;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.App.Views;
using LinFan.Core.Models;
using LinFan.Ipc.Messages;

namespace LinFan.App.UiTests;

/// <summary>
/// Smoke-Tests des Onboarding-Fensters. Schwerpunkt: die Schritt-Sichtbarkeit über
/// <c>EnumMatchConverter</c> (genau die Binding-Klasse, die früher als Platzhalter kaputt war) und das
/// ListBox-Einzelauswahl-Binding für die Profilwahl.
/// </summary>
public class OnboardingWindowSmokeTests
{
    private static (OnboardingController ctrl, OnboardingWindow window) ShowWizard()
    {
        var ctrl = new OnboardingController(
            sendStartCalibration: _ => Task.CompletedTask,
            sendCancelCalibration: () => Task.CompletedTask,
            sendConfig: _ => Task.FromResult(true),
            onClose: () => { });
        var window = new OnboardingWindow { DataContext = ctrl };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (ctrl, window);
    }

    private static Button Nav(OnboardingWindow w, string content) =>
        w.Find<Button>().Single(b => (b.Content as string) == content);

    [AvaloniaTheory]
    [InlineData(OnboardingStep.Welcome, true, false, false, false, true)]
    [InlineData(OnboardingStep.Fans, true, true, false, false, true)]
    [InlineData(OnboardingStep.Airflow, false, true, true, false, true)]
    [InlineData(OnboardingStep.Done, false, true, false, true, false)]
    public void Onboarding_NavButtonVisibility_TracksStep(
        OnboardingStep step, bool weiter, bool zurueck, bool fertig, bool schliessen, bool ueberspringen)
    {
        var (ctrl, window) = ShowWizard();

        ctrl.CurrentStep = step;
        Dispatcher.UIThread.RunJobs();

        // Exercised hier: EnumMatchConverter mit Einzel- ('Airflow') und Mehrwert-Parameter
        // ('Welcome,Fans,Airflow' - der Komma-Trap-Fall, einfach-gequotet).
        // Done: gespeichert - „Schließen" oder zurück, um etwas zu ändern; kein Fertigstellen/Überspringen.
        Assert.Equal(weiter, Nav(window, "Weiter").IsVisible);
        Assert.Equal(zurueck, Nav(window, "Zurück").IsVisible);
        Assert.Equal(fertig, Nav(window, "Fertigstellen").IsVisible);
        Assert.Equal(schliessen, Nav(window, "Schließen").IsVisible);
        Assert.Equal(ueberspringen, Nav(window, "Einrichtung überspringen").IsVisible);
    }

    [AvaloniaFact]
    public void Onboarding_FansStep_TheSchemaPlacesTheSelectedFan_AndThePositionChipFollows()
    {
        var (ctrl, window) = ShowWizard();
        ctrl.Apply(new MonitorSnapshot(
            "test",
            [new SensorReading("temp1", "CPU", SensorKind.Temperature, "°C", 50)],
            [new FanReading("f1", "Case Fan", 900, 100, CanControl: true), new FanReading("f2", "Rear", 800, 90, CanControl: true)],
            AppConfig.Empty), fresh: true);
        ctrl.CurrentStep = OnboardingStep.Fans;
        Dispatcher.UIThread.RunJobs();

        ListBox list = Assert.Single(window.Find<ListBox>(), l => l.Name == "FanList");
        list.SelectedItem = ctrl.Fans[1]; // View → controller
        Dispatcher.UIThread.RunJobs();
        Assert.Same(ctrl.Fans[1], ctrl.SelectedFan);
        // The name field has a visible label, not only a screen reader name.
        Assert.Contains(window.Find<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "Name");
        Button chip = Assert.Single(window.Find<Button>(), b => b.Name == "PositionChip");
        Assert.Contains(chip.Find<TextBlock>(), t => t.Text == "Ohne Position");

        RadioButton rear = window.Find<RadioButton>().Single(r => r.DataContext is CaseZone { Key: FanLocation.CaseRearExhaust });
        rear.Command!.Execute(null); // a click on the zone
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(FanLocation.CaseRearExhaust, ctrl.Fans[1].Location.Value);
        Assert.Contains(chip.Find<TextBlock>(), t => t.Text == "Gehäuse hinten · Auslass");
        Assert.True(window.Find<RadioButton>().Single(r => r.DataContext is CaseZone { Key: FanLocation.CaseRearExhaust }).IsChecked);
        ListBox direction = Assert.Single(window.Find<ListBox>(), l => l.Name == "DirectionSwitch");
        Assert.True(direction.IsEffectivelyVisible);
        direction.SelectedIndex = 0; // intake
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(FanLocation.CaseRearIntake, ctrl.Fans[1].Location.Value);
    }

    [AvaloniaFact]
    public void Onboarding_FansStep_TheControlSwitch_LeavesAFanToHardwareAuto()
    {
        var (ctrl, window) = ShowWizard();
        ctrl.Apply(new MonitorSnapshot(
            "test", [], [new FanReading("f1", "Case Fan", 900, 100, CanControl: true)], AppConfig.Empty), fresh: true);
        ctrl.CurrentStep = OnboardingStep.Fans;
        Dispatcher.UIThread.RunJobs();

        ToggleSwitch control = Assert.Single(window.Find<ToggleSwitch>(), t => t.Name == "ControlSwitch");
        Assert.True(control.IsChecked);
        control.IsChecked = false;
        Dispatcher.UIThread.RunJobs();

        Assert.False(ctrl.Fans[0].IsManaged);
        Assert.Contains(window.Find<TextBlock>().Where(t => t.IsEffectivelyVisible).SelectMany(t => t.Inlines?.OfType<Run>() ?? []),
            run => run.Text == "Hardware-Auto");
        Assert.Contains(window.Find<PathIcon>(), i => i.IsEffectivelyVisible && i.Data == window.FindResource("IconFanOff"));
    }

    [AvaloniaFact]
    public void Onboarding_ProfileStep_TogglesAirflowAndPrimarySensorPanels()
    {
        // Honest binding verification for the two IsVisible bindings on the profile step: fallback mode
        // shows the primary-sensor chip, airflow mode (role-specific position set) swaps it for the
        // airflow summary panel.
        var (ctrl, window) = ShowWizard();
        ctrl.Apply(new MonitorSnapshot(
            "test",
            [new SensorReading("temp1", "CPU", SensorKind.Temperature, "°C", 50)],
            [new FanReading("f1", "Case Fan", 900, 100, CanControl: true)],
            AppConfig.Empty), fresh: true);

        ctrl.CurrentStep = OnboardingStep.Airflow; // no positions → fallback mode
        Dispatcher.UIThread.RunJobs();

        Button combo = Assert.Single(window.Find<Button>(), b => b.Name == "PrimarySensorChip");
        Assert.True(combo.IsEffectivelyVisible);
        Assert.DoesNotContain(window.Find<TextBlock>(),
            t => t.IsEffectivelyVisible && t.Text?.StartsWith("So strömt die Luft") == true);

        ctrl.Fans.Single(f => f.FanId == "f1").Location = FanLocationOption.For(FanLocation.CaseRearExhaust);
        ctrl.CurrentStep = OnboardingStep.Fans;       // leave and …
        ctrl.CurrentStep = OnboardingStep.Airflow; // … re-enter: the gate re-evaluates on entry
        Dispatcher.UIThread.RunJobs();

        Assert.False(combo.IsEffectivelyVisible);
        Assert.Contains(window.Find<TextBlock>(),
            t => t.IsEffectivelyVisible && t.Text?.StartsWith("So strömt die Luft") == true);
        Assert.True(Assert.Single(window.Find<ListBox>(), l => l.Name == "ProfileSwitch").IsEffectivelyVisible);
    }

    /// <summary>
    /// The position menu is a new list once the selected fan turned: the menu that was open before must show it, not the
    /// list its presenter got first - otherwise "Not connected" would stay offered for a fan that turns.
    /// </summary>
    [AvaloniaFact]
    public void Onboarding_PositionChip_DropsNotConnected_OnceTheSelectedFanTurned_AlsoInAMenuOpenedBefore()
    {
        MenuFlyoutPresenter? presenter = null;
        using IDisposable loaded = Control.LoadedEvent.AddClassHandler<MenuFlyoutPresenter>((p, _) => presenter = p);
        var (ctrl, window) = ShowWizard();
        MonitorSnapshot Snapshot(double header) => new(
            "test",
            [new SensorReading("temp1", "CPU", SensorKind.Temperature, "°C", 50)],
            [new FanReading("f1", "Header", header, 0, CanControl: true), new FanReading("f2", "Rear", 800, 90, CanControl: true)],
            AppConfig.Empty);
        ctrl.Apply(Snapshot(0), fresh: true);
        ctrl.CurrentStep = OnboardingStep.Fans;
        ctrl.SelectedFan = ctrl.Fans[0];
        Dispatcher.UIThread.RunJobs();
        Button chip = Assert.Single(window.Find<Button>(), b => b.Name == "PositionChip");
        var menu = (Avalonia.Controls.Primitives.PopupFlyoutBase)chip.Flyout!;

        menu.ShowAt(chip);
        Dispatcher.UIThread.RunJobs();
        Assert.NotNull(presenter);
        Assert.Contains(presenter.Items.OfType<MenuChoice>(), m => m.Header == "Nicht angeschlossen");
        menu.Hide();
        Dispatcher.UIThread.RunJobs();

        ctrl.Apply(Snapshot(700), fresh: true);
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(ctrl.PositionMenu, m => m.Header == "Nicht angeschlossen");
        menu.ShowAt(chip);
        Dispatcher.UIThread.RunJobs();

        Assert.True(menu.IsOpen);
        Assert.Contains(presenter.Items.OfType<MenuChoice>(), m => m.Header == "Ohne Position");
        Assert.DoesNotContain(presenter.Items.OfType<MenuChoice>(), m => m.Header == "Nicht angeschlossen");
        menu.Hide();
    }

    [AvaloniaFact]
    public void Onboarding_PrimarySensorChip_OpensItsMenu_AndAPickSelectsTheSensor()
    {
        var (ctrl, window) = ShowWizard();
        ctrl.Apply(new MonitorSnapshot(
            "test",
            [
                new SensorReading("temp1", "CPU", SensorKind.Temperature, "°C", 50),
                new SensorReading("temp2", "GPU", SensorKind.Temperature, "°C", 61.5),
            ],
            [new FanReading("f1", "Case Fan", 900, 100, CanControl: true)],
            AppConfig.Empty), fresh: true);
        ctrl.CurrentStep = OnboardingStep.Airflow;
        Dispatcher.UIThread.RunJobs();
        Button chip = Assert.Single(window.Find<Button>(), b => b.Name == "PrimarySensorChip");
        Assert.Contains(chip.Find<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "CPU");
        Assert.Contains(chip.Find<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "50.0 °C");

        chip.Flyout!.ShowAt(chip); // Opening builds the menu with the live values
        Dispatcher.UIThread.RunJobs();
        Assert.True(((Avalonia.Controls.Primitives.PopupFlyoutBase)chip.Flyout).IsOpen);
        MenuChoice gpu = Assert.Single(ctrl.PrimarySensorMenu, m => m.Header == "GPU");
        Assert.Equal("61.5 °C", gpu.Detail);
        gpu.Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("temp2", ctrl.SelectedPrimarySensor?.Id);
        Assert.Contains(chip.Find<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "GPU");
    }

    [AvaloniaFact]
    public void Onboarding_ProfileListBox_SelectionUpdatesController()
    {
        var (ctrl, window) = ShowWizard();
        ctrl.CurrentStep = OnboardingStep.Airflow;
        Dispatcher.UIThread.RunJobs();

        ListBox profiles = Assert.Single(window.Find<ListBox>(), l => l.Name == "ProfileList");
        ProfileOption performance = ctrl.ProfileOptions.Single(p => p.Id == "performance");

        profiles.SelectedItem = performance; // View → Controller (echtes Zwei-Wege-Binding)
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("performance", ctrl.SelectedProfileId);
    }

    /// <summary>The profiles are radio rows (the picked one not on the accent fill), and "Skip" does not look disabled.</summary>
    [AvaloniaFact]
    public void Onboarding_ProfileList_IsARadioList_AndSkipReadsAsAButton()
    {
        var (ctrl, window) = ShowWizard();
        ctrl.CurrentStep = OnboardingStep.Airflow;
        Dispatcher.UIThread.RunJobs();

        ListBox profiles = Assert.Single(window.Find<ListBox>(), l => l.Name == "ProfileList");
        Assert.Contains("choiceList", profiles.Classes);
        Assert.Equal(ctrl.ProfileOptions.Count, profiles.GetVisualDescendants().OfType<Ellipse>().Count(e => e.Classes.Contains("radio")));

        Button skip = Nav(window, Localizer.Instance["Onboarding.SkipWizard"]);
        Assert.Contains("quiet", skip.Classes);
        Assert.Equal(ResourceColor(window, "TextMuted"), ColorOf(skip.Foreground));
    }

    /// <summary>Identify is a chip beside the hardware address, so the selected fan's card does not grow by a wrapped button row.</summary>
    [AvaloniaFact]
    public void Onboarding_FansStep_IdentifySitsBesideTheAddress()
    {
        var (ctrl, window) = ShowWizard();
        ctrl.Apply(ThreeFans(), fresh: true);
        ctrl.CurrentStep = OnboardingStep.Fans;
        ctrl.SelectedFan = ctrl.Fans[1];
        Dispatcher.UIThread.RunJobs();

        Button identify = Assert.Single(window.Find<Button>(), b => b.Name == "IdentifyChip");
        TextBlock address = Assert.Single(window.Find<TextBlock>(), t => t.Text == "f2");
        Assert.Same(ctrl.Fans[1].IdentifyCommand, identify.Command);
        Assert.Same(address.Parent, identify.Parent);
        Assert.True(identify.IsEffectivelyVisible);
    }

    /// <summary>
    /// Eight fans on the fans step at the window's own size (880 × 780), in German: the list beside the case shows every
    /// one without scrolling - the selected fan's card below it does not wrap a button row any more.
    /// </summary>
    [AvaloniaFact]
    public void Onboarding_FansStep_EightFans_FitTheListWithoutScrolling()
    {
        var (ctrl, window) = ShowWizard();
        ctrl.Apply(new MonitorSnapshot(
            "test",
            [new SensorReading("k10temp/temp1", "Tctl", SensorKind.Temperature, "°C", 50)],
            [.. Enumerable.Range(1, 8).Select(i => new FanReading($"nct6798/pwm{i}", $"Fan {i}", 900, 100, CanControl: true))],
            AppConfig.Empty), fresh: true);
        ctrl.CurrentStep = OnboardingStep.Fans;
        Dispatcher.UIThread.RunJobs();
        for (int i = 0; i < 4; i++)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }

        ListBox list = Assert.Single(window.Find<ListBox>(), l => l.Name == "FanList");
        ScrollViewer scroller = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        Assert.True(scroller.Extent.Height <= scroller.Viewport.Height + 0.5,
            $"The list scrolls: {scroller.Extent.Height} in {scroller.Viewport.Height}");
    }

    private static Color ResourceColor(OnboardingWindow w, string key)
    {
        Assert.True(w.TryFindResource(key, w.ActualThemeVariant, out object? value), $"Resource '{key}' missing.");
        return Assert.IsAssignableFrom<ISolidColorBrush>(value).Color;
    }

    private static Color ColorOf(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    [AvaloniaFact]
    public void Onboarding_StepIndicator_HiddenOnWelcome_StylesDoneAndCurrent()
    {
        var (ctrl, window) = ShowWizard();
        ItemsControl indicator = window.Find<ItemsControl>().Single(i => ReferenceEquals(i.ItemsSource, ctrl.Steps));

        Assert.False(indicator.IsVisible);
        Assert.Contains(window.Find<TextBlock>(),
            t => t.IsEffectivelyVisible && t.Text == "Drei Schritte: Lüfter, Airflow & Profil, Fertig.");

        ctrl.CurrentStep = OnboardingStep.Airflow;
        Dispatcher.UIThread.RunJobs();

        // The Classes.done/current bindings must reach the window styles: accent bars up to the current step,
        // the current label brightest and semibold, done labels dimmer, the rest faint.
        Assert.True(indicator.IsVisible);
        List<Border> bars = indicator.Find<Border>().Where(b => b.Classes.Contains("stepBar")).ToList();
        List<TextBlock> labels = indicator.Find<TextBlock>().Where(t => t.Classes.Contains("stepLabel")).ToList();
        Color accent = ResourceColor(window, "Accent"), track = ResourceColor(window, "ControlTrack");
        Assert.Equal(new[] { accent, accent, track }, bars.Select(b => ColorOf(b.Background)));
        Assert.Equal(new[] { "1 · Lüfter", "2 · Airflow & Profil", "3 · Fertig" }, labels.Select(t => t.Text));
        Assert.Equal(new[] { FontWeight.Normal, FontWeight.SemiBold, FontWeight.Normal }, labels.Select(t => t.FontWeight));
        Assert.Equal(
            new[] { ResourceColor(window, "TextSecondary"), ResourceColor(window, "TextPrimary"), ResourceColor(window, "TextFaint") },
            labels.Select(t => ColorOf(t.Foreground)));

        // The steps are the navigation: a click on „Lüfter" goes there, „Fertig" is locked until saved.
        List<Button> steps = indicator.Find<Button>().ToList();
        Assert.False(steps[2].IsEffectivelyEnabled);
        steps[0].Command!.Execute(steps[0].CommandParameter);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(OnboardingStep.Fans, ctrl.CurrentStep);

        ctrl.CurrentStep = OnboardingStep.Welcome; // Back from the first step
        Dispatcher.UIThread.RunJobs();
        Assert.False(indicator.IsVisible);
    }

    [AvaloniaFact]
    public void Onboarding_CalibrationCard_StartStopAndAgain_NavigationLockedWhileItRuns()
    {
        var (ctrl, window) = ShowWizard();
        FanReading fan = new("f1", "CPU Fan", 900, 100, CanControl: true);
        var snapshot = new MonitorSnapshot(
            "test", [new SensorReading("k10temp/temp1", "Tctl", SensorKind.Temperature, "°C", 50)], [fan], AppConfig.Empty,
            Connected: true);
        ctrl.Apply(snapshot, fresh: true);
        ctrl.CurrentStep = OnboardingStep.Fans;
        Dispatcher.UIThread.RunJobs();
        // The card's button - the selected fan's own „Kalibrieren" sits in its detail.
        Button calibrate = window.Find<Button>().Single(b => (b.Content as string) == "Kalibrieren" && b.Name != "CalibrateFanButton");
        Button stop = Nav(window, "Abbrechen");
        Button again = Nav(window, "Neu kalibrieren");
        Assert.True(calibrate.IsEffectivelyVisible);
        Assert.False(stop.IsEffectivelyVisible || again.IsEffectivelyVisible);
        TextBlock duration = window.Find<TextBlock>().Single(t => t.Text == "Das dauert einige Minuten, und die Lüfter werden dabei kurz laut.");
        Assert.True(duration.IsEffectivelyVisible); // said before the start ...

        Task run = ctrl.CalibrateAllCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(ctrl.IsCalibrating);
        Assert.False(calibrate.IsEffectivelyVisible);
        Assert.True(stop.IsEffectivelyVisible);
        Assert.True(duration.IsEffectivelyVisible); // ... and while it runs
        Assert.False(Nav(window, "Zurück").IsEffectivelyEnabled);
        Assert.False(Nav(window, "Weiter").IsEffectivelyEnabled);

        ctrl.Apply(snapshot with
        {
            Calibration = new CalibrationStatus("f1", CalibrationPhase.Done, 0, 0, Running: false, Done: true, StartPwm: 96, FailReason: null),
        }, fresh: true);
        while (!run.IsCompleted)
            Dispatcher.UIThread.RunJobs(); // the sequence resumes through the dispatcher

        Assert.False(ctrl.IsCalibrating);
        Assert.True(again.IsEffectivelyVisible);
        Assert.False(calibrate.IsEffectivelyVisible || stop.IsEffectivelyVisible);
        Assert.False(duration.IsEffectivelyVisible);
        Assert.True(Nav(window, "Weiter").IsEffectivelyEnabled);
    }

    // Three controllable fans f1..f3; with an id, that fan's calibration reports done - the sequence goes on.
    private static MonitorSnapshot ThreeFans(string? calibratedFanId = null) => new(
        "test",
        [new SensorReading("k10temp/temp1", "Tctl", SensorKind.Temperature, "°C", 50)],
        [.. Enumerable.Range(1, 3).Select(i => new FanReading($"f{i}", $"Fan {i}", 900, 100, CanControl: true))],
        AppConfig.Empty)
    {
        Calibration = calibratedFanId is null ? null
            : new CalibrationStatus(calibratedFanId, CalibrationPhase.Done, 0, 0, Running: false, Done: true, StartPwm: 96, FailReason: null),
    };

    // The wizard on the fans step with „Calibrate" started: the first fan is being measured.
    private static (OnboardingController ctrl, OnboardingWindow window) CalibratingThreeFans()
    {
        var (ctrl, window) = ShowWizard();
        ctrl.Apply(ThreeFans(), fresh: true);
        ctrl.CurrentStep = OnboardingStep.Fans;
        Dispatcher.UIThread.RunJobs();
        _ = ctrl.CalibrateAllCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Same(ctrl.Fans[0], ctrl.SelectedFan);
        return (ctrl, window);
    }

    private static void Finish(OnboardingController ctrl, string fanId)
    {
        ctrl.Apply(ThreeFans(fanId), fresh: true);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void Onboarding_Calibrating_TheSelectionFollowsTheMeasuredFan()
    {
        var (ctrl, _) = CalibratingThreeFans();

        Finish(ctrl, "f1");
        Assert.Same(ctrl.Fans[1], ctrl.SelectedFan);
        Finish(ctrl, "f2"); // its own moves never count as the user's
        Assert.Same(ctrl.Fans[2], ctrl.SelectedFan);
        Assert.StartsWith("„Lüfter 3“ wird gerade gemessen", ctrl.CalibrationQuestion);
        Assert.Contains("Klick die Stelle", ctrl.CalibrationQuestion);
    }

    [AvaloniaFact]
    public void Onboarding_Calibrating_ANameBeingTyped_KeepsItsFan()
    {
        var (ctrl, window) = CalibratingThreeFans();
        TextBox name = Assert.Single(window.Find<TextBox>(), t => t.IsEffectivelyVisible
            && Avalonia.Automation.AutomationProperties.GetName(t) == "Name des ausgewählten Lüfters oder der Pumpe");

        name.Focus();
        window.KeyTextInput("Top");
        Dispatcher.UIThread.RunJobs();
        Finish(ctrl, "f1");
        window.KeyTextInput("Left");
        Dispatcher.UIThread.RunJobs();

        Assert.Same(ctrl.Fans[0], ctrl.SelectedFan);
        Assert.Equal("TopLeft", ctrl.Fans[0].Name);
        Assert.Equal("", ctrl.Fans[1].Name);
        // A click in the schema would place „TopLeft", so the card asks for no click on the measured fan.
        Assert.Equal($"„{ctrl.Fans[1].DisplayName}“ wird gerade gemessen: Er bleibt kurz stehen und läuft dann hoch. "
            + "Um ihn zu platzieren, wähl ihn in der Liste aus.", ctrl.CalibrationQuestion);
    }

    [AvaloniaFact]
    public void Onboarding_Calibrating_AnotherFanPicked_StaysUntilTheMeasuredOneIsPickedAgain()
    {
        var (ctrl, window) = CalibratingThreeFans();
        ListBox list = Assert.Single(window.Find<ListBox>(), l => l.Name == "FanList");

        list.SelectedItem = ctrl.Fans[2];
        Dispatcher.UIThread.RunJobs();
        Finish(ctrl, "f1");
        Assert.Same(ctrl.Fans[2], ctrl.SelectedFan);

        list.SelectedItem = ctrl.Fans[1]; // the one being measured: following resumes
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("Klick die Stelle", ctrl.CalibrationQuestion);
        Finish(ctrl, "f2");
        Assert.Same(ctrl.Fans[2], ctrl.SelectedFan);
    }

    private static MonitorSnapshot OneFan(CaseType caseType) => new(
        "test",
        [new SensorReading("k10temp/temp1", "Tctl", SensorKind.Temperature, "°C", 50)],
        [new FanReading("thinkpad/pwm1", "Fan", 2000, 128, CanControl: true)],
        AppConfig.Empty with { CaseType = caseType });

    [AvaloniaFact]
    public void Onboarding_TheWelcomeSwitch_ShowsTheSavedType_AndSetsIt()
    {
        var (ctrl, window) = ShowWizard();
        ctrl.Apply(OneFan(CaseType.Server), fresh: true);
        Dispatcher.UIThread.RunJobs();
        ListBox types = window.Find<ListBox>().Single(l => l.Name == "CaseTypeSwitch");

        Assert.Equal(CaseType.Server, ctrl.CaseType); // building the switch writes nothing back
        Assert.Equal(1, types.SelectedIndex);
        types.SelectedIndex = 2;
        Assert.Equal(CaseType.Laptop, ctrl.CaseType);
    }

    [AvaloniaFact]
    public void Onboarding_BuiltOnAFilledController_TheSwitchesWriteNothingBack()
    {
        // Built after the snapshot: a switch that selected its first item on build would write Tower, or the CPU fan.
        var ctrl = new OnboardingController(_ => Task.CompletedTask, () => Task.CompletedTask, _ => Task.FromResult(true), () => { });
        ctrl.Apply(OneFan(CaseType.Server), fresh: true);
        ctrl.SelectedFan!.Location = FanLocationOption.For(FanLocation.GpuCooler);
        var window = new OnboardingWindow { DataContext = ctrl };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(CaseType.Server, ctrl.CaseType);
        Assert.Equal(FanLocation.GpuCooler, ctrl.SelectedFan.Location.Value);
        // The fans step builds its switch only once shown - in a laptop, on a fan that sits at the GPU.
        ctrl.SelectedCaseTypeOption = ctrl.CaseTypeOptions.Single(o => o.Value == CaseType.Laptop);
        ctrl.CurrentStep = OnboardingStep.Fans;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, window.Find<ListBox>().Single(l => l.Name == "CoolsSwitch").SelectedIndex);
        Assert.Equal(FanLocation.GpuCooler, ctrl.SelectedFan.Location.Value);
    }

    [AvaloniaFact]
    public void Onboarding_Laptop_AsksWhatAFanCools_WithoutSchemaOrBalance()
    {
        var (ctrl, window) = ShowWizard();
        ctrl.Apply(OneFan(CaseType.Laptop), fresh: true);
        ctrl.CurrentStep = OnboardingStep.Fans;
        Dispatcher.UIThread.RunJobs();

        Assert.DoesNotContain(window.Find<CaseSchemaView>(), v => v.IsEffectivelyVisible);
        Assert.False(window.Find<Button>().Single(b => b.Name == "PositionChip").IsEffectivelyVisible);
        ListBox cools = window.Find<ListBox>().Single(l => l.Name == "CoolsSwitch");
        Assert.True(cools.IsEffectivelyVisible);
        Assert.Equal(2, cools.SelectedIndex); // no position yet: both
        cools.SelectedIndex = 0;
        Assert.Equal(FanLocation.CpuCooler, ctrl.SelectedFan!.Location.Value);
        Assert.True(window.Find<Button>().Single(b => b.Name == "CalibrateFanButton").IsEffectivelyVisible);

        ctrl.CurrentStep = OnboardingStep.Airflow;
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(window.Find<CaseSchemaView>(), v => v.IsEffectivelyVisible);
        Assert.DoesNotContain(window.Find<AirflowBalanceCard>(), v => v.IsEffectivelyVisible);
        Assert.Contains(window.Find<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "Profil" && t.Classes.Contains("wzTitle"));
    }

    /// <summary>
    /// Skip closes the window from code (the main window does on the controller's close): that close must not run Skip a
    /// second time - its save, built without OnboardingCompleted, would replace the first one.
    /// </summary>
    [AvaloniaFact]
    public async Task Skip_ClosesTheWindow_AndSavesOnce()
    {
        var sent = new List<AppConfig>();
        OnboardingWindow? window = null;
        var ctrl = new OnboardingController(_ => Task.CompletedTask, () => Task.CompletedTask,
            cfg => { sent.Add(cfg); return Task.FromResult(true); },
            () => { OnboardingWindow? open = window; window = null; open?.Close(); }); // as the main window: once
        OnboardingWindow shown;
        window = shown = new OnboardingWindow { DataContext = ctrl };
        shown.Show();
        ctrl.Apply(new MonitorSnapshot("", [], [], AppConfig.Empty, Connected: true), fresh: true);
        Dispatcher.UIThread.RunJobs();

        await ctrl.SkipCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(Assert.Single(sent).OnboardingCompleted);
        Assert.False(shown.IsVisible);
    }

    /// <summary>
    /// On opening the window shrinks to the screen's working area even below its minimum: a minimum kept above the usable
    /// height (1366×768 at 150 %) would hold it past the screen. The headless screen's working area is 1280 px high, so a
    /// minimum above that stands in for the small screen.
    /// </summary>
    [AvaloniaFact]
    public void Onboarding_FitsTheWorkingArea_EvenBelowItsMinimumHeight()
    {
        var ctrl = new OnboardingController(_ => Task.CompletedTask, () => Task.CompletedTask, _ => Task.FromResult(true), () => { });
        var window = new OnboardingWindow { DataContext = ctrl, Height = 1400, MinHeight = 1350 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        PixelRect area = window.Screens.Primary!.WorkingArea;
        Assert.True(area.Height < 1350, $"the headless working area grew to {area.Height}");
        Assert.True(window.ClientSize.Height * window.DesktopScaling <= area.Height, $"{window.ClientSize.Height} in {area.Height}");
        window.Close();
    }

    /// <summary>
    /// Fitted to a small screen (1366×768 at 150 % leaves about 440 px of client height) every step still shows its
    /// navigation inside the window - the steps scroll, the buttons stay.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(OnboardingStep.Welcome)]
    [InlineData(OnboardingStep.Fans)]
    [InlineData(OnboardingStep.Airflow)]
    [InlineData(OnboardingStep.Done)]
    public void Onboarding_FittedToASmallScreen_EveryStepKeepsItsNavigationInside(OnboardingStep step)
    {
        var (ctrl, window) = ShowWizard();
        window.MinHeight = 440;
        window.Height = 440;
        ctrl.Apply(new MonitorSnapshot(
            "test",
            [new SensorReading("k10temp/temp1", "Tctl", SensorKind.Temperature, "°C", 50)],
            Enumerable.Range(1, 4)
                .Select(i => new FanReading($"nct6798/pwm{i}", $"Fan {i}", 900, 100, CanControl: true))
                .ToArray(),
            AppConfig.Empty, Connected: true), fresh: true);
        ctrl.CurrentStep = step;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(440, window.ClientSize.Height);
        List<Button> nav = window.Find<Button>()
            .Where(b => b.IsEffectivelyVisible && b.Content is "Weiter" or "Zurück" or "Fertigstellen" or "Einrichtung überspringen")
            .ToList();
        Assert.NotEmpty(nav);
        Assert.All(nav, b =>
        {
            Point bottom = b.TranslatePoint(new Point(0, b.Bounds.Height), window) ?? throw new InvalidOperationException();
            Assert.True(bottom.Y <= window.ClientSize.Height, $"{step}: „{b.Content}“ ends at {bottom.Y:0} of {window.ClientSize.Height:0}");
        });
    }

    // A first run: eight fans, none placed yet - the tray under the case holds all of them.
    private static (OnboardingController ctrl, OnboardingWindow window) ShowWizardWithEightFans(OnboardingStep step)
    {
        var (ctrl, window) = ShowWizard();
        ctrl.Apply(new MonitorSnapshot(
            "test",
            [new SensorReading("k10temp/temp1", "Tctl", SensorKind.Temperature, "°C", 50)],
            Enumerable.Range(1, 8)
                .Select(i => new FanReading($"nct6798/pwm{i}", $"Fan {i}", 900, 100, CanControl: true))
                .ToArray(),
            AppConfig.Empty, Connected: true), fresh: true);
        ctrl.CurrentStep = step;
        Dispatcher.UIThread.RunJobs();
        return (ctrl, window);
    }

    /// <summary>
    /// The window is fixed at 880×780: the welcome page and the fans step must fit without scrolling - there the case
    /// and the fan list give up height, or the tray of unplaced fans under the case is cut off.
    /// The headless text stub measures text wider than real fonts (more line wraps), so this errs on the strict side.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(OnboardingStep.Welcome)]
    [InlineData(OnboardingStep.Fans)]
    public void Onboarding_FixedWindow_StepFitsWithoutScrolling(OnboardingStep step)
    {
        var (_, window) = ShowWizardWithEightFans(step);

        // The step's own, not one from a control template (a list box, a text box).
        ScrollViewer content = Assert.Single(window.Find<ScrollViewer>(),
            s => s.IsEffectivelyVisible && s.TemplatedParent is null);
        double contentHeight = Assert.IsAssignableFrom<Control>(content.Content).DesiredSize.Height;
        Assert.True(content.Viewport.Height > 0);
        Assert.True(contentHeight <= content.Viewport.Height,
            $"{step}: content {contentHeight:0} px, room {content.Viewport.Height:0} px");
    }

    /// <summary>
    /// The case gives up height while the window is short (a small screen shrinks it, FitOnScreen) and takes it back
    /// once there is room again - the step's content changes the same way while a calibration runs and ends.
    /// </summary>
    [AvaloniaFact]
    public void Onboarding_FansStep_TheCaseFollowsTheRoom()
    {
        var (_, window) = ShowWizardWithEightFans(OnboardingStep.Fans);
        CaseSchemaView schema = window.FindControl<CaseSchemaView>("FansSchema")!;

        window.MinHeight = 0;
        window.Height = 600;
        Dispatcher.UIThread.RunJobs();
        Assert.True(schema.CaseHeight < 380, $"case {schema.CaseHeight:0} px");

        window.Height = 1200;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(380, schema.CaseHeight);
    }
}
