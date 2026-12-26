// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>
/// „Install update“: downloads a release's Windows setup, verifies it and runs it. Behind an interface so the controller
/// can be tested without network, signatures or a setup.
/// </summary>
public interface IUpdateInstaller
{
    /// <summary>This copy can update itself: Windows, and installed by LinFan's setup into the folder it runs from.</summary>
    bool IsSupported { get; }

    /// <summary>
    /// Downloads, verifies and runs <paramref name="setup"/>, then waits until the setup ends. Never throws. Cancelling
    /// stops the download; once the setup runs it is not cancelled.
    /// </summary>
    Task<UpdateInstallOutcome> InstallAsync(
        UpdateSetupAsset setup, Action<UpdateInstallProgress> progress, CancellationToken ct);
}
