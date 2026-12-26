// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>Result of a successful update check: a newer version is available.</summary>
/// <param name="LatestVersion">Display name of the newest version (e.g. „0.2.0“).</param>
/// <param name="ReleaseUrl">The release's page (GitHub <c>html_url</c>), opened in the browser.</param>
/// <param name="Setup">The release's Windows setup, if it lists one with a usable digest - what „Install update“ runs.</param>
public sealed record UpdateInfo(string LatestVersion, string ReleaseUrl, UpdateSetupAsset? Setup = null);
