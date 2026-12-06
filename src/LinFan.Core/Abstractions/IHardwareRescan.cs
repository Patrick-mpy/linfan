// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;

namespace LinFan.Core.Abstractions;

/// <summary>
/// Optional capability of a backend whose hardware can show up after it was constructed: a fan or speed sensor plugged
/// in on a bench, a driver loaded later, a tachometer the platform lists only once it read a speed (LibreHardwareMonitor).
/// <para>
/// A rescan only <b>adds</b>: channels found since are appended to <see cref="ISensorBackend.DiscoverSensors"/> /
/// <see cref="IFanController.DiscoverFans"/>, and a backend may complete what it reports for a known channel (a speed
/// sensor paired to a fan once it exists). It never removes a channel or changes its id - a channel whose hardware went
/// away stays listed and reads NaN or fails its writes, so a temperature lost near the limit still counts toward the
/// fail-safe; when the same hardware comes back it takes over its ids again. It writes nothing and is safe next to reads
/// and writes on other threads. If it throws, nothing has changed - the caller logs it and tries again later.
/// </para>
/// </summary>
public interface IHardwareRescan
{
    /// <summary>Looks for hardware that came or went; <c>null</c> if nothing changed.</summary>
    HardwareRescan? Rescan();
}

/// <summary>What a rescan changed.</summary>
/// <param name="Appeared">
/// Fan channels that are new or came back (a driver reloaded, a device plugged in again): nobody knows what state they are
/// in - the caller has to bring them into a known one.
/// </param>
/// <param name="Lost">Fan channels whose hardware went away: still listed, but their writes fail.</param>
public sealed record HardwareRescan(IReadOnlyList<FanId> Appeared, IReadOnlyList<FanId> Lost)
{
    /// <summary>Known sensors whose hardware went away: still listed, they read NaN. Only Linux fills it (LHM never loses one during a run).</summary>
    public IReadOnlyList<SensorId> SensorsLost { get; init; } = [];

    /// <summary>Known sensors whose hardware came back and reads again under the same ids. Only Linux fills it.</summary>
    public IReadOnlyList<SensorId> SensorsBack { get; init; } = [];

    /// <summary>
    /// Whether nothing is known about the state of the <see cref="Appeared"/> channels, so even one without an auto mode
    /// has to be brought to full speed (Linux: a device that came back powered up in whatever state). <c>false</c> where an
    /// appeared channel is one the backend lists only late and this process never touched (Windows) - it is left as the
    /// start leaves such a channel: one without an auto mode is not written.
    /// </summary>
    public bool AppearedStateUnknown { get; init; } = true;
}
