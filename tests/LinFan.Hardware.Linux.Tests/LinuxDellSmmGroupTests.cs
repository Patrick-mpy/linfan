// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Hardware.Linux.Tests;

/// <summary>
/// dell_smm with <c>auto_fan</c>: one write-only <c>pwm1_enable</c> switches every fan between BIOS control and manual.
/// The channels are one group - whole or not at all: a member LinFan does not drive is parked at full speed while the
/// group is manual, and the BIOS gets the group back only once no member is driven and none is held.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxDellSmmGroupTests : IDisposable
{
    private readonly FakeSysfs _rig = new();
    private readonly string _dir;
    private readonly LinuxHwmonBackend _backend;
    private long _now = 1_000_000;

    private static readonly FanId Pwm1 = new("dell_smm/pwm1");
    private static readonly FanId Pwm2 = new("dell_smm/pwm2");
    private static readonly FanId Pwm3 = new("dell_smm/pwm3");

    public LinuxDellSmmGroupTests()
    {
        _dir = _rig.ChipFromFixture("dell_smm_autofan");
        _backend = new LinuxHwmonBackend(_rig.HwmonRoot, _rig.ModuleRoot) { Now = () => _now };
    }

    public void Dispose()
    {
        _backend.Dispose();
        _rig.Dispose();
    }

    private string Read(string file)
    {
        string path = Path.Combine(_dir, file);
        UnixFileMode mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, mode | UnixFileMode.UserRead); // the test reads what a write-only file holds
        try { return File.ReadAllText(path).Trim(); }
        finally { File.SetUnixFileMode(path, mode); }
    }

    /// <summary>
    /// Makes every write to <paramref name="file"/> fail, root's included (CI runs the tests as root, which file modes do
    /// not stop): a link to <c>/dev/full</c> (ENOSPC), else a directory. The test must not read the file afterwards.
    /// </summary>
    private void Unwritable(string file)
    {
        string path = Path.Combine(_dir, file);
        File.Delete(path);
        if (File.Exists("/dev/full"))
            File.CreateSymbolicLink(path, "/dev/full");
        else
            Directory.CreateDirectory(path);
    }

    /// <summary>
    /// Makes the next write to <paramref name="file"/> hang until <see cref="Release"/>: a FIFO without a reader, like an
    /// SMM call that does not return. Its value cannot be read meanwhile.
    /// </summary>
    private void Hanging(string file)
    {
        string path = Path.Combine(_dir, file);
        File.Delete(path);
        Assert.Equal(0, mkfifo(path, 0b110_100_100));
    }

    /// <summary>Lets the write hanging on <paramref name="file"/> finish, then makes it a plain file holding 128 again.</summary>
    private void Release(string file)
    {
        string path = Path.Combine(_dir, file);
        string plain = path + ".plain";
        File.WriteAllText(plain, "128");
        var reader = Task.Run(() =>
        {
            using var fifo = new FileStream(path, FileMode.Open, FileAccess.Read);
            // Swapped while the FIFO has its reader: the next write could otherwise open it after the reader is gone, and
            // hang for good.
            File.Move(plain, path, overwrite: true);
            fifo.CopyTo(Stream.Null);
        });
        if (!reader.Wait(TimeSpan.FromSeconds(10)))
        {
            using (new FileStream(path, FileMode.Open, FileAccess.Write)) { } // frees the reader
            Assert.Fail("nothing was writing to the FIFO");
        }
    }

    /// <summary>
    /// Runs <paramref name="write"/> on a thread that stops in its first <see cref="LinuxHwmonBackend.Now"/> call - made
    /// under the group's gate - until the result is disposed: a holder stuck in an SMM call.
    /// </summary>
    private IDisposable HoldTheGroupWith(Action write)
    {
        var holding = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        Thread? holder = null;
        _backend.Now = () =>
        {
            if (Thread.CurrentThread == holder && !holding.IsSet)
            {
                holding.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
            return _now;
        };
        holder = new Thread(() =>
        {
            try { write(); }
            catch (Exception) { } // the holder's own outcome is not what these tests check
        });
        holder.IsBackground = true;
        holder.Start();
        Assert.True(holding.Wait(TimeSpan.FromSeconds(10)));
        return new GroupHold(holding, release, holder);
    }

    private sealed class GroupHold(ManualResetEventSlim holding, ManualResetEventSlim release, Thread holder) : IDisposable
    {
        public void Dispose()
        {
            release.Set();
            Assert.True(holder.Join(TimeSpan.FromSeconds(10)), "the holder did not finish");
            holding.Dispose();
            release.Dispose();
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int mkfifo(string pathname, uint mode);

    private void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            Thread.Sleep(10);
        }
    }

    private void Set(string file, string value)
    {
        string path = Path.Combine(_dir, file);
        UnixFileMode mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, mode | UnixFileMode.UserWrite);
        File.WriteAllText(path, value);
        File.SetUnixFileMode(path, mode);
    }

    [Fact]
    public void EveryChannel_IsControllable_ThroughTheSharedEnable()
    {
        Assert.All(_backend.DiscoverFans(), f => Assert.True(f.CanControl));

        _backend.SetPwm(Pwm2, 100);

        Assert.Equal("1", Read("pwm1_enable"));
        Assert.Equal("100", Read("pwm2"));
    }

    [Fact]
    public void TheMembersNotDriven_AreParkedAtFullSpeed()
    {
        // pwm1_enable = 1 made them manual too: left alone they would sit on the BIOS's last value, unregulated.
        _backend.SetPwm(Pwm2, 100);

        Assert.Equal("255", Read("pwm1"));
        Assert.Equal("255", Read("pwm3"));
    }

    [Fact]
    public void TheGroup_GoesBackToTheBios_OnlyWithItsLastDrivenMember()
    {
        _backend.SetPwm(Pwm1, 80);
        _backend.SetPwm(Pwm2, 100);

        Assert.Throws<KeptAtFullSpeedException>(() => _backend.SetMode(Pwm2, FanMode.Auto)); // not auto: full speed
        Assert.Equal("1", Read("pwm1_enable"));             // pwm1 still runs its curve
        Assert.Equal("255", Read("pwm2"));                  // parked meanwhile

        _backend.SetMode(Pwm1, FanMode.Auto);
        Assert.Equal("2", Read("pwm1_enable"));
    }

    [Fact]
    public void Restore_HandsTheWholeGroupBack()
    {
        _backend.SetPwm(Pwm1, 80);
        _backend.SetPwm(Pwm3, 60);

        _backend.RestoreDefaults();

        Assert.Equal("2", Read("pwm1_enable"));
        Assert.Empty(_backend.LastRestoreProblems);
    }

    [Fact]
    public void AHeldMember_KeepsTheGroupManual_AndItsSiblingsAtFullSpeed()
    {
        // A pump on one header: enable 2 would give it to the BIOS as well.
        _backend.SetHeldChannels(new HashSet<string> { Pwm1.Value });
        _backend.SetPwm(Pwm1, 200);
        _backend.SetPwm(Pwm2, 90);

        _backend.RestoreDefaults();

        Assert.Equal("1", Read("pwm1_enable"));
        Assert.Equal("200", Read("pwm1"));
        Assert.Equal("255", Read("pwm2"));
        Assert.Equal("255", Read("pwm3"));
    }

    [Fact]
    public void AHeldMemberNeverWritten_StillKeepsTheSiblingsFromHandingTheGroupBack()
    {
        // The CLI restore behind ExecStopPost=: a new process that wrote nothing, the pump's ids from the config.
        _backend.SetHeldChannels(new HashSet<string> { Pwm1.Value });
        Set("pwm1_enable", "1");

        _backend.RestoreDefaults();

        Assert.Equal("1", Read("pwm1_enable"));
        Assert.Equal("255", Read("pwm2"));
    }

    [Fact]
    public void ASetModeAuto_OnAParkedMember_IsNotWrittenEveryTick()
    {
        _backend.SetPwm(Pwm2, 100);
        Set("pwm1", "77");                                  // marks whether it is written again

        Assert.Throws<KeptAtFullSpeedException>(() => _backend.SetMode(Pwm1, FanMode.Auto));
        Assert.Equal("77", Read("pwm1"));

        _now += LinuxHwmonBackend.ManualReassertIntervalMs;
        _backend.SetPwm(Pwm2, 100);                         // the parking is renewed with the next write
        Assert.Equal("255", Read("pwm1"));
    }

    [Fact]
    public void TheSharedEnable_IsWrittenOncePerTick_NotOncePerMember()
    {
        _backend.SetPwm(Pwm1, 80);
        Set("pwm1_enable", "x");                            // marks whether it is written again

        _backend.SetPwm(Pwm2, 90);
        Assert.Equal("x", Read("pwm1_enable"));

        _now += LinuxHwmonBackend.GroupEnableCoalesceMs;
        _backend.SetPwm(Pwm2, 90);                          // the next tick heals a takeover
        Assert.Equal("1", Read("pwm1_enable"));
    }

    [Fact]
    public void FullSpeed_AlwaysWritesTheEnable()
    {
        _backend.SetPwm(Pwm1, 80);
        Set("pwm1_enable", "x");

        _backend.SetPwm(Pwm2, 255);

        Assert.Equal("1", Read("pwm1_enable"));
    }

    [Fact]
    public void SetModeManual_OnAMember_ParksItsSiblings()
    {
        _backend.SetMode(Pwm3, FanMode.Manual);

        Assert.Equal("1", Read("pwm1_enable"));
        Assert.Equal("255", Read("pwm1"));
        Assert.Equal("255", Read("pwm2"));
        Assert.Equal(FanMode.Manual, _backend.GetMode(Pwm1)); // the enable is write-only, but this instance set it
    }

    [Fact]
    public void AMemberThatCannotBeParked_HandsTheGroupBack()
    {
        // Manual with nothing writing it would leave it on the BIOS's last value, unregulated.
        Unwritable("pwm3");

        Assert.Throws<IOException>(() => _backend.SetPwm(Pwm2, 100));

        Assert.Equal("2", Read("pwm1_enable"));
    }

    [Fact]
    public void AMemberThatCannotBeParked_NextToAHeldOne_IsWarnedAbout_TheGroupStaysManual()
    {
        _backend.SetHeldChannels(new HashSet<string> { Pwm1.Value });
        var warnings = new List<string>();
        _backend.RuntimeWarning += warnings.Add;
        Unwritable("pwm3");

        _backend.SetPwm(Pwm2, 100);
        _backend.SetPwm(Pwm2, 100);

        Assert.Equal("1", Read("pwm1_enable"));
        Assert.Contains(Pwm3.Value, Assert.Single(warnings)); // not once per write
    }

    [Fact]
    public void AMemberThatTakesNoFullSpeed_WhileASiblingIsDriven_HandsTheWholeGroupToTheBios()
    {
        // Its value write failed and so did 255: left manual, it would sit on its old value with nothing regulating it.
        _backend.SetPwm(Pwm1, 80);
        var warnings = new List<string>();
        _backend.RuntimeWarning += warnings.Add;
        Unwritable("pwm2");

        Assert.Throws<IOException>(() => _backend.SetPwm(Pwm2, 100)); // the value write's own error

        Assert.Equal("2", Read("pwm1_enable"));
        Assert.Contains(Pwm2.Value, Assert.Single(warnings)); // pwm1 lost its curve's value: said so
        // No longer driven by this instance: the mode is read from the write-only enable - unreadable, or 2 as root.
        FanMode? mode = null;
        try { mode = _backend.GetMode(Pwm1); }
        catch (IOException) { }
        Assert.NotEqual(FanMode.Manual, mode);
    }

    [Fact]
    public void AMemberThatTakesNoFullSpeed_WhenTheBiosRefusesTheGroup_SetsEveryOtherMemberToFullSpeed_AndSaysSo()
    {
        _backend.SetPwm(Pwm1, 80);
        Set("pwm3", "60");
        Unwritable("pwm2");
        Unwritable("pwm1_enable");

        var ex = Assert.Throws<IOException>(() => _backend.SetPwm(Pwm2, 100));

        Assert.Equal(("255", "255"), (Read("pwm1"), Read("pwm3")));
        Assert.Contains("BIOS refused", ex.Message);
    }

    [Fact]
    public void AMemberThatTakesNoFullSpeed_NextToAHeldOne_KeepsTheGroupManual_WithEveryOtherMemberAtFullSpeed()
    {
        // A pump on pwm3: never BIOS auto, so the group stays manual - and nothing runs on a value of its own.
        _backend.SetHeldChannels(new HashSet<string> { Pwm3.Value });
        _backend.SetPwm(Pwm3, 200);
        _backend.SetPwm(Pwm1, 80);
        Set("pwm1_enable", "x");                            // marks whether manual is written again
        Unwritable("pwm2");

        var ex = Assert.Throws<IOException>(() => _backend.SetPwm(Pwm2, 100));

        Assert.Equal(("1", "255", "255"), (Read("pwm1_enable"), Read("pwm1"), Read("pwm3")));
        Assert.Contains("held member", ex.Message);
    }

    [Fact]
    public void ASetModeAuto_OnAMemberThatTakesNoFullSpeed_HandsTheGroupToTheBios()
    {
        // The group goes to the BIOS - which is auto for this member, so no failure; pwm1 lost its value, which is warned.
        _backend.SetPwm(Pwm1, 80);
        _backend.SetPwm(Pwm2, 60);
        var warnings = new List<string>();
        _backend.RuntimeWarning += warnings.Add;
        Unwritable("pwm2");

        _backend.SetMode(Pwm2, FanMode.Auto);

        Assert.Equal("2", Read("pwm1_enable"));
        Assert.Contains("handed back to the BIOS", Assert.Single(warnings));
    }

    [Fact]
    public void ASetModeAuto_WhileASiblingIsDriven_ClaimsNoAuto()
    {
        // The callers fall back to full speed on NotSupportedException - the loop reports that write as full speed; on later
        // ticks, with nothing of its own to hand back, it still shows hardware auto (ControlLoop.FallBackToAuto).
        _backend.SetPwm(Pwm1, 80);
        _backend.SetPwm(Pwm2, 60);

        Assert.Throws<KeptAtFullSpeedException>(() => _backend.SetMode(Pwm2, FanMode.Auto));

        Assert.Equal(("1", "255", "80"), (Read("pwm1_enable"), Read("pwm2"), Read("pwm1")));
        Assert.Equal(FanMode.Manual, _backend.GetMode(Pwm2));
    }

    [Fact]
    public void TheCallersFullSpeedFallBack_ToAKeptMember_DoesNotKeepTheGroupManual()
    {
        // The loop hands a member without a config entry back once: driven, it would hold the group manual for good.
        _backend.SetPwm(Pwm1, 80);
        _backend.SetPwm(Pwm2, 60);
        Assert.Throws<KeptAtFullSpeedException>(() => _backend.SetMode(Pwm2, FanMode.Auto));
        _backend.SetPwm(Pwm2, 255);

        _backend.SetMode(Pwm1, FanMode.Auto);

        Assert.Equal("2", Read("pwm1_enable"));
    }

    [Fact]
    public void AKeptMember_AfterTheFallBack_IsNotWrittenAgainWithTheNextTick()
    {
        // The fall-back put it at full speed: the next SetMode to auto (each tick) needs no SMM call of its own.
        _backend.SetPwm(Pwm1, 80);
        _backend.SetPwm(Pwm2, 60);
        Assert.Throws<KeptAtFullSpeedException>(() => _backend.SetMode(Pwm2, FanMode.Auto));
        _backend.SetPwm(Pwm2, 255);
        Set("pwm2", "77");                                  // marks whether it is written again

        Assert.Throws<KeptAtFullSpeedException>(() => _backend.SetMode(Pwm2, FanMode.Auto));

        Assert.Equal("77", Read("pwm2"));
    }

    [Fact]
    public void AKeptMember_IsDrivenAgain_FromItsSecondWrite()
    {
        _backend.SetPwm(Pwm1, 80);
        _backend.SetPwm(Pwm2, 60);
        Assert.Throws<KeptAtFullSpeedException>(() => _backend.SetMode(Pwm2, FanMode.Auto));
        _backend.SetPwm(Pwm2, 255);                         // the fall-back
        _backend.SetPwm(Pwm2, 255);                         // its curve at 100 %

        Assert.Throws<KeptAtFullSpeedException>(() => _backend.SetMode(Pwm1, FanMode.Auto));
        Assert.Equal("1", Read("pwm1_enable"));
    }

    [Fact]
    public void AFullSpeedWrite_AfterAnotherCallOnTheGroup_IsNoFallBack_ButDrives()
    {
        // pwm2 had no curve, so it was handed back every tick, and no fall-back write followed (the loop never drove it).
        // Its new curve's first write at 100 % comes a tick later: it must keep the group manual.
        _backend.SetPwm(Pwm1, 80);
        Assert.Throws<KeptAtFullSpeedException>(() => _backend.SetMode(Pwm2, FanMode.Auto));
        _backend.SetPwm(Pwm1, 80);                          // the next tick
        _backend.SetPwm(Pwm2, 255);

        Assert.Throws<KeptAtFullSpeedException>(() => _backend.SetMode(Pwm1, FanMode.Auto));
        Assert.Equal("1", Read("pwm1_enable"));
    }

    [Fact]
    public void ACurveAtFullSpeed_OnAParkedMember_DrivesIt()
    {
        _backend.SetPwm(Pwm1, 80);                          // parks pwm2
        _backend.SetPwm(Pwm2, 255);                         // its own curve asks for 100 %

        Assert.Throws<KeptAtFullSpeedException>(() => _backend.SetMode(Pwm1, FanMode.Auto));
        Assert.Equal("1", Read("pwm1_enable"));
    }

    [Fact]
    public void ASetModeAuto_OnAMemberThatCouldNotBeParked_IsNoSuccess()
    {
        // The others were parked recently - but not this one: it may still run on the BIOS's last value.
        _backend.SetHeldChannels(new HashSet<string> { Pwm1.Value });
        Unwritable("pwm3");
        _backend.SetPwm(Pwm2, 100);
        Set("pwm2", "60");                                  // marks whether pwm2 goes to full speed with the group

        Assert.Throws<IOException>(() => _backend.SetMode(Pwm3, FanMode.Auto));

        Assert.Equal(("1", "255", "255"), (Read("pwm1_enable"), Read("pwm1"), Read("pwm2")));
    }

    [Fact]
    public void ASetModeAuto_ThatFailed_IsNotTakenForDone_OnTheNextTry()
    {
        _backend.SetHeldChannels(new HashSet<string> { Pwm3.Value });
        _backend.SetPwm(Pwm1, 80);
        _backend.SetPwm(Pwm2, 60);
        Unwritable("pwm2");
        Assert.Throws<IOException>(() => _backend.SetMode(Pwm2, FanMode.Auto));
        Set("pwm1", "70");                                  // marks whether the second try handles the group again
        Set("pwm1_enable", "x");

        Assert.Throws<IOException>(() => _backend.SetMode(Pwm2, FanMode.Auto));

        Assert.Equal(("1", "255", "255"), (Read("pwm1_enable"), Read("pwm1"), Read("pwm3")));
    }

    [Fact]
    public void TheRestore_WithAHeldMember_AndOneThatTakesNoFullSpeed_KeepsTheGroupManual_AndNamesIt()
    {
        _backend.SetHeldChannels(new HashSet<string> { Pwm1.Value });
        _backend.SetPwm(Pwm1, 200);
        _backend.SetPwm(Pwm3, 60);
        Unwritable("pwm2");

        _backend.RestoreDefaults();                         // never throws

        Assert.Equal(("1", "255"), (Read("pwm1_enable"), Read("pwm3")));
        Assert.Contains(_backend.LastRestoreProblems, p => p.StartsWith(Pwm2.Value, StringComparison.Ordinal));
    }

    [Fact]
    public void AFailedValueWrite_OfTheOnlyDrivenMember_HandsTheGroupBack()
    {
        Unwritable("pwm2");

        Assert.Throws<IOException>(() => _backend.SetPwm(Pwm2, 100)); // the write's own error: the hand-back went through

        Assert.Equal("2", Read("pwm1_enable"));
    }

    [Fact]
    public void TheHandBack_IsWrittenOnce_NotOncePerMember()
    {
        // Each write is an SMM call; the loop hands every member without a curve back every tick.
        _backend.SetPwm(Pwm1, 80);
        _backend.RestoreDefaults();
        Set("pwm1_enable", "x");

        _backend.SetMode(Pwm2, FanMode.Auto);
        _backend.SetMode(Pwm3, FanMode.Auto);
        Assert.Equal("x", Read("pwm1_enable"));

        _now += LinuxHwmonBackend.ManualReassertIntervalMs;
        _backend.SetMode(Pwm2, FanMode.Auto);
        Assert.Equal("2", Read("pwm1_enable"));
    }

    [Fact]
    public void TheRestore_WritesTheSharedAutoMode_EvenRightAfterAHandBack()
    {
        // Something else (a user's echo, another tool) switched the group manual since the hand-back.
        _backend.SetPwm(Pwm1, 80);
        _backend.SetMode(Pwm1, FanMode.Auto);
        Set("pwm1_enable", "1");

        _backend.RestoreDefaults();

        Assert.Equal("2", Read("pwm1_enable"));
    }

    [Fact]
    public void TheRestore_SetsFullSpeed_OnEveryMemberAHeldOneKeepsManual_EvenRightAfterParking()
    {
        _backend.SetHeldChannels(new HashSet<string> { Pwm1.Value });
        _backend.SetPwm(Pwm2, 90);                          // parks pwm3
        Set("pwm3", "77");                                  // the BIOS moved it meanwhile

        _backend.RestoreDefaults();

        Assert.Equal(("1", "255", "255"), (Read("pwm1_enable"), Read("pwm2"), Read("pwm3")));
    }

    [Fact]
    public void AfterAGap_TheMembersAreParkedAgainAtOnce()
    {
        _backend.SetPwm(Pwm2, 100);
        Set("pwm1", "77");                                  // the BIOS drove it while the enable was taken back

        _now += LinuxHwmonBackend.GroupReparkAfterGapMs;
        _backend.SetPwm(Pwm2, 100);

        Assert.Equal("255", Read("pwm1"));
    }

    /// <summary>See LinuxAutoModeTests: a firmware may leave a fan it takes over at a low value standing.</summary>
    [Fact]
    public void ADrivenMember_IsHandedBackFromFullSpeed_WithoutWritingItAgain()
    {
        if (!OperatingSystem.IsLinux())
            return;

        _backend.SetPwm(Pwm1, 0);
        _backend.SetMode(Pwm1, FanMode.Auto);
        Assert.Equal(("2", "255"), (Read("pwm1_enable"), Read("pwm1")));

        _backend.SetPwm(Pwm1, 0);
        _backend.SetPwm(Pwm2, 0);
        _backend.RestoreDefaults();
        Assert.Equal(("2", "255", "255"), (Read("pwm1_enable"), Read("pwm1"), Read("pwm2")));

        File.WriteAllText(Path.Combine(_dir, "pwm1"), "90");    // the BIOS's own value: no slow SMM call every tick
        _backend.RestoreDefaults();
        Assert.Equal("90", Read("pwm1"));
    }

    [Fact]
    public void AGroupHandBackThatFailedAltogether_IsMadeUpFor_FromFullSpeed()
    {
        if (!OperatingSystem.IsLinux())
            return;

        _backend.SetPwm(Pwm1, 0);
        Unwritable("pwm1");
        Unwritable("pwm1_enable");
        Assert.ThrowsAny<Exception>(() => _backend.SetMode(Pwm1, FanMode.Auto));

        foreach ((string file, string value) in new[] { ("pwm1", "0"), ("pwm1_enable", "1") })
        {
            File.Delete(Path.Combine(_dir, file));
            File.WriteAllText(Path.Combine(_dir, file), value);
        }
        _backend.SetMode(Pwm1, FanMode.Auto);

        Assert.Equal(("2", "255"), (Read("pwm1_enable"), Read("pwm1")));
    }

    [Fact]
    public void ANewProcess_HandsEveryMemberBackFromFullSpeed()
    {
        if (!OperatingSystem.IsLinux())
            return;

        _backend.SetPwm(Pwm1, 0);
        _backend.SetPwm(Pwm2, 0);
        new LinuxHwmonBackend(_rig.HwmonRoot, _rig.ModuleRoot).RestoreDefaults();

        Assert.Equal(("2", "255", "255"), (Read("pwm1_enable"), Read("pwm1"), Read("pwm2")));
    }

    [Fact]
    public void Dispose_HandsTheGroupBack()
    {
        _backend.SetPwm(Pwm2, 100);

        _backend.Dispose();

        Assert.Equal("2", Read("pwm1_enable"));
    }

    [Fact]
    public void AModelWithAReadableEnablePerFan_FormsNoGroup()
    {
        using var rig = new FakeSysfs();
        string dir = rig.ChipFromFixture("dell_smm");
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        backend.SetPwm(Pwm2, 100);

        Assert.Equal("2", File.ReadAllText(Path.Combine(dir, "pwm1_enable")).Trim());
        Assert.Equal("128", File.ReadAllText(Path.Combine(dir, "pwm1")).Trim());
    }

    [Fact]
    public void AReadableSharedEnable_StillMakesOneGroup()
    {
        using var rig = new FakeSysfs();
        string dir = rig.ChipFromFixture("dell_smm_autofan");
        File.SetUnixFileMode(Path.Combine(dir, "pwm1_enable"), (UnixFileMode)0b110_100_100); // a kernel that makes it 0644
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        backend.SetPwm(Pwm2, 100);

        Assert.Equal("1", File.ReadAllText(Path.Combine(dir, "pwm1_enable")).Trim());
        Assert.Equal("255", File.ReadAllText(Path.Combine(dir, "pwm1")).Trim());
    }

    [Theory]
    [InlineData("pwm3")]
    [InlineData("pwm1_enable")]
    public void AMemberOrTheEnable_ThatCannotBeWritten_MakesTheWholeGroupUncontrollable(string file)
    {
        using var rig = new FakeSysfs();
        string dir = rig.ChipFromFixture("dell_smm_autofan");
        File.SetUnixFileMode(Path.Combine(dir, file), (UnixFileMode)0b100_100_100);
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        Assert.All(backend.DiscoverFans(), f =>
        {
            Assert.False(f.CanControl);
            Assert.Equal(FanReadOnlyReason.NoControlInterface, f.ReadOnlyReason);
        });
        Assert.Throws<NotSupportedException>(() => backend.SetPwm(Pwm2, 100));
    }

    [Fact]
    public async Task TheRestore_DoesNotWaitForAGroupWriteThatHangs_AndTheWriterKeepsNoStaleState()
    {
        Hanging("pwm3");
        var writer = Task.Run(() => _backend.SetPwm(Pwm1, 100)); // hangs parking pwm3, holding the group
        WaitFor(() => Read("pwm1_enable") == "1");
        try
        {
            await Task.Run(_backend.RestoreDefaults).WaitAsync(TimeSpan.FromSeconds(5)); // throws if it waited for the write

            Assert.Equal("2", Read("pwm1_enable"));
        }
        finally
        {
            Release("pwm3");
        }
        await writer.WaitAsync(TimeSpan.FromSeconds(10));

        _backend.SetPwm(Pwm2, 100); // within the enable coalescing of the hung write - which the restore overwrote

        Assert.Equal(("1", "255"), (Read("pwm1_enable"), Read("pwm1")));
    }

    [Fact]
    public async Task AWrite_ThatBeganBeforeARestore_DoesNotTurnTheGroupManualAgain()
    {
        Hanging("pwm3");
        var first = Task.Run(() => _backend.SetPwm(Pwm1, 100)); // hangs parking pwm3, holding the group
        WaitFor(() => Read("pwm1_enable") == "1");
        Exception? secondFailed = null;
        var second = new Thread(() =>
        {
            try { _backend.SetPwm(Pwm2, 50); }
            catch (Exception ex) { secondFailed = ex; }
        });
        second.IsBackground = true;
        try
        {
            second.Start();
            // Blocked means at the group's gate: the write reads the restore epoch before anything that could block.
            WaitFor(() => second.ThreadState.HasFlag(ThreadState.WaitSleepJoin));
            await Task.Run(_backend.RestoreDefaults).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            Release("pwm3");
        }
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(second.Join(TimeSpan.FromSeconds(10)));

        Assert.IsType<IOException>(secondFailed);
        Assert.Equal("2", Read("pwm1_enable"));
        Assert.NotEqual("50", Read("pwm2"));
    }

    [Fact]
    public void AModelWithOneFan_IsAGroupOfOne_WhoseEnableIsNotWrittenWithEveryValue()
    {
        using var rig = new FakeSysfs();
        string dir = rig.ChipFromFixture("dell_smm_autofan");
        File.Delete(Path.Combine(dir, "pwm2"));
        File.Delete(Path.Combine(dir, "pwm3"));
        long now = 1_000_000;
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot) { Now = () => now };
        string enable = Path.Combine(dir, "pwm1_enable");

        backend.SetPwm(Pwm1, 100);
        File.SetUnixFileMode(enable, (UnixFileMode)0b110_000_000);
        File.WriteAllText(enable, "2");                     // marks whether the next value write writes the enable
        backend.SetPwm(Pwm1, 90);                           // within GroupEnableCoalesceMs

        Assert.Equal("2", File.ReadAllText(enable).Trim());
    }

    [Theory]
    [InlineData(false, "2")]
    [InlineData(true, "1")]
    public void TheRestore_HandsAnUncontrollableGroup_ToTheBios_UnlessAMemberIsHeld_WhichItReports(
        bool pumpInGroup, string expected)
    {
        using var rig = new FakeSysfs();
        string dir = rig.ChipFromFixture("dell_smm_autofan");
        File.SetUnixFileMode(Path.Combine(dir, "pwm3"), (UnixFileMode)0b100_100_100);
        string enable = Path.Combine(dir, "pwm1_enable");
        File.SetUnixFileMode(enable, (UnixFileMode)0b110_000_000);
        File.WriteAllText(enable, "1");                     // left manual by a run before
        File.SetUnixFileMode(enable, (UnixFileMode)0b010_000_000);
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        if (pumpInGroup)
            backend.SetHeldChannels(new HashSet<string> { Pwm2.Value });

        backend.RestoreDefaults();

        File.SetUnixFileMode(enable, (UnixFileMode)0b110_000_000);
        Assert.Equal(expected, File.ReadAllText(enable).Trim());
        Assert.Equal(pumpInGroup ? 1 : 0, backend.LastRestoreProblems.Count);
    }

    [Fact]
    public async Task AHeldMembersWrite_DoesNotWaitForAGroupWriteThatHangs()
    {
        _backend.SetHeldChannels(new HashSet<string> { Pwm2.Value });
        using (HoldTheGroupWith(() => _backend.SetPwm(Pwm1, 100)))
        {
            // The pump guard's restore writes a pump like this.
            await Task.Run(() => _backend.SetPwm(Pwm2, 255)).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(("1", "255", "255"), (Read("pwm1_enable"), Read("pwm2"), Read("pwm3")));
        }
    }

    [Fact]
    public async Task ARescan_DoesNotWaitForAGroupWriteThatHangs()
    {
        using (HoldTheGroupWith(() => _backend.SetPwm(Pwm1, 100)))
        {
            Directory.Delete(_dir, recursive: true);       // the driver unloaded: every member is lost

            HardwareRescan? found = await Task.Run(_backend.Rescan).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(3, found?.Lost.Count);
        }
    }

    [Fact]
    public async Task TheRestore_BesideTheGate_KeepsAGroupWithAHeldMemberManual_AtFullSpeed()
    {
        _backend.SetHeldChannels(new HashSet<string> { Pwm2.Value });
        _backend.SetPwm(Pwm2, 200);                         // the pump keeps the group manual
        Set("pwm1", "100");
        Set("pwm3", "100");
        using (HoldTheGroupWith(() => _backend.SetPwm(Pwm1, 100)))
        {
            await Task.Run(_backend.RestoreDefaults).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(("1", "255", "255"), (Read("pwm1_enable"), Read("pwm1"), Read("pwm3")));
        }
    }

    [Fact]
    public async Task AHeldMembersFailedWrite_ParksItsSiblings_WithoutWaitingForTheGroup()
    {
        _backend.SetHeldChannels(new HashSet<string> { Pwm2.Value });
        Unwritable("pwm2");
        using (HoldTheGroupWith(() => _backend.SetPwm(Pwm1, 100)))
        {
            Task write = Task.Run(() => _backend.SetPwm(Pwm2, 80));

            await Assert.ThrowsAsync<IOException>(() => write.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(("1", "255", "255"), (Read("pwm1_enable"), Read("pwm1"), Read("pwm3")));
        }
    }

    [Fact]
    public void AnEnableOnSomeChannelsOnly_StillMakesOneGroupOfAll()
    {
        using var rig = new FakeSysfs();
        string dir = rig.ChipFromFixture("dell_smm_autofan");
        File.WriteAllText(Path.Combine(dir, "pwm2_enable"), "2"); // no layout of the driver
        using var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);

        backend.SetPwm(Pwm1, 100);

        Assert.Equal("255", File.ReadAllText(Path.Combine(dir, "pwm2")).Trim());
        Assert.Equal("255", File.ReadAllText(Path.Combine(dir, "pwm3")).Trim());
    }

    // --- with the control loop: a member whose writes fail at runtime -------------------------------------------------

    /// <summary>
    /// Makes every read and write of <paramref name="file"/> fail from now on, as an SMM call that keeps returning an
    /// error would: a directory (EISDIR, root's writes included; reads fail as well, so nothing hangs on them).
    /// </summary>
    private void FailsFromNowOn(string file)
    {
        string path = Path.Combine(_dir, file);
        File.Delete(path);
        Directory.CreateDirectory(path);
    }

    /// <summary>Clock for the loop's rest after failed writes; the backend's <see cref="_now"/> moves along with it.</summary>
    private sealed class TestClock : TimeProvider
    {
        public long Ms { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Ms;
    }

    private readonly TestClock _clock = new();

    private ControlLoop Loop() => new(_backend, _backend, time: _clock);

    private void Advance(TimeSpan by)
    {
        _clock.Ms += (long)by.TotalMilliseconds;
        _now += (long)by.TotalMilliseconds;
    }

    /// <summary>Every tick writes its curve's value (no hysteresis band, no smoothing).</summary>
    private AppConfig Curves(params FanId[] fans)
    {
        string temp = _backend.DiscoverSensors().Single(s => s.Kind == SensorKind.Temperature).Id.Value;
        return new AppConfig
        {
            FailSafeTempC = 90,
            Curves =
            [
                new CurveConfig
                {
                    Id = "c", Name = "c", SourceSensorIds = [temp], SmoothingSeconds = 0, HysteresisC = 0,
                    Points = [new CurvePoint(30, 0), new CurvePoint(80, 100)],
                },
            ],
            Fans = fans.Select(f => new FanConfig { FanId = f.Value, AssignedCurveId = "c" }).ToArray(),
        };
    }

    /// <summary>Ticks once a second; returns the actions for <paramref name="fan"/>.</summary>
    private List<FanAction> Ticks(ControlLoop loop, AppConfig config, int count, FanId fan)
    {
        var actions = new List<FanAction>();
        for (int i = 0; i < count; i++)
        {
            Advance(TimeSpan.FromSeconds(1));
            actions.AddRange(loop.Tick(config).Actions.Where(a => a.FanId == fan.Value));
        }
        return actions;
    }

    /// <summary>Marks the files the group's SMM calls write, so a test can tell whether a tick made any.</summary>
    private void MarkUntouched()
    {
        Set("pwm1_enable", "9");
        Set("pwm3", "7");
    }

    private bool Untouched() => (Read("pwm1_enable"), Read("pwm3")) == ("9", "7");

    [Fact]
    public void ACurveMemberWhoseWritesFailAtRuntime_SwingsTheGroupForThreeTicks_ThenRests_AndRetriesOnceAMinute()
    {
        // Both swing states are safe - BIOS control, or manual with the others parked at full speed -, but each swing is a
        // handful of SMM calls. The loop's back-off (WriteFailureLimit 3, WriteRetryInterval 60 s) bounds them.
        ControlLoop loop = Loop();
        AppConfig config = Curves(Pwm1);
        Assert.Equal(FanActionKind.Applied, Assert.Single(Ticks(loop, config, 1, Pwm1)).Kind);
        FailsFromNowOn("pwm1");

        var failing = new List<FanAction>();
        for (int i = 0; i < 3; i++)
        {
            MarkUntouched();
            failing.AddRange(Ticks(loop, config, 1, Pwm1));
            Assert.Equal("2", Read("pwm1_enable"));          // each failed write hands the group back to the BIOS
        }

        Assert.All(failing, a => Assert.Equal(FanActionKind.Failed, a.Kind));
        Assert.True(failing[^1].HandedBack);
        MarkUntouched();
        Assert.All(Ticks(loop, config, 50, Pwm1), a => Assert.Equal(FanActionKind.Failed, a.Kind));
        Assert.True(Untouched());                             // resting: not one SMM call

        Advance(TimeSpan.FromSeconds(10));                    // the minute is over: one more try
        Ticks(loop, config, 1, Pwm1);
        Assert.Equal(("2", "255"), (Read("pwm1_enable"), Read("pwm3"))); // manual for the try, then back to the BIOS
        MarkUntouched();
        Ticks(loop, config, 30, Pwm1);
        Assert.True(Untouched());                             // the count stays: the failed try rests it at once
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AMemberThatCannotBeParked_FailsItsDrivenSiblingsWritesToo_UntilTheyRest(bool withACurve)
    {
        // pwm2 fails at runtime: pwm1's writes, which park it, fail as well - and so do pwm2's own, if it has a curve.
        // Every driven member rests, and the group stays with the BIOS.
        ControlLoop loop = Loop();
        AppConfig config = withACurve ? Curves(Pwm1, Pwm2) : Curves(Pwm1);
        Ticks(loop, config, 1, Pwm1);
        Advance(TimeSpan.FromMilliseconds(LinuxHwmonBackend.ManualReassertIntervalMs)); // the next write parks again
        FailsFromNowOn("pwm2");

        Ticks(loop, config, 6, Pwm1);                         // 3 failures each; with a curve the two start a tick apart
        MarkUntouched();

        Assert.All(Ticks(loop, config, 30, Pwm1), a => Assert.Equal(FanActionKind.Failed, a.Kind));
        Assert.True(Untouched());
    }

    [Fact]
    public void AMemberWithoutACurve_NextToADrivenOne_IsReportedAtFullSpeed_UntilTheGroupGoesBackToTheBios()
    {
        ControlLoop loop = Loop();
        AppConfig driven = Curves(Pwm1) with
        {
            Fans = [new FanConfig { FanId = Pwm1.Value, AssignedCurveId = "c" }, new FanConfig { FanId = Pwm2.Value }],
        };

        Assert.Equal(FanControlState.FullSpeed, Assert.Single(Ticks(loop, driven, 1, Pwm2)).State);
        Assert.Equal("255", Read("pwm2"));

        AppConfig noneDriven = driven with { Fans = driven.Fans.Select(f => f with { AssignedCurveId = null }).ToArray() };
        loop.ConfigChanged();
        Ticks(loop, noneDriven, 1, Pwm1);

        Assert.Equal("2", Read("pwm1_enable"));
        Assert.Equal(FanControlState.HardwareAuto, Assert.Single(Ticks(loop, noneDriven, 1, Pwm2)).State);
    }

    [Fact]
    public void AManualValue_NextToAMemberThatCannotBeParked_SwingsTheGroupEveryTick()
    {
        // Accepted, not wanted: a manual value from the GUI never rests (every failure stays visible), so the group goes
        // manual and back to the BIOS on every tick for as long as it is set. Both states are safe.
        ControlLoop loop = Loop();
        AppConfig config = new() { FailSafeTempC = 90 };
        loop.SetManualOverride(Pwm1.Value, 100);
        Ticks(loop, config, 1, Pwm1);
        Advance(TimeSpan.FromMilliseconds(LinuxHwmonBackend.ManualReassertIntervalMs));
        FailsFromNowOn("pwm2");

        for (int i = 0; i < 5; i++)
        {
            MarkUntouched();
            Assert.Equal(FanActionKind.Failed, Assert.Single(Ticks(loop, config, 1, Pwm1)).Kind);
            Assert.Equal(("2", "255"), (Read("pwm1_enable"), Read("pwm3")));
        }
    }
}
