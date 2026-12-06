// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using LinFan.Core.Services;

namespace LinFan.App.Services;

/// <summary>
/// The GUI's error log: errors the GUI caught - an exception nobody handled, a snapshot it could not read - as plain
/// lines in <c>&lt;ApplicationData&gt;/linfan/logs/gui.log</c>, next to <c>ui.json</c>. Errors only, nothing per tick.
/// The file is a <see cref="CappedLogFile"/> like the daemon's: capped at <see cref="DefaultMaxBytes"/> plus one rolled
/// file (<c>gui.log.1</c>), owner-only on Unix, never written through a link; foreign text is escaped onto its record's
/// line (<see cref="UntrustedText.Escape"/>).
/// <para>
/// The same error within <see cref="RepeatWindow"/> is counted, not written again, and at most
/// <see cref="MaxRecordsPerWindow"/> records go out per window: a failure on every tick must neither fill the log nor
/// roll its first, most telling record away. Best effort - a write that fails is dropped, the log never raises an error
/// of its own.
/// </para>
/// </summary>
public sealed class GuiErrorLog
{
    public const long DefaultMaxBytes = 1024 * 1024;
    public const int MaxRecordsPerWindow = 20;
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(1);

    private const string ContinuationIndent = "    ";
    private const int MaxTrackedErrors = 256;

    private static readonly Lazy<GuiErrorLog> LazyDefault = new(() => new GuiErrorLog(DefaultPath(), book: LogBook.Default));

    private readonly CappedLogFile _file;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly LogBook? _book;
    private readonly Dictionary<string, Repeat> _repeats = new(StringComparer.Ordinal);
    private long? _windowStart; // monotonic timestamps: a clock change must not reopen or stall the windows
    private int _windowCount;
    private int _heldBack; // records the budget kept out since the last one written

    /// <param name="clock">Time source of the repeat window and the timestamps (tests advance it by hand).</param>
    /// <param name="book">The live log that also gets each recorded error (Settings › Diagnostics); none in most tests.</param>
    public GuiErrorLog(string filePath, TimeProvider? clock = null, long maxBytes = DefaultMaxBytes, LogBook? book = null)
    {
        _book = book;
        _clock = clock ?? TimeProvider.System;
        // At the top of every file this process writes, so each record can be matched to the build behind it.
        _file = new CappedLogFile(filePath, maxBytes, () =>
            $"{Now()} [INF] LinFan GUI {UntrustedText.Escape(AppVersion.InformationalRaw)} on "
            + UntrustedText.Escape(RuntimeInformation.OSDescription));
    }

    /// <summary>This user's GUI log (<see cref="DefaultPath"/>); nothing is created before the first error.</summary>
    public static GuiErrorLog Default => LazyDefault.Value;

    public string FilePath => _file.FilePath;

    /// <summary>
    /// Beside the UI settings (<see cref="UiSettingsStore.DefaultPath"/>): the GUI runs as the user, not as the service.
    /// </summary>
    public static string DefaultPath() =>
        Path.Combine(Path.GetDirectoryName(UiSettingsStore.DefaultPath())!, "logs", "gui.log");

    /// <summary>
    /// Records an error. Returns whether it is new - neither a repeat within <see cref="RepeatWindow"/> nor held back by
    /// the budget - so a caller tells the user about new errors only. A write that fails still counts as new.
    /// </summary>
    public bool Error(string source, string message, Exception? exception = null)
    {
        lock (_gate)
        {
            long now = _clock.GetTimestamp();
            string key = string.Join("\u001F", source, message, exception?.GetType().FullName, exception?.Message);
            _repeats.TryGetValue(key, out Repeat? repeat);
            if (repeat is not null && _clock.GetElapsedTime(repeat.WrittenAt, now) < RepeatWindow)
            {
                repeat.Suppressed++;
                return false;
            }

            if (_windowStart is not { } start || _clock.GetElapsedTime(start, now) >= RepeatWindow)
            {
                _windowStart = now;
                _windowCount = 0;
            }
            if (_windowCount >= MaxRecordsPerWindow)
            {
                _heldBack++;
                return false;
            }
            _windowCount++;

            // The budget writes at most MaxRecordsPerWindow per window, so dropping the expired entries is enough.
            if (_repeats.Count >= MaxTrackedErrors)
            {
                foreach (string old in _repeats.Where(r => _clock.GetElapsedTime(r.Value.WrittenAt, now) >= RepeatWindow)
                             .Select(r => r.Key).ToList())
                    _repeats.Remove(old);
            }
            _repeats[key] = new Repeat(now);
            _file.Append(Record("ERR", source, message, exception, Notes(repeat?.Suppressed ?? 0)));
            _book?.AddWindow(LogSeverity.Error, source, exception is null ? message : $"{message} – {exception.Message}");
            return true;
        }
    }

    /// <summary>
    /// The record of an error that ends the process - written whatever the repeat window and the budget say: it is the
    /// one record that explains why the GUI is gone.
    /// </summary>
    public void Fatal(string source, string message, Exception? exception = null)
    {
        lock (_gate)
            _file.Append(Record("FTL", source, message, exception, Notes(0)));
    }

    private string Notes(int repeats)
    {
        var notes = new StringBuilder();
        if (repeats > 0)
            notes.Append(CultureInfo.InvariantCulture, $" (repeated {repeats} times since its last record)");
        if (_heldBack > 0)
            notes.Append(CultureInfo.InvariantCulture, $" ({_heldBack} further errors not recorded, rate limit)");
        _heldBack = 0;
        return notes.ToString();
    }

    private string Record(string level, string source, string message, Exception? exception, string notes)
    {
        // One record starts one line and nothing else does: exception messages may quote what the daemon sent.
        var sb = new StringBuilder()
            .Append(Now()).Append(" [").Append(level).Append("] ").Append(UntrustedText.Escape(source)).Append(": ")
            .Append(UntrustedText.Cap(UntrustedText.Escape(message), CappedLogFile.MaxRecordChars / 2)).Append(notes);
        if (exception is not null)
        {
            foreach (string line in exception.ToString().Split('\n'))
            {
                sb.Append(Environment.NewLine).Append(ContinuationIndent)
                  .Append(UntrustedText.Escape(line.TrimEnd('\r')));
            }
        }
        return sb.ToString(); // CappedLogFile caps the whole record
    }

    private string Now() => _clock.GetLocalNow().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private sealed class Repeat(long writtenAt)
    {
        public long WrittenAt { get; } = writtenAt;
        public int Suppressed { get; set; }
    }
}
