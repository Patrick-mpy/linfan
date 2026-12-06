// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Services;

namespace LinFan.App.Tests;

/// <summary>The live log's store (<see cref="LogBook"/>): service and window side, merged by time.</summary>
public sealed class LogBookTests
{
    private static LogEntry Service(int second, string message, LogSeverity level = LogSeverity.Info) =>
        new(DateTimeOffset.UnixEpoch.AddSeconds(second), level, FromService: true, "ControlLoopService", message);

    [Fact]
    public void ANewConnection_ReplacesTheServicesPart_FurtherSnapshotsAddToIt()
    {
        var book = new LogBook();
        book.AddService([Service(1, "a"), Service(2, "b")]);
        book.ReplaceService([Service(2, "b"), Service(3, "c")]); // what the service still holds, after a reconnect
        book.AddService([Service(4, "d")]);

        Assert.Equal(["b", "c", "d"], book.Entries().Select(e => e.Message));
    }

    [Fact]
    public void BothSides_AreMergedByTime()
    {
        var clock = new ManualClock();
        var book = new LogBook(clock);
        book.AddService([Service(-10, "earlier")]);
        book.AddWindow(LogSeverity.Info, "IPC", "window");
        book.AddService([Service((int)clock.GetUtcNow().ToUnixTimeSeconds() + 5, "later")]);

        Assert.Equal(["earlier", "window", "later"], book.Entries().Select(e => e.Message));
        Assert.False(book.Entries()[1].FromService);
    }

    [Fact]
    public void TheWindowsDebugDetail_IsKeptOnlyWhileVerbose()
    {
        var book = new LogBook();
        book.AddWindow(LogSeverity.Debug, "IPC", "hidden");
        book.WindowVerbose = true;
        book.AddWindow(LogSeverity.Debug, "IPC", "kept");

        Assert.Equal(["kept"], book.Entries().Select(e => e.Message));
    }

    [Fact]
    public void DebugDetail_GoesFirst_SoAWarningStays()
    {
        var book = new LogBook();
        book.AddService([Service(0, "the warning", LogSeverity.Warning)]);
        book.AddService(Enumerable.Range(1, LogBook.Capacity).Select(i => Service(i, $"d{i}", LogSeverity.Debug)));

        Assert.Equal("the warning", book.Entries()[0].Message);
        Assert.Equal(LogBook.Capacity, book.Entries().Count);
    }

    [Fact]
    public void ARecord_StaysOnOneLine_AndTheOldestGo()
    {
        var book = new LogBook();
        book.AddService([Service(0, "one\ntwo")]);
        Assert.DoesNotContain('\n', book.Entries()[0].Message);

        long before = book.Version;
        book.AddService(Enumerable.Range(1, LogBook.Capacity).Select(i => Service(i, $"r{i}")));
        Assert.True(book.Version > before);
        Assert.Equal(LogBook.Capacity, book.Entries().Count);
        Assert.Equal("r1", book.Entries()[0].Message);
    }
}
