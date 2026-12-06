// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.App.Views;

namespace LinFan.App.UiTests;

/// <summary>The normal geometry the main window saves, so a window closed maximized or minimized comes back usable.</summary>
public sealed class MainWindowGeometryUiTests : IDisposable
{
    private readonly string _uiSettings = Path.Combine(Path.GetTempPath(), $"linfan-uitest-{Guid.NewGuid():N}.json");
    private readonly MainController _ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(UiTestHelpers.SampleSnapshot()));

    public void Dispose()
    {
        _ctrl.Dispose();
        File.Delete(_uiSettings);
    }

    private MainWindow ShowAt(PixelPoint position)
    {
        var window = new MainWindow(_ctrl, new UiSettingsStore(_uiSettings));
        window.Show();
        window.Position = position;
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private UiSettings CloseAndLoad(MainWindow window)
    {
        window.PrepareForShutdown();
        window.Close();
        Dispatcher.UIThread.RunJobs();
        return new UiSettingsStore(_uiSettings).Load();
    }

    [AvaloniaFact]
    public void AWindowThatMaximizes_KeepsTheNormalPositionItHadBefore()
    {
        MainWindow window = ShowAt(new PixelPoint(100, 120));

        // What Windows does when maximizing: the new position arrives while WindowState still reads Normal.
        window.Position = new PixelPoint(-8, -8);
        window.WindowState = WindowState.Maximized;
        Dispatcher.UIThread.RunJobs();

        UiSettings saved = CloseAndLoad(window);
        Assert.True(saved.Maximized);
        Assert.Equal(100, saved.X);
        Assert.Equal(120, saved.Y);
    }

    [AvaloniaFact]
    public void AWindowMovedInTheNormalState_SavesTheNewPosition()
    {
        MainWindow window = ShowAt(new PixelPoint(100, 120));

        window.Position = new PixelPoint(300, 200);
        Dispatcher.UIThread.RunJobs();

        UiSettings saved = CloseAndLoad(window);
        Assert.False(saved.Maximized);
        Assert.Equal(300, saved.X);
        Assert.Equal(200, saved.Y);
    }
}
