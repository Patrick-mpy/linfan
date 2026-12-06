// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LinFan.App.Controllers;
using LinFan.App.Controls;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.App.Views;

namespace LinFan.App.UiTests;

/// <summary>
/// The colour picker through the real input pipeline - pointer drags in the field and the hue bar, the arrow keys on
/// its thumbs - on its own and on Settings › Darstellung, where it and the hex field follow each other.
/// </summary>
public class HsvColorPickerUiTests
{
    private static (Window Window, HsvColorPicker Picker) Show(Color color)
    {
        var before = new Button { Content = "vorher" };
        var picker = new HsvColorPicker { Color = color, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(20) };
        var window = new Window { Width = 400, Height = 300, Content = new StackPanel { Children = { before, picker } } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, picker);
    }

    private static Panel Part(HsvColorPicker picker, string name) =>
        picker.FindControl<Panel>(name) ?? throw new InvalidOperationException($"No {name} in the picker.");

    private static Thumb Thumb(HsvColorPicker picker, string name) =>
        picker.FindControl<Thumb>(name) ?? throw new InvalidOperationException($"No {name} in the picker.");

    private static Point At(Control part, Window window, double x, double y) =>
        part.TranslatePoint(new Point(x, y), window) ?? throw new InvalidOperationException();

    private static void Drag(Window window, Control part, params (double X, double Y)[] path)
    {
        window.MouseDown(At(part, window, path[0].X, path[0].Y), MouseButton.Left);
        foreach ((double x, double y) in path.Skip(1))
            window.MouseMove(At(part, window, x, y));
        window.MouseUp(At(part, window, path[^1].X, path[^1].Y), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Key(Window window, Key key, PhysicalKey physical, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, physical, null);
        window.KeyRelease(key, modifiers, physical, null);
        Dispatcher.UIThread.RunJobs();
    }

    private static string? Name(Control thumb) => AutomationProperties.GetName(thumb);

    [AvaloniaFact]
    public void Dragging_in_the_field_sets_saturation_and_brightness_and_focuses_its_thumb()
    {
        (Window window, HsvColorPicker picker) = Show(Color.Parse("#FF0000"));
        Panel field = Part(picker, "SvField"); // 220 × 132
        Thumb thumb = Thumb(picker, "SvThumb");

        Drag(window, field, (110, 33));
        Assert.Equal(Color.Parse("#BF6060"), picker.Color); // saturation 50 %, brightness 75 %
        Assert.Equal("Sättigung 50 %, Helligkeit 75 %", Name(thumb));
        Assert.True(thumb.IsFocused);

        Drag(window, field, (10, 10), (300, -40)); // past the corner: stops there
        Assert.Equal(Color.Parse("#FF0000"), picker.Color);
        Assert.Equal("Sättigung 100 %, Helligkeit 100 %", Name(thumb));
        Assert.Equal(220 - 8, Canvas.GetLeft(thumb), 3);
        Assert.Equal(-8, Canvas.GetTop(thumb), 3);

        Key(window, Avalonia.Input.Key.Right, PhysicalKey.ArrowRight); // the keys stop there too
        Key(window, Avalonia.Input.Key.Up, PhysicalKey.ArrowUp, RawInputModifiers.Shift);
        Assert.Equal("Sättigung 100 %, Helligkeit 100 %", Name(thumb));
        Assert.Equal(Color.Parse("#FF0000"), picker.Color);
    }

    [AvaloniaFact]
    public void A_press_on_a_thumb_sticking_out_of_the_field_still_drags_it()
    {
        (Window window, HsvColorPicker picker) = Show(Color.Parse("#FF0000")); // the thumb at the top right corner
        Panel field = Part(picker, "SvField");

        Drag(window, field, (224, -5), (110, -5)); // above the field, on the thumb's outer half

        Assert.Equal(Color.Parse("#FF8080"), picker.Color); // saturation 50 %, brightness 100 %
    }

    [AvaloniaFact]
    public void Dragging_the_hue_bar_keeps_saturation_and_brightness()
    {
        (Window window, HsvColorPicker picker) = Show(Color.Parse("#BF6060"));
        Panel bar = Part(picker, "HueBar"); // 16 × 132
        Thumb thumb = Thumb(picker, "HueThumb");

        Drag(window, bar, (8, 10), (8, 66));

        Assert.Equal(Color.Parse("#60BFBF"), picker.Color); // 180°
        Assert.Equal("Farbton 180°", Name(thumb));
        Assert.True(thumb.IsFocused);
    }

    /// <summary>
    /// The thumb follows the pointer inside the move, the colour goes out after it, once the dispatcher is free - so
    /// moves queued meanwhile go out as one colour: what binds it (the app's accent) takes far longer than a move.
    /// </summary>
    [AvaloniaFact]
    public void The_colour_goes_out_after_the_move_not_inside_it()
    {
        (Window window, HsvColorPicker picker) = Show(Color.Parse("#FF0000"));
        Panel field = Part(picker, "SvField");
        Thumb thumb = Thumb(picker, "SvThumb");
        (Color Color, string? Thumb) inMove = default;
        window.AddHandler(InputElement.PointerMovedEvent, (_, _) => inMove = (picker.Color, Name(thumb)),
            Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);

        Drag(window, field, (220, 0), (110, 0));

        Assert.Equal((Color.Parse("#FF0000"), "Sättigung 50 %, Helligkeit 100 %"), inMove);
        Assert.Equal(Color.Parse("#FF8080"), picker.Color);
    }

    /// <summary>On grey every hue is the same colour - the one dragged to stays, and the field shows it.</summary>
    [AvaloniaFact]
    public void A_hue_dragged_on_grey_stays_until_the_colour_changes()
    {
        (Window window, HsvColorPicker picker) = Show(Color.Parse("#808080"));
        Panel bar = Part(picker, "HueBar");
        Panel field = Part(picker, "SvField");
        Thumb hue = Thumb(picker, "HueThumb");

        Drag(window, bar, (8, 132 * 200 / 360.0));
        Assert.Equal(Color.Parse("#808080"), picker.Color); // still grey
        Assert.Equal("Farbton 200°", Name(hue));
        Assert.Equal(Color.Parse("#00AAFF"), ((ISolidColorBrush)picker.FindControl<Border>("SvHue")!.Background!).Color);

        picker.Color = Color.Parse("#808080"); // the same colour handed back (the two-way binding) moves nothing
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Farbton 200°", Name(hue));

        Drag(window, field, (220, 66)); // full saturation: the dragged hue
        Assert.Equal(200, picker.Color.ToHsv().H, 0);

        picker.Color = Color.Parse("#00FF00"); // another colour from outside: its own hue
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Farbton 120°", Name(hue));
        Assert.Equal("Sättigung 100 %, Helligkeit 100 %", Name(Thumb(picker, "SvThumb")));
    }

    /// <summary>On black every saturation is the same colour - the one dragged to stays, like the hue on grey.</summary>
    [AvaloniaFact]
    public void A_saturation_dragged_on_black_stays()
    {
        (Window window, HsvColorPicker picker) = Show(Color.Parse("#000000"));
        Thumb thumb = Thumb(picker, "SvThumb");

        Drag(window, Part(picker, "SvField"), (77, 132)); // the bottom edge: black at 35 %
        Assert.Equal(Color.Parse("#000000"), picker.Color);
        Assert.Equal("Sättigung 35 %, Helligkeit 0 %", Name(thumb));

        picker.Color = Color.Parse("#000000"); // handed back by the two-way binding
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Sättigung 35 %, Helligkeit 0 %", Name(thumb));
    }

    [AvaloniaFact]
    public void The_arrow_keys_move_the_field_thumb_by_one_percent_with_shift_by_ten()
    {
        (Window window, HsvColorPicker picker) = Show(Color.FromRgb(128, 64, 64)); // 0°, 50 %, 50 %
        Thumb thumb = Thumb(picker, "SvThumb");
        thumb.Focus(NavigationMethod.Tab);

        Key(window, Avalonia.Input.Key.Right, PhysicalKey.ArrowRight);
        Assert.Equal("Sättigung 51 %, Helligkeit 50 %", Name(thumb));

        Key(window, Avalonia.Input.Key.Up, PhysicalKey.ArrowUp, RawInputModifiers.Shift);
        Assert.Equal("Sättigung 51 %, Helligkeit 60 %", Name(thumb));

        Key(window, Avalonia.Input.Key.Down, PhysicalKey.ArrowDown);
        Key(window, Avalonia.Input.Key.Left, PhysicalKey.ArrowLeft, RawInputModifiers.Shift);
        Assert.Equal("Sättigung 41 %, Helligkeit 59 %", Name(thumb));
        Assert.Equal(new HsvColor(1, 0, 0.41, 0.59 + 0.5 / 255).ToRgb(), picker.Color);

        Key(window, Avalonia.Input.Key.Down, PhysicalKey.ArrowDown, RawInputModifiers.Control); // a shortcut, not a step
        Assert.Equal("Sättigung 41 %, Helligkeit 59 %", Name(thumb));
    }

    [AvaloniaFact]
    public void The_hue_thumb_goes_round_the_circle_and_takes_home_and_end()
    {
        (Window window, HsvColorPicker picker) = Show(Color.Parse("#FF0000"));
        Thumb thumb = Thumb(picker, "HueThumb");
        thumb.Focus(NavigationMethod.Tab);

        Key(window, Avalonia.Input.Key.Down, PhysicalKey.ArrowDown);
        Assert.Equal("Farbton 1°", Name(thumb));
        Key(window, Avalonia.Input.Key.Right, PhysicalKey.ArrowRight, RawInputModifiers.Shift);
        Assert.Equal("Farbton 11°", Name(thumb));
        Key(window, Avalonia.Input.Key.Home, PhysicalKey.Home);
        Key(window, Avalonia.Input.Key.Up, PhysicalKey.ArrowUp);
        Assert.Equal("Farbton 359°", Name(thumb));
        Key(window, Avalonia.Input.Key.End, PhysicalKey.End);
        Assert.Equal("Farbton 360°", Name(thumb));
        Assert.Equal(Color.Parse("#FF0000"), picker.Color);
        Assert.Equal(132 - 3.5, Canvas.GetTop(thumb), 3); // at the bottom of the bar
    }

    [AvaloniaFact]
    public void The_thumb_names_follow_the_language()
    {
        (Window _, HsvColorPicker picker) = Show(Color.Parse("#BF6060"));
        try
        {
            Localizer.Instance.SetLanguage(LanguageChoice.English);

            Assert.Equal("Saturation 50 %, brightness 75 %", Name(Thumb(picker, "SvThumb")));
            Assert.Equal("Hue 0°", Name(Thumb(picker, "HueThumb")));
        }
        finally
        {
            Localizer.Instance.SetLanguage(LanguageChoice.German); // the pinned test culture
        }
    }

    [AvaloniaFact]
    public void Only_the_two_thumbs_take_the_focus()
    {
        (Window window, HsvColorPicker picker) = Show(Color.Parse("#7C3AED"));
        var before = window.Find<Button>().Single();
        before.Focus(NavigationMethod.Tab);

        Key(window, Avalonia.Input.Key.Tab, PhysicalKey.Tab);
        Assert.True(Thumb(picker, "SvThumb").IsFocused);
        Key(window, Avalonia.Input.Key.Tab, PhysicalKey.Tab);
        Assert.True(Thumb(picker, "HueThumb").IsFocused);
        Assert.False(picker.Focusable);
    }

    /// <summary>
    /// On the appearance page the picker shows with „Eigene“ only; a drag or a key sets the own colour and the hex field
    /// follows, a hex typed into the field moves the picker.
    /// </summary>
    [AvaloniaFact]
    public void On_the_appearance_page_picker_and_hex_field_follow_each_other()
    {
        string path = Path.Combine(Path.GetTempPath(), $"linfan-picker-{Guid.NewGuid():N}.json");
        var settings = new SettingsController(new UiSettingsStore(path));
        var ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(UiTestHelpers.SampleSnapshot()), settings: settings);
        var window = new MainWindow(ctrl);
        window.Show();
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady);
            window.Find<TabControl>().Single().SelectedIndex = 2;
            settings.OpenSection(SettingsSection.Appearance);
            settings.Accent = AccentChoice.Indigo;
            Dispatcher.UIThread.RunJobs();
            HsvColorPicker picker = window.Find<HsvColorPicker>().Single(p => p.Name == "AccentPicker");
            Assert.False(picker.IsEffectivelyVisible);

            settings.AccentCustom = "#7C3AED";
            settings.Accent = AccentChoice.Custom;
            Dispatcher.UIThread.RunJobs();
            picker.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            Assert.True(picker.IsEffectivelyVisible);
            Assert.Equal(Color.Parse("#7C3AED"), picker.Color);

            Drag(window, Part(picker, "SvField"), (0, 0)); // top left: white
            Assert.Equal("#FFFFFF", settings.AccentCustom);
            Assert.Equal("#FFFFFF", settings.AccentHexText);

            Key(window, Avalonia.Input.Key.Down, PhysicalKey.ArrowDown, RawInputModifiers.Shift); // the thumb has the focus
            Assert.Equal("#E6E6E6", settings.AccentCustom);

            TextBox hex = window.Find<TextBox>().Single(t => t.Classes.Contains("hexInput"));
            hex.Text = "22c55e";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Color.Parse("#22C55E"), picker.Color);
            Assert.Equal("Farbton 142°", Name(Thumb(picker, "HueThumb")));
            Assert.Equal("22c55e", hex.Text); // the typed spelling stays

            settings.Accent = AccentChoice.Pink;
            Dispatcher.UIThread.RunJobs();
            Assert.False(picker.IsEffectivelyVisible);
        }
        finally
        {
            ctrl.Dispose();
            File.Delete(path);
        }
    }
}
