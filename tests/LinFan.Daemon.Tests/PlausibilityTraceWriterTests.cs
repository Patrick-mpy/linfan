// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using LinFan.Core.Services;
using LinFan.Daemon;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>The plausibility trace file: small enough for a long observation, yet showing every change of verdict.</summary>
public sealed class PlausibilityTraceWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "linfan-trace-" + Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new();

    private PlausibilityTraceWriter NewWriter() => new(Path.Combine(_dir, PlausibilityTraceWriter.FileName), _clock);

    private string[] Lines(PlausibilityTraceWriter writer) =>
        File.Exists(writer.FilePath) ? File.ReadAllLines(writer.FilePath).Where(l => !l.StartsWith('#')).ToArray() : [];

    private static PlausibilityReading Reading(
        double rpm = 600, CalibrationMismatch? verdict = CalibrationMismatch.Slower, CalibrationMismatch? reported = null,
        string fan = "hwmon7/pwm1") => new(fan, 128, rpm, 1200, InStartRegion: false, verdict, reported);

    [Fact]
    public void TheFirstReadingOfAFan_IsWritten_WithWhatTheCheckSaw()
    {
        PlausibilityTraceWriter writer = NewWriter();

        writer.Write([Reading()]);

        string line = Assert.Single(Lines(writer));
        Assert.Contains("fan=hwmon7/pwm1 pwm=128 rpm=600 expected=1200 ratio=0.50 start=no verdict=Slower reported=-", line);
    }

    [Fact]
    public void AnUnchangedVerdict_IsWrittenOncePerMinute_NotEveryTick()
    {
        PlausibilityTraceWriter writer = NewWriter();

        writer.Write([Reading()]);
        for (int i = 0; i < 5; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(10));
            writer.Write([Reading()]);
        }
        Assert.Single(Lines(writer));

        _clock.Advance(TimeSpan.FromSeconds(11)); // 61 s since the first line
        writer.Write([Reading()]);

        Assert.Equal(2, Lines(writer).Length);
    }

    [Fact]
    public void AChangedVerdict_IsWrittenAtOnce_AndAPlausibleOneSaysSo()
    {
        PlausibilityTraceWriter writer = NewWriter();

        writer.Write([Reading()]);
        writer.Write([Reading(rpm: 1150, verdict: null)]);
        writer.Write([Reading(verdict: CalibrationMismatch.Slower, reported: CalibrationMismatch.Slower)]);

        string[] lines = Lines(writer);
        Assert.Equal(3, lines.Length);
        Assert.Contains("verdict=plausible reported=-", lines[1]);
        Assert.Contains("reported=Slower", lines[2]);
    }

    [Fact]
    public void EachFan_IsThrottledOnItsOwn()
    {
        PlausibilityTraceWriter writer = NewWriter();

        writer.Write([Reading(fan: "a")]);
        writer.Write([Reading(fan: "a"), Reading(fan: "b")]);

        Assert.Equal(["a", "b"], Lines(writer).Select(l => l.Split("fan=")[1].Split(' ')[0]));
    }

    [Fact]
    public void ThePathBeside_IsInTheLogsFolder_AndNullWithoutALog()
    {
        string log = Path.Combine(_dir, "linfan.log");

        Assert.Equal(Path.Combine(_dir, "plausibility.log"), PlausibilityTraceWriter.PathBeside(log));
        Assert.Null(PlausibilityTraceWriter.PathBeside(null));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch { /* best effort */ }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public void Advance(TimeSpan by) => _ticks += (long)(by.TotalSeconds * TimestampFrequency);
        public override long GetTimestamp() => _ticks;
    }
}
