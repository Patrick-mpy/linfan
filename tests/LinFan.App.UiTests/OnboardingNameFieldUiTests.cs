// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LinFan.App.Controllers;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.App.Views;
using LinFan.Core.Models;

namespace LinFan.App.UiTests;

/// <summary>
/// The assistant's card for the selected fan names its name field: the label „Name" stands above a plain text box. The
/// field once carried the main window's borderless <c>ghost</c> class, whose style the assistant does not have - it read
/// as neither.
/// </summary>
public class OnboardingNameFieldUiTests
{
    private static (OnboardingController Ctrl, OnboardingWindow Window) OnTheFansStep()
    {
        var ctrl = new OnboardingController(
            sendStartCalibration: _ => Task.CompletedTask,
            sendCancelCalibration: () => Task.CompletedTask,
            sendConfig: _ => Task.FromResult(true),
            onClose: () => { });
        var window = new OnboardingWindow { DataContext = ctrl };
        window.Show();
        ctrl.Apply(new MonitorSnapshot(
            "test",
            [new SensorReading("temp1", "CPU", SensorKind.Temperature, "°C", 50)],
            [new FanReading("f1", "Case Fan", 900, 100, CanControl: true), new FanReading("f2", "Rear", 800, 90, CanControl: true)],
            AppConfig.Empty), fresh: true);
        ctrl.CurrentStep = OnboardingStep.Fans;
        ctrl.SelectedFan = ctrl.Fans[0];
        Dispatcher.UIThread.RunJobs();
        return (ctrl, window);
    }

    private static TextBox NameField(OnboardingWindow window) => Assert.Single(window.Find<TextBox>(),
        t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == Localizer.Instance["Onboarding.FanNameFieldName"]);

    [AvaloniaFact]
    public void TheNameLabel_StandsAboveTheFanNameField()
    {
        var (_, window) = OnTheFansStep();
        TextBox name = NameField(window);
        var column = Assert.IsType<StackPanel>(name.Parent);
        int at = column.Children.IndexOf(name);
        Assert.True(at > 0, "the name field has no label before it");
        TextBlock label = Assert.IsType<TextBlock>(column.Children[at - 1]);
        Assert.Equal(Localizer.Instance["Onboarding.FanNameField"], label.Text);
        Assert.True(label.IsEffectivelyVisible);

        Point labelTop = label.TranslatePoint(default, window)!.Value;
        Point fieldTop = name.TranslatePoint(default, window)!.Value;
        Assert.True(labelTop.Y + label.Bounds.Height <= fieldTop.Y,
            $"label {labelTop.Y}+{label.Bounds.Height} overlaps the field at {fieldTop.Y}");
        Assert.Equal(fieldTop.X, labelTop.X); // flush above it, not beside it
    }

    /// <summary>A plain field: no class whose style only the main window defines, and Fluent's own frame around it.</summary>
    [AvaloniaFact]
    public void TheFanNameField_IsAPlainFramedTextBox()
    {
        var (_, window) = OnTheFansStep();
        TextBox name = NameField(window);

        Assert.DoesNotContain("ghost", name.Classes);
        Assert.NotEqual(default, name.BorderThickness);
        Assert.NotNull(name.BorderBrush);
    }
}
