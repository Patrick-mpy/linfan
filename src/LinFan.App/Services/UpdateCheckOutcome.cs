// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

public enum UpdateCheckOutcome
{
    /// <summary>The latest release is not newer than this build.</summary>
    UpToDate,
    NewerAvailable,
    /// <summary>No usable answer: offline, rate limit, no release found, an unreadable reply.</summary>
    Failed,
}
