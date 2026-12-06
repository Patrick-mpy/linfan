// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.App.Tests;

/// <summary>
/// <see cref="OverviewTiles"/> - the hottest-sensor, average and fans tiles, the running profile and the section captions
/// from one snapshot.
/// </summary>
public sealed class OverviewTilesTests
{
    private static readonly CurveConfig Quiet = new()
    {
        Id = "c1",
        Name = "Quiet",
        SourceSensorIds = new[] { "t1" },
        Points = new[] { new CurvePoint(30, 20), new CurvePoint(80, 100) },
    };

    private static MonitorSnapshot Snapshot(SensorReading[]? sensors = null, FanReading[]? fans = null, bool dryRun = false) => new(
        "ok",
        sensors ?? new[]
        {
            new SensorReading("t1", "Tctl", SensorKind.Temperature, "°C", 61.24),
            new SensorReading("t2", "edge", SensorKind.Temperature, "°C", 95),        // hidden
            new SensorReading("t3", "Board", SensorKind.Temperature, "°C", double.NaN),
            new SensorReading("f1rpm", "fan", SensorKind.FanRpm, "RPM", 5000),
        },
        fans ?? new[]
        {
            new FanReading("f1", "CPU", 1200, 128, true, ControlState: FanControlState.Curve, ControlCurveId: "c1"),
            new FanReading("f2", "Front", null, 51, true, ManualOverride: true, ControlState: FanControlState.Manual),
            new FanReading("f3", "Rear", 900, 255, true, ControlState: FanControlState.HardwareAuto),
            new FanReading("ro", "Pump", 2400, 0, false, ControlState: FanControlState.NotControllable),
            new FanReading("hid", "Hidden", 3000, 255, true, ControlState: FanControlState.Curve, ControlCurveId: "c1"),
        },
        new AppConfig
        {
            Sensors = new[]
            {
                new SensorConfig { SensorId = "t1", Group = "cpu" },
                new SensorConfig { SensorId = "t2", Hidden = true },
            },
            SensorGroups = new[] { "CPU" },
            Fans = new[]
            {
                new FanConfig { FanId = "f1", AssignedCurveId = "c1" },
                new FanConfig { FanId = "hid", AssignedCurveId = "c1", Hidden = true },
            },
            Curves = new[] { Quiet, Quiet with { Id = "off", Enabled = false } },
            Profiles = new[] { new Profile { Id = "p1", Name = "Ausgewogen" } },
            ActiveProfileId = "p1",
        },
        Connected: true, DryRun: dryRun);

    [Fact]
    public void Hottest_IsTheHottestVisibleReadableSensor_WithItsSavedGroupName()
    {
        OverviewTiles tiles = OverviewTiles.Build(Snapshot(), connected: true);

        Assert.Equal("61.2 °C", tiles.HottestValue);   // the hidden 95 °C does not count
        Assert.Equal(61.24, tiles.HottestTemperature);
        Assert.False(tiles.HottestIsHot);
        Assert.Equal("Tctl · CPU", tiles.HottestName);  // the saved spelling of the group
        Assert.Equal("Heißester Sensor: 61.2 °C, Tctl · CPU", tiles.HottestTileName);
        Assert.Equal("2 Sensoren", tiles.SensorCountText);
    }

    [Fact]
    public void Hottest_Hot_IsSaidInTheTilesName_Ungrouped_Named()
    {
        OverviewTiles tiles = OverviewTiles.Build(
            Snapshot(new[] { new SensorReading("x", "Loose", SensorKind.Temperature, "°C", 85) }), connected: true);

        Assert.True(tiles.HottestIsHot);
        Assert.Equal("Loose · Ungruppiert", tiles.HottestName);
        Assert.Equal("Heißester Sensor: 85.0 °C (heiß), Loose · Ungruppiert", tiles.HottestTileName);
        Assert.Equal("1 Sensor", tiles.SensorCountText);
    }

    [Fact]
    public void NoSensor_ShowsADash()
    {
        OverviewTiles tiles = OverviewTiles.Build(Snapshot(Array.Empty<SensorReading>()), connected: true);

        Assert.Equal("-", tiles.HottestValue);
        Assert.Equal("Keine Sensoren", tiles.HottestName);
    }

    [Fact]
    public void Fans_AverageTheControllableVisibleOnes_AndSayWhoControlsThem()
    {
        OverviewTiles tiles = OverviewTiles.Build(Snapshot(), connected: true);

        // f1 50 %, f2 20 %, f3 100 % → 57 %; speed only from the fans with a tachometer: (1200 + 900) / 2.
        Assert.Equal("Ø 57 % · 1050 RPM", tiles.FanHeadline);
        Assert.Equal("3 steuerbar · 1 über Kurven, 1 manuell, 1 sonstige", tiles.FanDetail);
        // The read-only one is in the table too; the hidden controllable one on hardware auto.
        Assert.Equal("4 Lüfter · dazu 1 nicht gesteuert · Verlauf: letzte 60 Sek.", tiles.FanCountText);
    }

    [Fact]
    public void Fans_Offline_DoNotClaimWhoControlsThem()
    {
        Assert.Equal("3 steuerbar", OverviewTiles.Build(Snapshot(), connected: false).FanDetail);
    }

    [Fact]
    public void Fans_InADryRun_CountByCurves()
    {
        Assert.StartsWith("3 steuerbar · 1 über Kurven", OverviewTiles.Build(Snapshot(dryRun: true), true).FanDetail);
    }

    [Fact]
    public void Profile_NamesTheRunningOne()
    {
        OverviewTiles tiles = OverviewTiles.Build(Snapshot(), connected: true);

        Assert.Equal("Ausgewogen", tiles.ProfileName);
        Assert.Equal("Sensor → Kurve → Lüfter · Profil „Ausgewogen“", tiles.LoopsSubtitle);
    }

    private static readonly SensorReading[] Mixed =
    {
        new("t1", "Tctl", SensorKind.Temperature, "°C", 70),
        new("t4", "CCD", SensorKind.Temperature, "°C", 60),
        new("t5", "NVMe", SensorKind.Temperature, "°C", 35),
        new("t2", "edge", SensorKind.Temperature, "°C", 95),         // hidden
        new("t3", "Board", SensorKind.Temperature, "°C", double.NaN),
    };

    private static MonitorSnapshot WithCurves(params (CurveConfig Curve, FanConfig Fan)[] loops)
    {
        MonitorSnapshot snapshot = Snapshot(Mixed);
        return snapshot with
        {
            Config = snapshot.Config with
            {
                Sensors = new[] { new SensorConfig { SensorId = "t2", Hidden = true } },
                Curves = loops.Select(l => l.Curve).ToArray(),
                Fans = loops.Select(l => l.Fan).ToArray(),
            },
        };
    }

    [Fact]
    public void Average_IsTakenOverTheSensorsTheCurvesRead()
    {
        // t1 + t4 from the curve; the cool NVMe sensor does not count, the hidden and the unreadable one neither.
        OverviewTiles tiles = OverviewTiles.Build(WithCurves(
            (Quiet with { SourceSensorIds = new[] { "t1", "t4", "t2", "t3" } }, new FanConfig { FanId = "f1", AssignedCurveId = "c1" })),
            connected: true);

        Assert.Equal("65.0 °C", tiles.AverageValue);
        Assert.Equal(65, tiles.AverageTemperature);
        Assert.Equal("2 Sensoren deiner Kurven", tiles.AverageDetail);
        Assert.Equal("Tctl, CCD", tiles.AverageSensors);
        Assert.Equal("Ø Temperatur: 65.0 °C, 2 Sensoren deiner Kurven", tiles.AverageTileName);
        Assert.True(tiles.HasReadableSensor);
    }

    [Fact]
    public void Average_OfOneCurveSensor_NamesIt()
    {
        OverviewTiles tiles = OverviewTiles.Build(WithCurves((Quiet, new FanConfig { FanId = "f1", AssignedCurveId = "c1" })), true);

        Assert.Equal("70.0 °C", tiles.AverageValue);
        Assert.Equal("Sensor deiner Kurve: Tctl", tiles.AverageDetail);
    }

    /// <summary>
    /// A curve that drives no fan - switched off, without a fan, or only with one LinFan leaves alone - does not pick the
    /// sensors: then every visible readable one counts.
    /// </summary>
    [Fact]
    public void Average_WithoutADrivingCurve_IsOverEveryVisibleSensor()
    {
        OverviewTiles off = OverviewTiles.Build(WithCurves(
            (Quiet with { Enabled = false }, new FanConfig { FanId = "f1", AssignedCurveId = "c1" })), true);
        OverviewTiles leftAlone = OverviewTiles.Build(WithCurves(
            (Quiet, new FanConfig { FanId = "f1", AssignedCurveId = "c1", Hidden = true })), true);
        OverviewTiles none = OverviewTiles.Build(WithCurves(), true);

        foreach (OverviewTiles tiles in new[] { off, leftAlone, none })
        {
            Assert.Equal("55.0 °C", tiles.AverageValue); // (70 + 60 + 35) / 3
            Assert.Equal("Alle 3 Sensoren", tiles.AverageDetail);
            Assert.Equal("Tctl, CCD, NVMe", tiles.AverageSensors);
        }
    }

    [Fact]
    public void Average_WhenTheCurvesSensorsCannotBeRead_IsOverEveryVisibleSensor()
    {
        OverviewTiles tiles = OverviewTiles.Build(WithCurves(
            (Quiet with { SourceSensorIds = new[] { "t2", "t3" } }, new FanConfig { FanId = "f1", AssignedCurveId = "c1" })), true);

        Assert.Equal("55.0 °C", tiles.AverageValue); // the hidden and the unreadable source give way to t1, t4, t5
        Assert.Equal("Alle 3 Sensoren", tiles.AverageDetail);
    }

    [Fact]
    public void Average_WithoutAReadableSensor_ShowsADash()
    {
        OverviewTiles tiles = OverviewTiles.Build(Snapshot(new[] { new SensorReading("x", "X", SensorKind.Temperature, "°C", double.NaN) }), true);

        Assert.Equal("-", tiles.AverageValue);
        Assert.True(double.IsNaN(tiles.AverageTemperature));
        Assert.Equal("Keine Sensoren", tiles.AverageDetail);
        Assert.Null(tiles.AverageSensors); // no empty tooltip
        Assert.False(tiles.HasReadableSensor);
    }

    [Fact]
    public void Texts_FollowTheLanguage()
    {
        try
        {
            Localizer.Instance.SetLanguage(LanguageChoice.English);
            OverviewTiles tiles = OverviewTiles.Build(Snapshot(), connected: true);

            Assert.Equal("3 controllable · 1 by curves, 1 manual, 1 other", tiles.FanDetail);
            Assert.Equal("Your curve’s sensor: Tctl", tiles.AverageDetail);
        }
        finally
        {
            Localizer.Instance.SetLanguage(LanguageChoice.German); // the pinned test culture
        }
    }
}
