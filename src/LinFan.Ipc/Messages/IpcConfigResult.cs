// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Ipc.Messages;

/// <summary>
/// The daemon's answer to a <c>replaceConfig</c> or <c>resetConfig</c> that carried <see cref="IpcCommand.RequestId"/>
/// (<see cref="IpcSnapshot.ConfigResults"/>). <paramref name="Outcome"/> is the name of a
/// <c>LinFan.Core.Services.ConfigChangeOutcome</c> member, by name for the reason given on <see cref="IpcFan"/>;
/// <paramref name="Corrections"/> how many entries the sanitizer corrected (details in the daemon's log).
/// </summary>
public sealed record IpcConfigResult(string RequestId, string Outcome, int Corrections = 0);
