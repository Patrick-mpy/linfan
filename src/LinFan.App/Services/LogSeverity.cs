// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>How serious a <see cref="LogEntry"/> is; the live view's filters and colours go by it.</summary>
public enum LogSeverity
{
    Debug,
    Info,
    Warning,
    Error,
}
