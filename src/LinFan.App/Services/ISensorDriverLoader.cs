// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>
/// Runs the daemon's <c>load-driver</c> as root through polkit (<c>pkexec</c>, a password prompt): the daemon itself cannot
/// load kernel modules (its sandbox forbids it), and the GUI runs without root. Behind an interface so the controller is
/// tested without starting anything.
/// </summary>
public interface ISensorDriverLoader
{
    /// <summary>Whether a load can be offered at all here (Linux with pkexec installed).</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Runs <paramref name="command"/> as root, one argument per entry (never through a shell), off the calling thread -
    /// only a command <see cref="SensorDriverCommand.IsAllowed"/> takes; any other is refused as a result without exit code,
    /// as is a process that fails to start. Never throws.
    /// </summary>
    Task<SensorDriverLoadResult> LoadAsync(IReadOnlyList<string> command);
}
