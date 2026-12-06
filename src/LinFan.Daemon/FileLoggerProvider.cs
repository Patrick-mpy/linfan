// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text;
using LinFan.Core.Services;
using Microsoft.Extensions.Logging;

namespace LinFan.Daemon;

/// <summary>
/// Schlanker, size-capped Datei-Logger (nativ, keine Dependency) für die Diagnose - vor allem auf Windows,
/// wo der Dienst nur ins Event-Log schreibt und keine Konsole hat. Schreibt Klartext-Zeilen unter
/// <c>&lt;configdir&gt;/logs/linfan.log</c>; the file itself - roll to <c>linfan.log.1</c>, owner-only, no links,
/// best effort (a write error never takes the daemon down) - is a <see cref="CappedLogFile"/>.
/// </summary>
internal sealed class FileLoggerProvider : ILoggerProvider
{
    private const long DefaultMaxBytes = 1024 * 1024; // 1 MB je Datei

    private readonly CappedLogFile _file;
    private readonly LogLevel _minLevel;

    public FileLoggerProvider(string path, LogLevel minLevel = LogLevel.Information, long maxBytes = DefaultMaxBytes)
    {
        _file = new CappedLogFile(path, maxBytes);
        _minLevel = minLevel;
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose() { }

    /// <summary>
    /// Ermittelt den Log-Pfad: <c>LINFAN_LOG</c> gewinnt (leer/<c>off</c>/<c>0</c>/<c>none</c> ⇒ deaktiviert,
    /// sonst expliziter Pfad); sonst <c>&lt;configdir&gt;/logs/linfan.log</c> neben der Konfiguration.
    /// <c>null</c> ⇒ Datei-Logging aus.
    /// </summary>
    public static string? ResolveLogPath()
    {
        string? env = Environment.GetEnvironmentVariable("LINFAN_LOG");
        if (env is not null)
        {
            string trimmed = env.Trim();
            if (trimmed.Length == 0 || trimmed is "0"
                || trimmed.Equals("off", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
                return null;
            return trimmed;
        }

        try
        {
            string dir = Path.GetDirectoryName(JsonConfigStore.DefaultPath())!;
            return Path.Combine(dir, "logs", "linfan.log");
        }
        catch
        {
            return null; // Pfad nicht auflösbar → kein Datei-Logging (nicht kritisch)
        }
    }

    private bool IsEnabled(LogLevel level) => level != LogLevel.None && level >= _minLevel;

    private sealed class FileLogger : ILogger
    {
        private const string ContinuationIndent = "    ";

        private readonly FileLoggerProvider _provider;
        private readonly string _category;

        public FileLogger(FileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => _provider.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;

            // One record starts one line and nothing else does: the message is escaped onto that line, and every line
            // of an exception (its message may quote a peer's string) is indented - an IPC peer cannot forge a record.
            // The message alone gets half the record's cap, so a long one leaves the exception's lines room.
            string message = UntrustedText.Cap(UntrustedText.Escape(formatter(state, exception)), CappedLogFile.MaxRecordChars / 2);
            var sb = new StringBuilder()
                .Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
                .Append(" [").Append(Short(logLevel)).Append("] ")
                .Append(_category).Append(": ").Append(message);
            if (exception is not null)
            {
                foreach (string line in exception.ToString().Split('\n'))
                    sb.Append(Environment.NewLine).Append(ContinuationIndent).Append(UntrustedText.Escape(line.TrimEnd('\r')));
            }
            _provider._file.Append(sb.ToString());
        }

        private static string Short(LogLevel level) => level switch
        {
            LogLevel.Trace => "TRC",
            LogLevel.Debug => "DBG",
            LogLevel.Information => "INF",
            LogLevel.Warning => "WRN",
            LogLevel.Error => "ERR",
            LogLevel.Critical => "CRT",
            _ => "???",
        };
    }
}
