// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;

namespace LinFan.App.Controls;

/// <summary>
/// The pressure balance of the airflow analysis (intake against exhaust, its basis and the verdict) for an
/// <see cref="Controllers.AirflowBalance"/> in the DataContext. The frame around it belongs to the caller.
/// </summary>
public partial class AirflowBalanceCard : UserControl
{
    public AirflowBalanceCard() => InitializeComponent();
}
