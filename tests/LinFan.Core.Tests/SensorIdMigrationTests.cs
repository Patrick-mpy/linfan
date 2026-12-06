// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary>
/// Two NVMe drives used to be keyed by their probe order (<c>nvme@nvme0</c>), which swaps between boots; now by their PCI
/// address. The entries follow the device they recorded, not the old number.
/// </summary>
public class SensorIdMigrationTests
{
    private static readonly HardwareDevice A2000 = new("nvme", "nvme:KINGSTON SA2000M8500G");
    private static readonly HardwareDevice Fury = new("nvme", "nvme:KINGSTON SFYRD2000G");

    private static SensorDescriptor Detected(string id, HardwareDevice? device) =>
        new(new SensorId(id), "Composite", SensorKind.Temperature, "°C", id, device);

    private static SensorConfig Entry(string id, HardwareDevice? device, string name = "") =>
        new() { SensorId = id, Name = name, Device = device };

    private static CurveConfig Curve(params string[] sources) =>
        new() { Id = "ssd", Name = "SSD", SourceSensorIds = sources };

    private static AppConfig TwoDrives() => new()
    {
        Sensors =
        [
            Entry("nvme@nvme0/temp1", A2000, "SSD A2000"),
            Entry("nvme@nvme1/temp1", Fury, "SSD Fury"),
            Entry("nvme@nvme1/temp3", Fury),
            Entry("k10temp/temp1", new HardwareDevice("k10temp", "pci:1022:1443:0000:0000")),
        ],
        Curves = [Curve("nvme@nvme0/temp1", "nvme@nvme1/temp1", "k10temp/temp1")],
        Profiles = [new Profile { Id = "p", Name = "p", Curves = [Curve("nvme@nvme1/temp1")] }],
    };

    private static readonly SensorDescriptor[] Now =
    [
        Detected("nvme@0000:22:00.0/temp1", Fury),   // probed first this boot
        Detected("nvme@0000:22:00.0/temp3", Fury),
        Detected("nvme@0000:01:00.0/temp1", A2000),
        Detected("k10temp/temp1", new HardwareDevice("k10temp", "pci:1022:1443:0000:0000")),
    ];

    [Fact]
    public void EntriesFollowTheirDevice_IntoEveryReference()
    {
        AppConfig migrated = SensorIdMigration.Migrate(TwoDrives(), Now, out var moved);

        Assert.Equal(3, moved.Count);
        Assert.Equal(
            ["nvme@0000:01:00.0/temp1", "nvme@0000:22:00.0/temp1", "nvme@0000:22:00.0/temp3", "k10temp/temp1"],
            migrated.Sensors.Select(s => s.SensorId));
        Assert.Equal("SSD A2000", migrated.Sensors[0].Name);
        Assert.Equal(
            ["nvme@0000:01:00.0/temp1", "nvme@0000:22:00.0/temp1", "k10temp/temp1"],
            Assert.Single(migrated.Curves).SourceSensorIds);
        Assert.Equal(["nvme@0000:22:00.0/temp1"], Assert.Single(Assert.Single(migrated.Profiles).Curves).SourceSensorIds);
    }

    [Fact]
    public void FanSpeedSensors_AreMovedToo()
    {
        var device = new HardwareDevice("usbfan", "usb:1b1c:0c10");
        AppConfig config = new()
        {
            Sensors = [Entry("usbfan@hid3/fan1", device)],
            Fans =
            [
                new FanConfig
                {
                    FanId = "nct6797/pwm1", RpmSource = "usbfan@hid3/fan1",
                    Calibration = new FanCalibration { Tachometer = "usbfan@hid3/fan1" },
                },
            ],
        };

        AppConfig migrated = SensorIdMigration.Migrate(config, [Detected("usbfan@new/fan1", device)], out _);

        FanConfig fan = Assert.Single(migrated.Fans);
        Assert.Equal("nct6797/pwm1", fan.FanId);    // fan ids never move
        Assert.Equal("usbfan@new/fan1", fan.RpmSource);
        Assert.Equal("usbfan@new/fan1", fan.Calibration!.Tachometer);
    }

    [Fact]
    public void TwoDrivesOfOneModel_StayAsTheyAre()
    {
        AppConfig config = new() { Sensors = [Entry("nvme@nvme0/temp1", A2000), Entry("nvme@nvme1/temp1", A2000)] };
        SensorDescriptor[] now = [Detected("nvme@0000:01:00.0/temp1", A2000), Detected("nvme@0000:22:00.0/temp1", A2000)];

        Assert.Same(config, SensorIdMigration.Migrate(config, now, out var moved));
        Assert.Empty(moved);
    }

    [Fact]
    public void TwoEntriesClaimingOneSensor_StayAsTheyAre()
    {
        AppConfig config = new() { Sensors = [Entry("nvme@nvme0/temp1", A2000), Entry("nvme@nvme2/temp1", A2000)] };

        Assert.Same(config, SensorIdMigration.Migrate(config, [Detected("nvme@0000:01:00.0/temp1", A2000)], out _));
    }

    [Theory]
    [InlineData(true, false, false)]   // the entry's id is still detected
    [InlineData(false, true, false)]   // the entry recorded no fingerprint
    [InlineData(false, false, true)]   // another entry already uses the new id
    public void NothingMoves_WhereItCannotBeTold(bool stillDetected, bool noFingerprint, bool targetTaken)
    {
        var entries = new List<SensorConfig>
        {
            Entry("nvme@nvme0/temp1", noFingerprint ? new HardwareDevice("nvme", null) : A2000),
        };
        if (targetTaken)
            entries.Add(Entry("nvme@0000:01:00.0/temp1", A2000));
        AppConfig config = new() { Sensors = entries };
        var now = new List<SensorDescriptor> { Detected("nvme@0000:01:00.0/temp1", A2000) };
        if (stillDetected)
            now.Add(Detected("nvme@nvme0/temp1", Fury));

        Assert.Same(config, SensorIdMigration.Migrate(config, now, out _));
    }

    [Fact]
    public void OnlyTheEarlierClassDeviceForm_Moves()
    {
        // A drive keyed by its address already is merely missing right now - not moved to another unit of its model.
        AppConfig config = new() { Sensors = [Entry("nvme@0000:05:00.0/temp1", A2000)] };

        Assert.Same(config, SensorIdMigration.Migrate(config, [Detected("nvme@0000:01:00.0/temp1", A2000)], out _));
    }

    [Fact]
    public void ASensorAFanIsCoupledTo_IsNoFreeTarget()
    {
        // No entry, but a fan's speed sensor: moving another entry there would give one tachometer two fans.
        var device = new HardwareDevice("usbfan", "usb:1b1c:0c10");
        AppConfig config = new()
        {
            Sensors = [Entry("usbfan@hid3/fan1", device)],
            Fans = [new FanConfig { FanId = "f", RpmSource = "usbfan@0003:1B1C:0C10.0001/fan1" }],
        };

        Assert.Same(config, SensorIdMigration.Migrate(
            config, [Detected("usbfan@0003:1B1C:0C10.0001/fan1", device)], out _));
    }

    [Fact]
    public void Rename_DropsAStaleEntryNextToItsNewOne_AndFollowsItsReferences()
    {
        // A GUI open across the update saved the old id again, as an entry without a device.
        AppConfig config = new()
        {
            Sensors = [Entry("nvme@0000:01:00.0/temp1", A2000, "SSD A2000"), Entry("nvme@nvme0/temp1", null)],
            Curves = [Curve("nvme@nvme0/temp1")],
        };

        AppConfig renamed = SensorIdMigration.Rename(
            config, new Dictionary<string, string> { ["nvme@nvme0/temp1"] = "nvme@0000:01:00.0/temp1" });

        Assert.Equal("SSD A2000", Assert.Single(renamed.Sensors).Name);
        Assert.Equal(["nvme@0000:01:00.0/temp1"], Assert.Single(renamed.Curves).SourceSensorIds);
    }

    [Fact]
    public void AnotherChannel_IsNoMatch()
    {
        AppConfig config = new() { Sensors = [Entry("nvme@nvme0/temp2", A2000)] };

        Assert.Same(config, SensorIdMigration.Migrate(config, [Detected("nvme@0000:01:00.0/temp1", A2000)], out _));
    }

    private static readonly HardwareDevice Spd = new("spd5118", null);

    [Fact]
    public void DimmSensors_FollowTheirSlotAddress_WhateverTheBusNumber()
    {
        // amdgpu registered its i2c adapters first this boot: the SMBus moved from 5 to 9.
        AppConfig config = new()
        {
            Sensors = [Entry("spd5118@5-0050/temp1", Spd, "DIMM A1"), Entry("spd5118@5-0052/temp1", Spd, "DIMM B1")],
            Curves = [Curve("spd5118@5-0052/temp1")],
        };
        SensorDescriptor[] now =
        [
            Detected("spd5118@0000:00:14.0-i2c0-0050/temp1", Spd),
            Detected("spd5118@0000:00:14.0-i2c0-0052/temp1", Spd),
        ];

        AppConfig migrated = SensorIdMigration.Migrate(config, now, out var moved);

        Assert.Equal(2, moved.Count);
        Assert.Equal("DIMM A1", migrated.Sensors.Single(e => e.SensorId == "spd5118@0000:00:14.0-i2c0-0050/temp1").Name);
        Assert.Equal(["spd5118@0000:00:14.0-i2c0-0052/temp1"], Assert.Single(migrated.Curves).SourceSensorIds);
    }

    [Fact]
    public void ADimmAddressOnTwoAdapters_StaysAsItIs()
    {
        AppConfig config = new() { Sensors = [Entry("spd5118@5-0050/temp1", Spd)] };
        SensorDescriptor[] now =
        [
            Detected("spd5118@0000:00:14.0-i2c0-0050/temp1", Spd),
            Detected("spd5118@0000:00:14.0-i2c1-0050/temp1", Spd),
        ];

        Assert.Same(config, SensorIdMigration.Migrate(config, now, out _));
    }

    [Fact]
    public void DimmEntriesFromTwoBuses_StayAsTheyAre()
    {
        // Two segments in the config: an address alone no longer names the module.
        AppConfig config = new() { Sensors = [Entry("jc42@5-0018/temp1", Spd), Entry("jc42@6-0019/temp1", Spd)] };
        SensorDescriptor[] now =
        [
            Detected("jc42@0000:00:14.0-i2c0-0018/temp1", Spd),
            Detected("jc42@0000:00:14.0-i2c0-0019/temp1", Spd),
        ];

        Assert.Same(config, SensorIdMigration.Migrate(config, now, out _));
    }

    [Fact]
    public void DimmsBehindAMux_FollowTheirAddress()
    {
        AppConfig config = new() { Sensors = [Entry("spd5118@13-0050/temp1", Spd)] };

        AppConfig migrated = SensorIdMigration.Migrate(
            config, [Detected("spd5118@0000:00:1f.4-i2c0-0070-i2c1-0050/temp1", Spd)], out var moved);

        Assert.Equal("spd5118@0000:00:1f.4-i2c0-0070-i2c1-0050/temp1", Assert.Single(moved).Value);
        Assert.Equal("spd5118@0000:00:1f.4-i2c0-0070-i2c1-0050/temp1", Assert.Single(migrated.Sensors).SensorId);
    }

    [Fact]
    public void ADimmSensorStillReportedInItsOldForm_IsNoTarget()
    {
        // A chip with fans keeps the bus-number form: no entry moves onto another bus number.
        AppConfig config = new() { Sensors = [Entry("spd5118@5-0050/temp1", Spd)] };

        Assert.Same(config, SensorIdMigration.Migrate(config, [Detected("spd5118@9-0050/temp1", Spd)], out _));
    }
}
