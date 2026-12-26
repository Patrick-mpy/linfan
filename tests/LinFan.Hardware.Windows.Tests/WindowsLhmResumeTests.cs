// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Hardware.Windows.Lhm;

namespace LinFan.Hardware.Windows.Tests;

/// <summary>
/// After a sleep the chip is back on its own control while LHM still holds its mode and value - and passes a write on only
/// if one of them changes. Every channel's next write has to reach the register all the same.
/// </summary>
public sealed class WindowsLhmResumeTests
{
    private static readonly FanId Fan1 = new("io/control/1");

    private static (FakeLhmComputer Lhm, FakeLhmControl Control) OneFan(
        FakeLhmControl control, LhmHardwareType type = LhmHardwareType.SuperIO)
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable(Fan1.Value, "Fan Control #1", "SuperIO", control, type));
        return (lhm, control);
    }

    private static void Sleep(WindowsLhmBackend backend, FakeLhmControl control)
    {
        control.LosePower();
        backend.SystemResumed();
        Assert.True(backend.ResumedSinceLastCheck());
    }

    [Fact]
    public void AResume_IsReportedOnce_AndWritesNothing()
    {
        var (lhm, control) = OneFan(new FakeLhmControl());
        using var backend = new WindowsLhmBackend(lhm);
        Assert.False(backend.ResumedSinceLastCheck());

        Sleep(backend, control);

        Assert.False(backend.ResumedSinceLastCheck());
        Assert.Empty(control.Calls);
    }

    /// <summary>A pump: held at full speed before the sleep, the pump guard writes the same full speed after it.</summary>
    [Theory]
    [InlineData(255, 100f)]
    [InlineData(0, 0f)]
    public void TheSameValueAsBeforeTheSleep_ReachesTheChip(byte pwm, float percent)
    {
        var (lhm, control) = OneFan(new FakeLhmControl { ForwardsOnlyChanges = true });
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetHeldChannels(new HashSet<string> { Fan1.Value });
        backend.SetPwm(Fan1, pwm);

        Sleep(backend, control);
        backend.RestoreDefaults(); // a held channel keeps its last value ...
        Assert.False(control.RegisterManual);
        backend.SetPwm(Fan1, pwm);

        Assert.Equal((true, percent), (control.RegisterManual, control.RegisterPercent));
        int calls = control.SetSoftwareCalls;
        backend.SetPwm(Fan1, pwm); // ... and is written once more only once
        Assert.Equal(calls + 1, control.SetSoftwareCalls);
    }

    /// <summary>A channel that cannot go back to firmware auto sits at 100 % already, as far as LHM knows.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWrittenUsbChannel_GetsItsFullSpeedAgain(bool restore)
    {
        var (lhm, control) = OneFan(
            new FakeLhmControl { ForwardsOnlyChanges = true, FixedDefaultPercent = 40f }, LhmHardwareType.Other);
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 100);
        Assert.Throws<KeptAtFullSpeedException>(() => backend.SetMode(Fan1, FanMode.Auto));

        Sleep(backend, control);
        if (restore)
            backend.RestoreDefaults();
        else
            Assert.Throws<KeptAtFullSpeedException>(() => backend.SetMode(Fan1, FanMode.Auto));

        Assert.Equal((true, 100f), (control.RegisterManual, control.RegisterPercent));
    }

    [Fact]
    public void AUsbChannelNeverWritten_StaysUntouched()
    {
        var (lhm, control) = OneFan(
            new FakeLhmControl { ForwardsOnlyChanges = true, FixedDefaultPercent = 40f }, LhmHardwareType.Other);
        using var backend = new WindowsLhmBackend(lhm);

        Sleep(backend, control);
        backend.RestoreDefaults();
        Assert.Throws<NotSupportedException>(() => backend.SetMode(Fan1, FanMode.Auto));

        Assert.Empty(control.Calls);
        Assert.False(backend.ResumedStateUnknown); // so the daemon does not write it either
    }

    /// <summary>The fallback of a hand-back that fails: 100 %, also when LHM still holds that value from before the sleep.</summary>
    [Fact]
    public void AChannelWhoseHandBackFails_GetsItsFullSpeedAgain()
    {
        var (lhm, control) = OneFan(new FakeLhmControl { ForwardsOnlyChanges = true, ThrowOnSetDefault = true });
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 100);
        backend.RestoreDefaults();
        Assert.Equal(100f, control.RegisterPercent);

        Sleep(backend, control);
        backend.RestoreDefaults();

        Assert.Equal((true, 100f), (control.RegisterManual, control.RegisterPercent));
    }

    [Fact]
    public void AWriteThatFails_IsMadeInFullAgain()
    {
        var (lhm, control) = OneFan(new FakeLhmControl { ForwardsOnlyChanges = true });
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 255);
        Sleep(backend, control);

        control.ThrowOnSetSoftware = true;
        Assert.ThrowsAny<Exception>(() => backend.SetPwm(Fan1, 255));
        control.ThrowOnSetSoftware = false;
        backend.SetPwm(Fan1, 255);

        Assert.Equal((true, 100f), (control.RegisterManual, control.RegisterPercent));
    }

    [Fact]
    public void ACurveFan_GoesBackToTheFirmware_AndItsCurveWritesAgain()
    {
        var (lhm, control) = OneFan(new FakeLhmControl { ForwardsOnlyChanges = true });
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 128);
        float curve = control.RegisterPercent;

        Sleep(backend, control);
        backend.RestoreDefaults();
        Assert.False(control.RegisterManual);
        backend.SetPwm(Fan1, 128);

        Assert.Equal((true, curve), (control.RegisterManual, control.RegisterPercent));
    }
}
