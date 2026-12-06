// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.Core.Models;
using Xunit;

namespace LinFan.App.Tests;

/// <summary><see cref="NearLimitWatch"/> - when a sensor close to the fail-safe limit counts, and when it starts over.</summary>
public sealed class NearLimitWatchTests
{
    private readonly ManualClock _clock = new();

    private static MonitorSnapshot Snap(double? limit = 95, params SensorReading[] sensors) =>
        new("ok", sensors, Array.Empty<FanReading>(), new AppConfig(), Connected: true, FailSafeTempC: limit);

    private static SensorReading Temp(string id, double value, SensorKind kind = SensorKind.Temperature) =>
        new(id, id, kind, "°C", value);

    [Fact]
    public void CloseToTheLimit_CountsOnlyAfterTheHoldTime()
    {
        var watch = new NearLimitWatch(_clock);
        MonitorSnapshot snapshot = Snap(95, Temp("t1", 90), Temp("t2", 89.9));

        Assert.Empty(watch.Update(snapshot, connected: true));
        _clock.Advance(NearLimitWatch.Hold - TimeSpan.FromSeconds(1));
        Assert.Empty(watch.Update(snapshot, connected: true));
        _clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(new[] { "t1" }, watch.Update(snapshot, connected: true)); // 89.9 is below 95 - 5
    }

    [Fact]
    public void AfterAReset_TheHoldStartsOver()
    {
        // The window went to the tray while a sensor was close: hours later the first snapshot must not count them.
        var watch = new NearLimitWatch(_clock);
        MonitorSnapshot snapshot = Snap(95, Temp("t1", 92));
        watch.Update(snapshot, connected: true);

        watch.Reset();
        _clock.Advance(TimeSpan.FromHours(2));

        Assert.Empty(watch.Update(snapshot, connected: true));
        _clock.Advance(NearLimitWatch.Hold);
        Assert.Equal(new[] { "t1" }, watch.Update(snapshot, connected: true));
    }

    [Fact]
    public void AboveAKnownThrottlePoint_OnlyAReadingPastItIsClose()
    {
        var watch = new NearLimitWatch(_clock);
        // Limit 98 °C suggested for a Ryzen that throttles at 95 °C: sitting at 95 under load is normal, 96 is not.
        MonitorSnapshot snapshot = Snap(98, Temp("cpu", 95), Temp("nvme", 96)) with
        {
            Cpu = new CpuThermal("AMD Ryzen 9 7950X", 95),
        };
        watch.Update(snapshot, connected: true);
        _clock.Advance(NearLimitWatch.Hold);

        Assert.Equal(new[] { "nvme" }, watch.Update(snapshot, connected: true));
    }

    [Fact]
    public void AtOrBelowTheThrottlePoint_TheUsualMarginApplies()
    {
        var watch = new NearLimitWatch(_clock);
        MonitorSnapshot snapshot = Snap(90, Temp("cpu", 86)) with { Cpu = new CpuThermal("AMD Ryzen 9 7950X", 95) };
        watch.Update(snapshot, connected: true);
        _clock.Advance(NearLimitWatch.Hold);

        Assert.Equal(new[] { "cpu" }, watch.Update(snapshot, connected: true));
    }

    [Fact]
    public void DroppingBelowTheThreshold_StartsOver()
    {
        var watch = new NearLimitWatch(_clock);
        watch.Update(Snap(95, Temp("t1", 92)), connected: true);
        _clock.Advance(TimeSpan.FromSeconds(20));
        watch.Update(Snap(95, Temp("t1", 80)), connected: true);
        _clock.Advance(TimeSpan.FromSeconds(1));
        watch.Update(Snap(95, Temp("t1", 92)), connected: true);
        _clock.Advance(TimeSpan.FromSeconds(20));

        Assert.Empty(watch.Update(Snap(95, Temp("t1", 92)), connected: true));
    }

    [Fact]
    public void Offline_StartsOver_AndCountsNothing()
    {
        var watch = new NearLimitWatch(_clock);
        MonitorSnapshot snapshot = Snap(95, Temp("t1", 93));
        watch.Update(snapshot, connected: true);
        _clock.Advance(NearLimitWatch.Hold);

        Assert.Empty(watch.Update(snapshot, connected: false));
        Assert.Empty(watch.Update(snapshot, connected: true)); // the time offline does not count
    }

    [Fact]
    public void WithoutAReportedLimit_Unreadable_OrNotATemperature_NothingCounts()
    {
        var watch = new NearLimitWatch(_clock);
        watch.Update(Snap(null, Temp("t1", 99)), connected: true);
        watch.Update(Snap(95, Temp("t2", double.NaN), Temp("f1", 2000, SensorKind.FanRpm)), connected: true);
        _clock.Advance(NearLimitWatch.Hold);

        Assert.Empty(watch.Update(Snap(null, Temp("t1", 99)), connected: true));
        Assert.Empty(watch.Update(Snap(95, Temp("t2", double.NaN), Temp("f1", 2000, SensorKind.FanRpm)), connected: true));
    }
}
