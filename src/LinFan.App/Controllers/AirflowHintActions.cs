// SPDX-License-Identifier: GPL-3.0-or-later

using System.Windows.Input;

namespace LinFan.App.Controllers;

/// <summary>
/// Where the airflow notices lead: Settings › Airflow opens „Position wählen" and calibrates the fan, the assistant goes
/// back to its fans step. The tooltips say which.
/// </summary>
/// <param name="Open">Opens a fan to set its position or direction.</param>
/// <param name="ToFans">Where „Zu den Lüftern" leads.</param>
/// <param name="InCaseTooltip">The tooltip of a fan at a position the case type lacks, given the case type's name.</param>
/// <param name="CalibrateAll">
/// One action that calibrates every fan (the assistant) - labelled „Kalibrieren" whatever the count; <c>null</c> uses
/// <see cref="AirflowHintFan.Calibrate"/> of the first controlled fan.
/// </param>
public sealed record AirflowHintActions(
    Func<AirflowHintFan, ICommand> Open,
    ICommand ToFans,
    string PositionTooltip,
    string DirectionTooltip,
    Func<string, string> InCaseTooltip,
    string CalibrateTooltip,
    ICommand? CalibrateAll = null);
