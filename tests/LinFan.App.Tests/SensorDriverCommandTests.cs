// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Services;
using Xunit;

namespace LinFan.App.Tests;

public sealed class SensorDriverCommandTests
{
    [Theory]
    [InlineData("/opt/linfan/LinFan.Daemon", "load-driver")]
    [InlineData("/usr/bin/dotnet", "/opt/linfan/LinFan.Daemon.dll", "load-driver")]
    [InlineData("/usr/lib/dotnet/dotnet", "/opt/linfan/LinFan.Daemon.dll", "load-driver")]
    [InlineData("/usr/share/dotnet/dotnet", "/opt/linfan/LinFan.Daemon.dll", "load-driver")]
    [InlineData("/usr/lib64/dotnet/dotnet", "/opt/linfan/LinFan.Daemon.dll", "load-driver")]
    public void TheInstalledDaemonsLoadCommand_IsAllowed(params string[] command) =>
        Assert.True(SensorDriverCommand.IsAllowed(command));

    [Theory]
    [InlineData("/opt/linfan/LinFan.Daemon")]
    [InlineData("/opt/linfan/LinFan.Daemon", "load-driver", "nct6775")]
    [InlineData("/opt/linfan/LinFan.Daemon", "restore")]
    [InlineData("/home/user/LinFan.Daemon", "load-driver")]
    [InlineData("/opt/linfan/LinFan.Daemon.dll", "load-driver")]
    [InlineData("/home/user/dotnet", "/opt/linfan/LinFan.Daemon.dll", "load-driver")]
    [InlineData("/usr/bin/dotnet", "/home/user/LinFan.Daemon.dll", "load-driver")]
    [InlineData("/usr/bin/dotnet", "/opt/linfan/LinFan.Daemon.dll", "restore")]
    [InlineData("/usr/bin/dotnet", "/opt/linfan/LinFan.Daemon", "load-driver")]
    [InlineData("/bin/sh", "-c", "/opt/linfan/LinFan.Daemon load-driver")]
    public void AnyOtherCommand_IsRefused(params string[] command) =>
        Assert.False(SensorDriverCommand.IsAllowed(command));

    [Fact]
    public void AnEmptyCommand_IsRefused() => Assert.False(SensorDriverCommand.IsAllowed([]));
}
