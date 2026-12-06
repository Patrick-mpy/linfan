// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Services;

namespace LinFan.Core.Tests;

/// <summary>
/// The file behind the daemon's and the GUI's log: one line per record, capped with one rolled file, owner-only, never
/// written through a link, and silent about its own IO errors.
/// </summary>
public sealed class CappedLogFileTests : IDisposable
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode Wider = OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"linfan-cappedlog-{Guid.NewGuid():N}");

    private string LogPath => Path.Combine(_dir, "logs", "test.log");

    private string Rolled => LogPath + ".1";

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private void CreateFolder() => Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);

    [Fact]
    public void NothingIsCreated_BeforeTheFirstRecord()
    {
        _ = new CappedLogFile(LogPath, 1000);

        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public void Records_AreAppended_OneLineEach_InAFolderCreatedOnTheFirstWrite()
    {
        var log = new CappedLogFile(LogPath, 1000);

        log.Append("first");
        log.Append("second");

        Assert.Equal(["first", "second"], File.ReadAllLines(LogPath));
    }

    [Fact]
    public void AFullFile_RollsIntoDotOne_ReplacingTheOlderOne()
    {
        CreateFolder();
        File.WriteAllText(Rolled, "oldest\n");
        var log = new CappedLogFile(LogPath, maxBytes: 100);

        log.Append(new string('a', 150));
        log.Append("after the roll");

        Assert.Equal([new string('a', 150)], File.ReadAllLines(Rolled));
        Assert.Equal(["after the roll"], File.ReadAllLines(LogPath));
    }

    [Fact]
    public void TheHeader_StartsEveryFileThisInstanceWrites_OnceEach()
    {
        int calls = 0;
        var log = new CappedLogFile(LogPath, maxBytes: 100, header: () => $"header {++calls}");

        log.Append(new string('a', 150));
        log.Append("b");
        log.Append("c");

        Assert.Equal(["header 1", new string('a', 150)], File.ReadAllLines(Rolled));
        Assert.Equal(["header 2", "b", "c"], File.ReadAllLines(LogPath));
    }

    [Fact]
    public void ARecordPastTheCap_IsCut_SoTheFileCannotOvershootItsBoundByMore()
    {
        var log = new CappedLogFile(LogPath, 1000);

        log.Append(new string('x', 10 * CappedLogFile.MaxRecordChars));

        string record = Assert.Single(File.ReadAllLines(LogPath));
        Assert.True(record.Length < CappedLogFile.MaxRecordChars + 64, $"record has {record.Length} chars");
        Assert.EndsWith("characters cut]", record);
    }

    [Fact]
    public void ANewFile_AndItsRolledCopy_AreOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
            return; // ACLs there; the folder decides
        var log = new CappedLogFile(LogPath, maxBytes: 100);

        log.Append(new string('a', 150));
        log.Append("b");

        Assert.Equal(OwnerOnly, File.GetUnixFileMode(LogPath));
        Assert.Equal(OwnerOnly, File.GetUnixFileMode(Rolled));
    }

    [Fact]
    public void OlderFiles_WithAWiderMode_AreNarrowedOnTheFirstWrite()
    {
        if (OperatingSystem.IsWindows())
            return;
        CreateFolder();
        File.WriteAllText(LogPath, "old\n");
        File.WriteAllText(Rolled, "older\n");
        File.SetUnixFileMode(LogPath, Wider);
        File.SetUnixFileMode(Rolled, Wider);

        new CappedLogFile(LogPath, 1000).Append("x");

        Assert.Equal(OwnerOnly, File.GetUnixFileMode(LogPath));
        Assert.Equal(OwnerOnly, File.GetUnixFileMode(Rolled));
    }

    [Fact]
    public void ALinkPlantedAsTheLogFile_IsNeitherFollowedNorChanged()
    {
        if (OperatingSystem.IsWindows())
            return; // creating links needs a privilege there
        CreateFolder();
        string victim = Path.Combine(_dir, "victim");
        File.WriteAllText(victim, "untouched");
        File.SetUnixFileMode(victim, Wider);
        File.CreateSymbolicLink(LogPath, victim);

        new CappedLogFile(LogPath, 1000).Append("must not land in the link's target");

        Assert.Equal("untouched", File.ReadAllText(victim));
        Assert.Equal(Wider, File.GetUnixFileMode(victim));
    }

    [Fact]
    public void ALinkPlantedAsTheRolledFile_IsReplaced_NotFollowed()
    {
        if (OperatingSystem.IsWindows())
            return;
        CreateFolder();
        string victim = Path.Combine(_dir, "victim");
        File.WriteAllText(victim, "untouched");
        File.SetUnixFileMode(victim, Wider);
        File.CreateSymbolicLink(Rolled, victim);
        var log = new CappedLogFile(LogPath, maxBytes: 100);

        log.Append(new string('a', 150));
        log.Append("b");

        Assert.Equal("untouched", File.ReadAllText(victim));
        Assert.Equal(Wider, File.GetUnixFileMode(victim));
        Assert.Null(new FileInfo(Rolled).LinkTarget);
        Assert.Equal([new string('a', 150)], File.ReadAllLines(Rolled));
    }

    [Fact]
    public void AnUnwritablePath_IsNoErrorOfItsOwn()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "logs"), ""); // a file where the folder should be
        var log = new CappedLogFile(LogPath, 1000);

        Assert.Null(Record.Exception(() => log.Append("x")));
    }

    [Fact]
    public void ARollThatFails_KeepsWritingToTheCurrentFile()
    {
        CreateFolder();
        Directory.CreateDirectory(Rolled); // a folder no file can replace
        var log = new CappedLogFile(LogPath, maxBytes: 100);

        log.Append(new string('a', 150));
        log.Append("b");

        Assert.Equal([new string('a', 150), "b"], File.ReadAllLines(LogPath));
    }
}
