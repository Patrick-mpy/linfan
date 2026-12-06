// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;

namespace LinFan.Core.Services;

/// <summary>
/// The file behind a plain-text log - the daemon's and the GUI's: records appended as UTF-8 lines, capped at a size
/// with one rolled file (<c>&lt;path&gt;.1</c>), owner-only on Unix, never written through a link. Best effort: an
/// IO error drops the record, a log never raises an error of its own (diagnosis is never more critical than the
/// control path). Thread-safe.
/// </summary>
public sealed class CappedLogFile
{
    /// <summary>
    /// Longest record written. The size check runs before each append, so this is what the file can overshoot its
    /// bound by - a record may join text a peer sent, and without a cap one record could exceed the bound many times
    /// over. Far above a real one, stack traces included.
    /// </summary>
    public const int MaxRecordChars = 16 * 1024;

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string _rolled;
    private readonly long _maxBytes;
    private readonly Func<string>? _header;
    private readonly object _gate = new();
    private bool _ready; // folder created and older files narrowed, once per instance
    private bool _headerWritten; // the current file starts with this instance's header

    /// <param name="header">
    /// A line written at the top of every file this instance writes to - the first one and each after a roll; called
    /// right before it is written.
    /// </param>
    public CappedLogFile(string path, long maxBytes, Func<string>? header = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        FilePath = path;
        _rolled = path + ".1";
        _maxBytes = maxBytes;
        _header = header;
    }

    public string FilePath { get; }

    /// <summary>
    /// Appends <paramref name="record"/> as one line, cut to <see cref="MaxRecordChars"/>. The folder is created on the
    /// first call, not before - a log that is never written leaves no trace.
    /// </summary>
    public void Append(string record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_gate)
        {
            try
            {
                if (!_ready)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    NarrowExistingFiles();
                    _ready = true;
                }
                if (RollIfTooLarge())
                    _headerWritten = false;
                if (IsLink(FilePath))
                    return;

                var text = new StringBuilder();
                if (_header is not null && !_headerWritten)
                    text.Append(_header()).Append(Environment.NewLine);
                text.Append(UntrustedText.Cap(record, MaxRecordChars)).Append(Environment.NewLine);
                using var stream = new FileStream(FilePath, OwnerOnlyAppend());
                stream.Write(Encoding.UTF8.GetBytes(text.ToString()));
                _headerWritten = true;
            }
            catch
            {
                // best effort: a log that cannot be written must not become the next error
            }
        }
    }

    /// <summary>
    /// A log holds stack traces and what peers sent - nobody else's business: a new file is created owner-only (a root
    /// daemon's under /etc/linfan would otherwise be world-readable with the default umask).
    /// </summary>
    private static FileStreamOptions OwnerOnlyAppend()
    {
        var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = OwnerOnly;
        return options;
    }

    /// <summary>
    /// A file from before - an older build, or a process started through sudo with a wider umask - keeps its mode until
    /// it rolls over: narrow it once. Only touched when it differs, so a file already right costs no write.
    /// </summary>
    private void NarrowExistingFiles()
    {
        if (OperatingSystem.IsWindows())
            return; // ACLs there; the folder decides
        foreach (string file in new[] { FilePath, _rolled })
        {
            try
            {
                if (File.Exists(file) && !IsLink(file) && File.GetUnixFileMode(file) != OwnerOnly)
                    File.SetUnixFileMode(file, OwnerOnly);
            }
            catch
            {
                // best effort, like every other step here
            }
        }
    }

    /// <summary>
    /// A link where the log should be is never followed: a privileged process run with a user's HOME writes into a
    /// folder that user owns, and a planted link would let it change and fill any file. The log then stays silent.
    /// </summary>
    private static bool IsLink(string path)
    {
        try { return new FileInfo(path).LinkTarget is not null; }
        catch { return true; } // cannot tell - do not risk it
    }

    /// <summary>
    /// Moves a full log to <c>.1</c>; returns whether it did. One replacing rename (Unix: rename(2), Windows: MoveFileEx
    /// with replace): a link at <c>.1</c> is replaced, not followed, and a rename that fails keeps the old <c>.1</c> -
    /// a delete first would lose it, and leave a gap for something else to appear there.
    /// </summary>
    private bool RollIfTooLarge()
    {
        try
        {
            var file = new FileInfo(FilePath);
            if (!file.Exists || file.Length < _maxBytes)
                return false;
            File.Move(FilePath, _rolled, overwrite: true);
            return true;
        }
        catch
        {
            return false; // keep writing to the current file rather than lose the record
        }
    }
}
