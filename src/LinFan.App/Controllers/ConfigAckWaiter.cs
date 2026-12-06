// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Services;

namespace LinFan.App.Controllers;

/// <summary>
/// Waits for the daemon's answer to one import or reset (<see cref="MonitorSnapshot.ConfigResults"/>). Fed every snapshot
/// the GUI applies, on the UI thread; one request at a time - a newer one ends the wait for the one before.
/// </summary>
public sealed class ConfigAckWaiter
{
    /// <summary>
    /// How many new daemon ticks an answer may take: the daemon applies one change per tick, so a few may be queued ahead
    /// of it. Past that the command was dropped on its way (the server refuses an oversized line) or never applied.
    /// </summary>
    public const int GraceTicks = 10;

    private TaskCompletionSource<ConfigAck>? _pending;
    private string? _requestId;
    private int _graceTicks;

    /// <summary>Waits for the answer under <paramref name="requestId"/> - armed before the command goes out.</summary>
    public Task<ConfigAck> Arm(string requestId)
    {
        Finish(new ConfigAck(ConfigAckKind.NoAnswer));
        // Asynchronous continuations: the answer is reached inside the snapshot's Apply, and what awaits it (the import's
        // status and UI prefs, a language switch among them) must not run in the middle of it.
        _pending = new TaskCompletionSource<ConfigAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        _requestId = requestId;
        _graceTicks = GraceTicks;
        return _pending.Task;
    }

    /// <summary>Whether the answer under <paramref name="requestId"/> is still awaited.</summary>
    public bool IsWaitingFor(string? requestId) => _pending is not null && requestId is not null && requestId == _requestId;

    /// <summary>Nothing went out after all.</summary>
    public void Cancel() => Finish(new ConfigAck(ConfigAckKind.NoAnswer));

    /// <summary>
    /// Takes a snapshot in; returns the daemon's answer when this snapshot brought the one waited for. Only a new tick
    /// (<paramref name="fresh"/>) uses up the grace - the GUI applies the last snapshot again until the next one comes.
    /// </summary>
    public ConfigResultReading? Apply(MonitorSnapshot snapshot, bool fresh)
    {
        if (_pending is null)
            return null;
        if (!snapshot.Connected)
        {
            // Conservative: unreachable, a daemon restarted meanwhile has forgotten the answer; with data this GUI cannot read
            // it could not find it either.
            Finish(new ConfigAck(ConfigAckKind.NoAnswer));
            return null;
        }
        if (snapshot.ConfigResults is not { } results)
        {
            Finish(new ConfigAck(ConfigAckKind.Unsupported));
            return null;
        }
        if (results.LastOrDefault(r => r.RequestId == _requestId) is { } answer)
        {
            Finish(new ConfigAck(ConfigAckKind.Answered, answer.Outcome, answer.Corrections));
            return answer;
        }
        if (fresh && --_graceTicks <= 0)
            Finish(new ConfigAck(ConfigAckKind.NoAnswer));
        return null;
    }

    private void Finish(ConfigAck ack)
    {
        TaskCompletionSource<ConfigAck>? pending = _pending;
        _pending = null;
        _requestId = null;
        pending?.TrySetResult(ack);
    }
}
