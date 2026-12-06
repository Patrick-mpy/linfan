// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Ipc.Messages;

/// <summary>
/// One record of the daemon's log as the GUI's live view gets it (see <see cref="IpcSnapshot.Log"/>).
/// <para>
/// <paramref name="Seq"/> numbers the records within one daemon run, rising; the IPC server sends a connection only the
/// records past the last one it queued for it. <paramref name="Level"/> is the name of a
/// <c>Microsoft.Extensions.Logging.LogLevel</c> member (a name, not a contract enum, like <see cref="IpcSnapshot.FailSafe"/>).
/// <paramref name="Source"/> is the logging category's last part (<c>ControlLoopService</c>), <paramref name="Message"/>
/// the formatted text on one line, an exception's type and message appended.
/// </para>
/// </summary>
public sealed record IpcLogRecord(long Seq, DateTimeOffset Time, string Level, string Source, string Message);
