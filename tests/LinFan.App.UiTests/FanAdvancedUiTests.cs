// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LinFan.App.Controllers;
using LinFan.App.Controls;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.App.Views;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.UiTests;

/// <summary>
/// Settings › Fans › Advanced in the real window: the range slider and the steppers are bound to the row's limits, the
/// start-point hint offers to raise Min, „Control manually" turns the range into one thumb, read-only fans only get the state
/// block, and a speed sensor another fan holds is locked in „assign by hand".
/// </summary>
public class FanAdvancedUiTests
{
    private const int TabSettings = 2;

    private static MonitorSnapshot Snapshot() => new(
        "Verbunden",
        new[]
        {
            new SensorReading("hwmon0/temp1", "CPU", SensorKind.Temperature, "°C", 45.0),
            new SensorReading("hwmon0/fan1", "Fan 1", SensorKind.FanRpm, "RPM", 1180),
            new SensorReading("hwmon0/fan2", "Fan 2", SensorKind.FanRpm, "RPM", 820),
        },
        new[]
        {
            new FanReading("hwmon0/pwm1", "CPU Fan", 1180, 128, CanControl: true, ControlState: FanControlState.Curve),
            new FanReading("hwmon0/pwm2", "Front", 820, 100, CanControl: true, ControlState: FanControlState.HardwareAuto),
            new FanReading("gpu/pwm1", "GPU", 1450, 0, CanControl: false),
        },
        new AppConfig
        {
            Sensors = new[] { new SensorConfig { SensorId = "hwmon0/temp1", Name = "CPU" } },
            Fans = new[]
            {
                new FanConfig
                {
                    FanId = "hwmon0/pwm1", Name = "CPU Fan", MinPwm = 30, MaxPwm = 255,
                    Calibration = new FanCalibration { StartPwm = 46 },
                },
                new FanConfig { FanId = "hwmon0/pwm2", Name = "Front", RpmSource = "hwmon0/fan2" },
            },
        },
        Connected: true);

    private static (MainController Ctrl, MainWindow Window, FakeLiveMonitor Monitor) Show(
        MonitorSnapshot? snapshot = null)
    {
        var monitor = new FakeLiveMonitor(snapshot ?? Snapshot());
        var ctrl = UiTestHelpers.NewController(monitor);
        var window = new MainWindow(ctrl) { Height = 1400 };
        window.Show();
        UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady);
        Assert.Single(window.Find<TabControl>()).SelectedIndex = TabSettings;
        ctrl.Settings.SelectedSectionItem = ctrl.Settings.Sections.Single(s => s.Section == SettingsSection.Fans);
        foreach (FanAssignRow f in ctrl.Editor.Fans)
            f.ShowAdvanced = true;
        Dispatcher.UIThread.RunJobs();
        return (ctrl, window, monitor);
    }

    private static FanAssignRow Fan(MainController ctrl, string id) => ctrl.Editor.Fans.Single(f => f.FanId == id);

    private static T InRow<T>(MainWindow window, FanAssignRow row, Func<T, bool>? where = null) where T : Control =>
        window.Find<T>().Single(c => c.DataContext == row && c.IsEffectivelyVisible && (where?.Invoke(c) ?? true));

    /// <summary>
    /// The „Advanced" header takes a click across the whole row it sits in - also in the row's padding at the far left and
    /// right, where Fluent's shrink of a pressed button used to lose the release - while its text stays in line with the
    /// row's content.
    /// </summary>
    [AvaloniaFact]
    public void AdvancedHeader_TakesClicksAcrossTheWholeRow()
    {
        var (ctrl, window, _) = Show();
        FanAssignRow cpu = Fan(ctrl, "hwmon0/pwm1");
        cpu.ShowAdvanced = false;
        ToggleButton header = InRow<ToggleButton>(window, cpu, t => t.Name == "AdvancedToggle");
        Border row = header.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("deviceRow"));
        Settle(row);

        TextBlock title = header.Find<TextBlock>().First();
        Button grip = InRow<Button>(window, cpu, b => b.Classes.Contains("grip"));
        Assert.Equal(grip.TranslatePoint(default, row)!.Value.X, title.TranslatePoint(default, row)!.Value.X); // the row's inset
        double y = header.TranslatePoint(new Point(0, header.Bounds.Height / 2), row)!.Value.Y;
        void ClickRowAt(double x)
        {
            // Until the panel has finished folding, the list below scrolls the row; pointer input hit-tests the rendered
            // scene, not the layout.
            Settle(row);
            header.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame();
            Point at = row.TranslatePoint(new Point(x, y), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame(); // the pressed look is on screen before the release
            Assert.True(header.IsPressed);
            Assert.True(header.RenderTransform?.Value.IsIdentity ?? true); // not shrunk away from the row's ends
            window.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        ClickRowAt(2); // far left, in the row's padding
        Assert.True(cpu.ShowAdvanced);
        ClickRowAt(row.Bounds.Width - 2); // far right
        Assert.False(cpu.ShowAdvanced);
    }

    // Lets the fold animations run out: the row's height stays the same over a few frames.
    private static void Settle(Control row)
    {
        double last = -1;
        int same = 0;
        for (int i = 0; i < 200 && same < 3; i++)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
            same = row.Bounds.Height == last ? same + 1 : 0;
            last = row.Bounds.Height;
        }
    }

    /// <summary>The position header's „stop at 0 %" has a label: a gap between box and text, like any labelled check box.</summary>
    [AvaloniaFact]
    public void SectionSilentStop_KeepsTheGapBetweenBoxAndLabel()
    {
        var (_, window, _) = Show();
        CheckBox labelled = window.Find<CheckBox>().First(c => c.Name == "SectionSilentStop");
        CheckBox plain = window.Find<CheckBox>().First(c => !c.Classes.Contains("triState") && c.Content is not null);

        Assert.True(labelled.Padding.Left > 0);
        Assert.Equal(plain.Padding.Left, labelled.Padding.Left);
    }

    [AvaloniaFact]
    public void RangeSlider_AndSteppers_AreBoundToTheLimits_WithTheStartPointMarked()
    {
        var (ctrl, window, _) = Show();
        FanAssignRow cpu = Fan(ctrl, "hwmon0/pwm1");
        RangeSlider range = InRow<RangeSlider>(window, cpu);

        Assert.Equal(cpu.MinPercent, range.LowerValue);
        Assert.Equal(100, range.UpperValue);
        Assert.Equal(18, range.Marker);

        range.SetCurrentValue(RangeSlider.UpperValueProperty, 80d); // as a drag does
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(80, cpu.MaxPercent);

        NumericUpDown max = InRow<NumericUpDown>(window, cpu, n => n.Minimum > 0);
        Assert.Equal(80, max.Value);
        Assert.True(cpu.MinPercent < 18);
        Assert.Equal(18, max.Minimum); // the max stepper cannot go below the start point (nor below min)

        range.SetCurrentValue(RangeSlider.UpperValueProperty, 5d); // dragged below the start point
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(18, cpu.MaxPercent);
        Assert.Equal(18, range.UpperValue); // the thumb snaps back to it
    }

    [AvaloniaFact]
    public void BelowStartHint_Shows_AndItsButtonRaisesMin()
    {
        var (ctrl, window, _) = Show();
        FanAssignRow cpu = Fan(ctrl, "hwmon0/pwm1");
        Grid hint = InRow<Grid>(window, cpu, g => g.Name == "StartHint");

        Button raise = hint.Find<Button>().Single(b => b.Command == cpu.RaiseToStartCommand); // beside „stop at 0 %"
        Assert.Equal("Min auf 18 % setzen", raise.Content);
        raise.Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(46, cpu.MinPwm);
        Assert.False(hint.IsEffectivelyVisible);
    }

    /// <summary>
    /// The daemon's calibration check reaches the fan in the settings, not only the overview: a warning in place of the
    /// „calibrated" badge, the overview's finding above the test while „Advanced" is open and in the row while it is
    /// closed - and both go once the fan fits again.
    /// </summary>
    [AvaloniaFact]
    public void CalibrationMismatch_ShowsAtTheFan_WithAdvancedOpenOrClosed()
    {
        var (ctrl, window, monitor) = Show();
        FanAssignRow cpu = Fan(ctrl, "hwmon0/pwm1");
        MonitorSnapshot fits = monitor.Current;
        ItemsControl inRow = window.Find<ItemsControl>().Single(i => i.DataContext == cpu && i.Name == "FanFindings");
        ItemsControl atTest = window.Find<ItemsControl>().Single(i => i.DataContext == cpu && i.Name == "FanFindingsAdvanced");
        PathIcon badge = window.Find<PathIcon>().Single(i => i.DataContext == cpu && i.Name == "CalibrationMismatchBadge");
        Assert.False(inRow.IsEffectivelyVisible);
        Assert.False(atTest.IsEffectivelyVisible);
        Assert.False(badge.IsEffectivelyVisible);

        monitor.Current = fits with
        {
            Fans = fits.Fans.Select(f => f.Id == cpu.FanId ? f with { CalibrationMismatch = CalibrationMismatch.Slower } : f).ToArray(),
        };
        UiTestHelpers.PumpUntil(() => cpu.HasCalibrationMismatch);
        Dispatcher.UIThread.RunJobs();

        const string Slower = "CPU Fan dreht deutlich langsamer, als die Kalibrierung erwarten lässt - wurde der Lüfter getauscht? Neu kalibrieren empfohlen.";
        Assert.True(atTest.IsEffectivelyVisible); // „Advanced" is open
        Assert.False(inRow.IsEffectivelyVisible);
        Assert.Equal(Slower, atTest.Find<TextBlock>().Single().Text);
        Assert.True(badge.IsEffectivelyVisible);
        Assert.Equal(Slower, ToolTip.GetTip(badge)); // the finding's own text
        Assert.DoesNotContain(window.Find<PathIcon>(), i => i.DataContext == cpu && i.IsEffectivelyVisible
            && ToolTip.GetTip(i) is string tip && tip == cpu.CalibrationBadgeHint);
        Assert.True(InRow<Button>(window, cpu, b => b.Name == "CalibrateButton").IsEffectivelyEnabled);

        cpu.ShowAdvanced = false;
        Dispatcher.UIThread.RunJobs();
        Assert.True(inRow.IsEffectivelyVisible);
        Assert.Equal(Slower, inRow.Find<TextBlock>().Single().Text);

        // Identified now: the overview drops the notice of a fan a device action drives - the row's warning goes with it.
        monitor.Current = fits with
        {
            Fans = fits.Fans.Select(f => f.Id == cpu.FanId
                ? f with { CalibrationMismatch = CalibrationMismatch.Slower, ControlState = FanControlState.Identifying }
                : f).ToArray(),
        };
        UiTestHelpers.PumpUntil(() => !cpu.HasCalibrationMismatch);
        Dispatcher.UIThread.RunJobs();
        Assert.False(badge.IsEffectivelyVisible);
        Assert.False(inRow.IsEffectivelyVisible);
        Assert.False(cpu.ShowsCalibratedBadge); // no green check meanwhile: the finding is still true
        Assert.Equal(("passt nicht mehr", StatusTone.Muted), (cpu.CalibrationChipText, cpu.CalibrationChipTone));

        monitor.Current = fits;
        UiTestHelpers.PumpUntil(() => !cpu.HasCalibrationMismatch);
        Dispatcher.UIThread.RunJobs();
        Assert.False(inRow.IsEffectivelyVisible);
        Assert.False(badge.IsEffectivelyVisible);
    }

    /// <summary>
    /// A fan tested by hand that stands gets the overview's standstill finding right above the test, named as the row is
    /// named now; offline the finding goes, as in the overview - it could be stale.
    /// </summary>
    [AvaloniaFact]
    public void AStandingFan_ShowsTheStandstillInItsRow_UntilTheServiceIsGone()
    {
        var (ctrl, window, monitor) = Show();
        FanAssignRow cpu = Fan(ctrl, "hwmon0/pwm1");
        MonitorSnapshot fits = monitor.Current;
        ItemsControl findings = window.Find<ItemsControl>().Single(i => i.DataContext == cpu && i.Name == "FanFindingsAdvanced");
        cpu.Name = "Heck"; // not saved yet

        monitor.Current = fits with
        {
            Fans = fits.Fans.Select(f => f.Id == cpu.FanId
                ? f with { Rpm = 0, Pwm = 222, ManualOverride = true, ControlState = FanControlState.Manual }
                : f).ToArray(),
        };
        UiTestHelpers.PumpUntil(() => cpu.HasFindings);
        Dispatcher.UIThread.RunJobs();

        Assert.True(findings.IsEffectivelyVisible);
        Assert.Equal("Heck meldet 0 RPM bei 87 % - steht der Lüfter?", findings.Find<TextBlock>().Single().Text);
        PathIcon icon = findings.Find<PathIcon>().Single(); // the overview's icon styles reach the fans section
        Assert.NotNull(icon.Data);
        Assert.Equal(13, icon.Width);

        monitor.Current = MonitorSnapshot.Unavailable("getrennt", ConnectionProblem.Unreachable);
        UiTestHelpers.PumpUntil(() => !cpu.HasFindings);
        Dispatcher.UIThread.RunJobs();
        Assert.False(findings.IsEffectivelyVisible);
    }

    /// <summary>
    /// „Control manually" in the power range block: on, the same track - same width, same scale - holds one thumb for the
    /// fan's power, starting where the fan runs, keyboard-reachable and named, while the range stays put and its steppers
    /// are read-only; the live speed beside it turns to the accent. Off brings the two range thumbs back and hands the fan to its curve; so does
    /// collapsing „Advanced".
    /// </summary>
    [AvaloniaFact]
    public void ManualSwitch_TurnsTheRangeIntoOneThumb_AndOffOrCollapsingLetsGo()
    {
        var (ctrl, window, monitor) = Show();
        FanAssignRow cpu = Fan(ctrl, "hwmon0/pwm1");
        ToggleSwitch manual = InRow<ToggleSwitch>(window, cpu, t => t.Name == "ManualSwitch");
        RangeSlider range = InRow<RangeSlider>(window, cpu, r => r.Name == "PowerRange");
        StackPanel rpm = window.Find<StackPanel>().Single(p => p.DataContext == cpu && p.Name == "LiveRpm");
        TextBlock speed = rpm.Find<TextBlock>().First();
        double trackWidth = range.Bounds.Width;
        NumericUpDown min = InRow<NumericUpDown>(window, cpu, n => n.Value == cpu.MinPercent);
        (double Lower, double Upper) limits = (range.LowerValue, range.UpperValue);
        Assert.False(range.IsSingleValue);
        Assert.False(range.Focusable); // the range's keyboard path are the steppers
        Assert.Equal("1180", speed.Text); // the live speed beside the range either way
        Assert.DoesNotContain("manual", speed.Classes);
        Assert.Contains(window.Find<StackPanel>().Single(p => p.DataContext == cpu && p.Name == "LivePercent").Find<TextBlock>(),
            t => t.Text == "Leistung jetzt"); // the power beside it is named as well
        Assert.Equal("Manuell steuern", AutomationProperties.GetName(manual));
        Assert.Equal("Leistungsbereich", AutomationProperties.GetName(range));
        Button raise = InRow<Button>(window, cpu, b => b.Name == "RaiseToStartButton");
        ToggleSwitch stop = InRow<ToggleSwitch>(window, cpu, t => t.Name == "SilentStopSwitch");
        bool stopCouldMove = stop.IsEffectivelyEnabled;
        Assert.True(raise.IsEffectivelyEnabled);
        Assert.Null(ToolTip.GetTip(raise));

        manual.IsChecked = true;
        Dispatcher.UIThread.RunJobs();

        Assert.True(cpu.Manual.IsActive);
        Assert.True(range.IsSingleValue);
        Assert.Equal(50, range.Value); // pwm 128 ≈ 50 % - where the fan already ran
        Assert.Contains("manual", speed.Classes); // in the accent while by hand
        Assert.Equal(trackWidth, range.Bounds.Width); // the same track, the same scale
        Assert.False(min.IsEffectivelyEnabled);
        // What changes the range holds still as well, saying why; the warning itself stays.
        const string SwitchOffFirst = "Schalte „Manuell steuern“ erst aus.";
        Assert.False(raise.IsEffectivelyEnabled);
        Assert.Equal(SwitchOffFirst, ToolTip.GetTip(raise));
        Assert.True(InRow<Grid>(window, cpu, g => g.Name == "StartHint").IsEffectivelyVisible);
        Assert.False(stop.IsEffectivelyEnabled);
        Assert.Equal(SwitchOffFirst, ToolTip.GetTip(stop));
        UiTestHelpers.PumpUntil(() => monitor.ManualCalls.Count > 0);
        Assert.All(monitor.ManualCalls, c => Assert.Equal(("hwmon0/pwm1", (byte)128), c));

        Assert.True(range.Focusable);
        Assert.Equal("Leistung von Hand", AutomationProperties.GetName(range));
        range.Focus();
        range.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.PageUp });
        range.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(61, cpu.Manual.Percent);
        Assert.Equal(limits, (range.LowerValue, range.UpperValue)); // the range is not what moves
        UiTestHelpers.PumpUntil(() => monitor.ManualCalls[^1] == ("hwmon0/pwm1", PwmScale.ToPwm(61)));

        manual.IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(cpu.Manual.IsActive);
        Assert.False(range.IsSingleValue);
        Assert.DoesNotContain("manual", speed.Classes);
        Assert.True(min.IsEffectivelyEnabled);
        Assert.True(raise.IsEffectivelyEnabled);
        Assert.Equal(stopCouldMove, stop.IsEffectivelyEnabled);
        Assert.Equal("Leistungsbereich", AutomationProperties.GetName(range));
        Assert.Equal(["hwmon0/pwm1"], monitor.AutoCalls);

        manual.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        cpu.ShowAdvanced = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(cpu.Manual.IsActive);
        Assert.Equal(2, monitor.AutoCalls.Count);
    }

    /// <summary>
    /// A pump driven by hand: the thumb keeps its floor - what the service writes anyway - and the hint and tooltip speak
    /// of the pump.
    /// </summary>
    [AvaloniaFact]
    public void ManualSwitch_ForAPump_KeepsItsFloor()
    {
        MonitorSnapshot plain = Snapshot();
        MonitorSnapshot pump = plain with
        {
            Config = plain.Config with
            {
                Fans = plain.Config.Fans.Select(f => f.FanId == "hwmon0/pwm1" ? f with { IsPump = true, MinPwm = 77 } : f).ToArray(),
            },
        };
        var (ctrl, window, _) = Show(snapshot: pump);
        FanAssignRow cpu = Fan(ctrl, "hwmon0/pwm1");
        Assert.True(cpu.IsPump);
        InRow<ToggleSwitch>(window, cpu, t => t.Name == "ManualSwitch").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(cpu.Manual.IsActive);
        RangeSlider range = InRow<RangeSlider>(window, cpu, r => r.Name == "PowerRange");

        range.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Home });
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(30, range.Value);
        Assert.Equal(30, cpu.Manual.Percent);
        Assert.Equal("Unter 30 % geht die Pumpe nicht - LinFan schützt sie.",
            InRow<TextBlock>(window, cpu, t => t.Name == "ManualHint").Text);
        Assert.StartsWith("Regle die Pumpe", cpu.ManualTooltip);
    }

    /// <summary>While a device action locks manual control, the switch is locked with the reason - it cannot claim „on".</summary>
    [AvaloniaFact]
    public void ManualSwitch_IsLocked_WhileEngagingIsBlocked()
    {
        var (ctrl, window, monitor) = Show();
        FanAssignRow cpu = Fan(ctrl, "hwmon0/pwm1");
        ToggleSwitch manual = InRow<ToggleSwitch>(window, cpu, t => t.Name == "ManualSwitch");
        MonitorSnapshot idle = monitor.Current;
        monitor.Current = idle with
        {
            Calibration = new CalibrationStatus("hwmon0/pwm2", LinFan.Ipc.Messages.CalibrationPhase.Measuring, 100, 800,
                Running: true, Done: false, StartPwm: null, FailReason: null),
        };
        UiTestHelpers.PumpUntil(() => cpu.Manual.EngageBlocked);
        Dispatcher.UIThread.RunJobs();

        Assert.False(manual.IsEffectivelyEnabled);
        Assert.Equal("Gesperrt, weil gerade eine Kalibrierung, Identifizierung oder Tacho-Kopplung läuft.",
            ToolTip.GetTip(manual.GetVisualParent<StackPanel>()!));
        cpu.Manual.IsActive = true; // a path around the switch is refused as well
        Dispatcher.UIThread.RunJobs();
        Assert.False(cpu.Manual.IsActive);
        Assert.False(manual.IsChecked);
        Assert.False(InRow<RangeSlider>(window, cpu, r => r.Name == "PowerRange").IsSingleValue);
        Assert.Empty(monitor.ManualCalls);
    }

    /// <summary>
    /// A row that moves to another position section is built anew. Its manual switch must not write „off" back while the
    /// fan runs by hand - that would hand the fan to its curve for a moment.
    /// </summary>
    [AvaloniaFact]
    public void ManualSwitch_KeepsManualControl_WhenTheRowMovesToAnotherSection()
    {
        var (ctrl, window, monitor) = Show();
        FanAssignRow cpu = Fan(ctrl, "hwmon0/pwm1");
        ToggleSwitch before = InRow<ToggleSwitch>(window, cpu, t => t.Name == "ManualSwitch");
        before.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(cpu.Manual.IsActive);

        ctrl.Editor.SetFanLocations(["hwmon0/pwm1"], FanLocation.CaseRearExhaust);
        Dispatcher.UIThread.RunJobs();

        ToggleSwitch after = InRow<ToggleSwitch>(window, cpu, t => t.Name == "ManualSwitch");
        Assert.NotSame(before, after);
        Assert.True(cpu.Manual.IsActive);
        Assert.True(after.IsChecked);
        Assert.True(InRow<RangeSlider>(window, cpu, r => r.Name == "PowerRange").IsSingleValue);
        Assert.Empty(monitor.AutoCalls);
    }

    [AvaloniaFact]
    public void ReadOnlyFan_GetsOnlyTheStateBlock_AndANote()
    {
        var (ctrl, window, _) = Show();
        FanAssignRow gpu = Fan(ctrl, "gpu/pwm1");

        List<Border> blocks = window.Find<Border>()
            .Where(b => b.DataContext == gpu && b.Classes.Contains("block") && b.IsEffectivelyVisible).ToList();
        Assert.Single(blocks);
        Assert.DoesNotContain(window.Find<RangeSlider>(), r => r.DataContext == gpu && r.IsEffectivelyVisible);
        Assert.Contains(window.Find<TextBlock>(), t => t.DataContext == gpu && t.IsEffectivelyVisible
            && t.Text == "Diesen Lüfter kann LinFan nur anzeigen, nicht steuern. Leistungsbereich, manuelle Steuerung und Kalibrierung gibt es deshalb nicht.");
    }

    /// <summary>The row's tone ends up as the chip's class - the colour of the dot comes from Layout.axaml.</summary>
    [AvaloniaFact]
    public void StatusChips_CarryTheirToneAsClass()
    {
        var (ctrl, window, _) = Show();
        Border Chip(FanAssignRow row, string text) => window.Find<Border>().Single(b =>
            b.DataContext == row && b.Classes.Contains("statusChip") && b.IsEffectivelyVisible
            && b.Find<TextBlock>().Any(t => t.Text == text));

        Border calibrated = Chip(Fan(ctrl, "hwmon0/pwm1"), "kalibriert");
        Assert.Contains("ok", calibrated.Classes);
        Assert.DoesNotContain("warn", calibrated.Classes);
        Assert.Contains("muted", Chip(Fan(ctrl, "hwmon0/pwm2"), "nicht kalibriert").Classes);
    }

    /// <summary>A fan under hardware auto reports no power the test could start from: a dash, and full speed on engage.</summary>
    [AvaloniaFact]
    public void HardwareAutoFan_ShowsNoPower_AndManualStartsAtFullSpeed()
    {
        var (ctrl, _, monitor) = Show();
        FanAssignRow front = Fan(ctrl, "hwmon0/pwm2");
        Assert.Null(front.Manual.LivePercent);
        Assert.Equal("-", front.Manual.ShownPercentText);

        front.Manual.IsActive = true;
        UiTestHelpers.PumpUntil(() => monitor.ManualCalls.Count > 0);

        Assert.Equal(("hwmon0/pwm2", (byte)255), monitor.ManualCalls[0]);
        front.ShowAdvanced = false;
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void AssignByHand_LocksTheSensorAnotherFanHolds()
    {
        var (ctrl, window, monitor) = Show();
        FanAssignRow cpu = Fan(ctrl, "hwmon0/pwm1");
        cpu.ShowTachChoices = true;
        Dispatcher.UIThread.RunJobs();

        ListBox list = InRow<ListBox>(window, cpu, l => l.Classes.Contains("choiceList"));
        List<ListBoxItem> items = list.Find<ListBoxItem>().ToList();
        Assert.Equal(3, items.Count); // automatic, Fan 1, Fan 2
        Assert.True(items[1].IsEffectivelyEnabled);
        Assert.False(items[2].IsEffectivelyEnabled); // Fan 2 belongs to „Front"
        Assert.Equal("belegt: Front", ((TachChoice)items[2].DataContext!).TakenText);

        Fan(ctrl, "hwmon0/pwm2").Name = "Vorn"; // renaming the holder renames the lock
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("belegt: Vorn", ((TachChoice)items[2].DataContext!).TakenText);

        FanAssignRow front = Fan(ctrl, "hwmon0/pwm2");
        front.ShowTachChoices = true;
        Dispatcher.UIThread.RunJobs();
        Assert.False(front.TachChoices[1].IsTaken);

        list.SelectedIndex = 1;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(("hwmon0/pwm1", "hwmon0/fan1"), Assert.Single(monitor.SetTachometerCalls));
        Assert.Equal("Fan 1", cpu.TachName);
        Assert.Equal("belegt: CPU Fan", front.TachChoices[1].TakenText); // the other row follows the pick
    }

    /// <summary>
    /// The "Connected" choice (fan | water pump) in the real row: on a marked fan the slider's lower bound is the 30 % floor,
    /// the switch is locked while a device action runs, with the reason as its tooltip, and un-marking gives Min back.
    /// </summary>
    [AvaloniaFact]
    public void DeviceChoice_RaisesTheSlidersFloor_AndIsLockedWhileADeviceActionRuns()
    {
        var (ctrl, window, monitor) = Show();
        FanAssignRow front = Fan(ctrl, "hwmon0/pwm2");
        RangeSlider range = InRow<RangeSlider>(window, front);
        Assert.Equal(0, range.LowerMinimum);

        front.IsPump = true;
        Dispatcher.UIThread.RunJobs();
        ListBox pump = InRow<ListBox>(window, front, l => l.Name == "DeviceSwitch");
        Assert.Equal(1, pump.SelectedIndex);
        Assert.True(pump.IsEffectivelyEnabled);
        Assert.Null(ToolTip.GetTip(pump));
        Assert.Equal(30, range.LowerMinimum);
        Assert.Equal(30, range.LowerValue);

        MonitorSnapshot idle = monitor.Current;
        monitor.Current = idle with
        {
            Calibration = new CalibrationStatus("hwmon0/pwm1", LinFan.Ipc.Messages.CalibrationPhase.Measuring, 100, 800,
                Running: true, Done: false, StartPwm: null, FailReason: null),
        };
        UiTestHelpers.PumpUntil(() => !front.CanTogglePump);
        Dispatcher.UIThread.RunJobs();
        Assert.False(pump.IsEffectivelyEnabled);
        Assert.True(ToolTip.GetShowOnDisabled(pump));
        Assert.Equal("Gesperrt, weil gerade eine Kalibrierung, Identifizierung oder Tacho-Kopplung läuft.", ToolTip.GetTip(pump));

        monitor.Current = idle;
        UiTestHelpers.PumpUntil(() => front.CanTogglePump);
        Dispatcher.UIThread.RunJobs();
        Assert.True(pump.IsEffectivelyEnabled);

        pump.SelectedIndex = 0;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, range.LowerMinimum);
        Assert.Equal(0, range.LowerValue); // the Min marking raised is given back
    }

    /// <summary>
    /// Every controllable fan offers the "Connected" choice, so a pump can be marked before anything calibrates it; a
    /// read-only fan has none.
    /// </summary>
    [AvaloniaFact]
    public void DeviceChoice_IsOfferedOnAnUnmarkedFan_NotOnAReadOnlyOne()
    {
        var (ctrl, window, _) = Show();
        FanAssignRow front = Fan(ctrl, "hwmon0/pwm2");
        FanAssignRow gpu = Fan(ctrl, "gpu/pwm1");
        Assert.DoesNotContain(window.Find<ListBox>(), l => l.Name == "DeviceSwitch" && l.DataContext == gpu && l.IsEffectivelyVisible);

        ListBox pump = InRow<ListBox>(window, front, l => l.Name == "DeviceSwitch");
        Assert.Equal(0, pump.SelectedIndex);
        Assert.True(pump.IsEffectivelyEnabled);

        FanRow overview = ctrl.Fans.Single(f => f.FanId == "hwmon0/pwm2");
        FanRow other = ctrl.Fans.First(f => f.FanId != "hwmon0/pwm2" && f.CanControl);
        Assert.True(overview.CanCalibrate);
        Assert.True(overview.CanOperate);
        Assert.True(other.CanOperate);
        Assert.True(ctrl.StartOnboardingCommand.CanExecute(null));

        pump.SelectedIndex = 1;
        Dispatcher.UIThread.RunJobs();
        Assert.True(front.IsPump);
        Assert.Equal(30, InRow<RangeSlider>(window, front).LowerMinimum);

        // Not saved yet: nothing may calibrate it or take it over by hand - the settings row, the overview, the assistant.
        string locked = Localizer.Instance["FanSections.BlockedPumpUnsaved"];
        Assert.False(front.CalibrateCommand.CanExecute(null));
        Assert.Equal(locked, front.CalibrateTooltip);
        Assert.False(overview.CanCalibrate);
        Assert.Equal(locked, overview.CalibrateTooltip);
        Assert.False(overview.CanOperate);
        Assert.False(other.CanOperate); // every fan, as in Settings › Fans
        Assert.Equal(locked, other.ManualBusyTooltip);
        Assert.False(ctrl.StartOnboardingCommand.CanExecute(null));
        Assert.Equal(locked, ctrl.StartOnboardingTooltip);

        pump.SelectedIndex = 0;
        Dispatcher.UIThread.RunJobs();
        Assert.True(overview.CanCalibrate);
        Assert.True(other.CanOperate);
        Assert.True(ctrl.StartOnboardingCommand.CanExecute(null));
    }
}
