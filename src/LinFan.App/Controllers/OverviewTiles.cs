// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.Controllers;

/// <summary>
/// The overview's tiles besides the status (hottest sensor, average temperature, fans), the running profile's name and
/// the section captions, built from one snapshot - pure, so plain unit tests cover it. Value equality keeps an unchanged
/// tile from re-notifying the view.
/// </summary>
/// <param name="HasReadableSensor">At least one visible temperature sensor gives a value.</param>
/// <param name="AverageSensors">The names of the sensors the average is taken over (the tile's tooltip); <c>null</c>
/// without one.</param>
public sealed record OverviewTiles(
    string HottestValue, double HottestTemperature, bool HottestIsHot, string HottestName, string HottestTileName,
    bool HasReadableSensor, string AverageValue, double AverageTemperature, string AverageDetail, string? AverageSensors, string AverageTileName,
    string FanHeadline, string FanDetail, string FanTileName,
    string ProfileName, string LoopsSubtitle, string SensorCountText, string FanCountText)
{
    public static readonly OverviewTiles Empty = new("-", double.NaN, false, "", "", false, "-", double.NaN, "", "", "", "-", "", "", "-", "", "", "");

    /// <param name="live">The last connected snapshot (frozen while offline).</param>
    /// <param name="connected">Offline the fans tile does not say who controls them - that is unknown then.</param>
    public static OverviewTiles Build(MonitorSnapshot live, bool connected)
    {
        Localizer l = Localizer.Instance;
        AppConfig config = live.Config;

        // Hottest visible sensor.
        List<(SensorReading Reading, SensorConfig? Config)> sensors = live.Sensors
            .Where(s => s.Kind == SensorKind.Temperature)
            .Select(s => (s, config.Sensors.FirstOrDefault(c => c.SensorId == s.Id)))
            .Where(s => s.Item2?.Hidden != true)
            .ToList();
        var readable = sensors.Where(s => !double.IsNaN(s.Reading.Value)).ToList();
        string hottestValue = "-", hottestName = l["Overview.NoSensorsShort"];
        double hottestTemperature = double.NaN;
        bool hot = false;
        if (readable.Count > 0)
        {
            var h = readable.MaxBy(s => s.Reading.Value);
            hottestTemperature = h.Reading.Value;
            hot = TemperatureLevels.IsHot(hottestTemperature);
            hottestValue = hottestTemperature.ToString("0.0", CultureInfo.InvariantCulture) + " °C";
            hottestName = $"{h.Reading.Name} · {GroupName(h.Config?.Group, config)}";
        }
        string hottestSpoken = hot ? $"{hottestValue} ({l["Overview.HotName"]})" : hottestValue;

        // Average: over the sensors the running profile's curves read, so a cool board or drive sensor does not water
        // down what drives the fans; when none of them can be read, over every visible one.
        HashSet<string> curveSources = config.Curves
            .Where(c => c.Enabled && config.Fans.Any(f => f.AssignedCurveId == c.Id && !FanControlScope.IsLeftAlone(f)))
            .SelectMany(c => CurveSourceResolver.ResolveSources(c.SourceSensorId, c.SourceSensorIds))
            .ToHashSet(StringComparer.Ordinal);
        var fromCurves = readable.Where(s => curveSources.Contains(s.Reading.Id)).ToList();
        bool ofCurves = fromCurves.Count > 0;
        var averaged = ofCurves ? fromCurves : readable;
        string averageValue = "-", averageDetail = l["Overview.NoSensorsShort"];
        double averageTemperature = double.NaN;
        if (averaged.Count > 0)
        {
            averageTemperature = averaged.Average(s => s.Reading.Value);
            averageValue = averageTemperature.ToString("0.0", CultureInfo.InvariantCulture) + " °C";
            // One sensor is named: then "average" and "hottest" may show the same value, and the name says why.
            averageDetail = (ofCurves, averaged.Count == 1) switch
            {
                (true, true) => l.Format("Overview.AverageCurveOne", averaged[0].Reading.Name),
                (true, false) => l.Format("Overview.AverageCurves", averaged.Count),
                (false, true) => averaged[0].Reading.Name,
                (false, false) => l.Format("Overview.AverageAll", averaged.Count),
            };
        }
        string? averageSensors = averaged.Count == 0 ? null : string.Join(", ", averaged.Select(s => s.Reading.Name));

        // Fans: average power over the controllable visible fans, speed over those with a tachometer.
        List<FanReading> visibleFans = live.Fans
            .Where(f => config.Fans.FirstOrDefault(c => c.FanId == f.Id)?.Hidden != true)
            .ToList();
        List<FanReading> controllable = visibleFans.Where(f => f.CanControl).ToList();
        string fanHeadline = "-";
        if (controllable.Count > 0)
        {
            double pct = controllable.Average(f => PwmScale.ToPercent(f.Pwm));
            List<double> rpms = controllable.Select(f => f.Rpm).OfType<double>().Where(r => !double.IsNaN(r)).ToList();
            fanHeadline = rpms.Count == 0
                ? l.Format("Overview.FanAveragePercent", Math.Round(pct))
                : l.Format("Overview.FanAverage", Math.Round(pct), Math.Round(rpms.Average()));
        }
        var parts = new List<string>();
        if (connected)
        {
            // A dry run counts as "by curves": the chip itself says "(dry run)". So does a fan its curve stops (silent stop).
            int byCurve = controllable.Count(f => f.ControlState is FanControlState.Curve or FanControlState.Stopped);
            int manual = controllable.Count(f => f.ControlState == FanControlState.Manual);
            int other = controllable.Count - byCurve - manual;
            if (byCurve > 0) parts.Add(l.Format("Overview.FanByCurves", byCurve));
            if (manual > 0) parts.Add(l.Format("Overview.FanManual", manual));
            if (other > 0) parts.Add(l.Format("Overview.FanOther", other));
        }
        string controllableText = l.Format("Overview.FanControllable", controllable.Count);
        string fanDetail = parts.Count == 0 ? controllableText : $"{controllableText} · {string.Join(", ", parts)}";

        // Fans LinFan leaves to hardware auto: controllable but hidden - a hidden read-only fan has nothing to hand over.
        int unmanaged = live.Fans.Count(f => f.CanControl && config.Fans.FirstOrDefault(c => c.FanId == f.Id) is { } c && FanControlScope.IsLeftAlone(c));
        string fanCount = (visibleFans.Count == 1, unmanaged > 0) switch
        {
            (true, false) => l["Overview.FanCountOne"],
            (false, false) => l.Format("Overview.FanCount", visibleFans.Count),
            (true, true) => l.Format("Overview.FanCountOneUnmanaged", unmanaged),
            (false, true) => l.Format("Overview.FanCountUnmanaged", visibleFans.Count, unmanaged),
        };

        string profileName = config.Profiles.FirstOrDefault(p => p.Id == config.ActiveProfileId)?.Name is { Length: > 0 } name ? name : "-";

        return new OverviewTiles(
            hottestValue, hottestTemperature, hot, hottestName,
            l.Format("Overview.TileName", l["Overview.HottestSensor"], hottestSpoken, hottestName),
            readable.Count > 0, averageValue, averageTemperature, averageDetail, averageSensors,
            l.Format("Overview.TileName", l["Overview.AverageTemperature"], averageValue, averageDetail),
            fanHeadline, fanDetail, l.Format("Overview.TileName", l["MainWindow.Fans"], fanHeadline, fanDetail),
            profileName, l.Format("Overview.LoopsSubtitle", profileName),
            sensors.Count == 1 ? l["Overview.SensorCountOne"] : l.Format("Overview.SensorCount", sensors.Count),
            fanCount);
    }

    /// <summary>A sensor's group as the tiles name it: the saved spelling, or "ungrouped".</summary>
    private static string GroupName(string? group, AppConfig config)
    {
        string key = SensorGroup.KeyOf(group);
        if (key.Length == 0)
            return GroupLabels.Ungrouped;
        return config.SensorGroups.FirstOrDefault(g => string.Equals(g, key, StringComparison.OrdinalIgnoreCase)) ?? key;
    }
}
