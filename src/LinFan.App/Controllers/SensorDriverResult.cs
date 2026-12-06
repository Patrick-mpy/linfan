// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Controllers;

/// <summary>How the last driver load of <see cref="SensorDriverController"/> ended.</summary>
public enum SensorDriverResult
{
    /// <summary>No load yet (or its card went away since).</summary>
    None,

    /// <summary>A driver found the chip and loads at every start.</summary>
    Loaded,

    /// <summary>No in-tree driver found a chip (<c>load-driver</c> exit 4).</summary>
    NoChip,

    /// <summary>A driver found the chip, but the firmware (ACPI) claims its registers (<c>load-driver</c> exit 5).</summary>
    Conflict,

    /// <summary>The password prompt was dismissed (pkexec 126) - nothing changed.</summary>
    Dismissed,

    /// <summary>Authentication failed or pkexec could not run the command (pkexec 127).</summary>
    AuthFailed,

    /// <summary>Any other end, a process that did not start included.</summary>
    Failed,
}
