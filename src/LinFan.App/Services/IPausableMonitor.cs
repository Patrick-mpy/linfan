// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>
/// A live monitor that can ask the service to stop sending snapshots while no window shows them (the tray). Kept apart
/// from <see cref="ILiveMonitor"/> like <see cref="IReconnectable"/>, so monitors without a connection (test fakes) need
/// not implement it.
/// </summary>
public interface IPausableMonitor
{
    /// <summary>
    /// Pauses (<c>true</c>) or resumes the snapshots. The latest call wins; the monitor tells the service once its
    /// connection has delivered a snapshot, and again after every reconnect. A service that predates the pause keeps
    /// sending - nothing may rely on the pause having worked. A pause completes at once; a resume once
    /// <see cref="ILiveMonitor.Read"/> reflects a snapshot from after it, or the connection failed - at once without a
    /// connection or when the service was never told to pause.
    /// </summary>
    Task SetPausedAsync(bool paused);
}
