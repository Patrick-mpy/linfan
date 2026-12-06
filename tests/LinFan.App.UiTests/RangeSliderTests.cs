// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using LinFan.App.Controls;

namespace LinFan.App.UiTests;

/// <summary>
/// The two-thumb slider through the real input pipeline: a press takes the nearer thumb, dragging moves it in whole
/// steps, and a thumb stops at the other one instead of passing it.
/// </summary>
public class RangeSliderTests
{
    // 218 px wide: the usable track is 200 px between the 9-px insets, so 1 % = 2 px.
    private static (Window Window, RangeSlider Slider) Show(double lower, double upper)
    {
        var slider = new RangeSlider { Width = 218, LowerValue = lower, UpperValue = upper, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        var window = new Window { Width = 300, Height = 100, Content = slider };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, slider);
    }

    private static Point At(RangeSlider slider, Window window, double x) =>
        slider.TranslatePoint(new Point(x, slider.Bounds.Height - 11), window) ?? throw new InvalidOperationException();

    [AvaloniaFact]
    public void Drag_MovesTheNearerThumb_InWholeSteps()
    {
        var (window, slider) = Show(20, 80);

        window.MouseDown(At(slider, window, 51), MouseButton.Left); // near the lower thumb (x 49)
        window.MouseMove(At(slider, window, 70.6));
        window.MouseUp(At(slider, window, 70.6), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(31, slider.LowerValue); // (70.6 - 9) / 2 = 30.8 → 31
        Assert.Equal(80, slider.UpperValue);
    }

    [AvaloniaFact]
    public void Drag_StopsAtTheOtherThumb()
    {
        var (window, slider) = Show(20, 40);

        window.MouseDown(At(slider, window, 89), MouseButton.Left); // the upper thumb (x 89)
        window.MouseMove(At(slider, window, 10));                    // dragged far past the lower one
        window.MouseUp(At(slider, window, 10), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(20, slider.LowerValue);
        Assert.Equal(20, slider.UpperValue);
    }

    [AvaloniaFact]
    public void Drag_StopsTheLowerThumbAtItsMinimum()
    {
        var (window, slider) = Show(40, 80);
        slider.LowerMinimum = 30; // a pump's floor
        Dispatcher.UIThread.RunJobs();

        window.MouseDown(At(slider, window, 89), MouseButton.Left); // the lower thumb (x 89)
        window.MouseMove(At(slider, window, 10));                    // dragged towards 0
        window.MouseUp(At(slider, window, 10), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(30, slider.LowerValue);
        Assert.Equal(80, slider.UpperValue);
    }

    [AvaloniaFact]
    public void Disabled_IgnoresThePointer()
    {
        var (window, slider) = Show(20, 80);
        slider.IsEnabled = false;
        Dispatcher.UIThread.RunJobs();

        window.MouseDown(At(slider, window, 49), MouseButton.Left);
        window.MouseMove(At(slider, window, 150));
        window.MouseUp(At(slider, window, 150), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(20, slider.LowerValue);
    }

    [AvaloniaFact]
    public void TakesNoFocus_TheSteppersBesideItAreTheKeyboardPath()
    {
        var (_, slider) = Show(20, 80);
        Assert.False(slider.Focusable);
    }

    /// <summary>
    /// As one thumb (a fan driven by hand) a press or drag anywhere moves the value - below Min or above Max too - and the
    /// range stays as it is; the keys reach it as well. Back as a range, the value is left alone.
    /// </summary>
    [AvaloniaFact]
    public void SingleValue_MovesOnlyTheValue_ByPointerAndKeys()
    {
        var (window, slider) = Show(20, 80);
        slider.IsSingleValue = true;
        slider.Value = 50;
        Dispatcher.UIThread.RunJobs();
        Assert.True(slider.Focusable);

        window.MouseDown(At(slider, window, 51), MouseButton.Left); // beside the lower thumb's place (x 49)
        Assert.Equal(21, slider.Value);
        window.MouseMove(At(slider, window, 19));
        window.MouseUp(At(slider, window, 19), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(5, slider.Value); // (19 - 9) / 2, below Min
        Assert.Equal((20d, 80d), (slider.LowerValue, slider.UpperValue));

        slider.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.End });
        Assert.Equal(100, slider.Value);
        slider.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.PageDown });
        slider.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Left });
        Assert.Equal(89, slider.Value);

        slider.IsSingleValue = false;
        Assert.False(slider.Focusable);
        window.MouseDown(At(slider, window, 51), MouseButton.Left);
        window.MouseUp(At(slider, window, 51), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(89, slider.Value);
        Assert.Equal(21, slider.LowerValue); // a range again: the press took the lower thumb
    }

    /// <summary>
    /// For a screen reader the slider takes a value only as one thumb, and reports each change of the value it reads -
    /// as a range it is read-only (its keyboard path are the steppers) and a value set there changes nothing.
    /// </summary>
    [AvaloniaFact]
    public void AutomationPeer_SetsOnlyTheSingleValue_AndReportsChanges()
    {
        var (_, slider) = Show(20, 80);
        var peer = (RangeSliderAutomationPeer)ControlAutomationPeer.CreatePeerForElement(slider);
        var changes = new List<(object? Old, object? New)>();
        peer.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeValuePatternIdentifiers.ValueProperty)
                changes.Add((e.OldValue, e.NewValue));
        };

        Assert.True(peer.IsReadOnly);
        peer.SetValue(60);
        Assert.Equal((20d, 80d, 0d), (slider.LowerValue, slider.UpperValue, slider.Value));

        slider.IsSingleValue = true;
        Assert.False(peer.IsReadOnly);
        peer.SetValue(60);
        Assert.Equal(60, slider.Value);
        Assert.Equal((object?)0d, changes[^1].Old);
        Assert.Equal((object?)60d, changes[^1].New);

        slider.IsEnabled = false;
        peer.SetValue(70);
        Assert.Equal(60, slider.Value);
    }
}
