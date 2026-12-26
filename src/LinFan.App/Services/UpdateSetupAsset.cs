// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>
/// The Windows setup of a release as the GitHub API lists it: where to download it, its size and its SHA256. The hash
/// comes from the same API as the file, so it proves the download arrived intact, not that it is LinFan's - the
/// signature and version checks (<see cref="UpdateTrust"/>, <see cref="UpdateInstaller"/>) do that.
/// </summary>
/// <param name="Name">File name, <c>LinFan-Setup-X.Y.Z-win-x64.exe</c>.</param>
/// <param name="Version">The release's version as the setup's version resource names it (Inno's <c>AppVersion</c>).</param>
/// <param name="DownloadUrl">The asset's <c>browser_download_url</c>, already checked to be this repo's release download.</param>
/// <param name="Size">Size in bytes from the API; the download must match it exactly.</param>
/// <param name="Sha256">The asset's <c>digest</c> without the <c>sha256:</c> prefix, 32 bytes.</param>
public sealed record UpdateSetupAsset(string Name, string Version, Uri DownloadUrl, long Size, byte[] Sha256);
