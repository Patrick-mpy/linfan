// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.Versioning;
using LinFan.Conformance;

namespace LinFan.Hardware.Linux.Tests;

/// <summary>
/// Applies the shared conformance suite (INV-1..INV-11) to the real <see cref="LinuxHwmonBackend"/>, once per hwmon tree:
/// live dumps of the test box and fixtures read from the driver sources (<c>Fixtures/</c>, each file names its source).
/// Every tree gets an <c>nct6683</c> chip next to it for the hook's read-only channel and its unreadable sensor - on a
/// non-Mitac board that driver offers its pwm read-only.
/// <para>
/// Not in the suite, because the contract does not hold for them yet: <c>nzxt-smart2</c> (its <c>pwmN_enable</c> reports
/// whether a fan is connected, refuses 2, and the channel never starts in auto - INV-4) and <c>dell_smm</c> with
/// <c>auto_fan</c> (one global, write-only <c>pwm1_enable</c>: no mode to read; its group is covered by
/// <see cref="LinuxDellSmmGroupTests"/>).
/// </para>
/// </summary>
[SupportedOSPlatform("linux")]
public abstract class LinuxHwmonConformanceTests : BackendConformanceTests, IDisposable
{
    private readonly List<FakeSysfs> _rigs = [];

    /// <summary>The fixtures (without <c>.txt</c>) the tree under test consists of.</summary>
    protected abstract string[] Fixtures { get; }

    protected override BackendUnderTest CreateBackend()
    {
        var rig = new FakeSysfs();
        _rigs.Add(rig);
        foreach (string fixture in Fixtures.Append("nct6683"))
            rig.ChipFromFixture(fixture);
        var backend = new LinuxHwmonBackend(rig.HwmonRoot, rig.ModuleRoot);
        return new BackendUnderTest(backend, backend, backend);
    }

    public void Dispose()
    {
        foreach (FakeSysfs rig in _rigs)
            rig.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>Test box: NCT6797D (every channel on SmartFan IV, enable 5), RX 9070 (read-only pwm1) and k10temp.</summary>
[SupportedOSPlatform("linux")]
public sealed class TestBoxConformanceTests : LinuxHwmonConformanceTests
{
    protected override string[] Fixtures => ["testbox-nct6797", "testbox-amdgpu-rx9070", "testbox-k10temp"];
}

/// <summary>it87 (IT8728F): enable 0/1/2.</summary>
[SupportedOSPlatform("linux")]
public sealed class It87ConformanceTests : LinuxHwmonConformanceTests
{
    protected override string[] Fixtures => ["it87"];
}

/// <summary>corsair-cpro: pwm without any enable file - manual is a no-op, the hand-back is full speed.</summary>
[SupportedOSPlatform("linux")]
public sealed class CorsairCproConformanceTests : LinuxHwmonConformanceTests
{
    protected override string[] Fixtures => ["corsaircpro"];
}

/// <summary>gpd-fan: one EC channel, enable 0/1/2.</summary>
[SupportedOSPlatform("linux")]
public sealed class GpdFanConformanceTests : LinuxHwmonConformanceTests
{
    protected override string[] Fixtures => ["gpdfan"];
}

/// <summary>cros_ec: EC fan control, enable 1/2.</summary>
[SupportedOSPlatform("linux")]
public sealed class CrosEcConformanceTests : LinuxHwmonConformanceTests
{
    protected override string[] Fixtures => ["cros_ec"];
}

/// <summary>dell_smm on a whitelisted model: one readable enable per fan.</summary>
[SupportedOSPlatform("linux")]
public sealed class DellSmmConformanceTests : LinuxHwmonConformanceTests
{
    protected override string[] Fixtures => ["dell_smm"];
}
