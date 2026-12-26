// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LinFan.App.Controllers;
using LinFan.App.Controls;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.App.Views;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.UiTests;

/// <summary>
/// The overview tab through the real poll loop and window: offline freeze, tile order, hints, the control loops and
/// where the tiles lead.
/// </summary>
public class OverviewUiTests
{
    /// <summary>The sample with a calibrated fan, and the daemon reporting that its curve drives the fan.</summary>
    private static MonitorSnapshot Driven()
    {
        MonitorSnapshot sample = UiTestHelpers.SampleSnapshot();
        return sample with
        {
            Config = sample.Config with
            {
                Fans = new[]
                {
                    new FanConfig
                    {
                        FanId = "hwmon0/pwm1", Name = "CPU Fan", AssignedCurveId = "c1",
                        Calibration = new FanCalibration { StartPwm = 60, MinRpm = 400, MaxRpm = 1800, Revision = CalibrationService.CurrentRevision },
                    },
                },
            },
            Fans = new[]
            {
                new FanReading("hwmon0/pwm1", "CPU Fan", 1200, 120, CanControl: true,
                    ControlState: FanControlState.Curve, ControlCurveId: "c1"),
            },
        };
    }

    private static (MainController Ctrl, FakeLiveMonitor Monitor, MainWindow Window) Show(MonitorSnapshot snapshot)
    {
        var monitor = new FakeLiveMonitor(snapshot);
        var ctrl = UiTestHelpers.NewController(monitor, pollInterval: TimeSpan.FromMilliseconds(10));
        var window = new MainWindow(ctrl);
        window.Show();
        return (ctrl, monitor, window);
    }

    private static T Named<T>(MainWindow window, string name) where T : Control =>
        window.Find<T>().Single(c => c.Name == name);

    [AvaloniaFact]
    public void Tiles_SummariseTheRunningState()
    {
        var (ctrl, _, window) = Show(Driven());
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Loops.Count == 1 && ctrl.Fans.Count == 1 && ctrl.Tiles.FanDetail.Contains("Kurven"));

            Assert.Equal("OK", ctrl.OverviewStatus.Headline);
            Assert.Equal("Dienst aktiv · Kurven steuern", ctrl.OverviewStatus.Detail);
            Assert.False(ctrl.ToggleHintsCommand.CanExecute(null)); // nothing to open
            // The strip stays: without hints it says so.
            Assert.True(Named<Border>(window, "HintStrip").IsEffectivelyVisible);
            Assert.True(Named<TextBlock>(window, "NoHintsText").IsEffectivelyVisible);
            Assert.Equal("Keine Hinweise - Temperaturen und Lüfter im Rahmen", Named<TextBlock>(window, "NoHintsText").Text);
            Assert.False(Named<ContentControl>(window, "FirstHintRow").IsEffectivelyVisible);
            Assert.Equal("45.0 °C", ctrl.Tiles.HottestValue);
            Assert.Equal("CPU · Ungruppiert", ctrl.Tiles.HottestName);
            Assert.Equal("Ø 47 % · 1200 RPM", ctrl.Tiles.FanHeadline);
            Assert.Equal("1 steuerbar · 1 über Kurven", ctrl.Tiles.FanDetail);
            Assert.Equal("Standard", ctrl.Tiles.ProfileName);
            Assert.Equal("45.0 °C", ctrl.Tiles.AverageValue);
            Assert.Equal("Sensor → Kurve → Lüfter · Profil „Standard“", ctrl.Tiles.LoopsSubtitle);

            FanRow fan = ctrl.Fans.Single();
            Assert.Equal("Quiet", fan.ControlLabel);
            Assert.True(fan.ControlOpensCurve);
        }
        finally { ctrl.Dispose(); }
    }

    /// <summary>
    /// The fan table's control column keeps its longest label whole ("Full speed (after standstill)" of a pump that stood):
    /// it takes a second line instead of an ellipsis, in both languages, beside the temperatures (1150) and below them (1000).
    /// </summary>
    [AvaloniaTheory]
    [InlineData(LanguageChoice.English, 1150)]
    [InlineData(LanguageChoice.German, 1150)]
    [InlineData(LanguageChoice.English, 1000)]
    [InlineData(LanguageChoice.German, 1000)]
    public void TheControlColumn_WrapsALongLabel_InsteadOfCuttingIt(LanguageChoice language, double width)
    {
        Localizer.Instance.SetLanguage(language);
        MonitorSnapshot driven = Driven();
        var (ctrl, _, window) = Show(driven with
        {
            Config = driven.Config with { Fans = new[] { driven.Config.Fans[0] with { IsPump = true } } },
            Fans = new[] { new FanReading("hwmon0/pwm1", "AIO pump", 2400, 255, CanControl: true, ControlState: FanControlState.FailSafe) },
            LatchedPumps = new[] { "hwmon0/pwm1" },
        });
        try
        {
            window.Width = width;
            UiTestHelpers.PumpUntil(() => ctrl.Fans.Count == 1 && ctrl.Fans[0].ControlLabel == Localizer.Instance["Overview.ControlPumpLatched"]);
            Dispatcher.UIThread.RunJobs();

            TextBlock label = window.Find<TextBlock>().Single(t => t.Classes.Contains("controlText"));
            Assert.True(label.IsEffectivelyVisible);
            Assert.True(FullyShown(label), $"Cut: {label.Text}");
        }
        finally
        {
            ctrl.Dispose();
            Localizer.Instance.SetLanguage(LanguageChoice.German); // the pinned test culture
        }
    }

    /// <summary>
    /// The status tile's second line in a narrow window: whole, wrapped - and with the room for two lines kept while it is
    /// short, so a live change of the text does not move the overview below the tile.
    /// </summary>
    [AvaloniaFact]
    public void TheTilesSecondLine_WrapsAndKeepsTheRoomForTwoLines()
    {
        var (ctrl, monitor, window) = Show(Driven());
        try
        {
            window.Width = 760;
            UiTestHelpers.PumpUntil(() => ctrl.Fans.Count == 1 && ctrl.Tiles.FanDetail.Contains("Kurven"));
            Dispatcher.UIThread.RunJobs();
            Button tile = Named<Button>(window, "StatusTile");
            TextBlock detail = Named<TextBlock>(window, "StatusDetail");
            Assert.True(FullyShown(detail), $"Cut: {detail.Text}");
            int lines = detail.TextLayout.TextLines.Count;
            double height = tile.Bounds.Height;

            // Offline: another detail text, on another number of lines here - the tile keeps its height.
            monitor.Current = MonitorSnapshot.Unavailable("weg", ConnectionProblem.Unreachable);
            UiTestHelpers.PumpUntil(() => !ctrl.Connected);
            Dispatcher.UIThread.RunJobs();

            Assert.True(FullyShown(detail), $"Cut: {detail.Text}");
            Assert.NotEqual(lines, detail.TextLayout.TextLines.Count);
            Assert.True(detail.Bounds.Height >= 2 * detail.LineHeight); // the room for two lines, also when one would do
            Assert.Equal(height, tile.Bounds.Height);
        }
        finally { ctrl.Dispose(); }
    }

    // Every character of the text laid out, none collapsed into an ellipsis or dropped.
    private static bool FullyShown(TextBlock text) =>
        text.TextLayout.TextLines.All(l => !l.HasCollapsed)
        && text.TextLayout.TextLines.Sum(l => l.Length) >= (text.Text ?? "").Length;

    /// <summary>Without a single readable sensor "temperatures within range" would claim what nothing measures.</summary>
    [AvaloniaFact]
    public void NoReadableSensor_TheStripSaysLinFanFindsNone()
    {
        var (ctrl, _, window) = Show(Driven() with { Sensors = Array.Empty<SensorReading>() });
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Fans.Count == 1);
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(ctrl.Hints);
            Assert.False(ctrl.NoHintsAllGood);
            Assert.StartsWith("LinFan findet keine Temperatursensoren", Named<TextBlock>(window, "NoHintsText").Text);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void Offline_FreezesTheLastState_AndLocksTheControls()
    {
        var (ctrl, monitor, window) = Show(Driven());
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Loops.Count == 1 && ctrl.Fans.Count == 1);
            LoopRow loop = ctrl.Loops.Single();
            FanRow fan = ctrl.Fans.Single();
            UiTestHelpers.PumpUntil(() => loop.History.Count > 0);
            Assert.True(loop.CanToggle);
            Assert.False(Named<Border>(window, "FrozenStamp").IsEffectivelyVisible);

            monitor.Current = MonitorSnapshot.Unavailable("weg", ConnectionProblem.Unreachable);
            UiTestHelpers.PumpUntil(() => ctrl.OverviewFrozen);
            int history = loop.History.Count;
            UiTestHelpers.PumpUntil(() => false, timeoutMs: 80); // several offline ticks

            // The last state stays - nothing is blanked, nothing says "no sensors".
            Assert.Same(loop, Assert.Single(ctrl.Loops)); // the running curves are not dropped
            Assert.Equal(history, loop.History.Count);     // ... and gain no points
            Assert.Equal("45.0 °C", ctrl.Temperatures.Single().Display);
            Assert.Equal("1200 RPM", fan.Rpm);
            Assert.False(ctrl.ShowNoSensors);
            Assert.False(ctrl.ShowNoFans);
            Assert.StartsWith("Stand von ", ctrl.FrozenAtText);
            Assert.True(Named<Border>(window, "FrozenStamp").IsEffectivelyVisible);

            // Nothing about the control is known, and nothing can be sent.
            Assert.Equal("unbekannt", fan.ControlLabel);
            Assert.False(fan.ControlOpensCurve);
            Assert.True(fan.IsOffline);
            Assert.False(fan.CanOperate);
            Assert.False(fan.CanCalibrate);
            Assert.Equal("Gesperrt, weil der Hintergrunddienst nicht erreichbar ist.", fan.CalibrateTooltip);
            Assert.False(loop.CanToggle);
            Assert.Equal("Kritisch", ctrl.OverviewStatus.Headline);
            Assert.Equal(HintSeverity.Critical, ctrl.Hints[0].Severity);

            monitor.Current = Driven();
            UiTestHelpers.PumpUntil(() => !ctrl.OverviewFrozen && loop.CanToggle);
            Assert.False(fan.IsOffline);
            Assert.Equal("Quiet", fan.ControlLabel);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void TemperatureTiles_FollowTheSavedGroupOrder_UngroupedLast()
    {
        MonitorSnapshot Snapshot(params string[] order) => new(
            "ok",
            new[]
            {
                new SensorReading("t1", "Tctl", SensorKind.Temperature, "°C", 50),
                new SensorReading("t2", "Board", SensorKind.Temperature, "°C", 40),
                new SensorReading("t3", "Loose", SensorKind.Temperature, "°C", 30),
                new SensorReading("t4", "Disk", SensorKind.Temperature, "°C", 35),
            },
            Array.Empty<FanReading>(),
            new AppConfig
            {
                Sensors = new[]
                {
                    new SensorConfig { SensorId = "t1", Group = "CPU" },
                    new SensorConfig { SensorId = "t2", Group = "Zone" },
                    new SensorConfig { SensorId = "t4", Group = "aaa" }, // used, but not in the saved list
                },
                SensorGroups = order,
            },
            Connected: true);

        var (ctrl, monitor, _) = Show(Snapshot("Zone", "CPU"));
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.SensorGroups.Count == 4);
            Assert.Equal(new[] { "Zone", "CPU", "aaa", "Ungruppiert" }, ctrl.SensorGroups.Select(g => g.Name));

            // Reordering the saved list alone rebuilds the tiles - the order is part of the signature.
            monitor.Current = Snapshot("CPU", "Zone");
            UiTestHelpers.PumpUntil(() => ctrl.SensorGroups[0].Name == "CPU");
            Assert.Equal(new[] { "CPU", "Zone", "aaa", "Ungruppiert" }, ctrl.SensorGroups.Select(g => g.Name));
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void HotSensor_TheStripShowsItsHint_AndShowOpensTheTileAcrossItsRow()
    {
        MonitorSnapshot hot = Driven() with
        {
            Sensors = new[] { new SensorReading("hwmon0/temp1", "CPU", SensorKind.Temperature, "°C", 86.0) },
        };
        var (ctrl, _, window) = Show(hot);
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.OverviewStatus.Level == OverviewLevel.Notice);
            Assert.Equal("1 Hinweis", ctrl.OverviewStatus.Headline);
            Assert.Equal("Dienst aktiv · Kurven steuern", ctrl.OverviewStatus.Detail); // the hint stands in the strip
            Assert.True(ctrl.Tiles.HottestIsHot);
            Assert.True(ctrl.Temperatures.Single().IsHot);
            // Without a click, and with nothing more to open.
            Assert.True(Named<ContentControl>(window, "FirstHintRow").IsEffectivelyVisible);
            Assert.False(Named<TextBlock>(window, "NoHintsText").IsEffectivelyVisible);
            Assert.False(Named<Button>(window, "MoreHintsToggle").IsEffectivelyVisible);

            Button status = Named<Button>(window, "StatusTile");
            Assert.True(status.IsEffectivelyEnabled);
            status.Command!.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(ctrl.IsHintsOpen); // one hint: there is no rest to open

            OverviewHint hint = ctrl.Hints.Single(h => h.Action == HintAction.ShowTemperatureGroup);
            hint.Command!.Execute(null);
            Dispatcher.UIThread.RunJobs();

            SensorGroup tile = ctrl.SensorGroups.Single();
            Assert.True(tile.IsOpen);
            ContentPresenter container = window.Find<ContentPresenter>()
                .Single(p => p.DataContext == tile && p.GetVisualParent() is AutoFillGrid);
            Assert.True(AutoFillGrid.GetSpansRow(container)); // the style binding reaches the panel
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void Tiles_LeadToTheProfile_AndCurvesFallBackToIt()
    {
        var (ctrl, _, _) = Show(Driven());
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady && ctrl.Loops.Count == 1);

            ctrl.EditCurve("c1");
            Assert.Equal(1, ctrl.SelectedTabIndex);
            Assert.Equal(CurveTabPane.Curve, ctrl.Editor.Pane);
            Assert.Equal("c1", ctrl.Editor.SelectedCurve!.Id);

            ctrl.SelectedTabIndex = 0;
            ctrl.EditCurve("deleted-in-the-editor");
            Assert.Equal(1, ctrl.SelectedTabIndex);
            Assert.Equal(CurveTabPane.Profile, ctrl.Editor.Pane); // not some other curve

            ctrl.SelectedTabIndex = 0;
            ctrl.Editor.Pane = CurveTabPane.Curve;
            ctrl.OpenRunningProfileCommand.Execute(null);
            Assert.Equal(1, ctrl.SelectedTabIndex);
            Assert.Equal(CurveTabPane.Profile, ctrl.Editor.Pane);
            Assert.Same(ctrl.Editor.ActiveProfile, ctrl.Editor.SelectedProfile);

            OverviewSection? requested = null;
            ctrl.OverviewScrollRequested += (_, s) => requested = s;
            ctrl.ShowFansCommand.Execute(null);
            Assert.Equal(OverviewSection.Fans, requested);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void LoopRow_IsRendered_WithItsMiniCurve()
    {
        var (ctrl, _, window) = Show(Driven());
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Loops.Count == 1);
            Dispatcher.UIThread.RunJobs();

            MiniCurve mini = window.Find<MiniCurve>().Single();
            Assert.Equal(LoopRow.SampleCount, mini.Samples!.Count);
            Assert.Equal(45, mini.DotTemperature);
            ToggleSwitch toggle = window.Find<ToggleSwitch>().Single(t => t.DataContext is LoopRow);
            Assert.True(toggle.IsEffectivelyEnabled);
            Assert.Equal("Kurve „Quiet“ an/aus", Avalonia.Automation.AutomationProperties.GetName(toggle));
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void ThemeGrid_ArrowKeys_HomeAndEnd_MoveTheSelection()
    {
        string path = Path.Combine(Path.GetTempPath(), $"linfan-themegrid-{Guid.NewGuid():N}.json");
        var settings = new SettingsController(new UiSettingsStore(path)); // never the user's real settings
        var ctrl = UiTestHelpers.NewController(new FakeLiveMonitor(UiTestHelpers.SampleSnapshot()), settings: settings);
        var window = new MainWindow(ctrl);
        window.Show();
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady);
            window.Find<TabControl>().Single().SelectedIndex = 2;
            ctrl.Settings.SelectedSectionItem = ctrl.Settings.Sections.Single(s => s.Section == SettingsSection.Appearance);
            Dispatcher.UIThread.RunJobs();

            ListBox grid = Named<ListBox>(window, "ThemeGrid");
            Assert.True(grid.IsEffectivelyVisible);
            Assert.Equal(ThemeChoice.System, settings.Theme);
            ListBoxItem first = grid.GetVisualDescendants().OfType<ListBoxItem>().First();
            first.Focus();

            void Press(Key key, PhysicalKey physical)
            {
                window.KeyPress(key, RawInputModifiers.None, physical, null);
                Dispatcher.UIThread.RunJobs();
            }

            Press(Key.Right, PhysicalKey.ArrowRight);
            Assert.Equal(ThemeChoice.Light, settings.Theme);
            Press(Key.End, PhysicalKey.End);
            Assert.Equal(ThemeChoice.Cockpit, settings.Theme);
            Press(Key.Home, PhysicalKey.Home);
            Assert.Equal(ThemeChoice.System, settings.Theme);
            Press(Key.Left, PhysicalKey.ArrowLeft); // wraps, like the radio group of the design
            Assert.Equal(ThemeChoice.Cockpit, settings.Theme);
        }
        finally
        {
            ctrl.Dispose();
            File.Delete(path);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    [AvaloniaFact]
    public void Frozen_SaysTheTimeOfTheLastConnectedSnapshot()
    {
        var monitor = new FakeLiveMonitor(Driven());
        var ctrl = UiTestHelpers.NewController(monitor, pollInterval: TimeSpan.FromMilliseconds(10),
            clock: new FixedClock(new DateTimeOffset(2026, 11, 8, 14, 3, 12, TimeSpan.Zero)));
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.HasLiveData);
            monitor.Current = MonitorSnapshot.Unavailable("weg", ConnectionProblem.Unreachable);
            UiTestHelpers.PumpUntil(() => ctrl.OverviewFrozen);

            Assert.Equal("Stand von 14:03:12", ctrl.FrozenAtText);
            OverviewHint only = Assert.Single(ctrl.Hints); // offline: nothing from the frozen state, it may be stale
            Assert.Equal("offline", only.Key);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void Offline_LocksTheCurveSwitches_InTheOverviewAndTheCurvesTab()
    {
        var (ctrl, monitor, window) = Show(Driven());
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Editor.IsReady && ctrl.Loops.Count == 1);
            window.Find<TabControl>().Single().SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            ToggleSwitch curveTab = Named<ToggleSwitch>(window, "CurveEnabledSwitch");
            Assert.True(curveTab.IsEffectivelyEnabled);

            monitor.Current = MonitorSnapshot.Unavailable("weg", ConnectionProblem.Unreachable);
            UiTestHelpers.PumpUntil(() => ctrl.OverviewFrozen);
            Dispatcher.UIThread.RunJobs();

            Assert.False(curveTab.IsEffectivelyEnabled);
            Assert.False(ctrl.Loops.Single().CanToggle);
            ctrl.Editor.SelectedCurveEnabled = false; // even if something sets it: refused, nothing sent
            Assert.True(ctrl.Editor.SelectedCurveEnabled);
            Assert.Empty(monitor.CurveEnabledCalls);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void ALoopToggle_ReachesTheDaemon_AndTheRowSurvivesTheConfirmingRebuild()
    {
        var (ctrl, monitor, _) = Show(Driven());
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Loops.Count == 1);
            LoopRow loop = ctrl.Loops.Single();
            UiTestHelpers.PumpUntil(() => loop.History.Count >= 2);
            int revision = ctrl.Editor.LiveCurvesRevision;

            loop.Enabled = false;
            Assert.Equal(("c1", false), Assert.Single(monitor.CurveEnabledCalls));

            // The daemon persists it: the running set comes back with the curve off and is rebuilt.
            MonitorSnapshot off = Driven();
            CurveConfig quietOff = off.Config.Curves.Single() with { Enabled = false };
            monitor.Current = off with { Config = off.Config with { Curves = new[] { quietOff } } };
            UiTestHelpers.PumpUntil(() => ctrl.Editor.LiveCurvesRevision > revision);
            Dispatcher.UIThread.RunJobs();

            Assert.Same(loop, Assert.Single(ctrl.Loops)); // re-pointed, not replaced - a focused switch stays
            Assert.Same(ctrl.Editor.LiveCurves.Single(), loop.Curve);
            Assert.False(loop.Enabled);
            Assert.True(loop.History.Count >= 2); // the history is kept per curve id
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void AnOpenTile_StaysOpen_WhenTheTilesAreRebuilt()
    {
        var (ctrl, monitor, _) = Show(Driven());
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.SensorGroups.Count == 1);
            ctrl.SensorGroups.Single().ToggleCommand.Execute(null);

            MonitorSnapshot more = Driven();
            monitor.Current = more with
            {
                Sensors = more.Sensors.Append(new SensorReading("hwmon0/temp9", "Board", SensorKind.Temperature, "°C", 35)).ToArray(),
                Config = more.Config with { Sensors = more.Config.Sensors.Append(new SensorConfig { SensorId = "hwmon0/temp9", Group = "Mainboard" }).ToArray() },
            };
            UiTestHelpers.PumpUntil(() => ctrl.SensorGroups.Count == 2);

            Assert.True(ctrl.SensorGroups.Single(g => g.Key == "").IsOpen);
            Assert.False(ctrl.SensorGroups.Single(g => g.Key == "Mainboard").IsOpen);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void AHint_KeepsItsInstance_WhileItsValueChanges()
    {
        MonitorSnapshot Hot(double value) => Driven() with
        {
            Sensors = new[] { new SensorReading("hwmon0/temp1", "CPU", SensorKind.Temperature, "°C", value) },
        };
        var (ctrl, monitor, _) = Show(Hot(86.0));
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Hints.Any(h => h.Text.Contains("86.0")));
            OverviewHint hint = ctrl.Hints.Single();

            monitor.Current = Hot(86.4);
            UiTestHelpers.PumpUntil(() => hint.Text.Contains("86.4"));

            Assert.Same(hint, ctrl.Hints.Single());
            Assert.Equal("1 Hinweis", ctrl.OverviewStatus.Headline);
        }
        finally { ctrl.Dispose(); }
    }

    [AvaloniaFact]
    public void HotSensor_TurnsCritical_OnlyAfterStayingCloseToTheLimit()
    {
        MonitorSnapshot Hot(double value) => Driven() with
        {
            Sensors = new[] { new SensorReading("hwmon0/temp1", "CPU", SensorKind.Temperature, "°C", value) },
            FailSafeTempC = 95,
        };
        var clock = new SteppingClock();
        var monitor = new FakeLiveMonitor(Hot(91.0));
        var ctrl = UiTestHelpers.NewController(monitor, pollInterval: TimeSpan.FromMilliseconds(10), clock: clock);
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Hints.Any(h => h.Key == "hot:hwmon0/temp1"));
            OverviewHint hint = ctrl.Hints.Single();
            Assert.Equal(HintSeverity.Notice, hint.Severity);

            clock.Advance(NearLimitWatch.Hold);
            UiTestHelpers.PumpUntil(() => hint.Severity == HintSeverity.Critical);
            Assert.Same(hint, ctrl.Hints.Single()); // the same row, now critical
            Assert.Equal("Kritisch", ctrl.OverviewStatus.Headline);
            Assert.Equal("CPU bleibt nahe der Fail-Safe-Grenze (91.0 °C, Fail-Safe ab 95 °C).", hint.Text);

            monitor.Current = Hot(88.0);
            UiTestHelpers.PumpUntil(() => hint.Severity == HintSeverity.Notice);
            Assert.Equal("1 Hinweis", ctrl.OverviewStatus.Headline);
        }
        finally { ctrl.Dispose(); }
    }

    /// <summary>A monotonic clock that only moves when the test says so; timers keep running in real time.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>
    /// Two hints: the heaviest stays on top, "+1" lists the other below it - from the strip's button or the status tile -
    /// and the list closes by itself once only one hint is left.
    /// </summary>
    [AvaloniaFact]
    public void TwoHints_TheFirstStaysOnTop_AndPlusOneListsTheOther()
    {
        MonitorSnapshot two = Driven() with
        {
            Sensors = new[] { new SensorReading("hwmon0/temp1", "CPU", SensorKind.Temperature, "°C", 86.0) },
            LatchedPumps = new[] { "hwmon0/pwm1" },
        };
        var (ctrl, monitor, window) = Show(two);
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Hints.Count == 2);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(ctrl.Hints[0], ctrl.FirstHint);
            Assert.Equal(new[] { ctrl.Hints[1] }, ctrl.MoreHints);
            Button toggle = Named<Button>(window, "MoreHintsToggle");
            Assert.True(toggle.IsEffectivelyVisible);
            Assert.Equal("+1 weiterer", ctrl.MoreHintsText);
            Assert.Equal("Weitere Hinweise anzeigen", ctrl.ToggleHintsTooltip);
            Assert.Equal("+1 weiterer - Weitere Hinweise anzeigen", Avalonia.Automation.AutomationProperties.GetName(toggle));
            Assert.False(Named<ItemsControl>(window, "MoreHintList").IsEffectivelyVisible); // starts closed

            toggle.Command!.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(Named<ItemsControl>(window, "MoreHintList").IsEffectivelyVisible);
            Assert.Equal("Weitere Hinweise ausblenden", ctrl.ToggleHintsTooltip);

            toggle.Command.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(ctrl.IsHintsOpen);

            OverviewSection? requested = null;
            ctrl.OverviewScrollRequested += (_, s) => requested = s;
            Named<Button>(window, "StatusTile").Command!.Execute(null);
            Assert.True(ctrl.IsHintsOpen);
            Assert.Equal(OverviewSection.Hints, requested);

            // The hot sensor cools down: one hint left, nothing more to list.
            monitor.Current = two with { Sensors = new[] { new SensorReading("hwmon0/temp1", "CPU", SensorKind.Temperature, "°C", 50.0) } };
            UiTestHelpers.PumpUntil(() => ctrl.Hints.Count == 1);
            Assert.False(ctrl.IsHintsOpen);
            Assert.Empty(ctrl.MoreHints);
            Assert.False(ctrl.ToggleHintsCommand.CanExecute(null));
        }
        finally { ctrl.Dispose(); }
    }

    /// <summary>
    /// A pump the daemon still holds at full speed after it stood still: its hint's button, through the real list, sends
    /// the acknowledgement for that pump.
    /// </summary>
    [AvaloniaFact]
    public void ALatchedPump_ItsHintsButton_SendsTheAcknowledgement()
    {
        var (ctrl, monitor, window) = Show(Driven() with { LatchedPumps = new[] { "hwmon0/pwm1" } });
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Hints.Any(h => h.Key == "pumpLatched:hwmon0/pwm1"));
            OverviewHint hint = ctrl.Hints.Single(h => h.Key == "pumpLatched:hwmon0/pwm1");
            ctrl.ShowHintsCommand.Execute(null); // the status tile: lists the rest, if there is one
            Dispatcher.UIThread.RunJobs();

            Button button = window.Find<Button>()
                .Single(b => b.Classes.Contains("hintAction") && b.DataContext == hint && b.IsEffectivelyVisible);
            Assert.True(button.IsEffectivelyEnabled);
            Assert.Equal("Bestätigen", button.Content);
            button.Command!.Execute(null);

            Assert.Equal(new[] { "hwmon0/pwm1" }, monitor.AcknowledgePumpStopCalls);
        }
        finally { ctrl.Dispose(); }
    }

    /// <summary>
    /// A pump held after a standstill: its row says so in the warning tone (no red „Fail-Safe“ - the other fans run their
    /// curves), and its chip in the control loop is marked as not driven by the curve. A dry run holds nothing.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALatchedPump_IsMarkedInItsRowAndChip_ButNotInADryRun(bool dryRun)
    {
        MonitorSnapshot driven = Driven();
        MonitorSnapshot latched = driven with
        {
            Config = driven.Config with { Fans = driven.Config.Fans.Select(f => f with { IsPump = true }).ToList() },
            Fans = new[]
            {
                new FanReading("hwmon0/pwm1", "CPU Fan", 3000, 255, CanControl: true, ControlState: FanControlState.FailSafe),
            },
            LatchedPumps = new[] { "hwmon0/pwm1" },
            DryRun = dryRun,
        };
        var (ctrl, _, window) = Show(latched);
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Loops.Count == 1 && ctrl.Fans.Count == 1 && ctrl.Fans[0].ControlIsWarning);
            Dispatcher.UIThread.RunJobs();
            FanRow pump = ctrl.Fans.Single();

            Assert.Equal(dryRun ? "Stillstand (Dry-Run)" : "Volle Drehzahl (nach Stillstand)", pump.ControlLabel);
            Assert.False(pump.ControlIsDanger);
            Assert.Equal(!dryRun, pump.PumpHeld);
            Assert.Same(pump, Assert.Single(ctrl.Loops.Single().Fans));
            PathIcon marker = window.Find<PathIcon>().Single(i => i.DataContext == pump && i.Parent is DockPanel);
            Assert.Equal(!dryRun, marker.IsEffectivelyVisible);
            Assert.Equal(!dryRun, pump.ChipTooltip.Contains("bis zum Bestätigen auf voller Drehzahl gehalten"));
        }
        finally { ctrl.Dispose(); }
    }

    /// <summary>
    /// Outdated calibrations: the hint leads to the fans and offers „don't show again" below its text; hiding it is
    /// remembered with the service's revision in the GUI's settings, and Settings › Diagnostics brings it back.
    /// </summary>
    [AvaloniaFact]
    public void OutdatedCalibrationHint_CanBeHidden_AndBroughtBackInTheDiagnostics()
    {
        string path = Path.Combine(Path.GetTempPath(), "linfan-uitests", $"ui-{Guid.NewGuid():N}.json");
        var store = new UiSettingsStore(path);
        MonitorSnapshot driven = Driven();
        var monitor = new FakeLiveMonitor(driven with // a calibration from before the service's revision
        {
            CalibrationRevision = 1,
            Config = driven.Config with
            {
                Fans = driven.Config.Fans.Select(f => f with { Calibration = f.Calibration! with { Revision = 0 } }).ToArray(),
            },
        });
        var ctrl = UiTestHelpers.NewController(monitor, pollInterval: TimeSpan.FromMilliseconds(10),
            settings: new SettingsController(store));
        var window = new MainWindow(ctrl);
        window.Show();
        try
        {
            UiTestHelpers.PumpUntil(() => ctrl.Hints.Any(h => h.Key == "calibrationOutdated"));
            ctrl.IsHintsOpen = ctrl.HasMoreHints;
            Dispatcher.UIThread.RunJobs();
            OverviewHint hint = ctrl.Hints.Single(h => h.Key == "calibrationOutdated");
            Button[] buttons = window.Find<Button>().Where(b => b.DataContext == hint && b.IsEffectivelyVisible).ToArray();
            Assert.Equal(new object?[] { "Jetzt kalibrieren …", "Nicht mehr anzeigen" }, buttons.Select(b => b.Content));
            Assert.False(ctrl.CalibrationHintHidden);

            // The action opens Settings › Fans with the question; nothing starts before it is confirmed.
            hint.Command!.Execute(null);
            Assert.True(ctrl.IsSettingsOpen);
            Assert.Equal(SettingsSection.Fans, ctrl.Settings.SelectedSection);
            Assert.True(ctrl.Editor.HasCalibrationRequest);
            Assert.Empty(monitor.CalibrateCalls);
            ctrl.Editor.DismissCalibrationRequestCommand.Execute(null);

            hint.DismissCommand!.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.DoesNotContain(ctrl.Hints, h => h.Key == "calibrationOutdated");
            Assert.Equal(1, store.Load().DismissedCalibrationRevision);
            Assert.True(ctrl.CalibrationHintHidden);

            ctrl.ShowCalibrationHintAgainCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.Contains(ctrl.Hints, h => h.Key == "calibrationOutdated");
            Assert.Null(store.Load().DismissedCalibrationRevision);
            Assert.False(ctrl.CalibrationHintHidden);
        }
        finally
        {
            ctrl.Dispose();
            File.Delete(path);
        }
    }
}
