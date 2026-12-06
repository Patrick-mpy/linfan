// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using LinFan.App.Controllers;

namespace LinFan.App.Controls;

/// <summary>The role curve tiles of the airflow analysis: which curve each role gets, its sources and the fans on it.</summary>
public partial class AirflowRoleList : UserControl
{
    public static readonly StyledProperty<IEnumerable<AirflowRoleTile>?> RolesProperty =
        AvaloniaProperty.Register<AirflowRoleList, IEnumerable<AirflowRoleTile>?>(nameof(Roles));

    public static readonly StyledProperty<double> MinTileWidthProperty =
        AvaloniaProperty.Register<AirflowRoleList, double>(nameof(MinTileWidth), 230);

    public IEnumerable<AirflowRoleTile>? Roles
    {
        get => GetValue(RolesProperty);
        set => SetValue(RolesProperty, value);
    }

    /// <summary>The narrowest a tile gets before the grid drops a column.</summary>
    public double MinTileWidth
    {
        get => GetValue(MinTileWidthProperty);
        set => SetValue(MinTileWidthProperty, value);
    }

    public AirflowRoleList() => InitializeComponent();
}
