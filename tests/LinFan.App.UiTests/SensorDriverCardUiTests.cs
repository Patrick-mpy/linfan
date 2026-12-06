// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LinFan.App.Controllers;
using LinFan.App.Controls;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.App.Views;
using LinFan.Core.Models;

namespace LinFan.App.UiTests;

/// <summary>
/// The sensor driver card in the real windows: Settings › Diagnostics and the assistant's welcome page show it while the
/// service reports the hint, the button runs the load, the result is shown - and the card goes with the hint.
/// </summary>
public sealed class SensorDriverCardUiTests : IDisposable
{
    private static readonly string[] Command = ["/opt/linfan/LinFan.Daemon", "load-driver"];

    private sealed class FakeLoader : ISensorDriverLoader
    {
        public bool IsAvailable { get; set; } = true;

        public List<IReadOnlyList<string>> Runs { get; } = new();

        public int? ExitCode { get; set; }

        public string Error { get; set; } = "";

        public Task<SensorDriverLoadResult> LoadAsync(IReadOnlyList<string> command)
        {
            Runs.Add(command);
            return Task.FromResult(new SensorDriverLoadResult(ExitCode, "", Error));
        }
    }

    // The UI settings files of this test: a hidden card or a load that gave up is written there, never to the user's.
    private readonly List<string> _settingsFiles = [];

    public void Dispose()
    {
        // The store creates the folder on its first save only: a test that saved nothing may leave no folder at all.
        foreach (string path in _settingsFiles.Where(File.Exists))
            File.Delete(path);
    }

    private UiSettingsStore NewStore()
    {
        string path = Path.Combine(Path.GetTempPath(), "linfan-uitests", $"ui-{Guid.NewGuid():N}.json");
        _settingsFiles.Add(path);
        return new UiSettingsStore(path);
    }

    private (MainController Ctrl, MainWindow Window, FakeLiveMonitor Monitor) ShowDiagnostics(FakeLoader loader,
        SensorDriverReading? hint = null)
    {
        (MainController ctrl, MainWindow window, FakeLiveMonitor monitor) = ShowMain(loader, hint);
        Assert.Single(window.Find<TabControl>()).SelectedIndex = 2;
        ctrl.Settings.OpenSection(SettingsSection.Diagnostics);
        UiTestHelpers.PumpUntil(() => Visible(window, "DiagnosticsSensorDriver"));
        return (ctrl, window, monitor);
    }

    private (MainController Ctrl, MainWindow Window, FakeLiveMonitor Monitor) ShowMain(FakeLoader loader,
        SensorDriverReading? hint = null)
    {
        var monitor = new FakeLiveMonitor(hint is null
            ? WithHint(UiTestHelpers.SampleSnapshot())
            : UiTestHelpers.SampleSnapshot() with { SensorDriver = hint });
        MainController ctrl = UiTestHelpers.NewController(monitor, sink: monitor, driverLoader: loader,
            settings: new SettingsController(NewStore()));
        var window = new MainWindow(ctrl);
        window.Show();
        UiTestHelpers.PumpUntil(() => UiTestHelpers.Applied(ctrl));
        return (ctrl, window, monitor);
    }

    private static T Named<T>(Window window, string name) where T : Control =>
        window.Find<T>().Single(c => c.Name == name);

    private static OnboardingController NewWizard(SensorDriverController? driver) => new(
        sendStartCalibration: _ => Task.CompletedTask,
        sendCancelCalibration: () => Task.CompletedTask,
        sendConfig: _ => Task.FromResult(true),
        onClose: () => { })
    {
        SensorDriver = driver,
    };

    private static MonitorSnapshot WithHint(MonitorSnapshot snapshot) =>
        snapshot with { SensorDriver = new SensorDriverReading(SensorDriverProblem.NotLoaded, null, Command.ToList()) };

    // Any, not Single: the settings content is built only once its tab is shown - until then the panel is not there.
    private static bool Visible(Window window, string name) =>
        window.Find<Panel>().Any(p => p.Name == name && p.IsEffectivelyVisible);

    [AvaloniaFact]
    public void Diagnostics_ShowsTheCard_RunsTheLoad_AndHidesItWithTheHint()
    {
        var loader = new FakeLoader { ExitCode = 0 };
        var (ctrl, window, monitor) = ShowDiagnostics(loader);

        // Something to do: the warning style; the terminal is the second way, collapsed.
        Border banner = Named<Border>(window, "SensorDriverBanner");
        Assert.Contains("warning", banner.Classes);
        Assert.True(Named<TextBlock>(window, "SensorDriverText").IsEffectivelyVisible);
        Assert.False(Named<StackPanel>(window, "SensorDriverCommandDirect").IsEffectivelyVisible);
        Expander terminal = Named<Expander>(window, "SensorDriverTerminal");
        Assert.True(terminal.IsEffectivelyVisible);
        Assert.False(terminal.IsExpanded);

        Button load = Named<Button>(window, "LoadDriverButton");
        Assert.True(load.IsEffectivelyVisible);
        load.Command!.Execute(null);
        UiTestHelpers.PumpUntil(() => ctrl.SensorDriver.ShowResult);

        Assert.Equal(Command, Assert.Single(loader.Runs));
        TextBlock result = Named<TextBlock>(window, "SensorDriverResult");
        Assert.True(result.IsEffectivelyVisible);
        Assert.Equal(Localizer.Instance["SensorDriver.ResultLoaded"], result.Text);
        Assert.DoesNotContain("warning", banner.Classes);
        Assert.True(Named<PathIcon>(window, "SensorDriverSuccessIcon").IsEffectivelyVisible);
        Assert.False(Named<Expander>(window, "SensorDriverDetails").IsEffectivelyVisible); // nothing to report

        monitor.Current = UiTestHelpers.SampleSnapshot(); // the rescan found the chip
        UiTestHelpers.PumpUntil(() => !Visible(window, "DiagnosticsSensorDriver"));
    }

    /// <summary>Windows without PawnIO: the warning style, the link to its site, nothing to load or to type.</summary>
    [AvaloniaFact]
    public void Diagnostics_PawnIoMissing_LinksItsSite_AndOffersNoLoad()
    {
        var (_, window, _) = ShowDiagnostics(new FakeLoader(),
            new SensorDriverReading(SensorDriverProblem.NotInstalled, "PawnIO", null));

        Assert.Contains("warning", Named<Border>(window, "SensorDriverBanner").Classes);
        Assert.Equal(Localizer.Instance["SensorDriver.NotInstalledText"], Named<TextBlock>(window, "SensorDriverText").Text);
        Assert.True(Named<Button>(window, "OpenDriverPageButton").IsEffectivelyVisible);
        Assert.True(Named<Button>(window, "DismissDriverButton").IsEffectivelyVisible);
        Assert.False(Named<Button>(window, "LoadDriverButton").IsEffectivelyVisible);
        Assert.False(Named<Expander>(window, "SensorDriverTerminal").IsEffectivelyVisible);
        Assert.False(Named<StackPanel>(window, "SensorDriverCommandDirect").IsEffectivelyVisible);
    }

    /// <summary>No chip: the result says it all - "Try again" instead of the main button, the raw output collapsed.</summary>
    [AvaloniaFact]
    public void Diagnostics_NoChip_OffersTryAgain_AndKeepsTheOutputBehindDetails()
    {
        var loader = new FakeLoader { ExitCode = SensorDriverController.ExitNoChip, Error = "IT8688E: frankcrawford/it87" };
        var (ctrl, window, _) = ShowDiagnostics(loader);

        Named<Button>(window, "LoadDriverButton").Command!.Execute(null);
        UiTestHelpers.PumpUntil(() => ctrl.SensorDriver.ShowResult);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(Localizer.Instance["SensorDriver.ResultNoChip"], Named<TextBlock>(window, "SensorDriverResult").Text);
        Assert.False(Named<TextBlock>(window, "SensorDriverText").IsEffectivelyVisible);
        Assert.False(Named<Button>(window, "LoadDriverButton").IsEffectivelyVisible);
        Assert.True(Named<Button>(window, "RetryDriverButton").IsEffectivelyVisible);
        Assert.False(Named<Expander>(window, "SensorDriverTerminal").IsEffectivelyVisible);
        Assert.DoesNotContain("warning", Named<Border>(window, "SensorDriverBanner").Classes);

        Expander details = Named<Expander>(window, "SensorDriverDetails");
        Assert.True(details.IsEffectivelyVisible);
        Assert.False(details.IsExpanded);
        details.IsExpanded = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Exit-Code 4\nIT8688E: frankcrawford/it87", Named<SelectableTextBlock>(window, "SensorDriverOutput").Text);
    }

    /// <summary>Without a password prompt the terminal command is the way - in the open.</summary>
    [AvaloniaFact]
    public void Diagnostics_WithoutPkexec_ShowsTheTerminalCommandDirectly()
    {
        var (_, window, _) = ShowDiagnostics(new FakeLoader { IsAvailable = false });

        Assert.False(Named<Button>(window, "LoadDriverButton").IsEffectivelyVisible);
        Assert.False(Named<Expander>(window, "SensorDriverTerminal").IsEffectivelyVisible);
        Assert.True(Named<StackPanel>(window, "SensorDriverCommandDirect").IsEffectivelyVisible);
        Assert.Equal("sudo /opt/linfan/LinFan.Daemon load-driver", Named<SelectableTextBlock>(window, "SensorDriverCommandText").Text);
    }

    /// <summary>Nothing to do on this board: the card can be hidden, and Settings › Diagnostics brings it back.</summary>
    [AvaloniaFact]
    public void Diagnostics_AHiddenCard_LeavesALine_ThatBringsItBack()
    {
        var (ctrl, window, _) = ShowDiagnostics(new FakeLoader(),
            new SensorDriverReading(SensorDriverProblem.LoadedWithoutChip, "nct6775", null));

        Button dismiss = Named<Button>(window, "DismissDriverButton");
        Assert.True(dismiss.IsEffectivelyVisible);
        Assert.False(Named<Grid>(window, "SensorDriverHiddenNote").IsEffectivelyVisible);
        dismiss.Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(Visible(window, "DiagnosticsSensorDriver"));
        Assert.False(Named<Border>(window, "SensorDriverBanner").IsEffectivelyVisible);
        Assert.True(Named<Grid>(window, "SensorDriverHiddenNote").IsEffectivelyVisible);
        Assert.NotNull(ctrl.Settings.Store.Load().DismissedSensorDriverHint);

        Named<Button>(window, "SensorDriverShowAgain").Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(Named<Border>(window, "SensorDriverBanner").IsEffectivelyVisible);
        Assert.False(Named<Grid>(window, "SensorDriverHiddenNote").IsEffectivelyVisible);
    }

    /// <summary>After the assistant the overview names the missing driver and leads to the card.</summary>
    [AvaloniaFact]
    public void TheOverviewHint_OpensTheCardInDiagnostics()
    {
        var (ctrl, window, _) = ShowMain(new FakeLoader());
        UiTestHelpers.PumpUntil(() => ctrl.Hints.Any(h => h.Key == "sensorDriver"));
        OverviewHint hint = ctrl.Hints.Single(h => h.Key == "sensorDriver");
        Assert.True(hint.Command!.CanExecute(null));

        hint.Command.Execute(null);
        UiTestHelpers.PumpUntil(() => Visible(window, "DiagnosticsSensorDriver"));

        Assert.Equal(SettingsSection.Diagnostics, ctrl.Settings.SelectedSection);
        Assert.True(Named<Button>(window, "LoadDriverButton").IsEffectivelyVisible);
    }

    /// <summary>
    /// Hiding the card - here while the load is still on offer - takes the overview hint with it at once, not with the
    /// next tick; the toast's "Undo" brings both back.
    /// </summary>
    [AvaloniaFact]
    public void HidingTheCard_RemovesTheOverviewHintAtOnce_AndUndoBringsItBack()
    {
        var (ctrl, window, _) = ShowDiagnostics(new FakeLoader());
        UiTestHelpers.PumpUntil(() => ctrl.Hints.Any(h => h.Key == "sensorDriver"));
        Assert.True(Named<Button>(window, "LoadDriverButton").IsEffectivelyVisible);

        Named<Button>(window, "DismissDriverButton").Command!.Execute(null);

        Assert.DoesNotContain(ctrl.Hints, h => h.Key == "sensorDriver"); // no pump: the same call rebuilt them
        Dispatcher.UIThread.RunJobs();
        Assert.True(Named<Toast>(window, "SensorDriverStatusToast").IsEffectivelyVisible);
        Button undo = Named<Button>(window, "SensorDriverUndoButton");
        Assert.True(undo.IsEffectivelyVisible);

        undo.Command!.Execute(null);

        Assert.Contains(ctrl.Hints, h => h.Key == "sensorDriver");
        Dispatcher.UIThread.RunJobs();
        Assert.True(Named<Border>(window, "SensorDriverBanner").IsEffectivelyVisible);
        Assert.False(Named<Toast>(window, "SensorDriverStatusToast").IsEffectivelyVisible);
    }

    /// <summary>A load that found no chip ends the overview hint at once - there is nothing to set up any more.</summary>
    [AvaloniaFact]
    public void ALoadThatGaveUp_RemovesTheOverviewHint()
    {
        var (ctrl, window, _) = ShowDiagnostics(new FakeLoader { ExitCode = SensorDriverController.ExitNoChip });
        UiTestHelpers.PumpUntil(() => ctrl.Hints.Any(h => h.Key == "sensorDriver"));

        Named<Button>(window, "LoadDriverButton").Command!.Execute(null);

        UiTestHelpers.PumpUntil(() => ctrl.SensorDriver.ShowResult);
        Assert.DoesNotContain(ctrl.Hints, h => h.Key == "sensorDriver");
        Assert.True(Named<Button>(window, "RetryDriverButton").IsEffectivelyVisible);
        Assert.True(Named<Button>(window, "DismissDriverButton").IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public void Diagnostics_WithoutAHint_ShowsNoCard()
    {
        var monitor = new FakeLiveMonitor(UiTestHelpers.SampleSnapshot());
        MainController ctrl = UiTestHelpers.NewController(monitor, sink: monitor, driverLoader: new FakeLoader());
        var window = new MainWindow(ctrl);
        window.Show();
        UiTestHelpers.PumpUntil(() => UiTestHelpers.Applied(ctrl));
        Assert.Single(window.Find<TabControl>()).SelectedIndex = 2;
        ctrl.Settings.OpenSection(SettingsSection.Diagnostics);
        UiTestHelpers.PumpUntil(() => window.Find<Border>().Any(b => b.Name == "ProgramLog" && b.IsEffectivelyVisible));

        Assert.Single(window.Find<Panel>(), p => p.Name == "DiagnosticsSensorDriver");
        Assert.False(Visible(window, "DiagnosticsSensorDriver"));
    }

    [AvaloniaFact]
    public void TheWelcomePage_ShowsTheCard_WhileTheServiceReportsTheHint()
    {
        var driver = new SensorDriverController(new FakeLoader());
        OnboardingController ctrl = NewWizard(driver);
        var window = new OnboardingWindow { DataContext = ctrl };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.Single(window.Find<Panel>(), p => p.Name == "WelcomeSensorDriver");
        Assert.False(Visible(window, "WelcomeSensorDriver"));

        driver.Apply(WithHint(UiTestHelpers.SampleSnapshot()));
        Dispatcher.UIThread.RunJobs();

        Assert.True(Visible(window, "WelcomeSensorDriver"));
        Assert.True(window.Find<Button>().Single(b => b.Name == "LoadDriverButton").IsEffectivelyVisible);

        ctrl.CurrentStep = OnboardingStep.Fans;
        Dispatcher.UIThread.RunJobs();
        Assert.False(Visible(window, "WelcomeSensorDriver"));
    }

    /// <summary>A card the user hid stays hidden in the assistant too (no store: hidden for this run only).</summary>
    [AvaloniaFact]
    public void TheWelcomePage_LeavesAHiddenCardOut()
    {
        var driver = new SensorDriverController(new FakeLoader());
        driver.Apply(UiTestHelpers.SampleSnapshot() with
        {
            SensorDriver = new SensorDriverReading(SensorDriverProblem.LoadedWithoutChip, null, null),
        });
        driver.DismissCommand.Execute(null);
        var window = new OnboardingWindow { DataContext = NewWizard(driver) };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.False(Visible(window, "WelcomeSensorDriver"));
    }

    [AvaloniaFact]
    public void TheWelcomePage_WithoutTheSharedController_ShowsNoCard()
    {
        OnboardingController ctrl = NewWizard(null);
        var window = new OnboardingWindow { DataContext = ctrl };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Single(window.Find<Panel>(), p => p.Name == "WelcomeSensorDriver");
        Assert.False(Visible(window, "WelcomeSensorDriver"));
    }

    /// <summary>After a load the card goes with the hint; the welcome page then says the fans were found, until it is left.</summary>
    [AvaloniaFact]
    public async Task TheWelcomePage_SaysTheFansWereFound_UntilTheUserLeavesIt()
    {
        var driver = new SensorDriverController(new FakeLoader { ExitCode = 0 });
        OnboardingController ctrl = NewWizard(driver);
        var window = new OnboardingWindow { DataContext = ctrl };
        window.Show();
        MonitorSnapshot withHint = WithHint(UiTestHelpers.SampleSnapshot());
        driver.Apply(withHint);
        ctrl.Apply(withHint, fresh: true);
        await driver.LoadCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(Named<StackPanel>(window, "WelcomeDriverFound").IsEffectivelyVisible); // the card still says it

        MonitorSnapshot found = UiTestHelpers.SampleSnapshot();
        driver.Apply(found); // as MainController does: the card first, then the assistant
        ctrl.Apply(found, fresh: true);
        Dispatcher.UIThread.RunJobs();

        Assert.False(Visible(window, "WelcomeSensorDriver"));
        Assert.True(Named<StackPanel>(window, "WelcomeDriverFound").IsEffectivelyVisible);

        ctrl.CurrentStep = OnboardingStep.Fans;
        ctrl.CurrentStep = OnboardingStep.Welcome;
        ctrl.Apply(found, fresh: true);
        Dispatcher.UIThread.RunJobs();
        Assert.False(Named<StackPanel>(window, "WelcomeDriverFound").IsEffectivelyVisible);
    }

    /// <summary>A chip found before this run is no news on its welcome page.</summary>
    [AvaloniaFact]
    public async Task AChipFoundBeforeTheRun_IsNotReportedOnItsWelcomePage()
    {
        var driver = new SensorDriverController(new FakeLoader { ExitCode = 0 });
        MonitorSnapshot withHint = WithHint(UiTestHelpers.SampleSnapshot());
        driver.Apply(withHint);
        await driver.LoadCommand.ExecuteAsync(null);
        driver.Apply(UiTestHelpers.SampleSnapshot());
        Assert.Equal(1, driver.ChipsFound);

        OnboardingController ctrl = NewWizard(driver);
        ctrl.Apply(UiTestHelpers.SampleSnapshot(), fresh: true);

        Assert.False(ctrl.DriverFound);
    }
}
