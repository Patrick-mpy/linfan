// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Ipc.Messages;
using Xunit;

namespace LinFan.App.Tests;

/// <summary>The silent stop's switch and its calibration evidence across the GUI's IPC mapping.</summary>
public class SilentStopMappingTests
{
    private static IpcSnapshot Snapshot(IpcConfig config) =>
        new(DaemonStatus.Active, DryRun: false, 40, Array.Empty<IpcSensor>(), Array.Empty<IpcFan>(), Config: config);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void TheStopFlag_IsAlwaysSentExplicitly_AndSurvivesTheRoundTrip(bool stopAtZero, bool withDaemonOwned)
    {
        var config = new AppConfig { Fans = new[] { new FanConfig { FanId = "f1", StopAtZero = stopAtZero } } };

        IpcConfig wire = IpcLiveMonitor.ToIpcConfig(config, withDaemonOwned);

        Assert.Equal(stopAtZero, Assert.Single(wire.Fans).StopAtZero); // never null: the daemon would keep its own value
        Assert.Equal(stopAtZero, Assert.Single(IpcLiveMonitor.Convert(Snapshot(wire)).Config.Fans).StopAtZero);
    }

    [Fact]
    public void FromADaemonWithoutTheStopFlag_ItReadsOff()
    {
        var wire = new IpcConfig(Array.Empty<IpcCurve>(), new[] { new IpcFanAssignment("f1", "", 0, 255) },
            Array.Empty<IpcSensorName>(), Array.Empty<IpcProfile>(), ActiveProfileId: null);

        Assert.False(Assert.Single(IpcLiveMonitor.Convert(Snapshot(wire)).Config.Fans).StopAtZero);
    }

    [Fact]
    public void TheStopEvidenceAndRevision_SurviveTheExportPath_AndAnOlderDaemonReadsAsRevisionZero()
    {
        var cal = new FanCalibration
        {
            StartPwm = 64,
            MinRpm = 400,
            MaxRpm = 1800,
            Tachometer = "t",
            StopPwm = 0,
            Revision = 1,
            Samples = [new(0, 0), new(64, 400)],
        };
        var config = new AppConfig { Fans = new[] { new FanConfig { FanId = "f1", Calibration = cal } } };

        IpcConfig export = IpcLiveMonitor.ToIpcConfig(config, withDaemonOwned: true);
        FanCalibration read = Assert.Single(IpcLiveMonitor.Convert(Snapshot(export)).Config.Fans).Calibration!;
        Assert.Equal(((byte?)0, 1), (read.StopPwm, read.Revision));

        var older = new IpcConfig(Array.Empty<IpcCurve>(),
            new[] { new IpcFanAssignment("f1", "", 64, 255, Calibration: new IpcFanCalibration(64, 400, 1800)) },
            Array.Empty<IpcSensorName>(), Array.Empty<IpcProfile>(), ActiveProfileId: null);
        FanCalibration old = Assert.Single(IpcLiveMonitor.Convert(Snapshot(older)).Config.Fans).Calibration!;
        Assert.Equal(((byte?)null, 0), (old.StopPwm, old.Revision));
    }
}
