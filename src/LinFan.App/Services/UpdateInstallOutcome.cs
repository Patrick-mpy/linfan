// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>
/// How an „Install update“ ended while the GUI was still running. A successful update never reports: the setup closes
/// the GUI (Restart Manager) before it replaces the files, and starts it again afterwards.
/// </summary>
public enum UpdateInstallOutcome
{
    /// <summary>The user cancelled the download.</summary>
    Cancelled,
    /// <summary>No connection, an HTTP error, a stalled download, or the file could not be written.</summary>
    DownloadFailed,
    /// <summary>Size or SHA256 differ from what the release lists - nothing was run.</summary>
    Corrupt,
    /// <summary>The signature rules (<see cref="UpdateTrust"/>) refuse the setup - nothing was run.</summary>
    Untrusted,
    /// <summary>Windows did not start the setup.</summary>
    NotStarted,
    /// <summary>The setup ended without closing the GUI: the UAC prompt was declined, or it stopped before installing.</summary>
    SetupEnded,
}
