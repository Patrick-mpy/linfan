// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.RegularExpressions;
using LinFan.Core.Models;

namespace LinFan.Core.Services;

/// <summary>
/// The fail-safe limit LinFan suggests for a processor: a few degrees above the point where it throttles itself, so a CPU
/// that runs at its limit by design (Ryzen 7000/9000 under all-core load) does not trip the fail-safe in normal work;
/// <see cref="AppConfig.DefaultFailSafeTempC"/> where that point is not known for certain. A suggestion only - the limit
/// stays what the user or the file sets.
/// </summary>
public static partial class FailSafeSuggestion
{
    /// <summary>How far above the throttle point the suggestion lies.</summary>
    public const int MarginC = 3;

    /// <summary>The highest limit ever suggested (and the highest <c>setFailSafeTemp</c> accepts).</summary>
    public const int MaxC = 105;

    /// <summary>The suggested limit for a processor that throttles at <paramref name="throttleTempC"/> (°C).</summary>
    public static int For(int? throttleTempC) =>
        throttleTempC is { } t ? Math.Min(MaxC, t + MarginC) : (int)AppConfig.DefaultFailSafeTempC;

    /// <summary>The suggested limit for <paramref name="cpu"/>; the default when it is unknown.</summary>
    public static int For(CpuThermal? cpu) => For(cpu?.ThrottleTempC);

    // Desktop Ryzen whose Tjmax AMD's product pages state (checked 2026-11-21). Deliberately left out, so they get the
    // default: mobile parts (100 °C and more), PRO, APUs, Threadripper and Ryzen 1000/2000 (Tctl carries an offset of 10 to
    // 27 °C there), and every model whose value was not confirmed. Zen 4 X3D throttles at 89 °C, Zen 5 X3D at 95 °C - an
    // "X3D" rule would be wrong for one of them, hence whole model names.
    private static readonly Dictionary<string, int> AmdThrottle = new(StringComparer.OrdinalIgnoreCase)
    {
        ["5950X"] = 90,
        ["5900X"] = 90,
        ["5800X3D"] = 90,
        ["5800X"] = 90,
        ["5800XT"] = 90,
        ["5600X"] = 95,
        ["7950X3D"] = 89,
        ["7900X3D"] = 89,
        ["7800X3D"] = 89,
        ["7950X"] = 95,
        ["7900X"] = 95,
        ["7900"] = 95,
        ["7700X"] = 95,
        ["7700"] = 95,
        ["7600X"] = 95,
        ["7600"] = 95,
        ["7500F"] = 95,
        ["9950X"] = 95,
        ["9900X"] = 95,
        ["9700X"] = 95,
        ["9600X"] = 95,
        ["9600"] = 95,
        ["9950X3D"] = 95,
        ["9900X3D"] = 95,
        ["9850X3D"] = 95,
        ["9800X3D"] = 95,
    };

    /// <summary>
    /// Tjmax of an AMD processor named <paramref name="name"/> (as <c>/proc/cpuinfo</c> or Windows give it, like
    /// <c>AMD Ryzen 7 7800X3D 8-Core Processor</c>); <c>null</c> when it is not one of the models known for certain.
    /// </summary>
    public static int? AmdThrottleTempC(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        // "Ryzen <tier> <model>" with nothing between: "Ryzen 7 PRO 7745" or "Threadripper" never match.
        Match m = RyzenModel().Match(name);
        return m.Success && AmdThrottle.TryGetValue(m.Groups["model"].Value, out int t) ? t : null;
    }

    [GeneratedRegex(@"\bRyzen\s+\d\s+(?<model>\d{4}[A-Z0-9]*)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RyzenModel();
}
