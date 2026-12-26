// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Controllers;

/// <summary>
/// A calibration the settings ask the user to confirm before it starts: the fans of its scope (<see cref="FanIds"/>, in list
/// order), the controlled fans of the scope it leaves out for lack of a speed sensor to measure with
/// (<see cref="SkippedIds"/>), and the fans the user picked that LinFan does not control (<see cref="NotControlledIds"/>;
/// only for a scope the user picked fan by fan). Ids, not names: the question names them as they are called right now.
/// </summary>
public sealed record CalibrationRequest(
    IReadOnlyList<string> FanIds, IReadOnlyList<string> SkippedIds, IReadOnlyList<string> NotControlledIds);
