// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using System.Text.Json;
using LinFan.Core.Services;
using LinFan.Ipc;
using LinFan.Ipc.Messages;
using LinFan.Ipc.Transport;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>
/// The daemon's log file as the diagnosis ZIP gets it (<see cref="ServiceLogReader"/>): rolled file, then current,
/// without the IPC layer's records - their exception lines included - and cut at its start to fit one snapshot line.
/// </summary>
public sealed class ServiceLogReaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "linfan-servicelog-" + Guid.NewGuid().ToString("N"));

    public ServiceLogReaderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string LogPath => Path.Combine(_dir, "linfan.log");

    private static string Header(int second, string category, string level = "INF") =>
        $"2026-11-28 10:00:{second:00}.000 [{level}] {category}: ";

    private static string Text((string? Text, string? Problem) read)
    {
        Assert.Null(read.Problem);
        return Assert.IsType<string>(read.Text);
    }

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void TheIpcLayersRecords_StayOut_WithTheirExceptionLines_WrittenByTheRealLogger()
    {
        using (var provider = new FileLoggerProvider(LogPath))
        {
            ILogger loop = provider.CreateLogger("LinFan.Daemon.ControlLoopService");
            ILogger server = provider.CreateLogger("LinFan.Ipc.IpcServer");
            ILogger transport = provider.CreateLogger("LinFan.Ipc.Transport.UnixSocketServerTransport");
            loop.LogInformation("loop started");
            server.LogInformation("IPC: saveConfig from connection #3 (uid=1000 gid=1000 pid=4242).");
            server.LogWarning(new InvalidOperationException("peer uid=1000 secret detail"), "IPC: handling the command failed.");
            transport.LogInformation("peer pid=4242 connected");
            loop.LogWarning(new TimeoutException("the fan did not answer"), "write failed");
            loop.LogInformation("loop still running");
        }

        string text = Text(ServiceLogReader.Read(LogPath));

        Assert.Contains("loop started", text);
        Assert.Contains("write failed", text);
        Assert.Contains("the fan did not answer", text); // a kept record keeps its exception lines
        Assert.Contains("loop still running", text);
        Assert.DoesNotContain("LinFan.Ipc", text);
        Assert.DoesNotContain("uid=1000", text);
        Assert.DoesNotContain("secret detail", text);
        Assert.DoesNotContain("pid=4242", text);
        Assert.DoesNotContain(nameof(InvalidOperationException), text);
    }

    [Fact]
    public void ARecordForgedInsideAnIpcRecord_DoesNotSurface()
    {
        string forged = "\n" + Header(1, "LinFan.Startup") + "forged uid=1000";
        using (var provider = new FileLoggerProvider(LogPath))
        {
            ILogger server = provider.CreateLogger("LinFan.Ipc.IpcServer");
            server.LogInformation("IPC: peer said {Text}", forged);
            server.LogWarning(new IOException("bad line" + forged), "IPC: reading failed.");
            provider.CreateLogger("LinFan.Startup").LogInformation("own record");
        }

        string text = Text(ServiceLogReader.Read(LogPath));

        Assert.DoesNotContain("forged", text);
        Assert.DoesNotContain("uid=1000", text);
        Assert.Equal([Header(0, "LinFan.Startup")[23..] + "own record"], Lines(text).Select(l => l[23..]));
    }

    [Fact]
    public void TheIpcPrefix_IsTheNamespaceTheServerLogsUnder()
    {
        // The daemon hands the server an ILogger<IpcServer>, the server hands it on to its transports.
        using var provider = new FileLoggerProvider(LogPath);
        using ILoggerFactory factory = LoggerFactory.Create(b => b.AddProvider(provider));
        factory.CreateLogger<IpcServer>().LogInformation("IPC: connection #1 accepted (uid=1000).");
        factory.CreateLogger<UnixSocketServerTransport>().LogInformation("peer uid=1000 refused");
        factory.CreateLogger("LinFan.Startup").LogInformation("own record");

        string text = Text(ServiceLogReader.Read(LogPath));

        Assert.Equal("LinFan.Ipc", LogStreamProvider.IpcCategoryPrefix);
        Assert.DoesNotContain("uid=1000", text);
        Assert.Contains("own record", text);
    }

    [Fact]
    public void TheRolledFileComesFirst()
    {
        File.WriteAllText(LogPath + ".1", Header(1, "LinFan.Startup") + "older\n");
        File.WriteAllText(LogPath, Header(2, "LinFan.Startup") + "newer\n");

        Assert.Equal([Header(1, "LinFan.Startup") + "older", Header(2, "LinFan.Startup") + "newer"],
            Lines(Text(ServiceLogReader.Read(LogPath))));
    }

    [Fact]
    public void LinesBeforeAFilesFirstRecord_GoToo()
    {
        File.WriteAllText(LogPath, "    at a stack frame of a record left out\nstray text\n"
            + Header(1, "LinFan.Startup") + "kept\n    at its own frame\n");

        Assert.Equal([Header(1, "LinFan.Startup") + "kept", "    at its own frame"],
            Lines(Text(ServiceLogReader.Read(LogPath))));
    }

    [Fact]
    public void NoRecordCarriesOverFromTheRolledFile_AndARolledFileCutInsideAnIpcRecord_LeaksNothing()
    {
        // .1: an IPC record whose exception lines the read starts in, then a kept record. The current file begins with
        // lines of no record of its own - they must not count as the kept record's.
        string ipc = Header(1, "LinFan.Ipc.IpcServer") + "IPC: failed\n"
            + string.Concat(Enumerable.Range(0, 50).Select(i => $"    at peer uid=1000 frame {i}\n"));
        string kept = Header(2, "LinFan.Startup") + "rolled kept\n";
        File.WriteAllText(LogPath + ".1", ipc + kept);
        string current = "    at leaked uid=1000\n" + Header(3, "LinFan.Startup") + "current kept\n";
        File.WriteAllText(LogPath, current);

        string text = Text(ServiceLogReader.Read(LogPath, maxReadBytes: current.Length + kept.Length + 200));

        Assert.DoesNotContain("uid=1000", text);
        Assert.Equal([ServiceLogReader.CutMarker, kept.TrimEnd('\n'), Header(3, "LinFan.Startup") + "current kept"],
            Lines(text));
    }

    [Fact]
    public void WithoutAFileLog_TheAnswerSaysSo()
    {
        Assert.Equal((null, IpcServiceLog.NoFileLog), ServiceLogReader.Read(null));
    }

    [Fact]
    public void WithoutEitherFile_TheLogIsMissing()
    {
        Assert.Equal((null, IpcServiceLog.Missing), ServiceLogReader.Read(LogPath));
    }

    [Fact]
    public void AFileHeldExclusively_IsUnreadable_AndNoError()
    {
        if (!OperatingSystem.IsWindows())
            return; // FileShare.None is a Windows lock; Unix locks are advisory and the reader takes none
        File.WriteAllText(LogPath, Header(1, "LinFan.Startup") + "held\n");
        using var held = new FileStream(LogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.Equal((null, IpcServiceLog.Unreadable), ServiceLogReader.Read(LogPath));
    }

    [Fact]
    public void AFolderWhereTheLogShouldBe_IsUnreadable()
    {
        Directory.CreateDirectory(LogPath);

        Assert.Equal((null, OperatingSystem.IsWindows() ? IpcServiceLog.Missing : IpcServiceLog.Unreadable),
            ServiceLogReader.Read(LogPath));
    }

    [Fact]
    public void ALinkWhereTheLogShouldBe_IsNotFollowed()
    {
        if (OperatingSystem.IsWindows())
            return; // creating links needs a privilege there
        string victim = Path.Combine(_dir, "victim");
        File.WriteAllText(victim, Header(1, "LinFan.Startup") + "secret of another file\n");
        File.CreateSymbolicLink(LogPath, victim);

        Assert.Equal((null, IpcServiceLog.Unreadable), ServiceLogReader.Read(LogPath));

        File.CreateSymbolicLink(LogPath + ".1", victim);
        File.Delete(LogPath);
        File.WriteAllText(LogPath, Header(2, "LinFan.Startup") + "own\n");
        string text = Text(ServiceLogReader.Read(LogPath));
        Assert.Contains("own", text);
        Assert.DoesNotContain("secret", text);
    }

    [Fact]
    public async Task AFifoWhereTheLogShouldBe_DoesNotHang()
    {
        if (!OperatingSystem.IsLinux())
            return; // mkfifo
        using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", LogPath))
            await mkfifo.WaitForExitAsync();
        Assert.True(File.Exists(LogPath));

        Task<(string? Text, string? Problem)> read = Task.Run(() => ServiceLogReader.Read(LogPath));

        Assert.Equal((null, IpcServiceLog.Unreadable), await read.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void ACap_KeepsTheNewestEnd_FromARecordOn()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 200; i++)
        {
            sb.Append(Header(i % 60, "LinFan.Daemon.ControlLoopService")).Append("record ").Append(i).Append('\n')
              .Append("    at frame of record ").Append(i).Append('\n');
        }
        File.WriteAllText(LogPath, sb.ToString());

        foreach ((string? text, _) in new[]
        {
            ServiceLogReader.Read(LogPath, maxEncodedBytes: 2000),
            ServiceLogReader.Read(LogPath, maxTextChars: 2000),
        })
        {
            string[] lines = Lines(text!);
            Assert.Equal(ServiceLogReader.CutMarker, lines[0]);
            Assert.StartsWith("2026-", lines[1]);
            Assert.Equal("    at frame of record 199", lines[^1]);
            Assert.DoesNotContain("record 0\n", text);
            Assert.True(JsonEncodedText.Encode(text!).EncodedUtf8Bytes.Length <= 2000 || text!.Length <= 2000);
        }
    }

    [Fact]
    public async Task AWholeLogOfNonAsciiText_StillFitsOneSnapshotLine_ForTheRealClient()
    {
        // Two files of umlauts and degree signs, past their usual cap: each such character takes six bytes
        // JSON-escaped, the worst case for the line.
        string record = Header(1, "LinFan.Daemon.ControlLoopService") + new string('ü', 200) + " 50 °C → 60 °C\n";
        string file = string.Concat(Enumerable.Repeat(record, 3 * 512 * 1024 / Encoding.UTF8.GetByteCount(record) + 1));
        File.WriteAllText(LogPath + ".1", file);
        File.WriteAllText(LogPath, file);

        (string? text, _) = ServiceLogReader.Read(LogPath);
        byte[] line = IpcJson.SerializeLine(new IpcSnapshot(DaemonStatus.Active, false, 40, [], [],
            ServiceLog: new IpcServiceLog("r", text)));

        await using var client = new IpcClient("wire", new BytesTransport(line));
        await client.ConnectAsync();
        IpcSnapshot? read = null;
        await foreach (IpcSnapshot? snapshot in client.ReadSnapshotsAsync())
        {
            read = snapshot;
            break;
        }
        Assert.NotNull(read); // null: the client could not take the line
        Assert.Equal(text, read.ServiceLog!.Text);
        Assert.StartsWith(ServiceLogReader.CutMarker, text);
        Assert.True(line.Length > ServiceLogReader.MaxEncodedBytes * 9 / 10); // the encoded cap was the bound
    }

    [Fact]
    public void TheServersRequestIdBound_IsTheDaemonsForEveryRequestId()
    {
        Assert.Equal(ConfigLimits.MaxTextLength, IpcServer.MaxRequestIdChars);
    }

    private sealed class BytesTransport(byte[] bytes) : IIpcClientTransport
    {
        public Task<Stream> ConnectAsync(string endpoint, CancellationToken ct) =>
            Task.FromResult<Stream>(new InboundStream(bytes));
    }

    /// <summary>Delivers fixed bytes; what the client writes (its opt-ins) goes nowhere.</summary>
    private sealed class InboundStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _incoming = new(bytes, writable: false);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _incoming.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
    }
}
