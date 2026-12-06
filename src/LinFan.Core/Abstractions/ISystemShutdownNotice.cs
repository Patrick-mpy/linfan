// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Abstractions;

/// <summary>
/// Optional capability of an <see cref="IFanController"/>: the operating system is powering off or restarting, so the
/// hand-backs that follow are the last ones before the power goes. A backend may drop steps that only guard a hand-back
/// the fans live with for long (the Windows backend skips its full-speed write before <c>SetDefault()</c>, which makes
/// the board's own fan logic ramp down from 100 % while the PC shuts down). Every fail-safe fallback stays as it is.
/// </summary>
public interface ISystemShutdownNotice
{
    /// <summary>Called once, from the service manager's thread, before the host starts to stop. Must not block.</summary>
    void SystemShuttingDown();
}
