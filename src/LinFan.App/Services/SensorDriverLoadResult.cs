// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>How a <see cref="ISensorDriverLoader.LoadAsync"/> run ended.</summary>
/// <param name="ExitCode">The exit code of <c>pkexec</c> - the command's own, or pkexec's 126 (dismissed, not authorized)
/// and 127 (authentication failed, or the command could not run). <c>null</c> when the process could not be started.</param>
/// <param name="Output">What the command wrote to stdout.</param>
/// <param name="Error">What it wrote to stderr, or why it could not be started.</param>
public sealed record SensorDriverLoadResult(int? ExitCode, string Output, string Error);
