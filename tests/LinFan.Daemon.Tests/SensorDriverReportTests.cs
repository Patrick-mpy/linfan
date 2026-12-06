// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Daemon;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>The snapshot's driver hint names this daemon's own executable as the command that fixes it.</summary>
public class SensorDriverReportTests
{
    [Fact]
    public void AnApphostInstall_IsItsOwnExecutable()
    {
        var report = ControlLoopService.SensorDriverReport(
            new SensorDriverHint(SensorDriverProblem.NotLoaded), "/opt/linfan/LinFan.Daemon", "");

        Assert.Equal(["/opt/linfan/LinFan.Daemon", "load-driver"], report!.LoadCommand);
        Assert.Equal("NotLoaded", report.Problem);
    }

    [Fact]
    public void AFrameworkDependentInstall_IsDotnetAndItsDll()
    {
        var report = ControlLoopService.SensorDriverReport(
            new SensorDriverHint(SensorDriverProblem.NotLoaded), "/usr/bin/dotnet", "/opt/linfan/LinFan.Daemon.dll");

        Assert.Equal(["/usr/bin/dotnet", "/opt/linfan/LinFan.Daemon.dll", "load-driver"], report!.LoadCommand);
    }

    [Fact]
    public void ADriverWithoutAChip_GetsNoCommand()
    {
        // Loading again would not help - the conflict is only explained.
        var report = ControlLoopService.SensorDriverReport(
            new SensorDriverHint(SensorDriverProblem.LoadedWithoutChip, "it87"), "/opt/linfan/LinFan.Daemon", "");

        Assert.Null(report!.LoadCommand);
        Assert.Equal("it87", report.Driver);
    }

    [Fact]
    public void NothingMissing_IsNoReport() =>
        Assert.Null(ControlLoopService.SensorDriverReport(null, "/opt/linfan/LinFan.Daemon", ""));
}
