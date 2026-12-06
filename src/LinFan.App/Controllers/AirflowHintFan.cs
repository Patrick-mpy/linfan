// SPDX-License-Identifier: GPL-3.0-or-later

using System.Windows.Input;
using LinFan.Core.Models;

namespace LinFan.App.Controllers;

/// <summary>
/// A fan as the airflow notices see it (<see cref="AirflowHintBuilder"/>): one that moves air - controlled, on hardware
/// auto or read-only and shown.
/// </summary>
/// <param name="IsControlled">LinFan drives it: only such a fan falls back to the default curve and can be calibrated.</param>
/// <param name="TurnsOnEmptyMark">A fan turns on an output marked as not connected - someone plugged one in.</param>
/// <param name="Calibrate">Calibrates this fan; <c>null</c> where the notices offer one action for all (the assistant).</param>
public sealed record AirflowHintFan(string FanId, string Name, FanLocation Location, bool IsControlled, ICommand? Calibrate = null,
                                   bool TurnsOnEmptyMark = false);
