// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

/// <summary>
/// A channel with a writable PWM but no auto mode (no pwmN_enable, e.g. dell_smm_hwmon): setting auto always fails.
/// The loop hands back a fan it drove at full speed - once per hand-back, as RestoreDefaults does - and does not
/// write a fan it has not driven (the daemon's start-up RestoreDefaults has set such a channel to full speed already).
/// </summary>
public class ControlLoopNoAutoModeTests
{
    private static CurveConfig Curve(bool enabled) => new()
    {
        Id = "c",
        Name = "c",
        SourceSensorIds = new[] { "t" },
        SmoothingSeconds = 0,
        Enabled = enabled,
        Points = new[] { new CurvePoint(30, 0), new CurvePoint(80, 100) },
    };

    private static AppConfig WithCurve(bool enabled) => new()
    {
        FailSafeTempC = 90,
        Curves = new[] { Curve(enabled) },
        Fans = new[] { new FanConfig { FanId = "f", AssignedCurveId = "c" } },
    };

    private static FakeHardware Hw(bool autoMode)
    {
        var hw = new FakeHardware { ThrowOnSetMode = !autoMode };
        hw.AddTempSensor("t", 60);                      // 60 % → pwm 153
        hw.AddFan("f");
        return hw;
    }

    private static int FullSpeedWrites(FakeHardware hw) => hw.Writes.Count(w => w == ("f", (byte)255));

    private static AppConfig EntryWithoutCurve(bool pump = false) =>
        new() { FailSafeTempC = 90, Fans = new[] { new FanConfig { FanId = "f", IsPump = pump } } };

    [Fact]
    public void NeverDriven_WithoutCurve_IsNeverWritten()
    {
        var hw = Hw(autoMode: false);
        var loop = new ControlLoop(hw, hw);
        var config = new AppConfig { FailSafeTempC = 90, Fans = new[] { new FanConfig { FanId = "f" } } };

        for (int i = 0; i < 5; i++)
        {
            FanAction a = Assert.Single(loop.Tick(config).Actions);
            Assert.Equal(FanActionKind.Skipped, a.Kind);   // not Failed: no warning flood either
            Assert.Equal(FanControlState.HardwareAuto, a.State);
        }
        Assert.Empty(hw.Writes);                           // not rewritten tick after tick
    }

    [Fact]
    public void NeverDriven_ABackendThatKeepsItAtFullSpeed_IsReportedAsFullSpeed()
    {
        // A mode-group member another member keeps manual: the backend set full speed, so the loop can say so. A plain
        // NotSupportedException (above) is not proof - the restore that set full speed may have failed since.
        var hw = Hw(autoMode: true);
        hw.KeepAtFullSpeedOnAuto = true;
        var loop = new ControlLoop(hw, hw);
        var config = new AppConfig { FailSafeTempC = 90, Fans = new[] { new FanConfig { FanId = "f" } } };

        FanAction a = Assert.Single(loop.Tick(config).Actions);

        Assert.Equal((FanActionKind.Skipped, FanControlState.FullSpeed), (a.Kind, a.State));
        Assert.Contains("kept at full speed", a.Note);
        Assert.Empty(hw.Writes);                           // the backend wrote it; the loop adds nothing
    }

    [Fact]
    public void CurveSwitchedOff_HandsBackAtFullSpeedOnce_AgainAfterDrivingAgain()
    {
        var hw = Hw(autoMode: false);
        var loop = new ControlLoop(hw, hw);
        loop.Tick(WithCurve(enabled: true));
        Assert.Equal(("f", (byte)153), Assert.Single(hw.Writes));

        loop.ConfigChanged();                               // as the daemon does on the config change
        FanAction handBack = Assert.Single(loop.Tick(WithCurve(enabled: false)).Actions);
        for (int i = 0; i < 3; i++)
            Assert.Equal(FanControlState.FullSpeed, Assert.Single(loop.Tick(WithCurve(enabled: false)).Actions).State);

        Assert.Equal(FanActionKind.FullSpeed, handBack.Kind);
        Assert.Equal((FanControlState.FullSpeed, "c"), (handBack.State, handBack.CurveId));
        Assert.Equal(1, FullSpeedWrites(hw));              // once, not every tick
        Assert.Equal(2, hw.Writes.Count);

        loop.ResetFilters();                               // driven again → handed back again
        loop.Tick(WithCurve(enabled: true));
        loop.ResetFilters();
        loop.Tick(WithCurve(enabled: false));
        loop.Tick(WithCurve(enabled: false));

        Assert.Equal(2, FullSpeedWrites(hw));
    }

    [Fact]
    public void ManualRelease_HandsBackAtFullSpeedOnce()
    {
        var hw = Hw(autoMode: false);
        var loop = new ControlLoop(hw, hw);
        var noFans = new AppConfig { FailSafeTempC = 90 };
        loop.SetManualOverride("f", 0);
        loop.Tick(noFans);

        loop.SetManualOverride("f", null);
        Assert.Equal(FanActionKind.FullSpeed, Assert.Single(loop.Tick(noFans).Actions).Kind);
        for (int i = 0; i < 3; i++)
            Assert.Empty(loop.Tick(noFans).Actions);      // no longer tracked: no retry

        Assert.Equal(new[] { ("f", (byte)0), ("f", (byte)255) }, hw.Writes);
    }

    [Fact]
    public void AfterAFailSafe_TheRestoreWasTheHandBack()
    {
        // RestoreDefaults already put the channel to full speed - the loop does not write it again.
        var hw = Hw(autoMode: false);
        var loop = new ControlLoop(hw, hw);
        loop.Tick(WithCurve(enabled: true));
        hw.Values["t"] = 95;
        Assert.True(loop.Tick(WithCurve(enabled: true)).FailSafeTriggered);

        hw.Values["t"] = 60;
        FanAction after = Assert.Single(loop.Tick(WithCurve(enabled: false)).Actions);

        Assert.Equal(0, FullSpeedWrites(hw));
        Assert.Equal(FanControlState.HardwareAuto, after.State); // the restore's full speed is not confirmed
    }

    /// <summary>A loop that drove "f" and handed it back at full speed - reported as such.</summary>
    private static ControlLoop HandedBackAtFullSpeed(FakeHardware hw)
    {
        var loop = new ControlLoop(hw, hw);
        loop.Tick(WithCurve(enabled: true));
        loop.ResetFilters();
        Assert.Equal(FanControlState.FullSpeed, Assert.Single(loop.Tick(WithCurve(enabled: false)).Actions).State);
        Assert.Equal(FanControlState.FullSpeed, Assert.Single(loop.Tick(WithCurve(enabled: false)).Actions).State);
        return loop;
    }

    private static FanControlState StateAfterATick(ControlLoop loop) =>
        Assert.Single(loop.Tick(WithCurve(enabled: false)).Actions).State;

    // The loop's own full-speed write is known; what anything else wrote since - a restore, an owner, a device that came
    // back, a write that failed - is not.

    [Fact]
    public void AfterTheHandBack_ADeviceThatCameBack_IsHandedBackAtFullSpeedAgain()
    {
        var hw = Hw(autoMode: false);
        ControlLoop loop = HandedBackAtFullSpeed(hw);
        Assert.Equal(1, FullSpeedWrites(hw));

        loop.ChannelAppeared("f", stateUnknown: true);                         // the daemon's answer to a channel that came back

        // The earlier full speed says nothing about the device now - the loop writes it again and reports its own write.
        Assert.Equal(FanControlState.FullSpeed, StateAfterATick(loop));
        Assert.Equal(FanControlState.FullSpeed, StateAfterATick(loop));
        Assert.Equal(2, FullSpeedWrites(hw));              // once more, not every tick
    }

    // Hotplug: a channel with a config entry but no curve that went away and came back would otherwise keep whatever
    // state it powered up in - the loop had not driven it, so a channel without an auto mode was never written.

    [Fact]
    public void NeverDriven_WithoutCurve_ThatCameBack_IsHandedBackAtFullSpeedOnce()
    {
        var hw = Hw(autoMode: false);
        var loop = new ControlLoop(hw, hw);
        AppConfig config = EntryWithoutCurve();
        loop.Tick(config);
        Assert.Empty(hw.Writes);

        loop.ChannelAppeared("f", stateUnknown: true);
        FanAction handBack = Assert.Single(loop.Tick(config).Actions);
        for (int i = 0; i < 3; i++)
            Assert.Equal(FanControlState.FullSpeed, Assert.Single(loop.Tick(config).Actions).State);

        Assert.Equal((FanActionKind.FullSpeed, FanControlState.FullSpeed), (handBack.Kind, handBack.State));
        Assert.Equal(new[] { ("f", (byte)255) }, hw.Writes);
    }

    [Fact]
    public void NeverDriven_WithAutoMode_ThatCameBack_IsSetToAuto_NotFullSpeed()
    {
        var hw = Hw(autoMode: true);
        var loop = new ControlLoop(hw, hw);
        AppConfig config = EntryWithoutCurve();

        loop.ChannelAppeared("f", stateUnknown: true);
        FanAction a = Assert.Single(loop.Tick(config).Actions);

        Assert.Equal(FanControlState.HardwareAuto, a.State);
        Assert.Empty(hw.Writes);
        Assert.Contains(("f", FanMode.Auto), hw.ModeWrites);
    }

    [Fact]
    public void AReadOnlyChannelThatCameBack_IsNotWritten_AndDoesNotArmTheBlindWatchdog()
    {
        var hw = new FakeHardware { ThrowOnSetMode = true };
        hw.AddTempSensor("t", double.NaN);                 // nothing readable
        hw.AddFan("f", canControl: false);
        var loop = new ControlLoop(hw, hw);
        AppConfig config = EntryWithoutCurve();

        loop.ChannelAppeared("f", stateUnknown: true);
        for (int i = 0; i < 10; i++)
            Assert.False(loop.Tick(config).FailSafeTriggered); // the loop controls nothing - blind is no reason here

        Assert.Empty(hw.Writes);
    }

    [Fact]
    public void AChannelTheBackendKnowsUntouched_IsLeftAsItIs()
    {
        // Windows: a channel LHM lists late was never written - like at the start, one without an auto mode stays as it is.
        var hw = Hw(autoMode: false);
        var loop = new ControlLoop(hw, hw);

        loop.ChannelAppeared("f", stateUnknown: false);
        for (int i = 0; i < 3; i++)
            Assert.Equal(FanControlState.HardwareAuto, Assert.Single(loop.Tick(EntryWithoutCurve()).Actions).State);

        Assert.Empty(hw.Writes);
    }

    [Fact]
    public void ACurveThatIsSwitchedOff_DoesNotDriveAChannelThatCameBack_ItIsHandedBackOnce()
    {
        var hw = Hw(autoMode: false);
        var loop = new ControlLoop(hw, hw);

        loop.ChannelAppeared("f", stateUnknown: true);
        for (int i = 0; i < 3; i++)
            loop.Tick(WithCurve(enabled: false));

        Assert.Equal(new[] { ("f", (byte)255) }, hw.Writes);
    }

    [Fact]
    public void WhileAnOwnerDrivesIt_AChannelThatCameBack_IsNotWritten_ThenHandedBackOnce()
    {
        var hw = Hw(autoMode: false);
        var loop = new ControlLoop(hw, hw);
        loop.Suspend("f", FanControlState.Calibrating);

        loop.ChannelAppeared("f", stateUnknown: true);
        loop.Tick(EntryWithoutCurve());
        Assert.Empty(hw.Writes);

        loop.Resume("f");
        for (int i = 0; i < 3; i++)
            loop.Tick(EntryWithoutCurve());

        Assert.Equal(new[] { ("f", (byte)255) }, hw.Writes);
    }

    [Fact]
    public void APumpThatCameBack_StaysAtFullSpeed_EveryTick_NeverAuto()
    {
        var hw = Hw(autoMode: true);
        var loop = new ControlLoop(hw, hw);

        loop.ChannelAppeared("f", stateUnknown: true);
        for (int i = 0; i < 3; i++)
            loop.Tick(EntryWithoutCurve(pump: true));

        Assert.Equal(3, FullSpeedWrites(hw));
        Assert.DoesNotContain(hw.ModeWrites, w => w.Mode == FanMode.Auto);
    }

    [Fact]
    public void ATransientAutoFailure_OnAChannelThatCameBack_GivesFullSpeed_AndAutoIsTriedAgain()
    {
        var hw = Hw(autoMode: true);
        hw.FailSetModeTransiently = true;
        var loop = new ControlLoop(hw, hw);

        loop.ChannelAppeared("f", stateUnknown: true);
        Assert.Equal(FanActionKind.FullSpeed, Assert.Single(loop.Tick(EntryWithoutCurve()).Actions).Kind);
        hw.FailSetModeTransiently = false;
        Assert.Equal(FanControlState.HardwareAuto, Assert.Single(loop.Tick(EntryWithoutCurve()).Actions).State);
        loop.Tick(EntryWithoutCurve());

        Assert.Equal(1, FullSpeedWrites(hw));
        Assert.Contains(("f", FanMode.Auto), hw.ModeWrites);
    }

    [Fact]
    public void AFailSafe_RightAfterAChannelAppeared_IsItsHandBack()
    {
        var hw = Hw(autoMode: false);
        var loop = new ControlLoop(hw, hw);

        loop.ChannelAppeared("f", stateUnknown: true);
        hw.Values["t"] = 95;
        Assert.True(loop.Tick(EntryWithoutCurve()).FailSafeTriggered);
        hw.Values["t"] = 60;
        for (int i = 0; i < 3; i++)
            loop.Tick(EntryWithoutCurve());

        Assert.Equal(1, hw.RestoreCount);
        Assert.Empty(hw.Writes);                           // the restore put it to full speed; the loop adds nothing
    }

    [Fact]
    public void AfterTheHandBack_AnOwnersRelease_EndsTheFullSpeedReport()
    {
        var hw = Hw(autoMode: false);
        ControlLoop loop = HandedBackAtFullSpeed(hw);

        loop.Suspend("f", FanControlState.Calibrating);   // an owner writes the fan, then gives it back
        loop.Resume("f");

        Assert.Equal(FanControlState.HardwareAuto, StateAfterATick(loop));
    }

    [Fact]
    public void AfterTheHandBack_AFailSafe_EndsTheFullSpeedReport()
    {
        var hw = Hw(autoMode: false);
        ControlLoop loop = HandedBackAtFullSpeed(hw);

        hw.Values["t"] = 95;
        Assert.True(loop.Tick(WithCurve(enabled: false)).FailSafeTriggered);
        hw.Values["t"] = 60;

        Assert.Equal(FanControlState.HardwareAuto, StateAfterATick(loop));
    }

    [Fact]
    public void AfterTheHandBack_AWriteThatFailed_EndsTheFullSpeedReport()
    {
        var hw = Hw(autoMode: false);
        ControlLoop loop = HandedBackAtFullSpeed(hw);
        hw.ThrowOnSetPwm = true;

        loop.ResetFilters();
        Assert.Equal(FanControlState.Failed, Assert.Single(loop.Tick(WithCurve(enabled: true)).Actions).State);
        loop.ResetFilters();

        Assert.Equal(FanControlState.HardwareAuto, StateAfterATick(loop)); // the fan holds whatever the hardware has
    }

    [Fact]
    public void AfterTheHandBack_AnAutoThatFailsOtherwise_EndsTheFullSpeedReport()
    {
        var hw = Hw(autoMode: false);
        ControlLoop loop = HandedBackAtFullSpeed(hw);
        hw.ThrowOnSetMode = false;
        hw.FailSetModeTransiently = true;                  // e.g. the device went away: its state is unknown

        Assert.Equal(FanControlState.HardwareAuto, StateAfterATick(loop));

        hw.FailSetModeTransiently = false;
        hw.ThrowOnSetMode = true;
        Assert.Equal(FanControlState.HardwareAuto, StateAfterATick(loop)); // and stays unknown
    }

    [Fact]
    public void ChannelWithAutoMode_IsSetToAutoEveryTick_NeverToFullSpeed()
    {
        var hw = Hw(autoMode: true);
        var loop = new ControlLoop(hw, hw);
        loop.Tick(WithCurve(enabled: true));

        loop.ResetFilters();
        for (int i = 0; i < 3; i++)
            loop.Tick(WithCurve(enabled: false));

        Assert.Equal(3, hw.ModeWrites.Count(m => m == ("f", FanMode.Auto)));
        Assert.Equal(0, FullSpeedWrites(hw));
    }

    [Fact]
    public void TransientAutoFailure_GivesFullSpeed_AndRetriesAutoNextTick()
    {
        // The channel has pwm_enable; setting auto fails once (EIO). Full speed meanwhile - but the fan is not written
        // off as "no auto mode": auto is retried and taken as soon as it works.
        var hw = Hw(autoMode: true);
        var loop = new ControlLoop(hw, hw);
        loop.Tick(WithCurve(enabled: true));

        loop.ResetFilters();
        hw.FailSetModeTransiently = true;
        Assert.Equal(FanActionKind.FullSpeed, Assert.Single(loop.Tick(WithCurve(enabled: false)).Actions).Kind);
        Assert.Equal(1, FullSpeedWrites(hw));

        hw.FailSetModeTransiently = false;
        loop.Tick(WithCurve(enabled: false));
        Assert.Equal(("f", FanMode.Auto), Assert.Single(hw.ModeWrites));

        loop.Tick(WithCurve(enabled: false));
        Assert.Equal(1, FullSpeedWrites(hw));              // handed back for good now
    }

    [Fact]
    public void TransientAutoFailure_AfterManualRelease_KeepsTheFanTracked()
    {
        var hw = Hw(autoMode: true);
        var loop = new ControlLoop(hw, hw);
        var noFans = new AppConfig { FailSafeTempC = 90 };
        loop.SetManualOverride("f", 0);
        loop.Tick(noFans);

        loop.SetManualOverride("f", null);
        hw.FailSetModeTransiently = true;
        loop.Tick(noFans);                                 // full speed meanwhile
        hw.FailSetModeTransiently = false;
        loop.Tick(noFans);                                 // retried: now on auto

        Assert.Equal(new[] { ("f", (byte)0), ("f", (byte)255) }, hw.Writes);
        Assert.Equal(("f", FanMode.Auto), Assert.Single(hw.ModeWrites));
        Assert.Empty(loop.Tick(noFans).Actions);           // and left alone after that
    }

    [Fact]
    public void BlindDetection_StaysOn_WhileADrivenFanIsNotHandedBack()
    {
        // The fan was driven by a curve and has none now; handing it back keeps failing (no auto mode, full speed
        // rejected). Nothing else is controlled - the blind watchdog must still count.
        var hw = Hw(autoMode: false);
        var loop = new ControlLoop(hw, hw);
        loop.Tick(WithCurve(enabled: true));

        hw.ThrowOnSetPwm = true;
        hw.Values["t"] = double.NaN;
        var unassigned = new AppConfig { FailSafeTempC = 90, Fans = new[] { new FanConfig { FanId = "f" } } };
        Assert.Equal(FanControlState.Failed, Assert.Single(loop.Tick(unassigned).Actions).State);
        Assert.False(loop.Tick(unassigned).FailSafeTriggered);
        ControlTick tick = loop.Tick(unassigned);

        Assert.True(tick.FailSafeTriggered);
        Assert.Equal(FailSafeState.Blind, tick.FailSafe);
    }
}
