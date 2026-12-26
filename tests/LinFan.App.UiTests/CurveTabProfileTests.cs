// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Specialized;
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
using LinFan.App.Services;
using LinFan.App.Views;
using LinFan.Core.Models;

namespace LinFan.App.UiTests;

/// <summary>
/// The curves tab separates "open in the editor" from "regulating right now": the side menu lists the profiles, a
/// click only opens one. Checked here is what lies outside the controller - the side menu's wiring (one list, one
/// highlighted row, mouse and keyboard), the banner above a profile that is not running, the curve editor's bindings
/// and where the dashboard's curves come from.
/// </summary>
public class CurveTabProfileTests
{
    private const int TabCurves = 1;

    [AvaloniaFact]
    public void ClickingAProfile_OpensTheProfileEditor_ClickingACurveComesBack()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        ProfileRow silent = controller.Editor.Profiles.Single(p => p.Id == "p-silent");

        ClickNavRow(window, i => i is ProfileNavItem p && p.Profile == silent);
        Assert.Equal(CurveTabPane.Profile, controller.Editor.Pane);
        AssertOneHighlightedRow(window, controller);

        ClickNavRow(window, i => i is CurveNavItem);
        Assert.Equal(CurveTabPane.Curve, controller.Editor.Pane);
        AssertOneHighlightedRow(window, controller);

        ClickNavRow(window, i => i is ProfileNavItem p && p.Profile == silent);
        Assert.Equal(CurveTabPane.Profile, controller.Editor.Pane);
        AssertOneHighlightedRow(window, controller);
    }

    /// <summary>
    /// Opening another profile changes the list the click came from: it must be adjusted in place - a reset in the
    /// middle of the list box's own selection change would drop the click.
    /// </summary>
    [AvaloniaFact]
    public void ClickingAnotherProfile_ExpandsIt_WithoutResettingTheList()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        var actions = new List<NotifyCollectionChangedAction>();
        controller.Editor.NavItems.CollectionChanged += (_, e) => actions.Add(e.Action);

        ClickNavRow(window, i => i is ProfileNavItem p && p.Profile.Id == "p-loud");

        Assert.Equal("p-loud", controller.Editor.SelectedProfile!.Id);
        Assert.Equal(CurveTabPane.Profile, controller.Editor.Pane);
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
        Assert.Equal(new[] { "Silent", "Loud", "Loud-Kurve", "+" }, NavLabels(controller));
        AssertOneHighlightedRow(window, controller);
    }

    [AvaloniaFact]
    public void TheAddCurveRow_NeverTakesTheSelection()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        CurveTabNavItem before = controller.Editor.SelectedNavItem!;

        ClickNavRow(window, i => i is AddCurveNavItem);

        Assert.Same(before, controller.Editor.SelectedNavItem);
        AssertOneHighlightedRow(window, controller);
        Button add = Assert.Single(window.Find<Button>(), b => b.Name == "AddCurveButton");
        Assert.True(add.Flyout!.IsOpen); // the click opened the template menu instead
        add.Flyout.Hide();
    }

    [AvaloniaFact]
    public void EnterOnTheAddCurveRow_OpensTheTemplateMenu()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        CurveTabNavItem before = controller.Editor.SelectedNavItem!;
        ListBoxItem row = window.Find<ListBoxItem>().Single(i => i.DataContext is AddCurveNavItem);
        Assert.True(row.Focus());

        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Dispatcher.UIThread.RunJobs();

        Button add = Assert.Single(window.Find<Button>(), b => b.Name == "AddCurveButton");
        Assert.True(add.Flyout!.IsOpen);
        add.Flyout.Hide();
        Assert.Same(before, controller.Editor.SelectedNavItem);
        AssertOneHighlightedRow(window, controller);
    }

    /// <summary>
    /// Down from the "add curve" row opens the next profile - and the keyboard stays on that row: opening moves the
    /// "+" row below the new profile, which must not move (and so recycle) the focused profile row.
    /// </summary>
    [AvaloniaFact]
    public void ArrowingFromTheAddRowToTheNextProfile_KeepsTheFocusThere()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        ListBoxItem addRow = window.Find<ListBoxItem>().Single(i => i.DataContext is AddCurveNavItem);
        Assert.True(addRow.Focus());

        window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("p-loud", controller.Editor.SelectedProfile!.Id);
        ListBoxItem focused = Assert.IsType<ListBoxItem>(window.FocusManager!.GetFocusedElement());
        Assert.Equal("p-loud", Assert.IsType<ProfileNavItem>(focused.DataContext).Profile.Id);
        Assert.True(focused.IsAttachedToVisualTree());
        AssertOneHighlightedRow(window, controller);
    }

    /// <summary>The rows and the steppers carry names for assistive tech.</summary>
    [AvaloniaFact]
    public void TheRowsAndSteppers_HaveAccessibleNames()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());

        Assert.Equal(new[] { "Silent, läuft", "Quiet - CPU", "Kurve hinzufügen", "Loud" },
            controller.Editor.NavItems.Select(i => i.ToString()));

        TextBox pointTemperature = window.Find<TextBox>()
            .First(t => t.Name == "PART_TextBox" && t.TemplatedParent is NumericUpDown { Name: "PointTemperature" });
        Assert.Equal("Temperatur von Punkt 1 in °C", AutomationProperties.GetName(pointTemperature));
        RepeatButton plus = window.Find<RepeatButton>().First(b => b.Name == "PART_IncreaseButton");
        Assert.Equal(AccessibilityView.Raw, AutomationProperties.GetAccessibilityView(plus));
    }

    /// <summary>Arrowing onto the "add curve" row moves the keyboard there, but the highlight stays on what is open.</summary>
    [AvaloniaFact]
    public void ArrowingOntoTheAddCurveRow_KeepsTheHighlight()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        ListBoxItem curveRow = window.Find<ListBoxItem>().Single(i => i.DataContext is CurveNavItem);
        Assert.True(curveRow.Focus());
        CurveTabNavItem before = controller.Editor.SelectedNavItem!;

        window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        Dispatcher.UIThread.RunJobs();

        Assert.IsType<AddCurveNavItem>(Assert.IsType<ListBoxItem>(window.FocusManager!.GetFocusedElement()).DataContext);
        Assert.Same(before, controller.Editor.SelectedNavItem);
        AssertOneHighlightedRow(window, controller);

        // The list still follows the controller after it put its row back.
        controller.Editor.Pane = CurveTabPane.Profile;
        Dispatcher.UIThread.RunJobs();
        Assert.IsType<ProfileNavItem>(NavList(window).SelectedItem);
        AssertOneHighlightedRow(window, controller);
    }

    [AvaloniaFact]
    public void TheTemplateMenu_AddsTheChosenTemplate()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        Button add = Assert.Single(window.Find<Button>(), b => b.Name == "AddCurveButton");
        Assert.Equal("Kurve hinzufügen", AutomationProperties.GetName(add));

        add.Flyout!.ShowAt(add);
        Dispatcher.UIThread.RunJobs();
        // The entries are generated from CurveTemplates.Menu: the header line (off), then the four templates.
        List<MenuItem> entries = window.Find<MenuItem>().ToList();
        Assert.Equal(CurveTemplates.Menu.Count, entries.Count);
        Assert.False(entries[0].IsEffectivelyEnabled);
        Assert.Equal("Leise", AutomationProperties.GetName(entries[1]));
        MenuItem performance = entries.Single(m => m.CommandParameter is CurveTemplate.Performance);
        Assert.True(performance.IsEffectivelyEnabled);
        Assert.True(performance.Command!.CanExecute(performance.CommandParameter));
        performance.Command.Execute(performance.CommandParameter);
        add.Flyout.Hide();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(2, controller.Editor.Curves.Count);
        Assert.Equal("Neue Kurve · Leistung", controller.Editor.SelectedCurve!.Name);
        Assert.Equal(CurveTabPane.Curve, controller.Editor.Pane);
        AssertOneHighlightedRow(window, controller);
    }

    [AvaloniaFact]
    public void TheBanner_ShowsOnAnInactiveProfile_AndActivatesIt()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        Border banner = Assert.Single(window.Find<Border>(), b => b.Name == "InactiveProfileBanner");
        Assert.False(banner.IsVisible); // the running profile is open

        controller.Editor.SelectedProfile = controller.Editor.Profiles.Single(p => p.Id == "p-loud");
        Dispatcher.UIThread.RunJobs();
        Assert.True(banner.IsVisible);
        Assert.Equal("Du bearbeitest „Loud“ - aktiv ist „Silent“", controller.Editor.EditingInactiveProfileText);

        Button activate = Assert.Single(window.Find<Button>(), b => b.Name == "ActivateProfileButton");
        Assert.True(activate.IsEffectivelyEnabled);
        activate.Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("p-loud", controller.Editor.ActiveProfile!.Id);
        Assert.False(banner.IsVisible);
    }

    /// <summary>
    /// Offline nothing can switch the running profile - not the header's menu, not the banner button: the command would
    /// go nowhere, while the editor would already treat the other profile as running.
    /// </summary>
    [AvaloniaFact]
    public void NothingSwitchesTheRunningProfile_WhileOffline()
    {
        var monitor = new FakeLiveMonitor(TwoProfileSnapshot());
        var controller = UiTestHelpers.NewController(monitor, monitor);
        var window = new MainWindow(controller);
        window.Show();
        UiTestHelpers.PumpUntil(() => controller.Editor.IsReady);
        window.Find<TabControl>().Single().SelectedIndex = TabCurves;
        controller.Editor.SelectedProfile = controller.Editor.Profiles.Single(p => p.Id == "p-loud");
        Dispatcher.UIThread.RunJobs();
        Button activate = Assert.Single(window.Find<Button>(), b => b.Name == "ActivateProfileButton");
        Assert.True(activate.IsEffectivelyEnabled);

        monitor.Current = TwoProfileSnapshot() with { Connected = false };
        UiTestHelpers.PumpUntil(() => !controller.Editor.IsConnected);
        Dispatcher.UIThread.RunJobs();

        Assert.False(activate.IsEffectivelyEnabled);
        controller.RefreshProfileMenu();
        ProfileMenuEntry loud = controller.ProfileMenu.Single(e => e.IsProfile && e.Name == "Loud");
        Assert.False(loud.IsEnabled);
        Assert.StartsWith("Nicht verbunden", loud.Tooltip);
        loud.Command!.Execute(null);                 // even a direct call is refused
        controller.Editor.RequestProfileSwitch("p-loud");
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(monitor.ActiveProfileCalls);
        Assert.Empty(monitor.ConfigCalls);
        Assert.Equal("p-silent", controller.Editor.ActiveProfile!.Id);

        monitor.Current = TwoProfileSnapshot();
        UiTestHelpers.PumpUntil(() => controller.Editor.IsConnected);
        Dispatcher.UIThread.RunJobs();
        Assert.True(activate.IsEffectivelyEnabled);
    }

    /// <summary>Unsaved changes do not lock the banner button any more - activating asks what to do with them.</summary>
    [AvaloniaFact]
    public void TheActivateButton_AsksWhileChangesAreUnsaved()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot(), height: 800);
        controller.Editor.SelectedProfile = controller.Editor.Profiles.Single(p => p.Id == "p-loud");
        controller.Editor.Curves.Single().Name = "Entwurf";
        Dispatcher.UIThread.RunJobs();

        Button activate = Assert.Single(window.Find<Button>(), b => b.Name == "ActivateProfileButton");
        Assert.True(activate.IsEffectivelyEnabled);
        Assert.EndsWith("ob sie vorher übernommen werden.", controller.Editor.ActivateProfileHint);
        Click(window, activate);
        UiTestHelpers.PumpUntil(() => window.OwnedWindows.Count > 0);

        UnsavedChangesDialog dialog = Assert.IsType<UnsavedChangesDialog>(Assert.Single(window.OwnedWindows));
        Assert.Equal("Auf „Loud“ wechseln?", dialog.Title);
        dialog.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("p-silent", controller.Editor.ActiveProfile!.Id); // closing the dialog is "cancel"
        Assert.True(controller.Editor.HasUnsavedChanges);
    }

    /// <summary>The chart's bands and commands are bound to the curve row - including the decimal → double hysteresis.</summary>
    [AvaloniaFact]
    public void TheChart_IsWiredToTheCurveRow()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        CurveEditRow curve = controller.Editor.SelectedCurve!;
        curve.Hysteresis = 2.5m;
        controller.Editor.Fans.Single().MinPwm = 64; // 25 %
        Dispatcher.UIThread.RunJobs();

        CurveChart chart = Assert.Single(window.Find<CurveChart>(), c => c.Name == "CurveEditorChart");
        Assert.Equal(2.5, chart.Hysteresis);
        Assert.Equal("±2.5°", chart.HysteresisLabel);
        Assert.Equal(25, chart.LowerLimit);
        Assert.Equal("Min 25 % · CPU Fan", chart.LowerLimitLabel);
        Assert.Null(chart.UpperLimit);
        Assert.Same(curve.AddPointAtCommand, chart.AddPointCommand);
    }

    /// <summary>The bar below the chart edits the point marked in the chart; the temperature stops at the neighbours.</summary>
    [AvaloniaFact]
    public void ThePointBar_EditsTheSelectedPoint()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        CurveEditRow curve = controller.Editor.SelectedCurve!;
        while (curve.Points.Count > 1)
            curve.Points[^1].RemoveCommand!.Execute(null);
        curve.AddPointAtCommand.Execute(new ChartPoint(curve.Points[0].Temperature + 10, 60));
        curve.AddPointAtCommand.Execute(new ChartPoint(curve.Points[0].Temperature + 20, 80));
        curve.SelectedPoint = curve.Points[0];
        Dispatcher.UIThread.RunJobs();
        var before = curve.Points.Select(p => (p.Temperature, p.Percent)).ToList();
        CurveChart chart = Assert.Single(window.Find<CurveChart>(), c => c.Name == "CurveEditorChart");
        NumericUpDown temperature = Assert.Single(window.Find<NumericUpDown>(), n => n.Name == "PointTemperature");
        NumericUpDown percent = Assert.Single(window.Find<NumericUpDown>(), n => n.Name == "PointPercent");
        Button Named(string name) => Assert.Single(window.Find<Button>(), b => b.Name == name);
        Assert.False(Named("PreviousPoint").IsEffectivelyEnabled);

        Named("NextPoint").Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Same(curve.Points[1], chart.SelectedPoint);
        Assert.Equal("Punkt 2 von 3", Assert.Single(window.Find<TextBlock>(), t => t.Name == "PointLabel").Text);
        Assert.Equal((before[1].Temperature, 60m), (temperature.Value, percent.Value));
        Assert.Equal(before, curve.Points.Select(p => (p.Temperature, p.Percent))); // walking the points writes nothing

        Assert.Equal((before[0].Temperature + 1, before[2].Temperature - 1), (temperature.Minimum, temperature.Maximum));

        percent.Value = 70;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(70m, curve.Points[1].Percent);

        chart.SetCurrentValue(CurveChart.SelectedPointProperty, curve.Points[2]); // a press on its handle
        Dispatcher.UIThread.RunJobs();
        Assert.Same(curve.Points[2], curve.SelectedPoint);
        Assert.Equal(80m, percent.Value);
        Named("RemovePoint").Command!.Execute(null);
        Named("RemovePoint").Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Same(Assert.Single(curve.Points), chart.SelectedPoint);
        Assert.False(Named("RemovePoint").IsEffectivelyEnabled); // a curve keeps one
    }

    /// <summary>
    /// Typing passes through numbers that do not fit ("6" on the way to "60") and through an empty field: the text stays the
    /// user's until they are done, the point only takes what fits, and no conversion error shows.
    /// </summary>
    [AvaloniaFact]
    public void TypingIntoThePointBar_TakesWhatFits_AndNeverMixesTheOldNumberIn()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        CurveEditRow curve = controller.Editor.SelectedCurve!;
        while (curve.Points.Count > 1)
            curve.Points[^1].RemoveCommand!.Execute(null);
        curve.Points[0].Temperature = 30;
        curve.AddPointAtCommand.Execute(new ChartPoint(80, 90));
        curve.AddPointAtCommand.Execute(new ChartPoint(31, 50)); // right at its lower neighbour
        Dispatcher.UIThread.RunJobs();
        PointRow point = curve.Points[1];
        NumericUpDown temperature = Assert.Single(window.Find<NumericUpDown>(), n => n.Name == "PointTemperature");
        NumericUpDown percent = Assert.Single(window.Find<NumericUpDown>(), n => n.Name == "PointPercent");
        TextBox Box(NumericUpDown field) => field.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "PART_TextBox");
        void PressKey(Key key, PhysicalKey physical)
        {
            window.KeyPress(key, RawInputModifiers.None, physical, null);
            Dispatcher.UIThread.RunJobs();
        }
        void Type(string text)
        {
            foreach (char digit in text)
            {
                window.KeyTextInput(digit.ToString());
                Dispatcher.UIThread.RunJobs();
            }
        }
        void Enter() => PressKey(Key.Enter, PhysicalKey.Enter);
        void Clear(NumericUpDown field)
        {
            Box(field).Focus();
            Box(field).SelectAll();
            PressKey(Key.Back, PhysicalKey.Backspace);
            Assert.True(string.IsNullOrEmpty(Box(field).Text));
            Assert.False(DataValidationErrors.GetHasErrors(field));
        }

        Clear(temperature);
        Type("60");
        Assert.Equal(("60", 60m), (Box(temperature).Text, point.Temperature));
        Type("5"); // 605 does not fit
        Enter();
        Assert.Equal(("60", 60m), (Box(temperature).Text, point.Temperature));
        Clear(temperature);
        Type("6");
        PressKey(Key.Back, PhysicalKey.Backspace);
        Type("75");
        Assert.Equal(("75", 75m), (Box(temperature).Text, point.Temperature));

        Clear(percent);
        Enter();
        Assert.Equal(("50", 50m), (Box(percent).Text, point.Percent));
        Clear(percent);
        Box(temperature).Focus();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(("50", 50m), (Box(percent).Text, point.Percent));
    }

    /// <summary>An arrow that switches itself off at the end of the curve hands the keyboard focus on instead of losing it.</summary>
    [AvaloniaFact]
    public void AtTheEndOfTheCurve_TheFocusStaysInThePointBar()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        controller.Editor.SelectedCurve!.SelectedPointIndex = 1;
        Dispatcher.UIThread.RunJobs();
        Button previous = Assert.Single(window.Find<Button>(), b => b.Name == "PreviousPoint");
        previous.Focus(NavigationMethod.Tab);

        window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(0, controller.Editor.SelectedCurve.SelectedPointIndex);
        Assert.False(previous.IsEffectivelyEnabled);
        Assert.Equal("NextPoint", (window.FocusManager!.GetFocusedElement() as Control)?.Name);
    }

    [AvaloniaFact]
    public void Insert_InTheChart_AddsAPoint_AndSelectsIt()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        CurveEditRow curve = controller.Editor.SelectedCurve!;
        int count = curve.Points.Count;
        CurveChart chart = Assert.Single(window.Find<CurveChart>(), c => c.Name == "CurveEditorChart");
        chart.Focus();

        window.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(count + 1, curve.Points.Count);
        Assert.Same(curve.SelectedPoint, chart.SelectedPoint);
        Assert.Equal(count, curve.SelectedPointIndex);
    }

    /// <summary>Another curve's points and selection arrive through separate bindings: nothing is written across.</summary>
    [AvaloniaFact]
    public void SwitchingTheCurve_WritesNoPointValues()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        CurveEditRow first = controller.Editor.SelectedCurve!;
        first.SelectedPointIndex = first.Points.Count - 1;
        PointRow marked = first.SelectedPoint!;
        controller.Editor.DuplicateCurveCommand.Execute(null);
        CurveEditRow second = controller.Editor.SelectedCurve!;
        Assert.NotSame(first, second);
        second.Points[0].Percent = 7;
        Dispatcher.UIThread.RunJobs();
        var values = first.Points.Concat(second.Points).Select(p => (p.Temperature, p.Percent)).ToList();

        controller.Editor.SelectedCurve = first;
        Dispatcher.UIThread.RunJobs();
        Assert.Same(marked, first.SelectedPoint); // each curve keeps its own
        controller.Editor.SelectedCurve = second;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(values, first.Points.Concat(second.Points).Select(p => (p.Temperature, p.Percent)));
        Assert.Same(second.Points[0], second.SelectedPoint);
    }

    [AvaloniaFact]
    public void TheMix_ShowsWithTwoSources_AndItsSwitchWritesTheAggregation()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        CurveEditRow curve = controller.Editor.SelectedCurve!;
        ListBox mix = Assert.Single(window.Find<ListBox>(), l => l.Name == "AggregationSwitch");
        Assert.False(mix.IsEffectivelyVisible); // one source

        curve.SensorChecks.Single(c => c.Sensor.Id == "hwmon0/temp2").Selected = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(mix.IsEffectivelyVisible);

        mix.SelectedItem = AggregationOption.For(SensorAggregation.Avg);
        Assert.Equal(SensorAggregation.Avg, curve.Aggregation);

        ListBox shape = Assert.Single(window.Find<ListBox>(), l => l.Name == "InterpolationSwitch");
        shape.SelectedIndex = 1; // Spline - the second option
        Assert.Equal(InterpolationMode.Spline, curve.InterpolationMode);
    }

    /// <summary>
    /// The mix and shape switches neither write their first option into a curve on Avg or Spline when the curve editor is
    /// built, nor into the curve left or the curve shown when another one is selected - not even for a moment.
    /// </summary>
    [AvaloniaFact]
    public void TheMixAndShapeSwitches_WriteNothingBack_WhenBuiltOrSwitched()
    {
        var controller = UiTestHelpers.NewController(new FakeLiveMonitor(TwoCurveSnapshot()));
        var window = new MainWindow(controller);
        window.Show();
        UiTestHelpers.PumpUntil(() => controller.Editor.IsReady);
        var written = new List<string>();
        foreach (CurveEditRow curve in controller.Editor.Curves)
        {
            curve.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(CurveEditRow.Aggregation) or nameof(CurveEditRow.InterpolationMode))
                    written.Add($"{curve.Id}.{e.PropertyName}");
            };
        }

        window.Find<TabControl>().Single().SelectedIndex = TabCurves;
        Dispatcher.UIThread.RunJobs();
        ClickNavRow(window, i => i is CurveNavItem { Curve.Id: "plain" });
        ClickNavRow(window, i => i is CurveNavItem { Curve.Id: "smooth" });

        Assert.Empty(written);
        Assert.False(controller.Editor.HasUnsavedChanges);
        Assert.Equal("smooth", controller.Editor.SelectedCurve!.Id);
        ListBox mix = Assert.Single(window.Find<ListBox>(), l => l.Name == "AggregationSwitch");
        ListBox shape = Assert.Single(window.Find<ListBox>(), l => l.Name == "InterpolationSwitch");
        Assert.Equal(AggregationOption.For(SensorAggregation.Avg), mix.SelectedItem);
        Assert.Equal(InterpolationOption.For(InterpolationMode.Spline), shape.SelectedItem);
        // Both keep a selection whatever the user does.
        Assert.True(mix.SelectionMode.HasFlag(SelectionMode.AlwaysSelected));
        Assert.True(shape.SelectionMode.HasFlag(SelectionMode.AlwaysSelected));
    }

    [AvaloniaFact]
    public void TheSourceSections_OpenWithASelection_AndTheirHeaderSelectsTheGroup()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        CurveEditRow curve = controller.Editor.SelectedCurve!;
        SensorCheckGroup cpu = Assert.Single(controller.Editor.SourceSensorSections, g => g.Name == "CPU");
        Assert.True(cpu.IsOpen);            // holds the selected source
        Assert.Null(cpu.AllState);          // 1 of 2

        CheckBox header = window.Find<CheckBox>().Single(c => c.DataContext == cpu && c.Classes.Contains("triState"));
        Assert.Null(header.IsChecked);
        Click(window, header);

        Assert.Equal(2, curve.Sources.Count);
        Assert.True(header.IsChecked);
        Assert.Equal("2 von 2 gewählt", cpu.Summary);
    }

    [AvaloniaFact]
    public void EditingANonActiveProfile_LeavesTheDashboardOnTheRunningCurves()
    {
        var (controller, window) = ShowCurvesTab(TwoProfileSnapshot());
        LoopRow before = Assert.Single(controller.Loops);
        Assert.Equal("quiet", before.Curve.Id); // p-silent läuft

        controller.Editor.SelectedProfile = controller.Editor.Profiles.Single(p => p.Id == "p-loud");
        controller.Editor.Curves.Single().Name = "Entwurf";
        UiTestHelpers.PumpUntil(() => false, timeoutMs: 60); // ein paar Live-Ticks abwarten
        Dispatcher.UIThread.RunJobs();

        LoopRow after = Assert.Single(controller.Loops);
        Assert.Equal("quiet", after.Curve.Id);   // unverändert das laufende Profil
        Assert.NotEqual("Entwurf", after.Curve.Name);
        Assert.Equal("p-silent", controller.Editor.ActiveProfile!.Id);
        Assert.False(controller.Editor.SelectedProfileIsActive);
        Assert.False(controller.Editor.Curves.Single().IsActive); // Badge: regelt nicht
    }

    /// <param name="height">A taller window keeps the content above the floating unsaved-changes bar.</param>
    private static (MainController Controller, MainWindow Window) ShowCurvesTab(MonitorSnapshot snapshot, double? height = null)
    {
        var controller = UiTestHelpers.NewController(new FakeLiveMonitor(snapshot));
        var window = new MainWindow(controller);
        if (height is { } h)
            window.Height = h;
        window.Show();
        UiTestHelpers.PumpUntil(() => controller.Editor.IsReady);
        window.Find<TabControl>().Single().SelectedIndex = TabCurves;
        Dispatcher.UIThread.RunJobs();
        return (controller, window);
    }

    private static ListBox NavList(MainWindow window) => Assert.Single(window.Find<ListBox>(), l => l.Name == "CurveNavList");

    private static string[] NavLabels(MainController controller) => controller.Editor.NavItems.Select(i => i switch
    {
        ProfileNavItem p => p.Profile.Name,
        CurveNavItem c => c.Curve.Name,
        _ => "+",
    }).ToArray();

    /// <summary>The list box and the controller agree, and exactly one container is drawn as selected.</summary>
    private static void AssertOneHighlightedRow(MainWindow window, MainController controller)
    {
        ListBox list = NavList(window);
        Assert.NotNull(controller.Editor.SelectedNavItem);
        Assert.Same(controller.Editor.SelectedNavItem, list.SelectedItem);
        Assert.Single(list.GetVisualDescendants().OfType<ListBoxItem>(), i => i.IsSelected);
    }

    /// <summary>Clicks the side menu row whose entry satisfies <paramref name="match"/>.</summary>
    private static void ClickNavRow(MainWindow window, Func<CurveTabNavItem, bool> match)
    {
        ListBoxItem row = NavList(window).GetVisualDescendants().OfType<ListBoxItem>()
            .First(i => i.DataContext is CurveTabNavItem item && match(item));
        Click(window, row);
    }

    private static void Click(MainWindow window, Control target)
    {
        Point center = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)
                       ?? throw new InvalidOperationException("The row is not rendered.");
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Two profiles with a curve each; "p-silent" runs and drives the one fan. Two CPU sensors, so the source group "CPU"
    /// has a partial and a full state.
    /// </summary>
    // Two curves of one profile: "smooth" off both switches' first option (Avg, Spline), "plain" on it.
    private static MonitorSnapshot TwoCurveSnapshot()
    {
        var smooth = new CurveConfig
        {
            Id = "smooth",
            Name = "Smooth",
            SourceSensorIds = new[] { "hwmon0/temp1", "hwmon0/temp2" },
            Aggregation = SensorAggregation.Avg,
            InterpolationMode = InterpolationMode.Spline,
            Points = new[] { new CurvePoint(30, 20), new CurvePoint(80, 100) },
        };
        var plain = new CurveConfig
        {
            Id = "plain",
            Name = "Plain",
            SourceSensorIds = new[] { "hwmon0/temp1" },
            Points = new[] { new CurvePoint(30, 60), new CurvePoint(80, 100) },
        };
        MonitorSnapshot snapshot = TwoProfileSnapshot();
        AppConfig config = snapshot.Config with
        {
            Curves = new[] { smooth, plain },
            Fans = new[] { new FanConfig { FanId = "hwmon0/pwm1", Name = "CPU Fan", AssignedCurveId = "smooth" } },
            Profiles = new[]
            {
                new Profile
                {
                    Id = "p-silent", Name = "Silent", Curves = new[] { smooth, plain },
                    Assignments = new[] { new ProfileAssignment("hwmon0/pwm1", "smooth") },
                },
            },
        };
        return snapshot with { Config = config };
    }

    private static MonitorSnapshot TwoProfileSnapshot()
    {
        var quiet = new CurveConfig
        {
            Id = "quiet",
            Name = "Quiet",
            SourceSensorIds = new[] { "hwmon0/temp1" },
            Points = new[] { new CurvePoint(30, 20), new CurvePoint(80, 100) },
        };
        var loud = new CurveConfig
        {
            Id = "loud",
            Name = "Loud-Kurve",
            SourceSensorIds = new[] { "hwmon0/temp1" },
            Points = new[] { new CurvePoint(30, 60), new CurvePoint(80, 100) },
        };
        var config = new AppConfig
        {
            Sensors = new[]
            {
                new SensorConfig { SensorId = "hwmon0/temp1", Name = "CPU", Group = "CPU" },
                new SensorConfig { SensorId = "hwmon0/temp2", Name = "CPU 2", Group = "CPU" },
            },
            Curves = new[] { quiet },
            Fans = new[] { new FanConfig { FanId = "hwmon0/pwm1", Name = "CPU Fan", AssignedCurveId = "quiet" } },
            Profiles = new[]
            {
                new Profile
                {
                    Id = "p-silent", Name = "Silent", Curves = new[] { quiet },
                    Assignments = new[] { new ProfileAssignment("hwmon0/pwm1", "quiet") },
                },
                new Profile
                {
                    Id = "p-loud", Name = "Loud", Curves = new[] { loud },
                    Assignments = new[] { new ProfileAssignment("hwmon0/pwm1", "loud") },
                },
            },
            ActiveProfileId = "p-silent",
        };

        return new MonitorSnapshot(
            "Verbunden",
            new[]
            {
                new SensorReading("hwmon0/temp1", "CPU", SensorKind.Temperature, "°C", 45.0),
                new SensorReading("hwmon0/temp2", "CPU 2", SensorKind.Temperature, "°C", 47.0),
                new SensorReading("hwmon0/fan1", "CPU Fan", SensorKind.FanRpm, "RPM", 1200),
            },
            new[] { new FanReading("hwmon0/pwm1", "CPU Fan", 1200, 120, CanControl: true) },
            config,
            Connected: true);
    }
}
