// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;

namespace LinFan.GuiSim;

/// <summary>
/// The daemon's time in the simulator: wall-clock time sped up by <see cref="Speed"/>. The daemon ticks
/// <see cref="Speed"/> times a second, so one tick is still one second on this clock - checks that wait for a time (the
/// calibration check's 70 s, a calibration's settle delays) take that many ticks, as on a real machine, only faster.
/// </summary>
internal sealed class SimClock : TimeProvider
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset _startUtc = DateTimeOffset.UtcNow;

    public SimClock(double speed)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(speed, 1);
        Speed = speed;
    }

    public double Speed { get; }

    /// <summary>One second of this clock in wall-clock time - the daemon's tick.</summary>
    public TimeSpan Second => TimeSpan.FromSeconds(1 / Speed);

    public override long TimestampFrequency => Stopwatch.Frequency;

    public override long GetTimestamp() => _start + (long)((Stopwatch.GetTimestamp() - _start) * Speed);

    public override DateTimeOffset GetUtcNow() => _startUtc + Stopwatch.GetElapsedTime(_start) * Speed;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        System.CreateTimer(callback, state, Real(dueTime), Real(period));

    /// <summary>A delay of <paramref name="time"/> on this clock (the daemon's calibration and identify waits).</summary>
    public Task Delay(TimeSpan time, CancellationToken ct) => Task.Delay(Real(time), ct);

    private TimeSpan Real(TimeSpan time) => time <= TimeSpan.Zero || time == Timeout.InfiniteTimeSpan ? time : time / Speed;
}
