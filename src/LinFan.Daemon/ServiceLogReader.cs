// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LinFan.Ipc.Messages;
using Microsoft.Win32.SafeHandles;

namespace LinFan.Daemon;

/// <summary>
/// Reads the daemon's log file (<see cref="FileLoggerProvider"/>) for the diagnosis ZIP of a GUI
/// (<see cref="IpcCommand.ServiceLog"/>): the rolled file, then the current one, newest end first within a budget.
/// <para>
/// Every member of the <c>linfan</c> group may ask, so the IPC layer's records stay out, like in the live stream
/// (<see cref="LogStreamProvider"/>): the audit trail - peers, who sent which command - is for whoever reads the file
/// itself. A record is one header line (<c>yyyy-MM-dd HH:mm:ss.fff [LVL] category: message</c>) and the indented lines
/// of its exception; the writer escapes everything else onto the header line, so a line that is no header belongs to
/// the record before it and goes with it. Fail-closed, in each file on its own: lines before its first header - a file
/// read from the middle, or one that begins inside a record - go too.
/// </para>
/// </summary>
internal static partial class ServiceLogReader
{
    /// <summary>
    /// Bytes read from the two files at most, from their newest end: both at their cap (1 MB each), with room.
    /// </summary>
    public const int MaxReadBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Longest text sent, counted as it goes on the wire: JSON-escaped UTF-8, where a non-ASCII character takes up to
    /// six bytes. Below the client's line bound (16 MiB, <c>IpcClient</c>) it leaves the rest of the snapshot - a
    /// changed config (saved up to 4 MiB) and new live log records - its room: a longer line would reach the GUI as an
    /// unreadable snapshot.
    /// </summary>
    public const int MaxEncodedBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Longest text sent in characters - the GUI's cap for a file in the diagnosis ZIP
    /// (<c>DiagnosisBundle.MaxFileChars</c>), so the text is cut here, at a record, and not a second time there.
    /// </summary>
    public const int MaxTextChars = 2 * 1024 * 1024;

    /// <summary>The first line of a text cut at its start.</summary>
    public const string CutMarker = "[… older records left out]";

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} \[[A-Z?]{3}\] (?<category>[^ :]+): ",
        RegexOptions.CultureInvariant)]
    private static partial Regex RecordHeader();

    /// <summary>
    /// The log at <paramref name="path"/> (<c>null</c>: the daemon writes none) as <see cref="IpcServiceLog"/> carries
    /// it: its text, or without one why. Never throws for a file it cannot read - that is
    /// <see cref="IpcServiceLog.Unreadable"/>.
    /// </summary>
    public static (string? Text, string? Problem) Read(string? path, int maxReadBytes = MaxReadBytes,
        int maxEncodedBytes = MaxEncodedBytes, int maxTextChars = MaxTextChars)
    {
        if (path is null)
            return (null, IpcServiceLog.NoFileLog);

        // Newest first: the current file takes from the budget before the rolled one.
        Part current = ReadTail(path, maxReadBytes);
        Part rolled = ReadTail(path + ".1", maxReadBytes - current.Bytes);
        if (current.Text is null && rolled.Text is null)
        {
            bool missing = current.Problem == IpcServiceLog.Missing && rolled.Problem == IpcServiceLog.Missing;
            return (null, missing ? IpcServiceLog.Missing : IpcServiceLog.Unreadable);
        }

        var lines = new List<string>();
        foreach (string text in new[] { rolled.Text, current.Text }.OfType<string>())
        {
            bool keep = false; // fail-closed until this file's first header: no record carries over from the other
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                Match header = RecordHeader().Match(line);
                if (header.Success)
                {
                    keep = !header.Groups["category"].Value.StartsWith(LogStreamProvider.IpcCategoryPrefix,
                        StringComparison.Ordinal);
                }
                if (keep && line.Length > 0)
                    lines.Add(line);
            }
        }
        bool cut = current.Cut || rolled.Cut;
        int first = FirstWithin(lines, maxEncodedBytes - Encoded(CutMarker), maxTextChars - CutMarker.Length - 2,
            ref cut);
        var sb = new StringBuilder();
        if (cut)
            sb.Append(CutMarker).Append('\n');
        for (int i = first; i < lines.Count; i++)
            sb.Append(lines[i]).Append('\n');
        return (sb.ToString(), null);
    }

    /// <summary>
    /// The first of <paramref name="lines"/> to send: as many of the newest as fit both budgets, starting at a record's
    /// header. Sets <paramref name="cut"/> when older ones are left out.
    /// </summary>
    private static int FirstWithin(List<string> lines, int encodedBudget, int charBudget, ref bool cut)
    {
        int first = lines.Count;
        long encoded = 0, chars = 0;
        while (first > 0)
        {
            string line = lines[first - 1];
            encoded += Encoded(line);
            chars += line.Length + 2; // the GUI joins the lines with its own line break, CR LF on Windows
            if (encoded > encodedBudget || chars > charBudget)
                break;
            first--;
        }
        if (first == 0)
            return 0;
        cut = true;
        while (first < lines.Count && !RecordHeader().IsMatch(lines[first]))
            first++;
        return first;
    }

    /// <summary>The bytes a line takes in the JSON string, with its line feed (<c>\n</c>).</summary>
    private static int Encoded(string line) => JsonEncodedText.Encode(line).EncodedUtf8Bytes.Length + 2;

    /// <param name="Text">The file's text, <c>null</c> when it could not be read (<paramref name="Problem"/>).</param>
    /// <param name="Bytes">Bytes read.</param>
    /// <param name="Cut">The file was read from the middle; its first, partial line is gone.</param>
    private readonly record struct Part(string? Text, int Bytes, bool Cut, string? Problem);

    /// <summary>
    /// The last <paramref name="budget"/> bytes of the file at <paramref name="path"/>, from the first whole line on.
    /// The daemon runs as root and what it reads goes to every group member, so it reads only the file itself: never
    /// through a link, and never an entry that cannot seek or has no length - a FIFO or a device, whose read could hang
    /// or never end.
    /// </summary>
    private static Part ReadTail(string path, int budget)
    {
        try
        {
            using SafeFileHandle? handle = Open(path, out bool missing);
            if (handle is null)
                return new Part(null, 0, false, missing ? IpcServiceLog.Missing : IpcServiceLog.Unreadable);
            using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 0);
            if (!stream.CanSeek)
                return new Part(null, 0, false, IpcServiceLog.Unreadable);
            long length = stream.Length;
            if (length == 0)
                return new Part("", 0, false, null);
            if (budget <= 0)
                return new Part("", 0, Cut: true, null);

            long start = Math.Max(0, length - budget);
            stream.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[(int)Math.Min(budget, length - start)];
            int read = 0;
            while (read < buffer.Length && stream.Read(buffer, read, buffer.Length - read) is > 0 and var n)
                read += n;
            string text = Encoding.UTF8.GetString(buffer, 0, read);
            if (start > 0)
            {
                // Read from the middle: the first line is a piece, possibly of a record left out.
                int newline = text.IndexOf('\n');
                text = newline < 0 ? "" : text[(newline + 1)..];
            }
            return new Part(text, read, start > 0, null);
        }
        catch
        {
            return new Part(null, 0, false, IpcServiceLog.Unreadable);
        }
    }

    /// <summary>
    /// Opens <paramref name="path"/> for reading without following a link at it; <c>null</c> when it cannot be opened
    /// (<paramref name="missing"/>: because there is nothing). Linux and macOS: one <c>open(2)</c> with
    /// <c>O_NOFOLLOW</c> - no gap between a check and the open for a link or a FIFO to be swapped in - and
    /// <c>O_NONBLOCK</c>, so a FIFO's open does not wait for a writer. Windows: a link check, then the open; the log's
    /// folder there is the administrators'.
    /// </summary>
    private static SafeFileHandle? Open(string path, out bool missing)
    {
        missing = false;
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            int fd = open(path, OpenFlags());
            if (fd >= 0)
                return new SafeFileHandle(fd, ownsHandle: true);
            missing = Marshal.GetLastPInvokeError() == ENOENT;
            return null;
        }

        var info = new FileInfo(path);
        if (info.LinkTarget is not null)
            return null;
        if (!info.Exists)
        {
            missing = true;
            return null;
        }
        // The logger appends and rolls while this reads; anything less would make those fail.
        return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    private const int ENOENT = 2; // Linux and macOS alike

    /// <summary><c>O_RDONLY | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC</c> of the running kernel and architecture.</summary>
    private static int OpenFlags()
    {
        if (OperatingSystem.IsMacOS())
            return 0x0004 | 0x0100 | 0x01000000;
        // Linux: O_NOFOLLOW is 0400000 (octal) on the generic layout (x86, s390x, riscv, loongarch) but 0100000 on arm,
        // arm64 and powerpc; O_NONBLOCK (04000) and O_CLOEXEC (02000000) are the same on all of them.
        int noFollow = RuntimeInformation.ProcessArchitecture
            is Architecture.Arm or Architecture.Arm64 or Architecture.Armv6 or Architecture.Ppc64le
            ? 0x8000
            : 0x20000;
        return 0x800 | noFollow | 0x80000;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
}
