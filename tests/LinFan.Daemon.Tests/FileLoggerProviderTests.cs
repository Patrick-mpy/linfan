// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Services;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>
/// The provider's own part: level filter and record format. The file (roll, cap, mode, links) is
/// <see cref="CappedLogFile"/>'s and tested there.
/// </summary>
public class FileLoggerProviderTests
{
    private static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "linfan-logtest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void Writes_InformationLine_WithLevelAndCategory()
    {
        string dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "sub", "linfan.log"); // Unterordner wird best-effort angelegt
            using var provider = new FileLoggerProvider(path);
            ILogger log = provider.CreateLogger("MyCategory");

            log.LogInformation("hallo welt");

            string text = File.ReadAllText(path);
            Assert.Contains("hallo welt", text);
            Assert.Contains("[INF]", text);
            Assert.Contains("MyCategory", text);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void ALongMessage_LeavesTheExceptionItsLines()
    {
        string dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "linfan.log");
            using var provider = new FileLoggerProvider(path);
            ILogger log = provider.CreateLogger("Cat");

            log.LogWarning(new InvalidOperationException("the cause"), "Zuordnung: {Ids}", new string('x', 10 * CappedLogFile.MaxRecordChars));

            Assert.Contains("the cause", File.ReadAllText(path));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Debug_IsFiltered_AtDefaultMinLevel()
    {
        string dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "linfan.log");
            using var provider = new FileLoggerProvider(path); // minLevel = Information
            ILogger log = provider.CreateLogger("Cat");

            log.LogDebug("nur debug");
            log.LogInformation("sichtbar");

            string text = File.Exists(path) ? File.ReadAllText(path) : "";
            Assert.DoesNotContain("nur debug", text);
            Assert.Contains("sichtbar", text);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Rotates_WhenExceedingCap()
    {
        string dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "linfan.log");
            using var provider = new FileLoggerProvider(path, maxBytes: 200);
            ILogger log = provider.CreateLogger("Cat");

            for (int i = 0; i < 50; i++)
                log.LogInformation("Zeile mit etwas Text Nummer {N}", i);

            Assert.True(File.Exists(path + ".1"), "rollierte Datei sollte existieren");
            Assert.True(new FileInfo(path).Length < 1000, "aktuelle Datei sollte nach Rotation klein bleiben");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void PeerText_CannotForgeARecord_OrReachTheFileRaw()
    {
        string dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "linfan.log");
            using var provider = new FileLoggerProvider(path);
            ILogger log = provider.CreateLogger("Cat");

            log.LogWarning("Manuell aus: {Fan}", "x\n2026-01-01 00:00:00.000 [CRT] Forged: owned\0<0>\u001b]0;t\u0007");
            log.LogError(new InvalidOperationException("Unbekannter Lüfter: y\n2026-01-01 00:00:00.000 [CRT] Forged: again"),
                "Tick fehlgeschlagen");

            string[] lines = File.ReadAllLines(path);
            // Only the two real records start at column 0; every exception line is indented.
            Assert.Equal(2, lines.Count(l => l.Length > 0 && !char.IsWhiteSpace(l[0])));
            Assert.DoesNotContain(lines, l => l.StartsWith("2026-01-01", StringComparison.Ordinal));
            string text = File.ReadAllText(path);
            Assert.DoesNotContain('\0', text);
            Assert.DoesNotContain('\u001b', text);
            Assert.Contains("\\u000A2026-01-01", text); // the peer's line feed, visible and inert
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
