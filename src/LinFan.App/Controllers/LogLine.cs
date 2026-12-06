// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using LinFan.App.Localization;
using LinFan.App.Services;

namespace LinFan.App.Controllers;

/// <summary>One row of the live log in Settings › Diagnostics; the view styles it by its level.</summary>
public sealed class LogLine(LogEntry entry)
{
    public LogEntry Entry { get; } = entry;

    public string Time => Entry.Time.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>Short and fixed, like a log file's column - not translated.</summary>
    public string LevelText => Entry.Level switch
    {
        LogSeverity.Debug => "DEBUG",
        LogSeverity.Warning => "WARN",
        LogSeverity.Error => "ERROR",
        _ => "INFO",
    };

    public string Origin => Localizer.Instance[Entry.FromService ? "Program.LogFromService" : "Program.LogFromWindow"];

    public string Message => Entry.Message;

    public bool IsWarning => Entry.Level == LogSeverity.Warning;

    public bool IsError => Entry.Level == LogSeverity.Error;

    public bool IsDebug => Entry.Level == LogSeverity.Debug;

    /// <summary>The row as one line of text (copy, diagnosis).</summary>
    public static string Format(LogEntry e) => string.Create(CultureInfo.InvariantCulture,
        $"{e.Time:yyyy-MM-dd HH:mm:ss.fff zzz} {new LogLine(e).LevelText,-5} {(e.FromService ? "service" : "window"),-7} {e.Source}: {e.Message}");
}
