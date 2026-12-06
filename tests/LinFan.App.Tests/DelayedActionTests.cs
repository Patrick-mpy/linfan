// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;

namespace LinFan.App.Tests;

/// <summary>
/// <see cref="DelayedAction"/>: an action after a delay, where the newest schedule wins and a cancel stops it - the
/// shared core of the toasts' auto-hide, the "Copied" ticks and the held calibration results.
/// </summary>
public sealed class DelayedActionTests
{
    private readonly ManualClock _clock = new();

    [Fact]
    public void TheAction_RunsAfterItsDelay()
    {
        var delayed = new DelayedAction(_clock);
        int runs = 0;

        delayed.Schedule(TimeSpan.FromSeconds(2), () => runs++);
        _clock.Advance(TimeSpan.FromSeconds(1.9));
        Assert.Equal(0, runs);
        Assert.True(delayed.IsPending);

        _clock.Advance(TimeSpan.FromSeconds(0.1));

        Assert.Equal(1, runs);
        Assert.False(delayed.IsPending);
    }

    [Fact]
    public void ANewerSchedule_Wins_AndTheOlderDelayDoesNothing()
    {
        var delayed = new DelayedAction(_clock);
        var runs = new List<string>();

        delayed.Schedule(TimeSpan.FromSeconds(2), () => runs.Add("first"));
        _clock.Advance(TimeSpan.FromSeconds(1));
        delayed.Schedule(TimeSpan.FromSeconds(2), () => runs.Add("second"));
        _clock.Advance(TimeSpan.FromSeconds(1)); // the first delay runs out
        Assert.Empty(runs);
        Assert.True(delayed.IsPending);

        _clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(new[] { "second" }, runs);
    }

    [Fact]
    public void Cancel_StopsTheAction()
    {
        var delayed = new DelayedAction(_clock);
        int runs = 0;

        delayed.Schedule(TimeSpan.FromSeconds(2), () => runs++);
        delayed.Cancel();
        _clock.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(0, runs);
        Assert.False(delayed.IsPending);
    }
}
