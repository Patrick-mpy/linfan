// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Controllers;

/// <summary>
/// A sensor group of the assistant: the group its sensors already have, or the one the classifier suggests for them -
/// the headings of the primary-sensor menu. The rows are the controller's <see cref="SensorOption"/> instances.
/// </summary>
public sealed record OnboardingSensorGroup(string Name, IReadOnlyList<SensorOption> Sensors);
