// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>
/// An expensive action asked for faster than it runs: it runs at once when it has rested, otherwise once after the
/// rest for every request in between - it reads the state as it is by then, so the last one wins. Each run rests
/// twice as long as it took, so while the requests keep coming it takes about a third of the time it can measure;
/// work the action leaves queued on the dispatcher (layout, rendering) is not counted. However quick, it runs at most
/// ten times a second - which keeps that queued work in bounds too. A colour dragged through the picker re-themes every
/// window this way, live but without stalling it.
/// </summary>
/// <remarks>
/// Requested on the UI thread, where a synchronization context takes the run after the rest back: there an exception
/// reaches the dispatcher's handler and the user is told, as for a run at once.
/// <see cref="Controllers.DelayedAction"/> waits the same way but leaves an exception to its discarded task, which is
/// only recorded.
/// </remarks>
internal sealed class PacedAction : IDisposable
{
    private const int RestFactor = 2;
    private const int MaxRunsPerSecond = 10;

    private readonly Action _action;
    private readonly TimeProvider _clock;
    private ITimer? _waiting;
    private long _restUntil; // timestamp of the clock

    public PacedAction(Action action, TimeProvider? clock = null)
    {
        _action = action;
        _clock = clock ?? TimeProvider.System;
    }

    public void Request()
    {
        if (_waiting is not null)
            return;
        TimeSpan rest = _clock.GetElapsedTime(_clock.GetTimestamp(), _restUntil);
        if (rest <= TimeSpan.Zero)
        {
            Run();
            return;
        }
        SynchronizationContext context = SynchronizationContext.Current
            ?? throw new InvalidOperationException("A paced action is requested on the UI thread.");
        // Started only once it is known as the waiting one: a timer firing at once would otherwise find none.
        _waiting = _clock.CreateTimer(_ => context.Post(_ => RunWaiting(), null), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _waiting.Change(rest, Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        _waiting?.Dispose();
        _waiting = null;
    }

    private void RunWaiting()
    {
        if (_waiting is null)
            return; // disposed meanwhile
        _waiting.Dispose();
        _waiting = null;
        Run();
    }

    private void Run()
    {
        long start = _clock.GetTimestamp();
        try
        {
            _action();
        }
        finally
        {
            long end = _clock.GetTimestamp();
            _restUntil = Math.Max(end + (end - start) * RestFactor,
                start + _clock.TimestampFrequency / MaxRunsPerSecond); // start to start
        }
    }
}
