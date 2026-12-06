// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Controllers;

/// <summary>
/// A calibration the settings ask the user to confirm before it starts: the fans of its scope (<see cref="FanIds"/>, in list
/// order), how many controlled fans of the scope it leaves out for lack of a speed sensor to measure with, and whether
/// a pump is among them (the question then names pumps next to fans).
/// </summary>
public sealed record CalibrationRequest(IReadOnlyList<string> FanIds, int SkippedWithoutSpeedSensor, bool IncludesPump = false);
