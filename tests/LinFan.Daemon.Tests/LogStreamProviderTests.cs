// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Ipc.Messages;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>The daemon's log as the GUI's live view gets it (<see cref="LogStreamProvider"/>).</summary>
public class LogStreamProviderTests
{
    private sealed class WallClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 16, 8, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The host's wiring (<c>DaemonHost</c>): information by default, debug past the filter for the stream only.</summary>
    private static (ILoggerFactory Factory, CollectingProvider Other) Host(LogStreamProvider stream)
    {
        var other = new CollectingProvider();
        ILoggerFactory factory = LoggerFactory.Create(b => b
            .SetMinimumLevel(LogLevel.Information)
            .AddProvider(other)
            .AddProvider(stream)
            .AddFilter<LogStreamProvider>(null, LogLevel.Debug));
        return (factory, other);
    }

    [Fact]
    public void Information_IsKept_DebugOnlyWhileVerbose_AndNeverInTheOtherSinks()
    {
        var clock = new WallClock();
        var stream = new LogStreamProvider(clock);
        var (factory, other) = Host(stream);
        ILogger log = factory.CreateLogger("LinFan.Daemon.ControlLoopService");

        log.LogInformation("an info");
        log.LogDebug("hidden debug");
        stream.SetVerbose(true);
        log.LogDebug("a debug");

        Assert.Equal(["an info", "a debug"], stream.Records().Select(r => r.Message));
        Assert.Equal(["Information", "Debug"], stream.Records().Select(r => r.Level));
        Assert.Equal("ControlLoopService", stream.Records()[0].Source);
        Assert.Equal(["an info"], other.Messages); // debug never reaches the file or the journal
    }

    [Fact]
    public void Verbose_EndsByItself()
    {
        var clock = new WallClock();
        var stream = new LogStreamProvider(clock);
        stream.SetVerbose(true);
        Assert.Equal(clock.Now.AddMinutes(IpcCommand.VerboseLogMinutes), stream.VerboseUntil);

        clock.Now = clock.Now.AddMinutes(IpcCommand.VerboseLogMinutes);
        Assert.Null(stream.VerboseUntil);

        stream.SetVerbose(true);
        stream.SetVerbose(false);
        Assert.Null(stream.VerboseUntil);
    }

    [Fact]
    public void TheIpcLayersRecords_StayOut()
    {
        // They name the peers and who sent which command - every member of the group reads the stream.
        var stream = new LogStreamProvider();
        var (factory, other) = Host(stream);

        factory.CreateLogger("LinFan.Ipc.IpcServer").LogInformation("IPC: saveConfig from connection #3 (uid=1000)");

        Assert.Empty(stream.Records());
        Assert.Single(other.Messages);
    }

    [Fact]
    public void ARecord_StaysOnOneLine_NamesItsException_AndIsCapped()
    {
        var stream = new LogStreamProvider();
        var (factory, _) = Host(stream);
        ILogger log = factory.CreateLogger("LinFan.Daemon.ControlLoopService");

        log.LogWarning(new IOException("disk\nfull"), "first\nsecond");
        log.LogWarning("{Text}", new string('x', 5000));

        IpcLogRecord record = stream.Records()[0];
        Assert.DoesNotContain('\n', record.Message);
        Assert.StartsWith("first", record.Message);
        Assert.Contains("IOException: disk", record.Message);
        Assert.True(stream.Records()[1].Message.Length < LogStreamProvider.MaxMessageChars + 50);
    }

    [Fact]
    public void TheOldestRecordsGo_TheNumbersGoOn()
    {
        var stream = new LogStreamProvider();
        var (factory, _) = Host(stream);
        ILogger log = factory.CreateLogger("x");

        for (int i = 0; i < LogStreamProvider.Capacity + 5; i++)
            log.LogInformation("record {I}", i);

        IReadOnlyList<IpcLogRecord> records = stream.Records();
        Assert.Equal(LogStreamProvider.Capacity, records.Count);
        Assert.Equal(6, records[0].Seq);
        Assert.Equal(LogStreamProvider.Capacity + 5, records[^1].Seq);
    }

    [Fact]
    public void DebugDetail_GoesFirst_SoAWarningStays()
    {
        var stream = new LogStreamProvider();
        var (factory, _) = Host(stream);
        ILogger log = factory.CreateLogger("x");
        log.LogWarning("the warning");
        stream.SetVerbose(true);

        for (int i = 0; i < LogStreamProvider.Capacity * 2; i++)
            log.LogDebug("tick {I}", i);

        Assert.Equal("the warning", stream.Records()[0].Message);
        Assert.Equal(LogStreamProvider.Capacity, stream.Records().Count);
    }

    private sealed class CollectingProvider : ILoggerProvider
    {
        public List<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose() { }

        private sealed class Logger(CollectingProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (owner.Messages)
                    owner.Messages.Add(formatter(state, exception));
            }
        }
    }
}
