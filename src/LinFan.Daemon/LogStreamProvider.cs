// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Services;
using LinFan.Ipc.Messages;
using Microsoft.Extensions.Logging;

namespace LinFan.Daemon;

/// <summary>
/// Keeps the daemon's latest log records in memory for the GUI's live view (<see cref="IpcSnapshot.Log"/>). Information
/// and above always; debug detail only while <see cref="SetVerbose"/> has it on - and those reach only this provider: the
/// host's own filter keeps them out of the file and the journal.
/// <para>
/// Every member of the <c>linfan</c> group reads what this holds, so the IPC layer's records stay out: they name the
/// peers (uid, pid) and which connection sent which command - the audit trail is for whoever reads the daemon's own log.
/// Like the file log, this never throws into a logging call.
/// </para>
/// </summary>
internal sealed class LogStreamProvider : ILoggerProvider
{
    /// <summary>Records kept. Past it the oldest debug record goes first, so debug detail never pushes a warning out.</summary>
    public const int Capacity = 1000;

    /// <summary>Longest message kept: the GUI shows one line per record, and a record joins strings peers sent.</summary>
    public const int MaxMessageChars = 1000;

    /// <summary>
    /// Categories never kept (see the class remarks); <see cref="ServiceLogReader"/> leaves them out alike. The IPC
    /// layer's own namespace, so a move of the server or its transports cannot slip past it.
    /// </summary>
    internal static readonly string IpcCategoryPrefix = typeof(LinFan.Ipc.IpcServer).Namespace!;

    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly List<IpcLogRecord> _records = new();
    private long _seq;
    private DateTimeOffset? _verboseUntil;

    public LogStreamProvider(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    /// <summary>When debug detail ends, <c>null</c> while it is off.</summary>
    public DateTimeOffset? VerboseUntil
    {
        get
        {
            lock (_gate)
            {
                if (_verboseUntil is { } until && _clock.GetUtcNow() >= until)
                    _verboseUntil = null;
                return _verboseUntil;
            }
        }
    }

    /// <summary>Debug detail on for <see cref="IpcCommand.VerboseLogMinutes"/> minutes (again from now), or off.</summary>
    public void SetVerbose(bool on)
    {
        lock (_gate)
            _verboseUntil = on ? _clock.GetUtcNow().AddMinutes(IpcCommand.VerboseLogMinutes) : null;
    }

    /// <summary>The records held, oldest first.</summary>
    public IReadOnlyList<IpcLogRecord> Records()
    {
        lock (_gate)
            return _records.ToArray();
    }

    public ILogger CreateLogger(string categoryName) => categoryName.StartsWith(IpcCategoryPrefix, StringComparison.Ordinal)
        ? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance
        : new StreamLogger(this, ShortName(categoryName));

    public void Dispose() { }

    private bool IsEnabled(LogLevel level) => level switch
    {
        LogLevel.None or LogLevel.Trace => false,
        LogLevel.Debug => VerboseUntil is not null,
        _ => true,
    };

    private void Add(LogLevel level, string source, string message)
    {
        lock (_gate)
        {
            _records.Add(new IpcLogRecord(++_seq, _clock.GetLocalNow(), level.ToString(), source, message));
            if (_records.Count > Capacity)
            {
                int debug = _records.FindIndex(r => r.Level == nameof(LogLevel.Debug));
                _records.RemoveAt(debug >= 0 ? debug : 0);
            }
        }
    }

    private static string ShortName(string category)
    {
        int dot = category.LastIndexOf('.');
        return dot >= 0 && dot < category.Length - 1 ? category[(dot + 1)..] : category;
    }

    private sealed class StreamLogger(LogStreamProvider provider, string source) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => provider.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            try
            {
                string message = formatter(state, exception);
                if (exception is not null)
                    message += $" – {exception.GetType().Name}: {exception.Message}";
                provider.Add(logLevel, source,
                    UntrustedText.Cap(UntrustedText.Escape(message), MaxMessageChars));
            }
            catch
            {
                // a record that cannot be kept is dropped - logging never fails the caller
            }
        }
    }
}
