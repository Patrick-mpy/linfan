// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Daemon;

/// <summary>What the control loop tells a watchdog that ends the process when the loop stops (see <see cref="LoopHangWatchdog"/>).</summary>
internal interface ILoopHeartbeat
{
    /// <summary>The loop is about to start (the first beat, which arms the watchdog), or one pass of it is done.</summary>
    void Beat();

    /// <summary>The loop ends on purpose (a stop, the end of the run): the watchdog never fires after this. Cannot be undone.</summary>
    void Disarm();
}
