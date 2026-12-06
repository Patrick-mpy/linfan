// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Services;

/// <summary>
/// What the daemon made of a config replacement (import) or a reset the GUI asked it for with a request id. Sent across
/// IPC by member name, like <see cref="FailSafeState"/>.
/// </summary>
public enum ConfigChangeOutcome
{
    /// <summary>The config is in place and saved.</summary>
    Applied,

    /// <summary>In place and saved, but the sanitizer had to correct entries it could not take as they were.</summary>
    Corrected,

    /// <summary>Refused: past the daemon's size limits. The running config stays.</summary>
    OverLimits,

    /// <summary>
    /// Not applied: a newer command of the same kind (another import, or another reset) arrived before the daemon got to
    /// it and took its place.
    /// </summary>
    Superseded,

    /// <summary>Not applied: it could not be read or saved. The running config stays.</summary>
    Failed,
}
