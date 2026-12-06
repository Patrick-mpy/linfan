// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;

namespace LinFan.App.Services;

/// <summary>
/// Why the mainboard's own fans and temperatures are missing, as the daemon reported it (<see cref="MonitorSnapshot.SensorDriver"/>).
/// </summary>
/// <param name="Problem">What is missing; <c>null</c> = a cause this GUI does not know (a newer daemon) - shown as missing,
/// nothing offered.</param>
/// <param name="Driver">The driver loaded without finding its chip, or the one to install (Windows: PawnIO), stripped of
/// unsafe characters; <c>null</c> otherwise.</param>
/// <param name="LoadCommand">The daemon's own <c>load-driver</c> command, one argument per entry, exactly as sent; <c>null</c>
/// where none is offered.</param>
public sealed record SensorDriverReading(SensorDriverProblem? Problem, string? Driver, IReadOnlyList<string>? LoadCommand);
