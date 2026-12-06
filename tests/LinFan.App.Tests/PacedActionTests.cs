// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Services;

namespace LinFan.App.Tests;

/// <summary>
/// <see cref="PacedAction"/>: an expensive action asked for faster than it runs (the app re-theming every window for a
/// colour dragged through the picker) runs at once when rested, else once after a rest twice as long as its last run -
/// and at most ten times a second. The run after the rest goes through the requesting thread's synchronization
/// context - here one that runs it inline, so it happens where the test advances the clock, or one that queues it until
/// the test lets it run.
/// </summary>
public sealed class PacedActionTests
{
    private static readonly TimeSpan Took = TimeSpan.FromMilliseconds(50); // each run, on the manual clock

    private readonly ManualClock _clock = new();
    private int _runs;

    private PacedAction NewPaced(Action? action = null, SynchronizationContext? context = null)
    {
        SynchronizationContext.SetSynchronizationContext(context ?? new InlineContext());
        return new PacedAction(action ?? (() =>
        {
            _runs++;
            _clock.Advance(Took);
        }), _clock);
    }

    [Fact]
    public void A_rested_action_runs_at_once()
    {
        using PacedAction paced = NewPaced();

        paced.Request();

        Assert.Equal(1, _runs);
    }

    [Fact]
    public void Requests_during_the_rest_run_once_after_it()
    {
        using PacedAction paced = NewPaced();
        paced.Request();

        paced.Request();
        paced.Request();
        paced.Request();
        Assert.Equal(1, _runs);

        _clock.Advance(2 * Took - TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, _runs);

        _clock.AdvanceMs(1);
        Assert.Equal(2, _runs);

        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, _runs); // once for all of them
    }

    [Fact]
    public void A_request_after_the_rest_runs_at_once()
    {
        using PacedAction paced = NewPaced();
        paced.Request();

        _clock.Advance(2 * Took);
        paced.Request();

        Assert.Equal(2, _runs);
    }

    /// <summary>However quick the action, the next run starts no sooner than 100 ms after the last one started.</summary>
    [Fact]
    public void A_quick_action_runs_at_most_ten_times_a_second()
    {
        using PacedAction paced = NewPaced(() =>
        {
            _runs++;
            _clock.AdvanceMs(10);
        });
        paced.Request();
        paced.Request();

        _clock.AdvanceMs(89); // 99 ms after the first run started
        Assert.Equal(1, _runs);

        _clock.AdvanceMs(1);
        Assert.Equal(2, _runs);
    }

    [Fact]
    public void A_waiting_run_rests_again_after_it_ran()
    {
        using PacedAction paced = NewPaced();
        paced.Request();
        paced.Request();
        _clock.Advance(2 * Took); // the waiting run

        paced.Request();
        Assert.Equal(2, _runs);

        _clock.Advance(2 * Took);
        Assert.Equal(3, _runs);
    }

    [Fact]
    public void Disposing_drops_the_waiting_run()
    {
        PacedAction paced = NewPaced();
        paced.Request();
        paced.Request();

        paced.Dispose();
        _clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(1, _runs);
    }

    /// <summary>
    /// The rest ran out and the run is on its way to the UI thread when the app shuts down: it does not run.
    /// </summary>
    [Fact]
    public void Disposing_drops_a_run_already_on_its_way()
    {
        var context = new QueueContext();
        PacedAction paced = NewPaced(context: context);
        paced.Request();
        paced.Request();
        _clock.Advance(2 * Took);

        paced.Dispose();
        context.RunAll();

        Assert.Equal(1, _runs);
    }

    /// <summary>
    /// The run after the rest goes back to where it was asked for (the UI thread), not the timer's thread.
    /// </summary>
    [Fact]
    public void The_waiting_run_goes_to_the_context_of_the_request()
    {
        var context = new QueueContext();
        using PacedAction paced = NewPaced(context: context);
        paced.Request();
        paced.Request();

        _clock.Advance(2 * Took);
        Assert.Equal(1, _runs);

        context.RunAll();
        Assert.Equal(2, _runs);
    }

    [Fact]
    public void A_failing_run_still_rests()
    {
        int calls = 0;
        using PacedAction paced = NewPaced(() =>
        {
            calls++;
            _clock.Advance(Took);
            throw new InvalidOperationException("boom");
        });

        Assert.Throws<InvalidOperationException>(paced.Request);
        paced.Request();

        Assert.Equal(1, calls);
    }

    /// <summary>A waiting run that throws (to the dispatcher's handler) leaves the paced action working.</summary>
    [Fact]
    public void A_failing_waiting_run_leaves_it_working()
    {
        bool fail = true;
        using PacedAction paced = NewPaced(() =>
        {
            _runs++;
            _clock.Advance(Took);
            if (fail)
                throw new InvalidOperationException("boom");
        });
        Assert.Throws<InvalidOperationException>(paced.Request);
        paced.Request();
        Assert.Throws<InvalidOperationException>(() => _clock.Advance(2 * Took));

        fail = false;
        _clock.Advance(2 * Took);
        paced.Request();

        Assert.Equal(3, _runs);
    }

    [Fact]
    public void A_request_off_the_UI_thread_is_refused_rather_than_run_there()
    {
        using PacedAction paced = NewPaced();
        paced.Request();
        SynchronizationContext.SetSynchronizationContext(null);

        Assert.Throws<InvalidOperationException>(paced.Request);
    }

    private sealed class InlineContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }

    private sealed class QueueContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _posted = new();

        public override void Post(SendOrPostCallback d, object? state) => _posted.Enqueue((d, state));

        public void RunAll()
        {
            while (_posted.TryDequeue(out (SendOrPostCallback Callback, object? State) next))
                next.Callback(next.State);
        }
    }
}
