// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.Versioning;
using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Hardware.Linux.Tests;

/// <summary>Noticing a suspend from the kernel's clocks, and what the backend writes after one.</summary>
[SupportedOSPlatform("linux")]
public class LinuxResumeTests
{
    private const long Second = 1_000_000_000;

    /// <summary>A clock whose next readings are given as (monotonic before, boot, monotonic after), in seconds.</summary>
    private static LinuxSleepClock Clock(params (double Before, double Boot, double After)?[] readings)
    {
        var queue = new Queue<(double Before, double Boot, double After)?>(readings);
        return new LinuxSleepClock(() => queue.Dequeue() is { } r
            ? new LinuxSleepClock.Reading((long)(r.Before * Second), (long)(r.Boot * Second), (long)(r.After * Second))
            : null);
    }

    [Fact]
    public void ASleep_IsReportedOnce()
    {
        LinuxSleepClock clock = Clock((10, 10, 10), (11, 11, 11), (12, 3612, 12), (13, 3613, 13));

        Assert.Equal([false, true, false], new[] { clock.Slept(), clock.Slept(), clock.Slept() });
    }

    [Fact]
    public void ASleepBeforeTheStart_IsNoResume()
    {
        LinuxSleepClock clock = Clock((10, 5010, 10), (11, 5011, 11));

        Assert.False(clock.Slept());
    }

    /// <summary>The thread held up between the reads widens the bounds; it must not look like a sleep.</summary>
    [Fact]
    public void AThreadHeldUpBetweenTheReads_IsNoSleep()
    {
        LinuxSleepClock clock = Clock((10, 10, 10), (11, 14, 14), (15, 15, 19), (20, 20, 20));

        Assert.Equal([false, false, false], new[] { clock.Slept(), clock.Slept(), clock.Slept() });
    }

    [Theory]
    [InlineData(11, 71, 11, true)]   // between the first monotonic read and the boot clock
    [InlineData(11, 11, 11, false)]  // after the boot clock: the next call says so
    public void ASleepBetweenTheReads_IsNotLost(double before, double boot, double after, bool atOnce)
    {
        LinuxSleepClock clock = Clock((10, 10, 10), (before, boot, after), (12, 72, 12));

        Assert.Equal((atOnce, !atOnce), (clock.Slept(), clock.Slept()));
    }

    [Fact]
    public void AClockThatFails_SaysNo_AndKeepsTheBaseline()
    {
        LinuxSleepClock clock = Clock((10, 10, 10), null, (12, 72, 12));

        Assert.False(clock.Slept());
        Assert.True(clock.Slept());
    }

    [Fact]
    public void TheKernelsClocks_CanBeRead_AndReportNoSleepNow()
    {
        if (!OperatingSystem.IsLinux())
            return;
        LinuxSleepClock.Reading reading = Assert.NotNull(LinuxSleepClock.ReadClocks());

        Assert.InRange(reading.MonotonicAfter, reading.MonotonicBefore, long.MaxValue);
        Assert.InRange(reading.Boot, reading.MonotonicBefore, long.MaxValue); // it counts the sleep on top
        Assert.False(new LinuxSleepClock().Slept());
    }

    private static string Chip(FakeSysfs rig, string hwmon, string chip, string pwm = "100")
    {
        string dir = Path.Combine(rig.HwmonRoot, hwmon);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "name"), chip);
        File.WriteAllText(Path.Combine(dir, "pwm1"), pwm);
        File.WriteAllText(Path.Combine(dir, "pwm1_enable"), "2");
        return dir;
    }

    private static LinuxSleepClock SleepsAtTheSecondLook() => Clock((10, 10, 10), (11, 3611, 11));

    /// <summary>
    /// A driver that reports manual from its cache while the chip lost it: the write after the resume sets manual again,
    /// although the last one was less than 30 s ago - a suspend does not count there. A held pump's too.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AfterAResume_TheFirstWrite_SetsManualAgain(bool pump)
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var rig = new FakeSysfs();
        string dir = Chip(rig, "hwmon0", "nct6776");
        string enable = Path.Combine(dir, "pwm1_enable");
        var id = new FanId("nct6776/pwm1");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot) { SleepClock = SleepsAtTheSecondLook(), Now = () => 1000 };
        PumpGuardFanController fans = PumpGuardFanController.Wrap(backend);
        if (pump)
            fans.SetPumps(new HashSet<string> { id.Value });
        fans.SetPwm(id, 128);

        Assert.True(backend.ResumedSinceLastCheck());
        fans.RestoreDefaults();
        Assert.Equal(pump ? "1" : "2", File.ReadAllText(enable));
        File.WriteAllText(enable, " 1\n"); // the driver's cache
        fans.SetPwm(id, 128);

        Assert.Equal("1", File.ReadAllText(enable));
        Assert.Equal("128", File.ReadAllText(Path.Combine(dir, "pwm1")));
    }

    /// <summary>
    /// The chips came back in another order: a rescan before the restore finds each one behind its new directory, so no
    /// write reaches the other's fan.
    /// </summary>
    [Fact]
    public void ChipsThatSwappedTheirDirectories_AreFoundAgain_BeforeAnythingIsWritten()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var rig = new FakeSysfs();
        string a = Chip(rig, "hwmon0", "nct6776");
        string b = Chip(rig, "hwmon1", "it8728");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot) { SleepClock = SleepsAtTheSecondLook() };
        backend.SetPwm(new FanId("nct6776/pwm1"), 128);
        Directory.Delete(a, recursive: true);
        Directory.Delete(b, recursive: true);
        Chip(rig, "hwmon0", "it8728");
        Chip(rig, "hwmon1", "nct6776");

        Assert.True(backend.ResumedSinceLastCheck());
        Assert.NotNull(backend.Rescan());
        backend.RestoreDefaults();
        backend.SetPwm(new FanId("nct6776/pwm1"), 77);

        Assert.Empty(backend.LastRestoreProblems);
        Assert.Equal("77", File.ReadAllText(Path.Combine(rig.HwmonRoot, "hwmon1", "pwm1")));
        Assert.NotEqual("77", File.ReadAllText(Path.Combine(rig.HwmonRoot, "hwmon0", "pwm1")));
        Assert.Equal("2", File.ReadAllText(Path.Combine(rig.HwmonRoot, "hwmon0", "pwm1_enable")));
    }
}
