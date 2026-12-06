// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Hardware.Windows.Lhm;

namespace LinFan.Hardware.Windows.Tests;

/// <summary>
/// Hand-backs LHM 0.9.6 does not verify: a SetDefault() that silently does nothing (W836XX, a busy ISA bus), USB fan
/// controllers whose SetDefault() sends a fixed value, controls LinFan does not drive (AMD GPU, ARCTIC), and a read-only
/// process that must not touch anything. Without markers; the crash-marker side is in <see cref="WindowsLhmRestoreMarkerTests"/>.
/// </summary>
public sealed class WindowsLhmHandBackTests
{
    private static readonly FanId Fan1 = new("io/control/1");

    private static (FakeLhmComputer Lhm, FakeLhmControl Control) OneFan(
        FakeLhmControl control, LhmHardwareType type = LhmHardwareType.SuperIO, string hardware = "SuperIO")
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable(Fan1.Value, "Fan Control #1", hardware, control, type));
        return (lhm, control);
    }

    private static FakeLhmControl UsbController() => new() { FixedDefaultPercent = 40f };

    /// <summary>The call a curve write of <paramref name="value"/> makes on a Super-I/O channel.</summary>
    private static string SoftwareWrite(byte value) =>
        $"SetSoftware({WindowsLhmBackend.ToPercent(value, LhmHardwareType.SuperIO).ToString(System.Globalization.CultureInfo.InvariantCulture)})";

    // --- 100 % before SetDefault() -----------------------------------------------------------

    [Fact]
    public void ASilentHandBack_LeavesAWrittenFanAtFullSpeed_OnRestore()
    {
        var (lhm, control) = OneFan(new FakeLhmControl { SilentHandBack = true });
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 51); // 20 %

        backend.RestoreDefaults();

        Assert.Equal(1, control.SetDefaultCalls);
        Assert.Equal(LhmControlMode.Default, control.Mode); // LHM's flag claims auto ...
        Assert.True(control.RegisterManual);                 // ... while the chip stays manual
        Assert.Equal(100f, control.RegisterPercent);         // at full speed, not at the 20 % of the curve
    }

    [Fact]
    public void ASilentHandBack_LeavesAWrittenFanAtFullSpeed_OnDispose()
    {
        var (lhm, control) = OneFan(new FakeLhmControl { SilentHandBack = true });
        var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 51);

        backend.Dispose();

        Assert.True(control.RegisterManual);
        Assert.Equal(100f, control.RegisterPercent);
    }

    [Fact]
    public void ASilentHandBack_LeavesAWrittenFanAtFullSpeed_OnSetModeAuto()
    {
        var (lhm, control) = OneFan(new FakeLhmControl { SilentHandBack = true });
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 51);

        backend.SetMode(Fan1, FanMode.Auto);

        Assert.Equal(100f, control.RegisterPercent);
    }

    [Fact]
    public void AHandBack_ThatWorks_EndsOnFirmwareAuto_AfterTheFullSpeedWrite()
    {
        var (lhm, control) = OneFan(new FakeLhmControl());
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 51);

        backend.RestoreDefaults();

        Assert.False(control.RegisterManual); // LHM wrote back the state saved before LinFan's first write
        Assert.Equal(2, control.SetSoftwareCalls);
    }

    // --- Windows shutting down: no 100 % before SetDefault() ---------------------------------

    [Fact]
    public void AtSystemShutdown_TheHandBack_SkipsTheFullSpeedWrite()
    {
        var (lhm, control) = OneFan(new FakeLhmControl());
        var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 51);

        backend.SystemShuttingDown();
        backend.RestoreDefaults();
        backend.Dispose();

        Assert.Equal([SoftwareWrite(51), "SetDefault"], control.Calls.Take(2));
        Assert.Equal(1, control.SetSoftwareCalls);
        Assert.False(control.RegisterManual);
    }

    [Fact]
    public void AtSystemShutdown_SetModeAuto_SkipsTheFullSpeedWrite()
    {
        var (lhm, control) = OneFan(new FakeLhmControl());
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 51);

        backend.SystemShuttingDown();
        backend.SetMode(Fan1, FanMode.Auto);

        Assert.Equal(1, control.SetSoftwareCalls);
        Assert.False(control.RegisterManual);
    }

    [Fact]
    public void AtSystemShutdown_AThrowingSetDefault_StillFallsBackToFullSpeed()
    {
        var (lhm, control) = OneFan(new FakeLhmControl { ThrowOnSetDefault = true });
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 51);

        backend.SystemShuttingDown();
        backend.RestoreDefaults();

        Assert.True(control.RegisterManual);
        Assert.Equal(100f, control.RegisterPercent);
    }

    [Fact]
    public void AtSystemShutdown_AFlagLeftOnSoftware_StillFallsBackToFullSpeed()
    {
        var (lhm, control) = OneFan(new FakeLhmControl { IgnoreSetDefault = true });
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 51);

        backend.SystemShuttingDown();
        backend.RestoreDefaults();

        Assert.True(control.RegisterManual);
        Assert.Equal(100f, control.RegisterPercent);
    }

    [Fact]
    public void AtSystemShutdown_AWrittenUsbController_StillGoesToFullSpeed()
    {
        var (lhm, control) = OneFan(UsbController(), LhmHardwareType.Other, "NZXT GRID+ V3");
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 51);

        backend.SystemShuttingDown();
        backend.RestoreDefaults();

        Assert.Equal(0, control.SetDefaultCalls);
        Assert.Equal(100f, control.RegisterPercent);
    }

    [Fact]
    public void AtSystemShutdown_AWrittenChannelOfAnAffectedChip_StillGoesToFullSpeed()
    {
        var control = new FakeLhmControl { Nct668xRestoreBug = true };
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("/lpc/nct6687d/0/control/1", "Fan #1", "Nuvoton NCT6687D", control));
        using var backend = new WindowsLhmBackend(lhm);
        var id = backend.DiscoverFans().Single().Id;
        backend.SetPwm(id, 51);

        backend.SystemShuttingDown();
        backend.RestoreDefaults();

        Assert.True(control.RegisterManual);
        Assert.Equal(100f, control.RegisterPercent);
    }

    [Fact]
    public void AChannelThisProcessNeverWrote_GetsNoFullSpeedWrite_BeforeSetDefault()
    {
        var (lhm, control) = OneFan(new FakeLhmControl());
        using var backend = new WindowsLhmBackend(lhm);

        backend.RestoreDefaults();
        backend.SetMode(Fan1, FanMode.Auto);

        Assert.Equal(0, control.SetSoftwareCalls);
        Assert.Equal(2, control.SetDefaultCalls);
    }

    [Fact]
    public void SetModeAuto_EveryTick_WritesFullSpeedOnlyOnce()
    {
        var (lhm, control) = OneFan(new FakeLhmControl());
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 51);

        for (int tick = 0; tick < 3; tick++)
            backend.SetMode(Fan1, FanMode.Auto);

        Assert.Equal(2, control.SetSoftwareCalls); // the curve write and one full-speed write before the hand-back
    }

    [Fact]
    public void AFailingFullSpeedWrite_StillLeadsToSetDefault()
    {
        var (lhm, control) = OneFan(new FakeLhmControl());
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 51);
        control.ThrowOnSetSoftware = true;

        backend.SetMode(Fan1, FanMode.Auto);

        Assert.Equal(1, control.SetDefaultCalls);
        Assert.False(control.RegisterManual);
    }

    [Fact]
    public void AFailingFullSpeedWrite_InTheRestore_StillLeadsToSetDefault()
    {
        var (lhm, control) = OneFan(new FakeLhmControl());
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 51);
        control.ThrowOnSetSoftware = true;

        backend.RestoreDefaults();

        Assert.Equal(1, control.SetDefaultCalls);
        Assert.False(control.RegisterManual);
    }

    [Fact]
    public void AnUnreadableMode_GetsTheFullSpeedWriteBeforeSetDefault_OnlyOnAWrittenChannel()
    {
        var written = new FakeLhmControl();
        var neverWritten = new FakeLhmControl();
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable(Fan1.Value, "Fan Control #1", "SuperIO", written));
        lhm.Add(FakeLhmSensor.Controllable("io/control/2", "Fan Control #2", "SuperIO", neverWritten));
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 51);
        written.ThrowOnRead = true;
        neverWritten.ThrowOnRead = true;

        backend.RestoreDefaults();

        Assert.Equal([SoftwareWrite(51), "SetSoftware(100)", "SetDefault"], written.Calls.Take(3));
        Assert.Equal("SetDefault", neverWritten.Calls[0]);
    }

    [Fact]
    public void AnAffectedChipsNeverWrittenChannel_GetsNoFullSpeedWriteBeforeSetDefault_EvenWithAnUnreadableMode()
    {
        var control = new FakeLhmControl { Nct668xRestoreBug = true };
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("/lpc/nct6687d/0/control/1", "Fan #1", "Nuvoton NCT6687D", control));
        using var backend = new WindowsLhmBackend(lhm);
        control.ThrowOnRead = true;

        backend.SetMode(new FanId("/lpc/nct6687d/0/control/1"), FanMode.Auto);

        Assert.Equal(["SetDefault"], control.Calls); // a first write would arm LHM's faulty restore
    }

    [Fact]
    public void AW836xChannel_Written_GoesToFullSpeed_WithoutSetDefault_AndLhmStaysOpen()
    {
        const string w836 = "/lpc/w83627dhg/0/control/1";
        var control = new FakeLhmControl { SilentHandBack = true };
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable(w836, "Fan #1", "Winbond W83627DHG", control));
        var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(new FanId(w836), 51);

        Assert.Throws<KeptAtFullSpeedException>(() => backend.SetMode(new FanId(w836), FanMode.Auto));
        backend.Dispose();

        Assert.Equal(0, control.SetDefaultCalls);
        Assert.Equal(100f, control.RegisterPercent);
        Assert.False(lhm.Disposed);
    }

    [Fact]
    public void SetModeManual_OnAChannelOutsideSoftwareMode_WritesFullSpeed_NotLhmsInitialZero()
    {
        var (lhm, control) = OneFan(new FakeLhmControl());
        using var backend = new WindowsLhmBackend(lhm);

        backend.SetMode(Fan1, FanMode.Manual);

        Assert.Equal(100f, control.RegisterPercent);
    }

    [Fact]
    public void SetModeManual_OnAChannelInSoftwareMode_KeepsItsValue()
    {
        var (lhm, control) = OneFan(new FakeLhmControl());
        using var backend = new WindowsLhmBackend(lhm);
        backend.SetPwm(Fan1, 51);

        backend.SetMode(Fan1, FanMode.Manual);

        Assert.Equal(WindowsLhmBackend.ToPercent(51, LhmHardwareType.SuperIO), control.RegisterPercent);
    }

    // --- A read-only process ---------------------------------------------------------------

    [Fact]
    public void AReadOnlyProcess_WithoutMarker_HandsNothingBack_OnDispose()
    {
        var (lhm, control) = OneFan(new FakeLhmControl());
        var backend = new WindowsLhmBackend(lhm); // no marker: a non-elevated or dry-run instance
        _ = backend.DiscoverFans();
        _ = backend.GetMode(Fan1);

        backend.Dispose();

        Assert.Equal(0, control.SetDefaultCalls);
        Assert.Equal(0, control.SetSoftwareCalls);
        Assert.True(lhm.Disposed);
    }

    // --- USB fan controllers without an automatic mode ----------------------------------------

    [Fact]
    public void AUsbController_NeverWritten_IsLeftAsItIs_ByRestoreAndDispose()
    {
        var (lhm, control) = OneFan(UsbController(), LhmHardwareType.Other, "NZXT GRID+ V3");
        var backend = new WindowsLhmBackend(lhm);

        backend.RestoreDefaults();
        backend.Dispose();

        Assert.Equal(0, control.SetDefaultCalls); // it would have sent 40 %
        Assert.Equal(0, control.SetSoftwareCalls);
        Assert.False(control.RegisterManual);
    }

    [Fact]
    public void AUsbController_NeverWritten_SetModeAuto_RefusesWithoutWriting()
    {
        var (lhm, control) = OneFan(UsbController(), LhmHardwareType.Other, "NZXT GRID+ V3");
        using var backend = new WindowsLhmBackend(lhm);

        var ex = Assert.Throws<NotSupportedException>(() => backend.SetMode(Fan1, FanMode.Auto));

        Assert.IsNotType<KeptAtFullSpeedException>(ex); // nothing was set: the loop shows it as hardware auto
        Assert.Equal(0, control.SetDefaultCalls);
        Assert.Equal(0, control.SetSoftwareCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(FanMode.Manual)]
    public void AUsbController_Written_GoesToFullSpeed_OnEveryHandBack(FanMode? write)
    {
        var (lhm, control) = OneFan(UsbController(), LhmHardwareType.Other, "NZXT GRID+ V3");
        var backend = new WindowsLhmBackend(lhm);
        if (write is { } mode)
            backend.SetMode(Fan1, mode);
        backend.SetPwm(Fan1, 51);

        Assert.Throws<KeptAtFullSpeedException>(() => backend.SetMode(Fan1, FanMode.Auto));
        Assert.Equal(100f, control.RegisterPercent);

        backend.SetPwm(Fan1, 51);
        backend.RestoreDefaults();
        Assert.Equal(100f, control.RegisterPercent);

        backend.SetPwm(Fan1, 51);
        backend.Dispose();
        Assert.Equal(100f, control.RegisterPercent);
        Assert.Equal(0, control.SetDefaultCalls);
        Assert.False(lhm.Disposed); // LHM's Close() must not run over the 100 %
    }

    [Fact]
    public void AControlWithoutAutoMode_AddedByARescan_IsHandledTheSameWay()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/2", "Fan Control #2", "SuperIO", new FakeLhmControl()));
        using var backend = new WindowsLhmBackend(lhm);
        var control = UsbController();
        lhm.Add(FakeLhmSensor.Controllable(Fan1.Value, "Fan #1", "Razer PWM PC Fan Controller", control, LhmHardwareType.Other));

        Assert.Equal([Fan1], backend.Rescan()!.Appeared);
        backend.SetPwm(Fan1, 51);
        backend.RestoreDefaults();

        Assert.Equal(0, control.SetDefaultCalls);
        Assert.Equal(100f, control.RegisterPercent);
    }

    [Fact]
    public void AUsbController_Held_KeepsItsValue_AndLhmStaysOpen()
    {
        var (lhm, control) = OneFan(UsbController(), LhmHardwareType.Other, "Nzxt Kraken Z");
        var backend = new WindowsLhmBackend(lhm);
        backend.SetHeldChannels(new HashSet<string> { Fan1.Value });
        backend.SetPwm(Fan1, 204); // 80 %

        backend.RestoreDefaults();
        backend.Dispose();

        Assert.Equal(0, control.SetDefaultCalls);
        Assert.Equal(80f, control.RegisterPercent); // a held channel keeps its value
        Assert.False(lhm.Disposed);
    }

    [Fact]
    public void AUsbController_InLhmsList_KeepsLhmOpen_EvenInAReadOnlyProcess()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable("io/control/2", "Fan Control #2", "SuperIO", new FakeLhmControl()));
        lhm.Add(FakeLhmSensor.Controllable(Fan1.Value, "Fan #1", "NZXT GRID+ V3", UsbController(), LhmHardwareType.Other));
        var backend = new WindowsLhmBackend(lhm);

        backend.Dispose();

        Assert.False(lhm.Disposed); // a controller's own Close() may write its fans
    }

    [Fact]
    public void StartupWarning_NamesAUsbController_WithAControllableFan()
    {
        var (lhm, _) = OneFan(UsbController(), LhmHardwareType.Other, "Razer PWM PC Fan Controller");

        using var backend = new WindowsLhmBackend(lhm);

        string? warning = ((IBackendDiagnostics)backend).StartupWarning;
        Assert.NotNull(warning);
        Assert.StartsWith("Razer PWM PC Fan Controller: ", warning);
        Assert.Contains("no automatic mode", warning);
    }

    [Fact]
    public void StartupWarning_NamesAnAffectedChip_ThenAUsbController()
    {
        var lhm = new FakeLhmComputer();
        lhm.Add(FakeLhmSensor.Controllable(Fan1.Value, "Fan #1", "Razer PWM PC Fan Controller", UsbController(), LhmHardwareType.Other));
        lhm.Add(FakeLhmSensor.Controllable("/lpc/w83627ehf/0/control/1", "Fan #1", "Winbond W83627EHF", new FakeLhmControl()));

        using var backend = new WindowsLhmBackend(lhm);

        string warning = ((IBackendDiagnostics)backend).StartupWarning!;
        Assert.StartsWith("Winbond W83627EHF: ", warning);
        Assert.Contains(". Razer PWM PC Fan Controller: ", warning);
    }

    // --- Controls LinFan does not drive ------------------------------------------------------

    [Theory]
    [InlineData(true, "AMD Radeon RX 9070")]
    [InlineData(false, "ARCTIC Fan Controller")]
    public void AControlLinFanDoesNotDrive_IsReadOnly_AndNeverTouched(bool amdGpu, string hardware)
    {
        var type = amdGpu ? LhmHardwareType.GpuAmd : LhmHardwareType.Other;
        var (lhm, control) = OneFan(new FakeLhmControl { FixedDefaultPercent = 30f }, type, hardware);
        var backend = new WindowsLhmBackend(lhm);

        var fan = Assert.Single(backend.DiscoverFans());
        Assert.False(fan.CanControl);
        Assert.Equal(FanReadOnlyReason.NoControlInterface, fan.ReadOnlyReason);
        Assert.Throws<NotSupportedException>(() => backend.SetPwm(Fan1, 128));
        backend.RestoreDefaults();
        backend.Dispose();

        Assert.Equal(0, control.SetDefaultCalls);
        Assert.Equal(0, control.SetSoftwareCalls);
    }

    [Fact]
    public void AnArcticController_KeepsLhmOpen_ThoughLinFanShowsItReadOnly()
    {
        var (lhm, _) = OneFan(new FakeLhmControl { FixedDefaultPercent = 30f }, LhmHardwareType.Other, "ARCTIC Fan Controller");
        var backend = new WindowsLhmBackend(lhm);

        backend.Dispose();

        Assert.False(lhm.Disposed); // its Close() sends 30 % to every channel
    }

    [Fact]
    public void AnAmdGpuControl_DoesNotKeepLhmOpen()
    {
        var (lhm, _) = OneFan(new FakeLhmControl(), LhmHardwareType.GpuAmd, "AMD Radeon RX 9070");
        var backend = new WindowsLhmBackend(lhm);

        backend.Dispose();

        Assert.True(lhm.Disposed);
    }
}
