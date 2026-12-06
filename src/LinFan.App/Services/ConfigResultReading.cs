// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Services;

namespace LinFan.App.Services;

/// <summary>
/// The daemon's answer to an import or reset sent with <paramref name="RequestId"/> (<see cref="MonitorSnapshot.ConfigResults"/>).
/// </summary>
/// <param name="Outcome">What the daemon made of it; <c>null</c> = an outcome this GUI does not know.</param>
/// <param name="Corrections">How many entries the daemon's sanitizer corrected.</param>
public sealed record ConfigResultReading(string RequestId, ConfigChangeOutcome? Outcome, int Corrections);
