// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.App.Views;

namespace LinFan.App.UiTests;

/// <summary>
/// A closed main window is released while its controller lives on - the controller lives as long as the app, and a
/// window it kept would keep every control and style instance it ever built.
/// </summary>
public sealed class MainWindowReleaseTests : IDisposable
{
    private readonly List<MainController> _controllers = new();
    private readonly string _uiSettings = Path.Combine(Path.GetTempPath(), $"linfan-uitest-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        foreach (MainController ctrl in _controllers)
            ctrl.Dispose();
        File.Delete(_uiSettings);
    }

    [AvaloniaFact]
    public void AClosedWindow_IsReleased_WhileItsControllerLives()
    {
        MainController ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(UiTestHelpers.SampleSnapshot()),
            pollInterval: TimeSpan.FromMilliseconds(10), settings: new SettingsController(new UiSettingsStore(_uiSettings)));
        _controllers.Add(ctrl);

        WeakReference window = ShowEveryViewAndClose(ctrl);

        Assert.True(Released(window), "the closed main window is still reachable");
        GC.KeepAlive(ctrl);
    }

    // The control case: if this one stays alive, the headless platform holds the window, not the app.
    [AvaloniaFact]
    public void AClosedWindow_WithoutController_IsReleased()
    {
        WeakReference window = ShowAndClose();

        Assert.True(Released(window), "the closed main window is still reachable");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference ShowEveryViewAndClose(MainController ctrl)
    {
        var window = new MainWindow(ctrl, new UiSettingsStore(_uiSettings));
        window.Show();
        UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady);
        Assert.True(ctrl.Editor.IsReady); // else the curves area shows only its loading hint

        // Every area once, so their controls subscribe what they subscribe.
        ctrl.SelectedTabIndex = 1;
        UiTestHelpers.PumpUntil(() => false, 50);
        ctrl.OpenSettingsCommand.Execute(null);
        foreach (SettingsSection section in Enum.GetValues<SettingsSection>())
        {
            ctrl.Settings.OpenSection(section);
            UiTestHelpers.PumpUntil(() => false, 50);
        }
        ctrl.SelectedTabIndex = 0;
        UiTestHelpers.PumpUntil(() => false, 50);

        return Close(window);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference ShowAndClose()
    {
        var window = new MainWindow(null, new UiSettingsStore(_uiSettings));
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return Close(window);
    }

    // Really closed - not held open by the unsaved-changes prompt, which would read as a leak below.
    private static WeakReference Close(MainWindow window)
    {
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.True(closed);
        return new WeakReference(window);
    }

    /// <summary>
    /// Collects until <paramref name="window"/> is gone, at most two seconds. Each round renders once: in the full suite
    /// a closed window sometimes stayed reachable until the next frame, and one render tick released it every time
    /// (2026-11-25). The headless platform draws a frame only when a test asks for one.
    /// </summary>
    private static bool Released(WeakReference window)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (!window.IsAlive)
                return true;
            Thread.Sleep(20);
        }
        while (sw.ElapsedMilliseconds < 2000);
        return false;
    }
}
