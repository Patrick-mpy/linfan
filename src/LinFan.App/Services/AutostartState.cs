// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>Whether the window starts with the user's login, and whether it then starts hidden in the tray.</summary>
public sealed record AutostartState(bool Enabled, bool Minimized);
