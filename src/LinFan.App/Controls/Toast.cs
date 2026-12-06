// SPDX-License-Identifier: GPL-3.0-or-later

using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Metadata;
using LinFan.App.Localization;

namespace LinFan.App.Controls;

/// <summary>
/// A card of the toast overlay: severity stripe, icon, the <see cref="Body"/> and a close button. The look is the
/// <c>Border.toast</c> styles of Theme/Layout.axaml; the stripe and icon follow <see cref="IsDanger"/> (and a
/// <c>swap</c> class on the toast). <see cref="Icon"/> replaces the severity symbol with a fixed one.
/// </summary>
public sealed class Toast : Border
{
    public static readonly StyledProperty<Control?> BodyProperty =
        AvaloniaProperty.Register<Toast, Control?>(nameof(Body));

    public static readonly StyledProperty<Geometry?> IconProperty =
        AvaloniaProperty.Register<Toast, Geometry?>(nameof(Icon));

    public static readonly StyledProperty<bool> IsDangerProperty =
        AvaloniaProperty.Register<Toast, bool>(nameof(IsDanger));

    public static readonly StyledProperty<ICommand?> DismissCommandProperty =
        AvaloniaProperty.Register<Toast, ICommand?>(nameof(DismissCommand));

    public static readonly StyledProperty<string?> DismissTipProperty =
        AvaloniaProperty.Register<Toast, string?>(nameof(DismissTip));

    private readonly Grid _grid;
    private readonly PathIcon _icon = new() { Classes = { "toastIcon" } };
    private readonly Button _close;

    public Toast()
    {
        Classes.Add("toast");
        var closeIcon = new PathIcon { Width = 11, Height = 11 };
        closeIcon.Bind(PathIcon.DataProperty, closeIcon.GetResourceObservable("IconClose"));
        _close = new Button { Classes = { "iconBtn" }, VerticalAlignment = VerticalAlignment.Top, Content = closeIcon };
        Grid.SetColumn(_icon, 1);
        Grid.SetColumn(_close, 3);
        _grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"),
            Children = { new Border { Classes = { "toastStripe" }, Margin = new Thickness(0, 0, 10, 0) }, _icon, _close },
        };
        Child = _grid;
        // Most toasts close with the plain "Close"; one that means something else names it.
        Bind(DismissTipProperty, (BindingBase)new TrExtension("MainWindow.Close").ProvideValue(null!));
    }

    // Styled as a Border: the toast styles - and any theme rule written against Border.toast - apply unchanged.
    protected override Type StyleKeyOverride => typeof(Border);

    /// <summary>The toast's message (text, a card, buttons), vertically centred next to the icon.</summary>
    [Content]
    public Control? Body
    {
        get => GetValue(BodyProperty);
        set => SetValue(BodyProperty, value);
    }

    /// <summary>A fixed symbol; <c>null</c> leaves the severity's own (check, alert, swap) from the styles.</summary>
    public Geometry? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public bool IsDanger
    {
        get => GetValue(IsDangerProperty);
        set => SetValue(IsDangerProperty, value);
    }

    public ICommand? DismissCommand
    {
        get => GetValue(DismissCommandProperty);
        set => SetValue(DismissCommandProperty, value);
    }

    public string? DismissTip
    {
        get => GetValue(DismissTipProperty);
        set => SetValue(DismissTipProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BodyProperty)
        {
            if (change.OldValue is Control old)
                _grid.Children.Remove(old);
            if (change.NewValue is Control body)
            {
                Grid.SetColumn(body, 2);
                body.VerticalAlignment = VerticalAlignment.Center;
                _grid.Children.Insert(2, body);
            }
        }
        else if (change.Property == IconProperty)
        {
            if (Icon is { } icon)
                _icon.Data = icon;
            else
                _icon.ClearValue(PathIcon.DataProperty);
        }
        else if (change.Property == IsDangerProperty)
            Classes.Set("danger", IsDanger);
        else if (change.Property == DismissCommandProperty)
            _close.Command = DismissCommand;
        else if (change.Property == DismissTipProperty)
            ToolTip.SetTip(_close, DismissTip);
    }
}
