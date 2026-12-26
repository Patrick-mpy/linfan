// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>Where a running „Install update“ is.</summary>
public enum UpdateInstallStep
{
    Downloading,
    /// <summary>Hash and signature of the finished download.</summary>
    Verifying,
    /// <summary>The setup runs: the UAC prompt, then the install, which closes the GUI.</summary>
    SetupRunning,
}
