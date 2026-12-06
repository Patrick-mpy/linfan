// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Services;
using Xunit;

namespace LinFan.App.Tests;

public class AutostartCommandTests
{
    [Fact]
    public void TheLinuxLaunchers_WinOverTheRuntimeItPinned()
    {
        // Full paths: on Windows Path.GetDirectoryName turns '/' into '\', so a literal Unix path would never match.
        string gui = Path.GetFullPath("/opt/linfan/gui/");
        string launcher = Path.GetFullPath("/opt/linfan/linfan-gui");

        IReadOnlyList<string> command = Autostart.LaunchCommand("/usr/lib/dotnet/dotnet", gui, p => p == launcher);

        Assert.Equal([launcher], command);
    }

    [Fact]
    public void WithoutALauncher_ADotnetHostGetsTheAppsDll()
    {
        IReadOnlyList<string> command = Autostart.LaunchCommand("/usr/lib/dotnet/dotnet", "/home/u/linfan/bin/", _ => false);

        Assert.Equal(["/usr/lib/dotnet/dotnet", Path.Combine("/home/u/linfan/bin/", "LinFan.App.dll")], command);
    }

    [Fact]
    public void AnAppHost_StartsAsItIs()
    {
        Assert.Equal(["/opt/x/LinFan.App"], Autostart.LaunchCommand("/opt/x/LinFan.App", "/opt/x/", _ => false));
    }

    [Fact]
    public void TheWindowsCommandLine_QuotesThePath_AndAddsTheFlagUnquoted()
    {
        Assert.Equal(@"""C:\Program Files\LinFan\App\LinFan.App.exe"" --minimized",
            WindowsAutostart.CommandLine([@"C:\Program Files\LinFan\App\LinFan.App.exe"], minimized: true));
        Assert.Equal(@"""C:\x\LinFan.App.exe""", WindowsAutostart.CommandLine([@"C:\x\LinFan.App.exe"], minimized: false));
    }

    [Theory]
    [InlineData(new byte[] { 0x03, 0, 0 }, true)]  // switched off in Task Manager
    [InlineData(new byte[] { 0x02, 0, 0 }, false)]
    [InlineData(new byte[] { 0x06 }, false)]
    [InlineData(new byte[0], false)]
    public void StartupApproved_AnOddFirstByteIsOff(byte[] value, bool off) =>
        Assert.Equal(off, WindowsAutostart.IsSwitchedOff(value));

    [Fact]
    public void StartupApproved_NoMarkIsOn() => Assert.False(WindowsAutostart.IsSwitchedOff(null));
}
