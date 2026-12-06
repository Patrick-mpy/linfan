// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Abstractions;

/// <summary>
/// <see cref="IFanController.SetMode"/> to auto refused for a channel whose auto is out of reach right now - a mode-group
/// member another driven or held member keeps manual, a channel whose firmware auto is not trusted until a restart - after
/// the backend set its full speed: in the call, or so recently that it does not write it again on every call. Unlike a
/// plain <see cref="NotSupportedException"/> (a channel without any auto mode, which the call does not write), the fan is
/// known to run at full speed.
/// </summary>
public sealed class KeptAtFullSpeedException : NotSupportedException
{
    public KeptAtFullSpeedException(string message) : base(message) { }
}
