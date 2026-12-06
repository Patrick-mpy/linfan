// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>What one update check found: a newer release (<see cref="Newer"/> set), none, or no answer.</summary>
public sealed record UpdateCheckResult(UpdateCheckOutcome Outcome, UpdateInfo? Newer = null)
{
    public static UpdateCheckResult UpToDate { get; } = new(UpdateCheckOutcome.UpToDate);
    public static UpdateCheckResult Failed { get; } = new(UpdateCheckOutcome.Failed);
    public static UpdateCheckResult Available(UpdateInfo info) => new(UpdateCheckOutcome.NewerAvailable, info);
}
