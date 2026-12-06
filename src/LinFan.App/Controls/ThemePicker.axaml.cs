// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;

namespace LinFan.App.Controls;

/// <summary>
/// The theme tiles of Settings › Darstellung: one live preview per theme, a single selection bound to the
/// <see cref="Controllers.SettingsController"/> in the DataContext. Shared with the setup assistant, which shows them
/// smaller (<see cref="MinTileWidth"/>, <see cref="PreviewHeight"/>).
/// </summary>
public partial class ThemePicker : UserControl
{
    public static readonly StyledProperty<double> MinTileWidthProperty =
        AvaloniaProperty.Register<ThemePicker, double>(nameof(MinTileWidth), 210);

    public static readonly StyledProperty<double> PreviewHeightProperty =
        AvaloniaProperty.Register<ThemePicker, double>(nameof(PreviewHeight), 86);

    /// <summary>The narrowest a tile gets before the grid drops a column.</summary>
    public double MinTileWidth
    {
        get => GetValue(MinTileWidthProperty);
        set => SetValue(MinTileWidthProperty, value);
    }

    /// <summary>Height of the miniature window in each tile.</summary>
    public double PreviewHeight
    {
        get => GetValue(PreviewHeightProperty);
        set => SetValue(PreviewHeightProperty, value);
    }

    public ThemePicker() => InitializeComponent();
}
