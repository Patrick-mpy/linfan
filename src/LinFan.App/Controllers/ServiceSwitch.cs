// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Controllers;

/// <summary>
/// An on/off setting the service owns (debug detail, the plausibility trace). The switch shows the user's choice until the
/// service reports it, the command does not go out, or <see cref="ConfirmTicks"/> fresh snapshots pass without it - then
/// the service's state again.
/// </summary>
internal sealed class ServiceSwitch
{
    /// <summary>Fresh snapshots a choice waits for the service to report it.</summary>
    public const int ConfirmTicks = 5;

    private readonly Func<bool, Task<bool>>? _send;
    private readonly Action<Action> _post;
    private readonly Action _changed;
    private bool _reported;
    private bool? _pending;
    private int _pendingTicks;

    /// <param name="send">Sends the setting; <c>null</c> without a connection to a service.</param>
    /// <param name="post">Runs a write-back after the change in progress has finished.</param>
    /// <param name="changed">Raises the owner's property changes when a failed send takes the choice back.</param>
    public ServiceSwitch(Func<bool, Task<bool>>? send, Action<Action> post, Action changed)
    {
        _send = send;
        _post = post;
        _changed = changed;
    }

    public bool CanSend => _send is not null;

    /// <summary>The user's pending choice, otherwise what the service reported.</summary>
    public bool Value => _pending ?? _reported;

    public bool IsPending => _pending is not null;

    /// <summary>Sends <paramref name="value"/> unless it is the current one or the switch is locked; whether it did.</summary>
    public bool Set(bool value, bool allowed)
    {
        if (value == Value || !allowed || _send is null)
            return false;
        _pending = value;
        _pendingTicks = 0;
        _ = SendAsync(value);
        return true;
    }

    /// <summary>Takes what a snapshot reports; <paramref name="fresh"/> counts it towards <see cref="ConfirmTicks"/>.</summary>
    public void Report(bool reported, bool connected, bool fresh)
    {
        _reported = reported;
        if (_pending is not { } pending)
            return;
        if (pending == reported || !connected)
            _pending = null;
        else if (fresh && ++_pendingTicks >= ConfirmTicks)
            _pending = null; // the service did not take it over
    }

    private async Task SendAsync(bool value)
    {
        bool sent = await _send!(value);
        if (!sent && _pending == value)
        {
            _pending = null;
            _post(_changed);
        }
    }
}
