// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;

namespace LinFan.Core.Abstractions;

/// <summary>
/// Optional start diagnosis of a hardware backend: a non-fatal notice from its discovery (e.g. PawnIO missing, or only
/// GPU sensors found → another monitoring or fan program may hold the chip). Informational only - an unremarkable
/// backend returns <c>null</c>. Filled per platform (only where such cases exist); the daemon and the CLI read it
/// <b>opt-in</b> by pattern match, so no platform logic leaks into the neutral layers.
/// </summary>
public interface IBackendDiagnostics
{
    /// <summary>
    /// A notice found when the backend opened, or <c>null</c> when unremarkable. A <b>snapshot from the start</b>, not a
    /// live monitor: a conflict that arises later is not caught, and the notice is not withdrawn when it clears.
    /// </summary>
    string? StartupWarning { get; }

    /// <summary>
    /// The driver the backend opened without, for the GUI's driver card - a snapshot from the start like
    /// <see cref="StartupWarning"/>: installing the driver later shows nothing until the backend is opened again, so the
    /// hint stays until then. Default: none.
    /// </summary>
    SensorDriverHint? MissingDriver => null;

    /// <summary>
    /// A non-fatal condition the backend only detects while running (e.g. Windows: another LinFan process's crash
    /// marker turns the fan hand-back into 100 %). Raised once per condition, outside the backend's locks, so the
    /// host can log it when it happens. Default: never raised.
    /// Raised on the thread that drives the fans (control loop, fail-safe restore, shutdown): subscribers must not
    /// block or marshal to a UI.
    /// </summary>
    event Action<string>? RuntimeWarning { add { } remove { } }
}
