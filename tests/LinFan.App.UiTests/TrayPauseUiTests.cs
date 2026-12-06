// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Headless.XUnit;
using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.App.Views;
using LinFan.Core.Models;

namespace LinFan.App.UiTests;

/// <summary>
/// The poll loop while the window sits in the tray: it reads and applies nothing, manual control ends and the service is
/// asked to pause its snapshots. A window coming back shows the current state at once instead of an interval later - never
/// the snapshot from before the pause.
/// </summary>
public sealed class TrayPauseUiTests : IDisposable
{
    private readonly List<MainController> _controllers = new();

    public void Dispose()
    {
        foreach (MainController ctrl in _controllers)
            ctrl.Dispose();
    }

    private MainController Start(FakeLiveMonitor monitor, TimeSpan pollInterval)
    {
        MainController ctrl = UiTestHelpers.NewController(monitor, pollInterval: pollInterval);
        _controllers.Add(ctrl);
        return ctrl;
    }

    /// <summary>A controller whose monitor can pause (found on the monitor, like <c>IpcLiveMonitor</c>).</summary>
    private MainController Start(PausableMonitor monitor, TimeSpan pollInterval)
    {
        MainController ctrl = UiTestHelpers.NewController(monitor, monitor.Inner, pollInterval: pollInterval);
        _controllers.Add(ctrl);
        return ctrl;
    }

    private static string Temperature(MainController ctrl) => ctrl.Temperatures.Single().Display;

    /// <summary>
    /// Reads through to a <see cref="FakeLiveMonitor"/> and records each pause and resume with the fan hand-backs sent
    /// by then. A resume completes when the test says (<see cref="PendingResumes"/>), unless <c>completeResumes</c>.
    /// </summary>
    private sealed class PausableMonitor(FakeLiveMonitor inner, bool completeResumes = false) : ILiveMonitor, IPausableMonitor
    {
        public FakeLiveMonitor Inner => inner;

        public List<(bool Paused, int AutoCallsBefore)> Calls { get; } = new();

        public List<TaskCompletionSource> PendingResumes { get; } = new();

        public MonitorSnapshot Read() => inner.Read();

        public Task SetPausedAsync(bool paused)
        {
            Calls.Add((paused, inner.AutoCalls.Count));
            if (paused || completeResumes)
                return Task.CompletedTask;
            var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            PendingResumes.Add(resumed);
            return resumed.Task;
        }
    }

    [AvaloniaFact]
    public void HidingTheWindow_PausesTheSnapshots_AndShowingItResumes()
    {
        var fake = new FakeLiveMonitor(UiTestHelpers.SampleSnapshot());
        var monitor = new PausableMonitor(fake, completeResumes: true);
        MainController ctrl = Start(monitor, TimeSpan.FromMilliseconds(10));
        var window = new MainWindow(ctrl);
        window.Show();
        UiTestHelpers.PumpUntil(() => fake.ReadCount >= 2);

        window.Hide();
        Assert.True(monitor.Calls[^1].Paused);
        int hidden = fake.ReadCount;
        window.Show();
        UiTestHelpers.PumpUntil(() => fake.ReadCount > hidden);

        Assert.Equal([false, true, false], monitor.Calls.Select(c => c.Paused)); // the first show: nothing to resume
        Assert.True(fake.ReadCount > hidden);
        window.Close();
    }

    [AvaloniaFact]
    public void WithAnHourLongPoll_TheResumedSnapshotShowsAtOnce()
    {
        var fake = new FakeLiveMonitor(UiTestHelpers.LiveSnapshot(45, 1200));
        var monitor = new PausableMonitor(fake);
        MainController ctrl = Start(monitor, TimeSpan.FromHours(1));
        UiTestHelpers.PumpUntil(() => ctrl.Temperatures.Count > 0); // the first read comes before the hour-long wait
        ctrl.SetWindowHidden(true);

        ctrl.SetWindowHidden(false);
        fake.Current = UiTestHelpers.LiveSnapshot(77, 1500); // the service's last tick, sent on the resume
        Assert.True(monitor.PendingResumes.Single().TrySetResult());
        UiTestHelpers.PumpUntil(() => Temperature(ctrl) == "77.0 °C", 2000);

        Assert.Equal("77.0 °C", Temperature(ctrl));
    }

    [AvaloniaFact]
    public void ThePrePauseSnapshot_IsNotShownAsCurrent()
    {
        var fake = new FakeLiveMonitor(UiTestHelpers.LiveSnapshot(45, 1200));
        var monitor = new PausableMonitor(fake);
        MainController ctrl = Start(monitor, TimeSpan.FromMilliseconds(10));
        UiTestHelpers.PumpUntil(() => ctrl.Temperatures.Count > 0);
        ctrl.SetWindowHidden(true);
        fake.Current = UiTestHelpers.LiveSnapshot(60, 1300); // still held when the window comes back: from before the pause

        ctrl.SetWindowHidden(false);
        UiTestHelpers.PumpUntil(() => false, 300);
        Assert.Equal("45.0 °C", Temperature(ctrl));

        fake.Current = UiTestHelpers.LiveSnapshot(70, 1400);
        Assert.True(monitor.PendingResumes.Single().TrySetResult());
        UiTestHelpers.PumpUntil(() => Temperature(ctrl) == "70.0 °C");
        Assert.Equal("70.0 °C", Temperature(ctrl));
    }

    [AvaloniaFact]
    public void AResumeOfAnEarlierShow_DoesNotEndTheWaitOfTheLatest()
    {
        var fake = new FakeLiveMonitor(UiTestHelpers.LiveSnapshot(45, 1200));
        var monitor = new PausableMonitor(fake);
        MainController ctrl = Start(monitor, TimeSpan.FromMilliseconds(10));
        UiTestHelpers.PumpUntil(() => ctrl.Temperatures.Count > 0);
        ctrl.SetWindowHidden(true);
        ctrl.SetWindowHidden(false);
        ctrl.SetWindowHidden(true);
        ctrl.SetWindowHidden(false);
        fake.Current = UiTestHelpers.LiveSnapshot(60, 1300);

        Assert.True(monitor.PendingResumes[0].TrySetResult());
        UiTestHelpers.PumpUntil(() => false, 300);
        Assert.Equal("45.0 °C", Temperature(ctrl));

        Assert.True(monitor.PendingResumes[1].TrySetResult());
        UiTestHelpers.PumpUntil(() => Temperature(ctrl) == "60.0 °C");
        Assert.Equal("60.0 °C", Temperature(ctrl));
    }

    [AvaloniaFact]
    public void Hiding_HandsTheOverviewsManualFansBack_BeforeThePause()
    {
        var hiddenFan = new FanConfig { FanId = "hwmon0/pwm2", Hidden = true }; // not in the table, still manual
        MonitorSnapshot snapshot = UiTestHelpers.SnapshotWithFans(
            new FanReading("hwmon0/pwm1", "CPU Fan", 1200, 200, CanControl: true, ManualOverride: true),
            new FanReading("hwmon0/pwm2", "Rear", 900, 150, CanControl: true, ManualOverride: true),
            new FanReading("hwmon0/pwm3", "Front", 800, 100, CanControl: true));
        snapshot = snapshot with { Config = snapshot.Config with { Fans = [hiddenFan] } };
        var fake = new FakeLiveMonitor(snapshot);
        var monitor = new PausableMonitor(fake);
        // One read only: the fake daemon never confirms the hand-back.
        MainController ctrl = Start(monitor, TimeSpan.FromHours(1));
        UiTestHelpers.PumpUntil(() => ctrl.Fans.Count == 2 && ctrl.Fans.Any(f => f.IsManual));

        ctrl.SetWindowHidden(true);

        Assert.Equal(["hwmon0/pwm1", "hwmon0/pwm2"], fake.AutoCalls.Order());
        Assert.Equal((true, 2), monitor.Calls.Single());
    }

    [AvaloniaFact]
    public void AHiddenWindow_StopsThePolling_AndShowingItResumes()
    {
        var monitor = new FakeLiveMonitor(UiTestHelpers.SampleSnapshot());
        MainController ctrl = Start(monitor, TimeSpan.FromMilliseconds(10));
        var window = new MainWindow(ctrl);
        window.Show();
        UiTestHelpers.PumpUntil(() => monitor.ReadCount >= 3);

        window.Hide();
        UiTestHelpers.PumpUntil(() => false, 100); // a read already under way may still finish
        int hidden = monitor.ReadCount;
        UiTestHelpers.PumpUntil(() => false, 300);

        Assert.Equal(hidden, monitor.ReadCount);

        window.Show();
        UiTestHelpers.PumpUntil(() => monitor.ReadCount > hidden);

        Assert.True(monitor.ReadCount > hidden);
        window.Close();
    }

    [AvaloniaFact]
    public void ShowingTheWindow_AppliesAtOnce_NotAnIntervalLater()
    {
        var monitor = new FakeLiveMonitor(UiTestHelpers.SampleSnapshot());
        MainController ctrl = Start(monitor, TimeSpan.FromHours(1));
        UiTestHelpers.PumpUntil(() => monitor.ReadCount >= 1); // the first read comes before the hour-long wait
        int before = monitor.ReadCount;

        ctrl.SetWindowHidden(false);
        UiTestHelpers.PumpUntil(() => monitor.ReadCount > before, 2000);

        Assert.Equal(before + 1, monitor.ReadCount);
    }

    [AvaloniaFact]
    public void Dispose_WhileHidden_EndsTheLoop()
    {
        var monitor = new FakeLiveMonitor(UiTestHelpers.SampleSnapshot());
        MainController ctrl = Start(monitor, TimeSpan.FromMilliseconds(10));
        UiTestHelpers.PumpUntil(() => monitor.ReadCount >= 1);
        ctrl.SetWindowHidden(true);
        UiTestHelpers.PumpUntil(() => false, 50);

        ctrl.Dispose();
        int disposed = monitor.ReadCount;
        ctrl.SetWindowHidden(false); // a window shown during shutdown must not wake a cancelled loop
        UiTestHelpers.PumpUntil(() => false, 200);

        Assert.Equal(disposed, monitor.ReadCount);
    }

    [AvaloniaFact]
    public void HidingAfterDispose_SendsNothing()
    {
        // At logoff the app disposes the controller before the window closes - and the close hides it.
        var fake = new FakeLiveMonitor(UiTestHelpers.SampleSnapshot());
        var monitor = new PausableMonitor(fake);
        // One read only: further ticks would let the test follow the fake daemon, which never confirms an override.
        MainController ctrl = Start(monitor, TimeSpan.FromHours(1));
        UiTestHelpers.PumpUntil(() => ctrl.Editor.Fans.Count > 0);
        FanAssignRow fan = ctrl.Editor.Fans.Single(f => f.FanId == "hwmon0/pwm1");
        ctrl.OpenSettingsCommand.Execute(null);
        ctrl.Settings.OpenSection(SettingsSection.Fans);
        fan.Manual.IsActive = true;
        ctrl.Dispose();
        Assert.Single(fake.AutoCalls); // the fan test ended

        ctrl.SetWindowHidden(true);
        UiTestHelpers.PumpUntil(() => false, 50);

        Assert.Single(fake.AutoCalls);
        Assert.Empty(monitor.Calls); // no pause either
    }
}
