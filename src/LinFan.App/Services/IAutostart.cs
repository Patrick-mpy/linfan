// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>
/// The window's start at login, for this user only (the service starts with the system anyway). Behind an interface so
/// the controller is tested without touching the user's session.
/// </summary>
public interface IAutostart
{
    /// <summary>The argument an autostart entry starts the window with to go straight to the tray.</summary>
    internal const string MinimizedArg = "--minimized";

    /// <summary>Whether this OS has an entry LinFan can manage (Linux, Windows; macOS not yet).</summary>
    bool IsSupported { get; }

    /// <summary>Whether a new user's first start turns it on (Windows: the installer used to do that).</summary>
    bool OnByDefault { get; }

    /// <summary>The entry as it is now; never throws (unreadable = off).</summary>
    AutostartState Read();

    /// <summary>Writes or removes the entry; <c>false</c> if that failed.</summary>
    bool Write(AutostartState state);
}
