// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Abstractions;

/// <summary>
/// Optional capability of an <see cref="IFanController"/>: channels that must <b>not</b> be handed back to firmware auto
/// when the controller restores - by <see cref="IFanController.RestoreDefaults"/>, by the restore its
/// <see cref="IDisposable.Dispose"/> does, or by rolling back a failed write. A water pump is the case: its firmware auto
/// curve may stand it still. A held channel keeps the value last written to it (the caller has put it on full speed);
/// one this instance never wrote is left as it is.
/// <para>
/// <see cref="Services.PumpGuardFanController"/> passes the pump ids on whenever its pump set changes. A backend that
/// does not implement this simply hands pumps back on dispose - a documented gap, not an error.
/// </para>
/// </summary>
public interface IHeldChannels
{
    /// <summary>Replaces the set of held channel ids (the <c>FanId</c> values). Callable from any thread; takes effect for the next restore.</summary>
    void SetHeldChannels(IReadOnlySet<string> fanIds);
}
