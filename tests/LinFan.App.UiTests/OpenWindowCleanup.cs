// SPDX-License-Identifier: GPL-3.0-or-later

using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using LinFan.App.Views;
using Xunit.v3;

[assembly: LinFan.App.UiTests.CloseOpenWindows]

namespace LinFan.App.UiTests;

/// <summary>
/// Closes every window a test left open. A shown window stays reachable in the headless test session until it is
/// closed - even after its test has ended, with its controller, view tree and theme resources. Hundreds of them took
/// the test host to several GB and past the memory of the CI runner, which then killed the job (exit code 137).
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class CloseOpenWindowsAttribute : BeforeAfterTestAttribute
{
    private static readonly HashSet<Window> Open = [];
    private static bool _tracking;

    // An Avalonia test runs these on the UI thread, which runs one such test at a time. A plain [Fact] or [Theory] runs
    // them on a thread of its own while an Avalonia test may be running there: its windows are not this test's to close.
    // Told apart by the attribute: Dispatcher.UIThread.CheckAccess() would bind the UI thread to the caller whenever a
    // test session has just reset it.
    public override void Before(MethodInfo methodUnderTest, IXunitTest test)
    {
        if (IsAvaloniaTest(methodUnderTest))
            StartTracking();
    }

    public override void After(MethodInfo methodUnderTest, IXunitTest test)
    {
        if (IsAvaloniaTest(methodUnderTest))
            CloseAll();
    }

    private static bool IsAvaloniaTest(MethodInfo method) =>
        method.IsDefined(typeof(AvaloniaFactAttribute)) || method.IsDefined(typeof(AvaloniaTheoryAttribute));

    private static void StartTracking()
    {
        if (_tracking)
            return;
        _tracking = true;
        Window.WindowOpenedEvent.AddClassHandler<Window>((w, _) => Open.Add(w), RoutingStrategies.Direct, handledEventsToo: true);
        Window.WindowClosedEvent.AddClassHandler<Window>((w, _) => Open.Remove(w), RoutingStrategies.Direct, handledEventsToo: true);
    }

    private static void CloseAll()
    {
        foreach (Window window in Open.ToArray())
        {
            if (window is MainWindow main)
                main.PrepareForShutdown(); // neither the tray nor the unsaved-changes dialog may keep it open
            window.Close();
        }
        Open.Clear();
        TestConfigHome.Reset(); // after the close: closing is what writes the geometry
    }
}
