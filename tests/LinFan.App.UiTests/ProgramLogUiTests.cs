// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.App.Views;

namespace LinFan.App.UiTests;

/// <summary>Settings › Diagnostics, the live log in the real window: rows, filter and the debug switch are bound.</summary>
public class ProgramLogUiTests
{
    private static (MainController Ctrl, MainWindow Window, FakeLiveMonitor Monitor, LogBook Book) Show(
        Func<MonitorSnapshot, MonitorSnapshot>? adjust = null)
    {
        var book = new LogBook();
        book.AddService([
            new LogEntry(DateTimeOffset.Now.AddMinutes(-2), LogSeverity.Info, true, "ControlLoopService", "Profil aktiviert"),
            new LogEntry(DateTimeOffset.Now.AddMinutes(-1), LogSeverity.Warning, true, "ControlLoopService", "Sensor nicht lesbar"),
        ]);
        MonitorSnapshot snapshot = UiTestHelpers.SampleSnapshot() with { ServiceLogStreams = true };
        var monitor = new FakeLiveMonitor(adjust?.Invoke(snapshot) ?? snapshot);
        var ctrl = UiTestHelpers.NewController(monitor, sink: monitor, logBook: book);
        var window = new MainWindow(ctrl);
        window.Show();
        UiTestHelpers.PumpUntil(() => UiTestHelpers.Applied(ctrl));
        Assert.Single(window.Find<TabControl>()).SelectedIndex = 2;
        ctrl.Settings.OpenSection(SettingsSection.Diagnostics);
        UiTestHelpers.PumpUntil(() => window.Find<ItemsControl>().Any(i => i.Name == "ProgramLogList" && i.IsEffectivelyVisible));
        return (ctrl, window, monitor, book);
    }

    private static List<string?> Messages(MainWindow window) =>
        window.Find<SelectableTextBlock>().Where(t => t.Classes.Contains("logMsg") && t.IsEffectivelyVisible).Select(t => t.Text).ToList();

    [AvaloniaFact]
    public void TheLogAndThePaths_LiveOnDiagnostics_NotOnProgram()
    {
        var (ctrl, window, _, _) = Show();
        bool Visible(string name) => window.Find<Border>().Single(b => b.Name == name).IsEffectivelyVisible;
        Assert.True(Visible("ProgramLog"));
        Assert.True(Visible("ProgramPaths"));

        ctrl.Settings.OpenSection(SettingsSection.Program);
        UiTestHelpers.PumpUntil(() => Visible("ProgramFailSafe"));

        Assert.False(Visible("ProgramLog"));
        Assert.False(Visible("ProgramPaths"));
    }

    [AvaloniaFact]
    public void TheRows_ShowTheRecords_AndTheFilterNarrowsThem()
    {
        var (_, window, _, _) = Show();
        Assert.Equal(["Profil aktiviert", "Sensor nicht lesbar"], Messages(window));

        ListBox filter = window.Find<ListBox>().Single(l => l.Name == "LogFilterSwitch");
        filter.SelectedIndex = 1;
        UiTestHelpers.PumpUntil(() => Messages(window).Count == 1);

        Assert.Equal(["Sensor nicht lesbar"], Messages(window));
    }

    [AvaloniaFact]
    public void TheDebugSwitch_SendsToTheService()
    {
        var (_, window, monitor, _) = Show();
        ToggleSwitch toggle = window.Find<ToggleSwitch>().Single(t => t.Name == "VerboseLogSwitch");
        Assert.True(toggle.IsEnabled);

        toggle.IsChecked = true;

        Assert.Equal([true], monitor.VerboseLogCalls);
    }

    /// <summary>The plausibility trace: shown in a development build only (the tests run one), and sent when switched.</summary>
    [AvaloniaFact]
    public void TheTraceSwitch_ShowsInADevelopmentBuild_AndSendsToTheService()
    {
        var (ctrl, window, monitor, _) = Show(s => s with { PlausibilityTrace = false });
        ToggleSwitch toggle = window.Find<ToggleSwitch>().Single(t => t.Name == "PlausibilityTraceSwitch");
        Assert.True(ctrl.Version.IsDevBuild);
        Assert.True(toggle.IsEffectivelyVisible);
        Assert.True(toggle.IsEnabled);

        toggle.IsChecked = true;

        Assert.Equal([true], monitor.PlausibilityTraceCalls);
        Assert.Empty(monitor.VerboseLogCalls);
    }
}
