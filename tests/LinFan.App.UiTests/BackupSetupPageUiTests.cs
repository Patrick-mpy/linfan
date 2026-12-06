// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LinFan.App.Controllers;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.App.Views;

namespace LinFan.App.UiTests;

/// <summary>
/// Settings › Backup &amp; setup in the real window: one row card per task (backup, setup assistant, factory reset), the
/// reset card framed in red with its red button, and every action locked while the service is unreachable.
/// </summary>
public class BackupSetupPageUiTests
{
    private const int TabSettings = 2;

    private static readonly string[] Actions = { "Exportieren …", "Importieren …", "Assistent starten", "Erst Backup …", "Zurücksetzen …" };

    private static (MainController Ctrl, MainWindow Window) Show(FakeLiveMonitor monitor)
    {
        var ctrl = UiTestHelpers.NewController(monitor);
        var window = new MainWindow(ctrl);
        window.Show();
        UiTestHelpers.PumpUntil(() => ctrl.Connected);
        Assert.Single(window.Find<TabControl>()).SelectedIndex = TabSettings;
        ctrl.Settings.SelectedSectionItem = ctrl.Settings.Sections.Single(s => s.Section == SettingsSection.Backup);
        Dispatcher.UIThread.RunJobs();
        return (ctrl, window);
    }

    private static List<Border> VisibleBlocks(MainWindow window) =>
        window.Find<Border>().Where(b => b.Classes.Contains("block") && b.IsEffectivelyVisible).ToList();

    private static Button Action(MainWindow window, string label) =>
        window.Find<Button>().Single(b => b.IsEffectivelyVisible && UiTestHelpers.ButtonLabel(b) == label);

    [AvaloniaFact]
    public void Page_HasOneRowPerTask_AndTheResetRowIsFramedInRed()
    {
        var (_, window) = Show(new FakeLiveMonitor(UiTestHelpers.SampleSnapshot()));

        List<Border> blocks = VisibleBlocks(window);
        Assert.Equal(3, blocks.Count);
        Border reset = Assert.Single(blocks, b => b.Classes.Contains("danger"));
        Assert.Same(reset, blocks[^1]);

        foreach (string label in Actions)
            Assert.True(Action(window, label).IsEffectivelyEnabled, label);
        Assert.Contains("danger", Action(window, "Zurücksetzen …").Classes);
        Assert.DoesNotContain(window.Find<TextBlock>(),
            t => t.IsEffectivelyVisible && t.Text == "Geht wieder, sobald der Hintergrunddienst erreichbar ist.");
    }

    [AvaloniaFact]
    public void Offline_LocksEveryAction_AndSaysWhy()
    {
        var monitor = new FakeLiveMonitor(UiTestHelpers.SampleSnapshot());
        var (ctrl, window) = Show(monitor);

        monitor.Current = MonitorSnapshot.Unavailable("weg", ConnectionProblem.Unreachable);
        UiTestHelpers.PumpUntil(() => !ctrl.Connected);
        Dispatcher.UIThread.RunJobs();

        foreach (string label in Actions)
            Assert.False(Action(window, label).IsEffectivelyEnabled, label);
        Assert.Contains(window.Find<TextBlock>(),
            t => t.IsEffectivelyVisible && t.Text == "Geht wieder, sobald der Hintergrunddienst erreichbar ist.");
    }

    /// <summary>
    /// The assistant works on the service's config and would drive a pump only the editor has marked so far: while such a
    /// marking waits to be saved, „Assistent starten" is locked, says why on the disabled button, and nothing opens.
    /// Taking the marking back frees it again.
    /// </summary>
    [AvaloniaFact]
    public void TheAssistant_CannotBeStarted_WhileAPumpMarkingIsUnsaved()
    {
        var (ctrl, window) = Show(new FakeLiveMonitor(UiTestHelpers.SampleSnapshot()));
        UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady && ctrl.Editor.Fans.Count == 1);
        Button start = window.Find<Button>().Single(b => b.Name == "StartOnboardingButton");
        Assert.True(start.IsEffectivelyEnabled);
        Assert.Equal(Localizer.Instance["Settings.StartOnboardingTooltip"], ToolTip.GetTip(start));

        FanAssignRow fan = ctrl.Editor.Fans.Single();
        fan.IsPump = true; // what the „Connected" choice in Settings › Fans › Advanced does
        Dispatcher.UIThread.RunJobs();
        Assert.True(fan.PumpMarkingUnsaved);

        Assert.False(start.IsEffectivelyEnabled);
        Assert.Equal(Localizer.Instance["FanSections.BlockedPumpUnsaved"], ToolTip.GetTip(start));
        Assert.True(ToolTip.GetShowOnDisabled(start));
        ctrl.StartOnboardingCommand.Execute(null); // a way past the button (keyboard, a stale binding) opens nothing either
        Assert.Null(ctrl.Onboarding);

        fan.IsPump = false;
        Dispatcher.UIThread.RunJobs();

        Assert.True(start.IsEffectivelyEnabled);
        Assert.Equal(Localizer.Instance["Settings.StartOnboardingTooltip"], ToolTip.GetTip(start));
    }
}
