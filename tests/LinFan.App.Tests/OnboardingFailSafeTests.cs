// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.Core.Models;
using Xunit;

namespace LinFan.App.Tests;

/// <summary>The fail-safe limit in the setup assistant: suggested on a first run, sent with "Finish" only when changed.</summary>
public sealed class OnboardingFailSafeTests
{
    private static readonly CpuThermal Ryzen = new("AMD Ryzen 9 7950X 16-Core Processor", 95);

    private readonly List<int> _limits = new();
    private bool _limitWorks = true;

    private OnboardingController New(bool withSender = true) => new(
        sendStartCalibration: _ => Task.CompletedTask,
        sendCancelCalibration: () => Task.CompletedTask,
        sendConfig: _ => Task.FromResult(true),
        onClose: () => { },
        sendFailSafeTemp: withSender ? v => { _limits.Add(v); return Task.FromResult(_limitWorks); }
    : null);

    private static MonitorSnapshot Snap(double? limit = 90, bool firstRun = true, CpuThermal? cpu = null,
        bool dryRun = false, double? max = 105) =>
        new("test",
            [new SensorReading("hwmon0/temp1", "CPU Package", SensorKind.Temperature, "°C", 55.0)],
            [new FanReading("hwmon0/pwm1", "CPU Fan", 1200, 128, CanControl: true)],
            new AppConfig { OnboardingCompleted = firstRun ? null : true },
            Connected: true, DryRun: dryRun, FailSafeTempC: limit, Cpu: cpu, FailSafeMaxC: max);

    [Fact]
    public async Task AFirstRun_StartsFromTheSuggestion_AndSendsIt()
    {
        OnboardingController ctrl = New();
        ctrl.Apply(Snap(cpu: Ryzen), fresh: true);

        Assert.True(ctrl.ShowFailSafe);
        Assert.Equal(98, ctrl.FailSafeLimit);
        Assert.Equal("Vorschlag", ctrl.FailSafeChipText);
        Assert.False(ctrl.ResetFailSafeCommand.CanExecute(null));
        Assert.Equal("„Fertigstellen“ setzt die Grenze von 90 °C auf 98 °C.", ctrl.FailSafeChangeNote);

        await ctrl.FinishCommand.ExecuteAsync(null);

        Assert.Equal([98], _limits);
        Assert.Equal(5, ctrl.DoneTiles.Count);
        Assert.Equal("98 °C", ctrl.DoneTiles[^1].Value);
    }

    [Fact]
    public async Task ALaterRun_ShowsTheServicesLimit_AndSendsNothingUntouched()
    {
        OnboardingController ctrl = New();
        ctrl.Apply(Snap(limit: 85, firstRun: false, cpu: Ryzen), fresh: true);

        Assert.Equal(85, ctrl.FailSafeLimit);
        Assert.Equal("von Hand", ctrl.FailSafeChipText);
        Assert.Equal("", ctrl.FailSafeChangeNote);
        Assert.Equal("Nicht über der Drosselgrenze der CPU (95 °C). Unter Last läuft sie regelmäßig dort - der Fail-Safe "
            + "kann dann bei normaler Arbeit auslösen.", ctrl.FailSafeWarning);

        await ctrl.FinishCommand.ExecuteAsync(null);
        Assert.Empty(_limits);
    }

    [Fact]
    public async Task APick_IsSent_AndResetReturnsToTheSuggestion()
    {
        OnboardingController ctrl = New();
        ctrl.Apply(Snap(limit: 85, firstRun: false, cpu: Ryzen), fresh: true);

        ctrl.FailSafeLimit = 101.4;
        Assert.Equal(101, ctrl.FailSafeLimit);
        Assert.True(ctrl.ResetFailSafeCommand.CanExecute(null));
        ctrl.ResetFailSafeCommand.Execute(null);
        Assert.Equal(98, ctrl.FailSafeLimit);

        ctrl.Apply(Snap(limit: 85, firstRun: false, cpu: Ryzen), fresh: true); // a later tick keeps the pick
        Assert.Equal(98, ctrl.FailSafeLimit);

        await ctrl.FinishCommand.ExecuteAsync(null);
        Assert.Equal([98], _limits);
    }

    [Fact]
    public async Task AFirstRunWhoseSuggestionIsTheDefault_SendsNothing()
    {
        OnboardingController ctrl = New();
        ctrl.Apply(Snap(cpu: new CpuThermal("AMD Ryzen AI 7 PRO 350", null)), fresh: true);
        Assert.Equal(90, ctrl.FailSafeLimit);

        await ctrl.FinishCommand.ExecuteAsync(null);
        Assert.Empty(_limits);
    }

    [Fact]
    public async Task AFailedSend_KeepsTheSetup_AndSaysSo()
    {
        _limitWorks = false;
        OnboardingController ctrl = New();
        ctrl.Apply(Snap(cpu: Ryzen), fresh: true);

        await ctrl.FinishCommand.ExecuteAsync(null);

        Assert.Equal(OnboardingStep.Done, ctrl.CurrentStep);
        Assert.Equal("Die Einrichtung ist gespeichert, die Fail-Safe-Grenze nicht. Du änderst sie unter Einstellungen › Programm.",
            ctrl.StatusMessage);
    }

    [Fact]
    public async Task AServiceThatDoesNotReportItsRange_IsKeptAt100()
    {
        OnboardingController ctrl = New();
        ctrl.Apply(Snap(cpu: new CpuThermal("Intel(R) Core(TM) i7-13700K", 100), max: null), fresh: true);

        Assert.Equal(100, ctrl.FailSafeMax);
        Assert.Equal(100, ctrl.FailSafeLimit); // 103 suggested, 100 is all an older service takes
        ctrl.FailSafeLimit = 104;
        Assert.Equal(100, ctrl.FailSafeLimit);

        await ctrl.FinishCommand.ExecuteAsync(null);
        Assert.Equal([100], _limits);
    }

    [Theory]
    [InlineData(true, false, 90.0)]  // dry run
    [InlineData(false, true, 90.0)]  // no sender
    [InlineData(false, false, null)] // a service that does not report its limit
    public async Task TheBlock_IsHidden_WhereTheServiceCannotTakeALimit(bool dryRun, bool noSender, double? limit)
    {
        OnboardingController ctrl = New(withSender: !noSender);
        ctrl.Apply(Snap(limit: limit, cpu: Ryzen, dryRun: dryRun), fresh: true);

        Assert.False(ctrl.ShowFailSafe);
        await ctrl.FinishCommand.ExecuteAsync(null);
        Assert.Empty(_limits);
        Assert.Equal(4, ctrl.DoneTiles.Count);
    }
}
