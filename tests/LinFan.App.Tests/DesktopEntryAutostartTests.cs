// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Services;
using Xunit;

namespace LinFan.App.Tests;

public sealed class DesktopEntryAutostartTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "linfan-autostart-" + Guid.NewGuid().ToString("N"), "autostart", "linfan.desktop");

    private DesktopEntryAutostart New(params string[] command) => new(_path, command);

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(_path))!, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void On_WritesAnEntryWithTheLaunchCommand_OffRemovesIt()
    {
        var autostart = New("/opt/linfan/dotnet", "/opt/linfan/gui/LinFan.App.dll");

        Assert.True(autostart.Write(new AutostartState(true, true)));
        Assert.Contains("Exec=/opt/linfan/dotnet /opt/linfan/gui/LinFan.App.dll --minimized\n", File.ReadAllText(_path));
        Assert.Equal(new AutostartState(true, true), autostart.Read());

        Assert.True(autostart.Write(new AutostartState(true, false)));
        Assert.Equal(new AutostartState(true, false), autostart.Read());

        Assert.True(autostart.Write(new AutostartState(false, false)));
        Assert.False(File.Exists(_path));
        Assert.Equal(new AutostartState(false, false), autostart.Read());
    }

    [Fact]
    public void APathWithSpacesOrSpecialCharacters_IsQuotedAndEscaped()
    {
        string entry = DesktopEntryAutostart.Entry(["/home/u/My Apps/Lin$Fan"], minimized: false);
        Assert.Contains("Exec=\"/home/u/My Apps/Lin\\\\$Fan\"\n", entry);
    }

    [Fact]
    public void APercentSign_IsNoFieldCode()
    {
        Assert.Contains("Exec=/home/u/100%%apps/LinFan.App\n", DesktopEntryAutostart.Entry(["/home/u/100%apps/LinFan.App"], minimized: false));
    }

    [Fact]
    public void ALineBreakInThePath_IsRefused()
    {
        Assert.False(New("/home/u/a\nHidden=true/LinFan.App").Write(new AutostartState(true, false)));
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void AnEntryCopiedFromTheAppMenu_ReadsAsOn_NotMinimized()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, "[Desktop Entry]\nType=Application\nName=LinFan\nExec=/opt/linfan/linfan-gui\n");

        Assert.Equal(new AutostartState(true, false), New("x").Read());
    }

    [Theory]
    [InlineData("Hidden=true")]
    [InlineData("X-GNOME-Autostart-enabled=false")]
    public void AnEntrySwitchedOffInPlace_ReadsAsOff(string key)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, $"[Desktop Entry]\nExec=/opt/linfan/linfan-gui --minimized\n{key}\n");

        Assert.Equal(new AutostartState(false, false), New("x").Read());
    }
}
