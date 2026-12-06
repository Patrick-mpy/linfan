// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>What came of asking the service for its log file (<see cref="ServiceLogReading"/>).</summary>
public enum ServiceLogOutcome
{
    /// <summary>The service sent it (without the records of its IPC layer).</summary>
    Received,

    /// <summary>No connection to a service, or it was lost while waiting.</summary>
    NotConnected,

    /// <summary>The service is older than the request and cannot answer it.</summary>
    NotSupported,

    /// <summary>The service did not answer in time.</summary>
    NoAnswer,

    /// <summary>The service writes no log file.</summary>
    NoFileLog,

    /// <summary>The service's log file does not exist yet.</summary>
    Missing,

    /// <summary>The service could not read its log file.</summary>
    Unreadable,

    /// <summary>The service gave a reason this GUI does not know (a newer service).</summary>
    Unknown,
}
