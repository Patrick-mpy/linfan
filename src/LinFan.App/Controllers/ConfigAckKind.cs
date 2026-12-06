// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Controllers;

/// <summary>How a <see cref="ConfigAck"/> came about.</summary>
public enum ConfigAckKind
{
    /// <summary>The daemon answered under the request id.</summary>
    Answered,

    /// <summary>The daemon does not answer imports and resets (older than this GUI).</summary>
    Unsupported,

    /// <summary>No answer: the connection dropped, nothing went out, a newer request took over, or it never came.</summary>
    NoAnswer,
}
