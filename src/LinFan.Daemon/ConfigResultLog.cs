// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Services;
using LinFan.Ipc.Messages;

namespace LinFan.Daemon;

/// <summary>
/// The answers to the latest config replacements and resets that carried a request id (<see cref="IpcSnapshot.ConfigResults"/>).
/// Written from IPC threads (a superseded command) and the loop thread, read for every snapshot. Keeps only the last
/// <see cref="Capacity"/>: a GUI waits for its answer for a few ticks, and a peer cannot grow the list.
/// </summary>
internal sealed class ConfigResultLog
{
    public const int Capacity = 8;

    private readonly object _lock = new();
    private IpcConfigResult[] _current = [];

    /// <summary>The answers, oldest first - empty, never <c>null</c>, so a GUI can tell this daemon answers at all.</summary>
    public IReadOnlyList<IpcConfigResult> Current
    {
        get
        {
            lock (_lock)
                return _current;
        }
    }

    /// <summary>Records an answer; a command without a request id wants none.</summary>
    public void Add(string? requestId, ConfigChangeOutcome outcome, int corrections = 0)
    {
        if (requestId is null)
            return;
        lock (_lock)
            _current = [.. _current.TakeLast(Capacity - 1), new IpcConfigResult(requestId, outcome.ToString(), corrections)];
    }
}
