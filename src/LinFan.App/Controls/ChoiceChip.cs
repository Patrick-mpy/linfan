// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace LinFan.App.Controls;

/// <summary>
/// A quiet choice chip (<c>Button.chip</c>): an optional faint label, the current value and a chevron, opening a menu of
/// <see cref="Controllers.MenuChoice"/> entries in the <see cref="ItemTheme"/> (<c>ChoiceMenuItem</c> or
/// <c>DetailMenuItem</c>). A chip whose content is more than label and value (an icon, alternative texts) stays a plain
/// <c>Button.chip</c>.
/// </summary>
public sealed class ChoiceChip : Button
{
    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<ChoiceChip, string?>(nameof(Label));

    public static readonly StyledProperty<string?> ValueProperty =
        AvaloniaProperty.Register<ChoiceChip, string?>(nameof(Value));

    public static readonly StyledProperty<double> ValueMaxWidthProperty =
        AvaloniaProperty.Register<ChoiceChip, double>(nameof(ValueMaxWidth), double.PositiveInfinity);

    public static readonly StyledProperty<IEnumerable?> ItemsProperty =
        AvaloniaProperty.Register<ChoiceChip, IEnumerable?>(nameof(Items));

    public static readonly StyledProperty<ControlTheme?> ItemThemeProperty =
        AvaloniaProperty.Register<ChoiceChip, ControlTheme?>(nameof(ItemTheme));

    public static readonly StyledProperty<PlacementMode> PlacementProperty =
        AvaloniaProperty.Register<ChoiceChip, PlacementMode>(nameof(Placement), PlacementMode.BottomEdgeAlignedLeft);

    private readonly TextBlock _label = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
    private readonly TextBlock _value = new()
    {
        FontSize = 12,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };
    private readonly LiveMenuFlyout _menu = new() { Placement = PlacementMode.BottomEdgeAlignedLeft, FlyoutPresenterClasses = { "choiceMenu" } };

    public ChoiceChip()
    {
        Classes.Add("chip");
        var chevron = new PathIcon { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center };
        chevron.Bind(PathIcon.DataProperty, chevron.GetResourceObservable("IconChevronDown"));
        chevron.Bind(ForegroundProperty, chevron.GetResourceObservable("TextFaint"));
        _label.Bind(TextBlock.ForegroundProperty, _label.GetResourceObservable("TextFaint"));
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Children = { _label, _value, chevron } };
        panel.Bind(StackPanel.SpacingProperty, panel.GetResourceObservable("SpacingXs"));
        Content = panel;
        Flyout = _menu;
    }

    // Styled as a Button: the chip styles - and any theme rule written against Button.chip - apply unchanged.
    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>What is chosen (Position, Gruppe …), faint before the value; empty shows the value alone.</summary>
    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public string? Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>Where a long value is cut off with an ellipsis.</summary>
    public double ValueMaxWidth
    {
        get => GetValue(ValueMaxWidthProperty);
        set => SetValue(ValueMaxWidthProperty, value);
    }

    public IEnumerable? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public ControlTheme? ItemTheme
    {
        get => GetValue(ItemThemeProperty);
        set => SetValue(ItemThemeProperty, value);
    }

    public PlacementMode Placement
    {
        get => GetValue(PlacementProperty);
        set => SetValue(PlacementProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LabelProperty)
        {
            _label.Text = Label;
            _label.IsVisible = !string.IsNullOrEmpty(Label);
        }
        else if (change.Property == ValueProperty)
            _value.Text = Value;
        else if (change.Property == ValueMaxWidthProperty)
            _value.MaxWidth = ValueMaxWidth;
        else if (change.Property == ItemsProperty)
            _menu.ItemsSource = Items;
        else if (change.Property == ItemThemeProperty)
            _menu.ItemContainerTheme = ItemTheme;
        else if (change.Property == PlacementProperty)
            _menu.Placement = Placement;
    }
}
