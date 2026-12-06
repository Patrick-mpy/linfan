// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO.Compression;
using System.Text;

namespace LinFan.App.Services;

/// <summary>
/// Writes the diagnosis ZIP of Settings › Diagnostics: one text file per part, each run through the
/// <see cref="DiagnosisRedactor"/> - nothing in it names the user, their home folder or the computer.
/// </summary>
public static class DiagnosisBundle
{
    /// <summary>
    /// Longest file taken in whole; a longer one keeps its end, where the latest records are. The service cuts its log
    /// file to this already (<c>ServiceLogReader.MaxTextChars</c>), at a record.
    /// </summary>
    internal const int MaxFileChars = 2 * 1024 * 1024;

    /// <summary>Writes the ZIP. <paramref name="files"/>: name in the archive → its text; empty ones are left out.</summary>
    public static void Write(Stream target, IEnumerable<KeyValuePair<string, string>> files, DiagnosisRedactor redactor)
    {
        using var zip = new ZipArchive(target, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
        foreach ((string name, string text) in files)
        {
            if (string.IsNullOrEmpty(text))
                continue;
            ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writer.Write(redactor.Redact(Tail(text)));
        }
    }

    /// <summary>The text of a file, or empty when it is missing or unreadable (a link is not followed).</summary>
    public static string ReadFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null)
                return "";
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch
        {
            return ""; // the bundle goes out without it
        }
    }

    /// <summary>The end of a text over <see cref="MaxFileChars"/>, from the first whole line on.</summary>
    private static string Tail(string text)
    {
        if (text.Length <= MaxFileChars)
            return text;
        int newline = text.IndexOf('\n', text.Length - MaxFileChars - 1);
        return "… [truncated]\n" + (newline < 0 ? "" : text[(newline + 1)..]);
    }
}
