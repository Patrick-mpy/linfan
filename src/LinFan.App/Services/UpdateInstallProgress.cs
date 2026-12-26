// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <param name="Step">The current step.</param>
/// <param name="Percent">Downloaded share in whole percent (0-100); 100 once the download is done.</param>
public readonly record struct UpdateInstallProgress(UpdateInstallStep Step, int Percent);
