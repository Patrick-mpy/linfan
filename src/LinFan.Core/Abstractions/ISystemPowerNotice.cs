// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Abstractions;

/// <summary>
/// Optional capability of an <see cref="IFanController"/>: what the operating system tells a service about the power.
/// Both calls come from the service manager's thread and must not block or wait for the hardware.
/// </summary>
public interface ISystemPowerNotice
{
    /// <summary>
    /// The system is powering off or restarting, so the hand-backs that follow are the last ones before the power goes. A
    /// backend may drop steps that only guard a hand-back the fans live with for long (the Windows backend skips its
    /// full-speed write before <c>SetDefault()</c>, which makes the board's own fan logic ramp down from 100 % while the PC
    /// shuts down). Every fail-safe fallback stays as it is. Called once, before the host starts to stop.
    /// </summary>
    void SystemShuttingDown();

    /// <summary>The system woke from sleep: the next <see cref="IResumeDetection.ResumedSinceLastCheck"/> says so.</summary>
    void SystemResumed();
}
