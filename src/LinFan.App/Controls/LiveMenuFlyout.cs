// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using Avalonia.Controls;

namespace LinFan.App.Controls;

/// <summary>
/// A <see cref="MenuFlyout"/> for menus the controller replaces as a new list (a position menu once its fan turned or moved,
/// the bulk menu with the selection): Avalonia 12.0.4 hands <see cref="ItemsControl.ItemsSource"/> to the presenter only when
/// it builds it on the first opening, and reuses that presenter - every later opening showed the first list. This one hands
/// the presenter the current list each time it opens. Not while it is open: a pick whose command rebuilds the list would
/// take its own entry out of the menu before the menu closes on it, and the menu stayed open.
/// </summary>
public class LiveMenuFlyout : MenuFlyout
{
    // After the Opening handlers: a list one of them builds is the one to show.
    protected override void OnOpening(CancelEventArgs args)
    {
        base.OnOpening(args);
        if (!args.Cancel && Popup.Child is ItemsControl presenter && !ReferenceEquals(presenter.ItemsSource, ItemsSource))
            presenter.ItemsSource = ItemsSource;
    }
}
