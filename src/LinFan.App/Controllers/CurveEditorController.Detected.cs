// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Services;
using LinFan.Core.Models;

namespace LinFan.App.Controllers;

// Sensor and fan rows: built once by Initialize, then appended per live tick for hardware the daemon detects later.
public partial class CurveEditorController
{
    /// <summary>
    /// Adds the row of a temperature sensor - its visibility and group from the daemon's config entry, if it has one.
    /// Rows are never removed singly (Resync drops them all), so the subscription needs no counterpart.
    /// </summary>
    private SensorOption AddSensorRow(SensorReading reading, AppConfig config)
    {
        SensorConfig? sc = config.Sensors.FirstOrDefault(x => x.SensorId == reading.Id);
        var opt = new SensorOption(reading.Id, reading.Name, visible: sc?.Hidden != true, group: sc?.Group, unit: reading.Unit,
                                   hardwareLabel: reading.Label);
        opt.PropertyChanged += OnSensorRowChanged;
        Sensors.Add(opt);
        if (opt.Visible)
            VisibleSensors.Add(opt);
        return opt;
    }

    /// <summary>Adds the row of a fan, without a curve - the caller assigns it. Subscribed like <see cref="AddSensorRow"/>.</summary>
    private FanAssignRow AddFanRow(FanReading reading, AppConfig config)
    {
        // A fan the config does not list has no own name - its row shows „Lüfter N" (RefreshDefaultFanNames).
        FanConfig baseFan = config.Fans.FirstOrDefault(fc => fc.FanId == reading.Id) ?? new FanConfig { FanId = reading.Id };
        var fan = new FanAssignRow(baseFan, selected: null, Curves, reading.CanControl, _calibrate,
                                   sendIdentify: _identify,
                                   sendManual: _sendManual, sendAuto: _sendAuto,
                                   sendTachMapping: _startTachMapping, cancelTachMapping: _cancelTachMapping,
                                   sendSetTach: _setFanTachometer, availableTachSensors: AvailableTachSensors,
                                   cancelCalibration: CancelCalibrationOfRow,
                                   readOnlyReason: reading.ReadOnlyReason)
        {
            TachOwner = TachOwnerOf,
            TachAutoOwner = TachAutoOwnerOf,
        };
        fan.PropertyChanged += OnFanRowChanged;
        Fans.Add(fan);
        return fan;
    }

    /// <summary>Own names of the fans the config lists but no row shows - „Lüfter N" must not reuse them.</summary>
    private void RefreshFanNamesWithoutRow(AppConfig config)
    {
        var rowIds = Fans.Select(f => f.FanId).ToHashSet(StringComparer.Ordinal);
        _fanNamesWithoutRow = config.Fans.Where(fc => !rowIds.Contains(fc.FanId)).Select(fc => fc.Name).ToList();
        RefreshDefaultFanNames();
    }

    /// <summary>
    /// Appends rows for the fans, temperature and speed sensors the snapshot lists but the editor has no row for - the
    /// daemon rescans its hardware and only ever adds entries while it runs. What it detected is no user edit: the
    /// baseline and every history step take the new rows in as the editor now writes them (<see cref="RebaselineLive"/>),
    /// so a clean editor stays clean and pending edits stay pending.
    /// </summary>
    private void AppendDetected(MonitorSnapshot snapshot)
    {
        // A save on its way sets the baseline to the config it sent once it returns - built without the new rows, they
        // would count as unsaved from then on. The next tick appends them.
        if (_saveInFlight)
            return;

        var sensorIds = Sensors.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var newSensors = new List<SensorOption>();
        foreach (SensorReading s in snapshot.Sensors.Where(r => r.Kind == SensorKind.Temperature))
            if (sensorIds.Add(s.Id))
                newSensors.Add(AddSensorRow(s, snapshot.Config));

        var tachIds = AvailableTachSensors.Select(o => o.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        bool tachAdded = false;
        foreach (SensorReading rpm in snapshot.Sensors.Where(r => r.Kind == SensorKind.FanRpm))
        {
            if (!tachIds.Add(rpm.Id))
                continue;
            AvailableTachSensors.Add(new TachSensorOption(rpm.Id, rpm.Name));
            tachAdded = true;
        }

        var fanIds = Fans.Select(f => f.FanId).ToHashSet(StringComparer.Ordinal);
        var newFans = new List<FanAssignRow>();
        foreach (FanReading f in snapshot.Fans)
            if (fanIds.Add(f.Id))
                newFans.Add(AddFanRow(f, snapshot.Config));

        if (tachAdded)
            foreach (FanAssignRow fan in Fans)
                fan.OnTachSensorsAdded();
        if (newSensors.Count == 0 && newFans.Count == 0)
            return; // the speed sensors are no part of the config

        if (newFans.Count > 0)
            AssignDetectedFans(newFans, snapshot.Config);
        if (newSensors.Count > 0)
            RefreshAfterDetectedSensors();

        List<SensorConfig> sensorConfigs = newSensors.Select(s => s.ToConfig()).ToList();
        List<FanConfig> fanConfigs = newFans.Select(f => f.ToConfig()).ToList();
        RebaselineLive(config => WithDetected(config, sensorConfigs, fanConfigs));
        RefreshDirty();
    }

    /// <summary>
    /// The new fans get the curve the profile shown assigned them while they were not detected (kept aside in
    /// <see cref="_undetectedAssignments"/>), every profile row takes them into its normalized shape, and what lists or
    /// counts fans follows.
    /// </summary>
    private void AssignDetectedFans(List<FanAssignRow> newFans, AppConfig daemonConfig)
    {
        Dictionary<string, string?> undetected = ByFan(_undetectedAssignments);
        foreach (FanAssignRow fan in newFans)
        {
            // Without profiles (a config before the profile migration) the curve comes from the fan entry, as in Initialize.
            string? curveId = SelectedProfile is null
                ? daemonConfig.Fans.FirstOrDefault(x => x.FanId == fan.FanId)?.AssignedCurveId
                : undetected.GetValueOrDefault(fan.FanId);
            fan.Selected = Curves.FirstOrDefault(c => c.Id == curveId);
        }
        var newIds = newFans.Select(f => f.FanId).ToHashSet(StringComparer.Ordinal);
        _undetectedAssignments = _undetectedAssignments.Where(a => !newIds.Contains(a.FanId)).ToList();
        foreach (ProfileRow profile in Profiles)
            profile.Assignments = Normalized(profile.Assignments);

        RefreshFanNamesWithoutRow(daemonConfig);
        RebuildFilteredFans();
        RefreshPositionMenus();
        RebuildSelectedCurveFans();
        RefreshCurveActivity(); // also the curves' power limits
        RefreshAirflow();
    }

    /// <summary>New temperature sensors: the settings list, and every curve offers them as a source.</summary>
    private void RefreshAfterDetectedSensors()
    {
        RebuildFilteredSensors();
        NotifyHiddenSensors();
        foreach (CurveEditRow curve in Curves)
            curve.RebuildSensorChecks();
        RebuildSourceSections();
        // The running curves resolve their sources once, when built - one on a sensor detected only now would stay
        // without a live value until its config changes.
        _liveCurvesSignature = "";
    }

    /// <summary>
    /// <paramref name="config"/> (the baseline or a history step) as the editor writes it with the new rows: their entries
    /// appended in row order, every profile's assignments normalized onto the rows (<see cref="Normalized"/>), and a new
    /// fan's running curve taken from that config's own running profile, as <see cref="BuildConfig"/> does.
    /// </summary>
    private AppConfig WithDetected(AppConfig config, IReadOnlyList<SensorConfig> sensors, IReadOnlyList<FanConfig> fans)
    {
        List<Profile> profiles = config.Profiles.Select(p => p with { Assignments = Normalized(p.Assignments) }).ToList();
        Dictionary<string, string?> live = profiles.FirstOrDefault(p => p.Id == config.ActiveProfileId) is { } active
            ? ByFan(active.Assignments)
            : new Dictionary<string, string?>(StringComparer.Ordinal); // no running profile: the row's own curve
        var sensorIds = config.Sensors.Select(s => s.SensorId).ToHashSet(StringComparer.Ordinal);
        var fanIds = config.Fans.Select(f => f.FanId).ToHashSet(StringComparer.Ordinal);
        return config with
        {
            Sensors = config.Sensors.Concat(sensors.Where(s => !sensorIds.Contains(s.SensorId))).ToList(),
            Fans = config.Fans
                .Concat(fans.Where(f => !fanIds.Contains(f.FanId)).Select(f => WithLiveAssignment(f, live)))
                .ToList(),
            Profiles = profiles,
        };
    }
}
