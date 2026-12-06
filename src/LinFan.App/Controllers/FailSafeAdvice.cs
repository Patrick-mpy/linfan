// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;

namespace LinFan.App.Controllers;

/// <summary>
/// The suggested fail-safe limit and what to say about it, shared by Settings › Program and the setup assistant: the limit
/// a few degrees above the CPU's throttle point where that is known (<see cref="FailSafeSuggestion"/>), else the default.
/// </summary>
public static class FailSafeAdvice
{
    /// <summary>The highest limit a daemon accepts that does not report it (one from before 105 °C).</summary>
    public const double LegacyMaxC = 100;

    /// <summary>The highest limit the daemon behind <paramref name="snapshot"/> accepts - what the sliders go up to.</summary>
    public static double MaxFor(MonitorSnapshot snapshot) =>
        snapshot.FailSafeMaxC is { } max && double.IsFinite(max)
            ? Math.Clamp(Math.Round(max), LegacyMaxC, IpcCommand.MaxFailSafeTempC)
            : LegacyMaxC;

    /// <summary>The suggested limit for <paramref name="cpu"/> (°C), never above what the daemon accepts.</summary>
    public static int Suggested(CpuThermal? cpu, double max) => (int)Math.Min(FailSafeSuggestion.For(cpu), max);

    /// <summary>Why the suggestion is what it is - names the CPU and its throttle point where known.</summary>
    public static string Reason(CpuThermal? cpu, double max)
    {
        int suggested = Suggested(cpu, max);
        if (cpu is null)
            return Localizer.Instance.Format("FailSafe.SuggestionNoCpu", suggested);
        if (cpu.ThrottleTempC is not { } t)
            return Localizer.Instance.Format("FailSafe.SuggestionUnknownCpu", cpu.Name, suggested);
        return Localizer.Instance.Format("FailSafe.SuggestionKnown", cpu.Name, suggested, suggested - t, t);
    }

    /// <summary>
    /// The warning for a limit at or below the CPU's throttle point: a CPU that runs there by design trips it in normal
    /// work. <c>null</c> when the throttle point is unknown or the limit lies above it.
    /// </summary>
    public static string? BelowThrottle(double limit, CpuThermal? cpu) =>
        cpu?.ThrottleTempC is { } t && limit <= t ? Localizer.Instance.Format("FailSafe.WarnBelowThrottle", t) : null;
}
