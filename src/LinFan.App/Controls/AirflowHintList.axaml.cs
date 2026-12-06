// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using LinFan.App.Controllers;

namespace LinFan.App.Controls;

/// <summary>The notices of the airflow analysis, each with the action that resolves it. The frame belongs to the caller.</summary>
public partial class AirflowHintList : UserControl
{
    public static readonly StyledProperty<IEnumerable<AirflowHintRow>?> HintsProperty =
        AvaloniaProperty.Register<AirflowHintList, IEnumerable<AirflowHintRow>?>(nameof(Hints));

    public IEnumerable<AirflowHintRow>? Hints
    {
        get => GetValue(HintsProperty);
        set => SetValue(HintsProperty, value);
    }

    public AirflowHintList() => InitializeComponent();
}
