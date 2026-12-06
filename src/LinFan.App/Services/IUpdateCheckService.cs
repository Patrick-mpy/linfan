// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>
/// Fragt die neueste veröffentlichte Version ab und meldet sie, wenn sie neuer als <paramref name="current"/> ist.
/// Never throws: an error (offline, rate limit, an unreadable reply) is <see cref="UpdateCheckOutcome.Failed"/>. Hinter einem Interface, damit der Controller im Test gemockt werden kann.
/// </summary>
public interface IUpdateCheckService
{
    Task<UpdateCheckResult> CheckAsync(SemVer current, CancellationToken ct = default);
}
