// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;

namespace LinFan.Core.Services;

/// <summary>
/// Moves configured sensors whose id the backend no longer reports to the id it reports now for the same device - a
/// backend that gave an unstable id before (Linux: <c>nvme@nvme0</c>, whose number follows the probe order and swaps
/// between boots) and a stable one now (the drive's PCI address). Matched by the device the entry recorded (name and
/// fingerprint) and the channel after the last <c>/</c>, and only where that is unambiguous both ways: one detected
/// sensor no entry uses yet, claimed by one entry. Two drives of the same model stay as they are - the user sees them
/// as missing and new. Only ids in that earlier form move (<c>chip@name7/channel</c>, an address that is a bare name with
/// a number): an entry whose device is merely missing right now must not move to another unit of the same model.
/// The same for an i2c client keyed by its bus number (<c>spd5118@5-0050</c>, a DIMM's sensor), matched by chip, client
/// address and channel - see <see cref="EarlierKey"/>.
/// <para>
/// Sensors only: a moved fan id would move a pump's protection, and no backend changes fan ids yet.
/// </para>
/// </summary>
public static partial class SensorIdMigration
{
    /// <summary>
    /// Returns <paramref name="config"/> with each movable entry renamed - its own entry, every curve source (the active
    /// curves and every profile's), every fan's speed sensor and calibration sensor. The same instance when nothing moved.
    /// </summary>
    /// <param name="moved">Old id → new id of each entry that moved.</param>
    public static AppConfig Migrate(
        AppConfig config, IEnumerable<SensorDescriptor> sensors, out IReadOnlyDictionary<string, string> moved)
    {
        ArgumentNullException.ThrowIfNull(config);
        var detected = new Dictionary<string, HardwareDevice?>(StringComparer.Ordinal);
        foreach (SensorDescriptor s in sensors)
            detected.TryAdd(s.Id.Value, s.Device);

        // Every id the config refers to, not only the entries: a coupled speed sensor or a curve source may have none,
        // and moving an entry onto it would give one sensor two meanings (two fans on one tachometer).
        var configured = new HashSet<string>(References(config), StringComparer.Ordinal);
        // Detected sensors no entry uses, by what an earlier id can be matched on: the targets an entry may move to.
        var free = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach ((string id, HardwareDevice? device) in detected)
        {
            if (configured.Contains(id))
                continue;
            foreach (string key in TargetKeys(id, device))
            {
                if (!free.TryGetValue(key, out List<string>? ids))
                    free[key] = ids = [];
                ids.Add(id);
            }
        }

        // An i2c address names a slot only within one bus segment: with several (piix4 ports, a mux, two sockets) the
        // entry's DIMM may sit on a segment that is missing now, and the one at its address is another module. So i2c
        // entries move only where the config's earlier ids of the chip name one bus and the detected ones one segment.
        var oneSegment = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chip in config.Sensors.Select(e => EarlierI2cForm().Match(e.SensorId)).Where(m => m.Success)
                     .GroupBy(m => m.Groups[1].Value, StringComparer.Ordinal))
        {
            bool oneBus = chip.Select(m => m.Groups[2].Value).Distinct().Count() == 1;
            bool oneDetected = detected.Keys.Select(id => StableI2cForm().Match(id))
                .Where(m => m.Success && m.Groups[1].Value == chip.Key)
                .Select(m => m.Groups[2].Value).Distinct().Count() == 1;
            if (oneBus && oneDetected)
                oneSegment.Add(chip.Key);
        }

        var claims = new Dictionary<string, List<string>>(StringComparer.Ordinal); // new id → old ids claiming it
        foreach (SensorConfig entry in config.Sensors)
        {
            if (detected.ContainsKey(entry.SensorId) || EarlierKey(entry, oneSegment) is not { } key
                || !free.TryGetValue(key, out List<string>? targets) || targets.Count != 1)
                continue;
            if (!claims.TryGetValue(targets[0], out List<string>? claimants))
                claims[targets[0]] = claimants = [];
            claimants.Add(entry.SensorId);
        }

        var map = claims.Where(c => c.Value.Count == 1).ToDictionary(c => c.Value[0], c => c.Key, StringComparer.Ordinal);
        moved = map;
        return map.Count == 0 ? config : Rename(config, map);
    }

    /// <summary>
    /// Renames sensor ids through <paramref name="map"/> everywhere <see cref="Migrate"/> does. An entry under an old id
    /// next to one under its new id - a save from a GUI that still had the old ids - is dropped: the new one holds what the
    /// migration moved. The same instance when the map is empty.
    /// </summary>
    public static AppConfig Rename(AppConfig config, IReadOnlyDictionary<string, string> map)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (map.Count == 0)
            return config;
        var present = new HashSet<string>(config.Sensors.Select(s => s.SensorId), StringComparer.Ordinal);
        string Id(string id) => map.TryGetValue(id, out string? to) ? to : id;
        string? MaybeId(string? id) => id is null ? null : Id(id);
        CurveConfig Curve(CurveConfig c) => c with
        {
            SourceSensorId = MaybeId(c.SourceSensorId),
            SourceSensorIds = c.SourceSensorIds.Select(Id).ToList(),
        };

        return config with
        {
            Sensors = config.Sensors
                .Where(s => !map.TryGetValue(s.SensorId, out string? to) || !present.Contains(to))
                .Select(s => s with { SensorId = Id(s.SensorId) })
                .ToList(),
            Curves = config.Curves.Select(Curve).ToList(),
            Profiles = config.Profiles.Select(p => p with { Curves = p.Curves.Select(Curve).ToList() }).ToList(),
            Fans = config.Fans.Select(f => f with
            {
                RpmSource = MaybeId(f.RpmSource),
                Calibration = f.Calibration is { } cal ? cal with { Tachometer = MaybeId(cal.Tachometer) } : null,
            }).ToList(),
        };
    }

    private static string Channel(string id) => id[(id.LastIndexOf('/') + 1)..];

    /// <summary>
    /// What an entry in an earlier form is matched on, or <c>null</c> for any other id:
    /// <list type="bullet">
    /// <item><c>chip@nvme0/temp1</c>, a class device numbered in probe order: the device it recorded (name and
    /// fingerprint - two drives of one model are told apart by nothing else) and the channel.</item>
    /// <item><c>spd5118@5-0050/temp1</c>, an i2c client named after its bus number: chip, client address and channel - the
    /// address is the DIMM's slot and stays, the bus number follows the order the adapters register in. An i2c device
    /// has no fingerprint, so only on a single bus segment (<paramref name="oneSegment"/>, the chips that have one).</item>
    /// </list>
    /// </summary>
    private static string? EarlierKey(SensorConfig entry, IReadOnlySet<string> oneSegment)
    {
        string id = entry.SensorId;
        if (ClassDeviceForm().IsMatch(id))
            return entry.Device is { Fingerprint: not null } device ? DeviceKey(device, Channel(id)) : null;
        return EarlierI2cForm().Match(id) is { Success: true } m && oneSegment.Contains(m.Groups[1].Value)
            ? I2cKey(m.Groups[1].Value, m.Groups[3].Value, m.Groups[4].Value)
            : null;
    }

    /// <summary>The keys a detected sensor can be found under by <see cref="EarlierKey"/>.</summary>
    private static IEnumerable<string> TargetKeys(string id, HardwareDevice? device)
    {
        if (device is { Fingerprint: not null })
            yield return DeviceKey(device, Channel(id));
        if (StableI2cForm().Match(id) is { Success: true } m)
            yield return I2cKey(m.Groups[1].Value, m.Groups[3].Value, m.Groups[4].Value);
    }

    private static string DeviceKey(HardwareDevice device, string channel) => $"device\n{device.Name}\n{device.Fingerprint}\n{channel}";

    private static string I2cKey(string chip, string address, string channel) => $"i2c\n{chip}\n{address}\n{channel}";

    /// <summary><c>chip@nvme0/temp1</c>: the key a class device had before - its own name, numbered in probe order.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^[^@/]+@[A-Za-z_]+[0-9]+/[^/]+$")]
    private static partial System.Text.RegularExpressions.Regex ClassDeviceForm();

    /// <summary><c>spd5118@5-0050/temp1</c>: an i2c client's key before - bus number and address.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^([^@/]+)@([0-9]+)-([0-9a-f]{4})/([^/]+)$")]
    private static partial System.Text.RegularExpressions.Regex EarlierI2cForm();

    /// <summary>
    /// <c>spd5118@0000:00:14.0-i2c0-0050/temp1</c>: the key now - controller, adapters by place (the segment, group 2),
    /// address.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^([^@/]+)@([^@/]+-i2c[0-9]+(?:-[0-9a-f]{4}-i2c[0-9]+)*)-([0-9a-f]{4})/([^/]+)$")]
    private static partial System.Text.RegularExpressions.Regex StableI2cForm();

    private static IEnumerable<string> References(AppConfig config)
    {
        foreach (SensorConfig s in config.Sensors)
            yield return s.SensorId;
        foreach (CurveConfig c in config.Curves.Concat(config.Profiles.SelectMany(p => p.Curves)))
        {
            if (c.SourceSensorId is { } single)
                yield return single;
            foreach (string id in c.SourceSensorIds)
                yield return id;
        }
        foreach (FanConfig f in config.Fans)
        {
            if (f.RpmSource is { } rpm)
                yield return rpm;
            if (f.Calibration?.Tachometer is { } tach)
                yield return tach;
        }
    }
}
