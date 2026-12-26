// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Abstractions;

/// <summary>
/// Optional capability of a backend that notices when the system slept. Sleep cuts the power of fan chips and
/// controllers: afterwards nobody knows what a channel does, and what the backend remembers writing may no longer be in
/// the hardware. Asked by the daemon's loop thread at the start of every pass; the answer to a resume is a fresh start -
/// rescan, restore, then the curves.
/// </summary>
public interface IResumeDetection
{
    /// <summary>
    /// Whether the system slept since the last call (the first one: since the backend was opened); each sleep is reported
    /// once. A backend that skips writes it believes to be in the hardware already has forgotten that belief when this
    /// returns <c>true</c>. Writes nothing.
    /// </summary>
    bool ResumedSinceLastCheck();

    /// <summary>
    /// Whether a channel without an auto mode has to be brought to full speed after a sleep even if this process never drove
    /// it - the counterpart of <see cref="HardwareRescan.AppearedStateUnknown"/>, for hardware that kept its ids.
    /// </summary>
    bool ResumedStateUnknown { get; }
}
