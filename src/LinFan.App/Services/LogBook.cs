// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Services;

namespace LinFan.App.Services;

/// <summary>
/// The live log behind Settings › Diagnostics: the service's records as its log stream delivers them and this window's own
/// (connection changes, the errors <see cref="GuiErrorLog"/> records, with debug detail on the commands it sends). Written
/// from the IPC reader and the UI thread, read by the view's controller: every member is thread-safe, and
/// <see cref="Version"/> tells a reader whether anything changed since it last looked.
/// <para>
/// In memory only - the files are <c>gui.log</c> and the service's own log. A new connection brings the records the
/// service still holds, so they replace the service's part rather than repeat it.
/// </para>
/// </summary>
public sealed class LogBook
{
    /// <summary>Records kept per side. Past it the oldest debug record goes first, then the oldest.</summary>
    public const int Capacity = 1000;

    /// <summary>Longest message of the window's kept (the service caps its own).</summary>
    private const int MaxMessageChars = 1000;

    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly List<LogEntry> _service = new();
    private readonly List<LogEntry> _window = new();
    private long _version;
    private bool _windowVerbose;

    public LogBook(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    /// <summary>The one this window writes to; tests build their own.</summary>
    public static LogBook Default { get; } = new();

    /// <summary>Counts every change; a reader compares it with the value it last saw.</summary>
    public long Version
    {
        get
        {
            lock (_gate)
                return _version;
        }
    }

    /// <summary>Whether the window records its debug detail - on while the service's is (the same switch).</summary>
    public bool WindowVerbose
    {
        get
        {
            lock (_gate)
                return _windowVerbose;
        }
        set
        {
            lock (_gate)
                _windowVerbose = value;
        }
    }

    /// <summary>The records of a new connection: what the service still holds replaces what this book had from it.</summary>
    public void ReplaceService(IEnumerable<LogEntry> records)
    {
        lock (_gate)
        {
            _service.Clear();
            AddAll(_service, records);
        }
    }

    /// <summary>Records the service logged since the last snapshot.</summary>
    public void AddService(IEnumerable<LogEntry> records)
    {
        lock (_gate)
            AddAll(_service, records);
    }

    /// <summary>A record of this window's; debug detail only while <see cref="WindowVerbose"/>.</summary>
    public void AddWindow(LogSeverity level, string source, string message)
    {
        lock (_gate)
        {
            if (level == LogSeverity.Debug && !_windowVerbose)
                return;
            AddAll(_window, [new LogEntry(_clock.GetLocalNow(), level, FromService: false, source,
                UntrustedText.Cap(message, MaxMessageChars))]);
        }
    }

    /// <summary>Every record, oldest first; the two sides merged by time.</summary>
    public IReadOnlyList<LogEntry> Entries()
    {
        lock (_gate)
            return _service.Concat(_window).OrderBy(e => e.Time).ToList(); // stable: a side keeps its own order
    }

    private void AddAll(List<LogEntry> side, IEnumerable<LogEntry> records)
    {
        foreach (LogEntry record in records)
        {
            side.Add(record with { Source = UntrustedText.Escape(record.Source), Message = UntrustedText.Escape(record.Message) });
            if (side.Count > Capacity)
            {
                int debug = side.FindIndex(e => e.Level == LogSeverity.Debug);
                side.RemoveAt(debug >= 0 ? debug : 0);
            }
        }
        _version++;
    }
}
