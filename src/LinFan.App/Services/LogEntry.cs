// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>
/// One record of the live log: from the service (its log over IPC) or from this window. <paramref name="Source"/> is the
/// service's logging category or the window's part that wrote it; <paramref name="Message"/> is one line.
/// </summary>
public sealed record LogEntry(DateTimeOffset Time, LogSeverity Level, bool FromService, string Source, string Message);
