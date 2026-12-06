// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.Daemon;

/// <summary>
/// What <see cref="SnapshotBuilder"/> looks up in the config for every snapshot, indexed once per config: the loop builds
/// it when it swaps in a new config object, not every tick. The first entry of an id wins, as the sanitizer keeps it.
/// </summary>
internal sealed class SnapshotConfigIndex
{
    private readonly Dictionary<string, string> _sensorNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _fanNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FanCalibration?> _calibrations = new(StringComparer.Ordinal);

    public SnapshotConfigIndex(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        Config = config;
        foreach (SensorConfig s in config.Sensors)
            _sensorNames.TryAdd(s.SensorId, s.Name ?? ""); // null only from a file written by hand
        foreach (FanConfig f in config.Fans)
        {
            _fanNames.TryAdd(f.FanId, f.Name ?? "");
            _calibrations.TryAdd(f.FanId, f.Calibration);
        }
        Tachometers = new FanTachometers(config.Fans);
    }

    /// <summary>The config indexed.</summary>
    public AppConfig Config { get; }

    /// <summary>The speed sensor each fan is read from (<see cref="FanTachometers"/>).</summary>
    public FanTachometers Tachometers { get; }

    /// <summary>The user's own name for the sensor, else <paramref name="hardware"/>.</summary>
    public string SensorName(string id, string hardware) =>
        _sensorNames.TryGetValue(id, out string? name) && name.Length > 0 ? name : hardware;

    /// <summary>The user's own name for the fan, else <paramref name="hardware"/>.</summary>
    public string FanName(string id, string hardware) =>
        _fanNames.TryGetValue(id, out string? name) && name.Length > 0 ? name : hardware;

    /// <summary>The fan's stored calibration, <c>null</c> without one or without a config entry.</summary>
    public FanCalibration? CalibrationOf(string fanId) => _calibrations.GetValueOrDefault(fanId);
}
