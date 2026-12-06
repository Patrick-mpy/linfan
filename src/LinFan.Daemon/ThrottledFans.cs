// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;

namespace LinFan.Daemon;

/// <summary>
/// The fans of a device action that drives one fan and throttles the others (identification, speed-sensor coupling).
/// </summary>
internal static class ThrottledFans
{
    /// <summary>Every controllable fan, in discovery order.</summary>
    public static List<FanId> Controllable(IFanController fans) =>
        fans.DiscoverFans().Where(f => f.CanControl).Select(f => f.Id).ToList();

    /// <summary>
    /// The fans the action takes: the target and every other controllable fan but the pumps - throttled, a pump would cut
    /// the loop's flow, so it is left as it is.
    /// </summary>
    public static List<FanId> Affected(IEnumerable<FanId> controllable, FanId target, IReadOnlySet<string> pumps) =>
        controllable.Where(f => f == target || !pumps.Contains(f.Value)).ToList();

    /// <summary>The pump channels <paramref name="pumps"/> names right now; none without it.</summary>
    public static IReadOnlySet<string> Pumps(Func<IReadOnlySet<string>>? pumps) => pumps?.Invoke() ?? new HashSet<string>();
}
