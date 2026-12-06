// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Services;

namespace LinFan.App.Controllers;

/// <summary>
/// What became of an import or reset sent with a request id (<see cref="ConfigAckWaiter"/>): the daemon's answer, a daemon
/// that does not answer (judge by the config it reports instead), or no answer at all.
/// </summary>
/// <param name="Outcome">With <see cref="ConfigAckKind.Answered"/>: what the daemon made of it; <c>null</c> = an outcome
/// this GUI does not know.</param>
/// <param name="Corrections">With <see cref="ConfigAckKind.Answered"/>: how many entries the daemon corrected.</param>
public sealed record ConfigAck(ConfigAckKind Kind, ConfigChangeOutcome? Outcome = null, int Corrections = 0);
