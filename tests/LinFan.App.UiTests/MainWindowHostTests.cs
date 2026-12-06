// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.App.Views;

namespace LinFan.App.UiTests;

/// <summary>
/// The main window's lifetime with a tray: going there closes it, coming back builds a new one, and the app ends only
/// on a real quit. The controller - with the unsaved edits - outlives every window.
/// </summary>
public sealed class MainWindowHostTests : IDisposable
{
    private readonly string _uiSettings = Path.Combine(Path.GetTempPath(), $"linfan-uitest-{Guid.NewGuid():N}.json");
    private readonly FakeLiveMonitor _monitor = new(UiTestHelpers.SampleSnapshot());
    private readonly MainController _ctrl;
    private readonly List<MainWindow?> _mainWindows = new(); // what the host reported as the lifetime's main window
    private int _shutdowns;
    private int _memoryReleases;

    public MainWindowHostTests()
    {
        _ctrl = UiTestHelpers.NewController(_monitor, pollInterval: TimeSpan.FromMilliseconds(10),
            settings: new SettingsController(new UiSettingsStore(_uiSettings)));
        _ctrl.Settings.MinimizeToTray = true;
    }

    public void Dispose()
    {
        // Whatever a test left open closes without asking.
        if (_mainWindows.Count > 0 && _mainWindows[^1] is { } open)
        {
            open.PrepareForShutdown();
            open.Close();
            Dispatcher.UIThread.RunJobs();
        }
        _ctrl.Dispose();
        File.Delete(_uiSettings);
    }

    private MainWindow? Current => _mainWindows.Count > 0 ? _mainWindows[^1] : null;

    private MainWindowHost Host(bool tray = true, TimeSpan? releaseDelay = null) =>
        new(_ctrl, _mainWindows.Add, () => _shutdowns++, () => new MainWindow(_ctrl, new UiSettingsStore(_uiSettings)),
            () => _memoryReleases++, releaseDelay ?? TimeSpan.FromMilliseconds(20))
        {
            TrayAvailable = tray,
        };

    private static void CloseByUser(MainWindow window)
    {
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void GoingToTheTray_ClosesTheWindow_AndComingBack_BuildsANewOne()
    {
        MainWindowHost host = Host();
        host.Show();
        MainWindow first = Current!;
        UiTestHelpers.PumpUntil(() => _ctrl.Editor.IsReady);

        CloseByUser(first);

        Assert.True(first.ReleasedToTray);
        Assert.Null(Current); // the lifetime's main window follows
        Assert.Equal(0, _shutdowns);

        host.Show();

        Assert.NotNull(Current);
        Assert.NotSame(first, Current);
        Assert.True(Current!.IsVisible);
        Assert.True(Current.TrayAvailable);
    }

    /// <summary>
    /// A double click on the tray icon at the first open: the build lets the dispatcher run the second click before there
    /// is a window to find. It used to build a second window on the same controller.
    /// </summary>
    [AvaloniaFact]
    public void ASecondShow_WhileTheWindowIsBuilt_BuildsNoSecondWindow()
    {
        int built = 0;
        MainWindowHost? host = null;
        host = new MainWindowHost(_ctrl, _mainWindows.Add, () => _shutdowns++, () =>
        {
            if (built++ == 0)
            {
                host!.Show(); // the second click, run while this window is built
                host.Quit();  // likewise a quit from the tray: carried out once the window is there
            }
            return new MainWindow(_ctrl, new UiSettingsStore(_uiSettings));
        }, () => _memoryReleases++, TimeSpan.FromMilliseconds(20))
        {
            TrayAvailable = true,
        };

        host.Show();

        Assert.Equal(1, built);
        MainWindow window = Assert.Single(_mainWindows)!;
        Assert.True(window.IsVisible);
        Assert.Equal(0, _shutdowns);

        Dispatcher.UIThread.RunJobs();

        Assert.False(window.IsVisible); // the quit came after the build
        Assert.Equal(1, _shutdowns);
    }

    [AvaloniaFact]
    public void UnsavedEdits_OutliveTheWindow()
    {
        MainWindowHost host = Host();
        host.Show();
        UiTestHelpers.PumpUntil(() => _ctrl.Editor.IsReady);
        _ctrl.Editor.Fans[0].Name = "Renamed in the tray test";
        Assert.True(_ctrl.Editor.HasUnsavedChanges);

        CloseByUser(Current!); // to the tray: no prompt
        host.Show();

        Assert.True(_ctrl.Editor.HasUnsavedChanges);
        Assert.Equal("Renamed in the tray test", _ctrl.Editor.Fans[0].Name);
    }

    [AvaloniaFact]
    public void AWindowInTheTray_StopsThePolling_AndANewOneResumesIt()
    {
        MainWindowHost host = Host();
        host.Show();
        UiTestHelpers.PumpUntil(() => _monitor.ReadCount >= 3);

        CloseByUser(Current!);
        UiTestHelpers.PumpUntil(() => false, 100); // a read already under way may still finish
        int inTray = _monitor.ReadCount;
        UiTestHelpers.PumpUntil(() => false, 300);
        Assert.Equal(inTray, _monitor.ReadCount);

        host.Show();
        UiTestHelpers.PumpUntil(() => _monitor.ReadCount > inTray);
        Assert.True(_monitor.ReadCount > inTray);
    }

    [AvaloniaFact]
    public void TheMemory_IsCollectedOnceAfterTheWindowWent_NotWhenItCameBackFirst()
    {
        MainWindowHost host = Host();
        host.Show();
        CloseByUser(Current!);
        UiTestHelpers.PumpUntil(() => _memoryReleases > 0, 2000);
        Assert.Equal(1, _memoryReleases);

        MainWindowHost quick = Host(releaseDelay: TimeSpan.FromMilliseconds(300));
        quick.Show();
        CloseByUser(Current!);
        quick.Show(); // back before the delay ran out
        UiTestHelpers.PumpUntil(() => false, 600);
        Assert.Equal(1, _memoryReleases);
    }

    [AvaloniaFact]
    public void WithoutATray_ClosingQuits_OnceTheWindowIsGone()
    {
        MainWindowHost host = Host(tray: false);
        host.Show();
        MainWindow window = Current!;

        window.Close();
        // Not from within Closed: the lifetime still counts the window then and would refuse to end the app.
        Assert.Equal(0, _shutdowns);
        Dispatcher.UIThread.RunJobs();

        Assert.False(window.ReleasedToTray);
        Assert.Equal(1, _shutdowns);
        Assert.Equal(0, _memoryReleases);
    }

    [AvaloniaFact]
    public void AShutdownBySystem_ClosesTheWindow_WithoutAskingToShutDownAgain()
    {
        // Logoff or a setup's Restart Manager: the lifetime asks first, then closes the window itself.
        MainWindowHost host = Host();
        host.Show();
        MainWindow window = Current!;

        host.PrepareForShutdown();
        CloseByUser(window);

        Assert.False(window.ReleasedToTray);
        Assert.Null(Current);
        Assert.Equal(0, _shutdowns);
    }

    [AvaloniaFact]
    public void QuitFromTheTray_WithoutAWindow_QuitsWithoutBuildingOne()
    {
        MainWindowHost host = Host();
        host.StartInTray();

        host.Quit();

        Assert.Equal(1, _shutdowns);
        Assert.Empty(_mainWindows);
    }

    [AvaloniaFact]
    public void QuitFromTheTray_WithUnsavedEdits_BuildsAWindowToAsk()
    {
        MainWindowHost host = Host();
        host.Show();
        UiTestHelpers.PumpUntil(() => _ctrl.Editor.IsReady);
        _ctrl.Editor.Fans[0].Name = "Renamed before quitting";
        CloseByUser(Current!);

        host.Quit();
        Dispatcher.UIThread.RunJobs();

        Assert.Contains(Current!.OwnedWindows, w => w is UnsavedChangesDialog);
        Assert.Equal(0, _shutdowns);
    }

    [AvaloniaFact]
    public void AStartInTheTray_BuildsNoWindow_AndPollsNothing()
    {
        MainWindowHost host = Host();
        host.StartInTray();
        UiTestHelpers.PumpUntil(() => _monitor.ReadCount >= 1); // the first read comes before the wait
        UiTestHelpers.PumpUntil(() => false, 100); // a read already under way may still finish
        int started = _monitor.ReadCount;
        UiTestHelpers.PumpUntil(() => false, 300);

        Assert.Empty(_mainWindows);
        Assert.Equal(started, _monitor.ReadCount);
    }

    [AvaloniaFact]
    public void ASetupAssistantStartedInTheTray_ShowsWithTheNextWindow()
    {
        MainWindowHost host = Host();
        host.Show();
        UiTestHelpers.PumpUntil(() => _ctrl.Editor.IsReady);
        CloseByUser(Current!);
        _ctrl.StartOnboardingCommand.Execute(null);
        UiTestHelpers.PumpUntil(() => _ctrl.Onboarding is not null);

        host.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Contains(Current!.OwnedWindows, w => w is OnboardingWindow);
    }

    [AvaloniaFact]
    public void AnOpenSetupAssistant_DoesNotHoldUpAQuit_AndIsNotSkipped()
    {
        MainWindowHost host = Host();
        host.Show();
        UiTestHelpers.PumpUntil(() => _ctrl.Editor.IsReady);
        _ctrl.StartOnboardingCommand.Execute(null);
        UiTestHelpers.PumpUntil(() => Current!.OwnedWindows.Any(w => w is OnboardingWindow));

        host.Quit();
        UiTestHelpers.PumpUntil(() => _shutdowns > 0, 1000);

        Assert.Equal(1, _shutdowns);
        Assert.NotNull(_ctrl.Onboarding); // not skipped - it comes back with the next start
    }
}
