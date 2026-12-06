// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Controllers;
using LinFan.App.Controls;

namespace LinFan.App.UiTests;

/// <summary>
/// The small shared view pieces (toast card, choice chip, block heading): what each sets up on its own - the parts the
/// windows bind into, the default tooltip, the class that carries the severity, the menu's look.
/// </summary>
public class SharedControlsUiTests
{
    private static Window Show(Control content)
    {
        var window = new Window { Content = content, Width = 600, Height = 400 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [AvaloniaFact]
    public void Toast_PutsTheBodyBetweenIconAndClose_AndForwardsDismiss()
    {
        int dismissed = 0;
        var body = new TextBlock { Classes = { "toastText" }, Text = "Gespeichert." };
        var toast = new Toast { Body = body, DismissCommand = new RelayCommand(() => dismissed++) };
        Show(toast);

        Assert.Equal(2, Grid.GetColumn(body));
        Assert.Equal(Avalonia.Layout.VerticalAlignment.Center, body.VerticalAlignment);
        Button close = toast.GetVisualDescendants().OfType<Button>().Single();
        Assert.Equal("Schließen", ToolTip.GetTip(close)); // the default, localised
        close.Command!.Execute(null);
        Assert.Equal(1, dismissed);

        toast.DismissTip = "Später";
        Assert.Equal("Später", ToolTip.GetTip(close));
    }

    [AvaloniaFact]
    public void Toast_IsDanger_SetsTheClass_AndAnIconOverridesTheSeveritySymbol_UntilCleared()
    {
        var toast = new Toast { Body = new TextBlock() };
        Window window = Show(toast);
        PathIcon icon = toast.GetVisualDescendants().OfType<PathIcon>().First(p => p.Classes.Contains("toastIcon"));
        Assert.True(window.TryFindResource("IconCheckCircle", out object? check));
        Assert.Same(check, icon.Data);

        toast.IsDanger = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("danger", toast.Classes);
        Assert.True(window.TryFindResource("IconAlertCircle", out object? alert));
        Assert.Same(alert, icon.Data);

        var gauge = Geometry.Parse("M0 0 L10 10");
        toast.Icon = gauge;
        Assert.Same(gauge, icon.Data);
        toast.Icon = null;
        Dispatcher.UIThread.RunJobs();
        Assert.Same(alert, icon.Data);
    }

    [AvaloniaFact]
    public void ChoiceChip_ShowsLabelOnlyWhenSet_AndWiresItsMenu()
    {
        var items = new[] { MenuChoice.Heading("Gruppe") };
        var theme = new ControlTheme(typeof(MenuItem));
        var chip = new ChoiceChip { Value = "Tower", ValueMaxWidth = 140, Items = items, ItemTheme = theme };
        Show(chip);

        Assert.Contains("chip", chip.Classes);
        TextBlock[] texts = chip.GetVisualDescendants().OfType<TextBlock>().ToArray();
        TextBlock value = texts.Single(t => t.Text == "Tower");
        Assert.Equal(140, value.MaxWidth);
        Assert.DoesNotContain(texts, t => t.IsVisible && t != value);

        chip.Label = "Gehäuse";
        Assert.Contains(chip.GetVisualDescendants().OfType<TextBlock>(), t => t.IsVisible && t.Text == "Gehäuse");

        var menu = Assert.IsType<LiveMenuFlyout>(chip.Flyout); // its presenter follows a rebuilt list
        Assert.Same(items, menu.ItemsSource);
        Assert.Same(theme, menu.ItemContainerTheme);
        Assert.Contains("choiceMenu", menu.FlyoutPresenterClasses);
        Assert.Equal(PlacementMode.BottomEdgeAlignedLeft, menu.Placement);
        chip.Placement = PlacementMode.BottomEdgeAlignedRight;
        Assert.Equal(PlacementMode.BottomEdgeAlignedRight, menu.Placement);
    }

    [AvaloniaFact]
    public void BlockHeader_IsTitleAndSubline_TwoApart()
    {
        var header = new BlockHeader { Title = "Sicherung", Sub = "In einer Datei." };
        Show(header);

        Assert.Equal(2, header.Spacing);
        var title = (TextBlock)header.Children[0];
        var sub = (TextBlock)header.Children[1];
        Assert.Equal(("Sicherung", "blockTitle"), (title.Text, title.Classes.Single()));
        Assert.Equal(("In einer Datei.", "blockSub"), (sub.Text, sub.Classes.Single()));
    }
}
