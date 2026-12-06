// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.App.Views;
using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Daemon.Tests;

namespace LinFan.EndToEnd.Tests;

/// <summary>
/// The GUI against a real daemon over the real transport: what the daemon reads reaches the window, what the user does
/// in the window reaches the fan, and a daemon that goes away leaves the fans to the firmware and the GUI offline.
/// </summary>
public class GuiOverDaemonTests
{
    private const string Temp = "hwmon0/temp1";
    private const string Tach = "hwmon0/fan1";
    private const string Fan = "hwmon0/pwm1";

    private static FakeHardware OneFan()
    {
        var hw = new FakeHardware();
        hw.AddTempSensor(Temp, 47);
        hw.AddFanSensor(Tach, 1234);
        hw.AddFan(Fan, tachId: Tach);
        return hw;
    }

    private static AppConfig Named() => AppConfig.Empty with
    {
        OnboardingCompleted = true, // no setup assistant over the window
        Sensors = new[] { new SensorConfig { SensorId = Temp, Name = "CPU" } },
        Fans = new[] { new FanConfig { FanId = Fan, Name = "CPU fan" } },
    };

    private static bool Shows(GuiOverDaemon stack) =>
        stack.Controller.Connected
        && stack.Controller.Fans.Any(f => f.FanId == Fan)
        && stack.Controller.Temperatures.Any(t => t.Id == Temp);

    private static IEnumerable<string> Texts(MainWindow window) =>
        window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "");

    /// <summary>What the PWM text of the overview's row reads once the fan runs at <paramref name="pwm"/>.</summary>
    private static bool RowShows(FanRow fan, byte pwm) => fan.Pwm.StartsWith($"pwm {pwm} ", StringComparison.Ordinal);

    [AvaloniaFact]
    public async Task TheWindowShowsWhatTheDaemonReads()
    {
        await using GuiOverDaemon stack = await GuiOverDaemon.StartAsync(OneFan(), Named());
        MainWindow window = stack.ShowWindow();

        // On screen, not only in the controller: the production XAML bound the daemon's names and readings.
        stack.PumpUntil(() => Texts(window).Contains("CPU fan") && Texts(window).Contains("1234"),
            "the fan's name and speed in the window");

        Assert.Equal(ConnectionProblem.None, stack.Controller.Connection.Problem);
        Assert.False(stack.Controller.Connection.DryRun);
        FanRow fan = stack.Controller.Fans.Single(f => f.FanId == Fan);
        Assert.True(fan.CanControl);
        SensorRow temp = stack.Controller.Temperatures.Single(t => t.Id == Temp);
        Assert.Equal("CPU", temp.Name);
        Assert.Contains("47", temp.Display);
    }

    [AvaloniaFact]
    public async Task AManualSpeedSetInTheGuiReachesTheFan()
    {
        FakeHardware hw = OneFan();
        await using GuiOverDaemon stack = await GuiOverDaemon.StartAsync(hw, Named());
        stack.ShowWindow();
        stack.PumpUntil(() => Shows(stack), "the fan in the GUI");
        FanRow fan = stack.Controller.Fans.Single(f => f.FanId == Fan);

        // What the overview's switch and slider do.
        fan.IsManual = true;
        fan.SliderPercent = 40;
        byte expected = PwmScale.ToPwm(40);

        // The daemon's snapshot reports the override, and the row the value read back from the fan.
        stack.PumpUntil(() => stack.DaemonReports(Fan) is { ManualOverride: true } && RowShows(fan, expected),
            $"pwm {expected} on the fan, manual");

        await stack.StopDaemonAsync();
        Assert.Contains((Fan, expected), hw.Writes);
    }

    [AvaloniaFact]
    public async Task ADaemonThatStopsHandsTheFansBackAndTheGuiGoesOffline()
    {
        FakeHardware hw = OneFan();
        await using GuiOverDaemon stack = await GuiOverDaemon.StartAsync(hw, Named());
        stack.ShowWindow();
        stack.PumpUntil(() => Shows(stack), "the fan in the GUI");
        FanRow fan = stack.Controller.Fans.Single(f => f.FanId == Fan);
        fan.IsManual = true;
        fan.SliderPercent = 60;
        byte manual = PwmScale.ToPwm(60);
        // Read from the daemon's snapshot, not the fake: the daemon's loop writes the fake's lists while it runs.
        stack.PumpUntil(() => stack.DaemonReports(Fan) is { ManualOverride: true } && RowShows(fan, manual),
            "the fan under manual control");

        await stack.StopDaemonAsync();

        Assert.Equal(FanMode.Auto, hw.ModeLog[Fan]); // the stop's restore: back on the firmware's curve
        stack.PumpUntil(() => stack.Controller.Connection.Problem == ConnectionProblem.Unreachable, "the GUI offline");
        Assert.True(fan.IsOffline);
        Assert.False(fan.CanOperate); // nothing can be sent any more
    }
}
