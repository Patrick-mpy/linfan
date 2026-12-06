// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using LinFan.App.Controllers;

namespace LinFan.App.Controls;

/// <summary>
/// Why the mainboard's sensors are missing, with the driver load (<see cref="SensorDriverController"/> in the DataContext).
/// Shared by Settings › Diagnostics and the setup assistant's welcome page. Code-behind only for the clipboard, a view service.
/// </summary>
public partial class SensorDriverCard : UserControl
{
    public SensorDriverCard() => InitializeComponent();

    private async void OnCopyCommand(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SensorDriverController controller || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;
        try
        {
            await clipboard.SetTextAsync(controller.ManualCommand);
            controller.MarkCopied();
        }
        catch (Exception ex)
        {
            controller.CopyFailed(ex);
        }
    }
}
