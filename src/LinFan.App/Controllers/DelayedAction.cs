// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Controllers;

/// <summary>
/// Runs an action after a delay unless a newer <see cref="Schedule(TimeSpan, Action)"/> or a <see cref="Cancel"/> came
/// first - latest wins (a toast's auto-hide, a "Copied" tick, a held result). A superseded delay still runs out, but
/// does nothing. <c>Task.Delay</c> on the given clock only, no dispatcher: the action runs on the caller's
/// synchronization context, and plain [Fact] tests drive it with their own clock.
/// </summary>
internal sealed class DelayedAction
{
    private readonly TimeProvider _clock;
    private int _run;

    public DelayedAction(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    /// <summary>A scheduled action waits for its delay - neither run yet nor cancelled or superseded.</summary>
    public bool IsPending { get; private set; }

    public void Schedule(TimeSpan delay, Action action) =>
        Schedule(delay, () =>
        {
            action();
            return Task.CompletedTask;
        });

    public void Schedule(TimeSpan delay, Func<Task> action) => _ = RunAsync(++_run, delay, action);

    public void Cancel()
    {
        _run++;
        IsPending = false;
    }

    private async Task RunAsync(int run, TimeSpan delay, Func<Task> action)
    {
        IsPending = true;
        await Task.Delay(delay, _clock);
        if (run != _run)
            return;
        IsPending = false;
        await action();
    }
}
