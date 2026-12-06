// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Ipc.Messages;

/// <summary>
/// The daemon's answer to <see cref="IpcCommand.ServiceLog"/> (<see cref="IpcSnapshot.ServiceLog"/>), for the diagnosis
/// ZIP. <paramref name="RequestId"/> is the id the request carried. <paramref name="Text"/> is the daemon's log file -
/// the rolled file, then the current one - without the IPC layer's records, cut at its start to fit one snapshot
/// line; <c>null</c> when there is none to send. <paramref name="Problem"/> then says why: one of the names below, by
/// name for the reason given on <see cref="IpcFan"/> (a name this GUI does not know is a newer daemon's reason).
/// </summary>
public sealed record IpcServiceLog(string RequestId, string? Text, string? Problem = null)
{
    /// <summary>The daemon writes no log file (<c>LINFAN_LOG</c> switched it off, or no path could be
    /// resolved).</summary>
    public const string NoFileLog = "NoFileLog";

    /// <summary>Neither the log file nor its rolled predecessor exists yet.</summary>
    public const string Missing = "Missing";

    /// <summary>
    /// The file could not be read: an IO error, a link where the log should be (never followed), or an entry that is no
    /// regular file.
    /// </summary>
    public const string Unreadable = "Unreadable";
}
