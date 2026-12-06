// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

public class PumpGuardFanControllerTests
{
    private static (FakeHardware Hw, PumpGuardFanController Guard) Setup()
    {
        var hw = new FakeHardware();
        hw.AddFan("pump");
        hw.AddFan("case");
        PumpGuardFanController guard = PumpGuardFanController.Wrap(hw);
        guard.SetPumps(new HashSet<string> { "pump" });
        return (hw, guard);
    }

    [Fact]
    public void APumpIsNeverWrittenBelowItsFloor()
    {
        var (hw, guard) = Setup();

        guard.SetPwm(new FanId("pump"), 0);
        guard.SetPwm(new FanId("pump"), 76);
        guard.SetPwm(new FanId("pump"), 200);

        Assert.Equal(new[] { PumpProtection.MinPwm, PumpProtection.MinPwm, (byte)200 },
            hw.Writes.Select(w => w.Pwm).ToArray());
    }

    [Fact]
    public void AnyOtherFanPassesThroughUntouched()
    {
        var (hw, guard) = Setup();

        guard.SetPwm(new FanId("case"), 0);
        guard.SetMode(new FanId("case"), FanMode.Auto);

        Assert.Equal(("case", (byte)0), hw.Writes.Single());
        Assert.Equal(("case", FanMode.Auto), hw.ModeWrites.Single());
    }

    [Fact]
    public void BackToAuto_LeavesAPumpManualAtFullSpeed()
    {
        var (hw, guard) = Setup();

        guard.SetMode(new FanId("pump"), FanMode.Auto);

        Assert.Empty(hw.ModeWrites);
        Assert.Equal(("pump", byte.MaxValue), hw.Writes.Single());
    }

    [Fact]
    public void ManualMode_ComesWithAFullSpeedWriteAtOnce()
    {
        var (hw, guard) = Setup();

        guard.SetMode(new FanId("pump"), FanMode.Manual);

        Assert.Equal(("pump", FanMode.Manual), hw.ModeWrites.Single());
        Assert.Equal(("pump", byte.MaxValue), hw.Writes.Single());
    }

    [Fact]
    public void RestoreDefaults_HandsBackTheFans_ButNotThePump()
    {
        var (hw, guard) = Setup();

        guard.RestoreDefaults();

        Assert.Equal(1, hw.RestoreCount);
        Assert.Equal(("pump", byte.MaxValue), hw.Writes.Single());
    }

    [Fact]
    public void RestoreDefaults_NeverThrows_AndNamesAPumpThatCannotBeWritten()
    {
        // Its callers - the fail-safe, every coordinator's finally, the shutdown - rely on a restore that does not throw.
        var hw = new FakeHardware();
        hw.AddFan("p1");
        hw.AddFan("p2");
        PumpGuardFanController guard = PumpGuardFanController.Wrap(hw);
        guard.SetPumps(new HashSet<string> { "p1", "p2" });
        hw.ThrowOnSetPwm = true;

        guard.RestoreDefaults();

        Assert.Equal(1, hw.RestoreCount);
        Assert.Equal(2, guard.PumpProblems.Count);
        Assert.Contains("p1", guard.PumpProblems[0]);
    }

    [Fact]
    public void RestoreDefaults_AFanListThatThrows_IsReportedNotThrown()
    {
        var hw = new ThrowingDiscovery(new FakeHardware());
        PumpGuardFanController guard = PumpGuardFanController.Wrap(hw);
        guard.SetPumps(new HashSet<string> { "p" });

        guard.RestoreDefaults();

        Assert.Single(guard.PumpProblems);
    }

    [Fact]
    public void RestoreDiagnostics_KeepTheBackendsProblems()
    {
        var hw = new DiagnosticFans(new FakeHardware());
        PumpGuardFanController guard = PumpGuardFanController.Wrap(hw);
        guard.SetPumps(new HashSet<string> { "p" });

        guard.RestoreDefaults(); // the fake lists no fans: no pump found, so no pump problem

        Assert.Equal(new[] { "x" }, ((IRestoreDiagnostics)guard).LastRestoreProblems);
    }

    [Fact]
    public void SetPumps_TellsABackendThatHoldsChannels()
    {
        var backend = new HoldingFans(new FakeHardware());
        PumpGuardFanController guard = PumpGuardFanController.Wrap(backend);

        guard.SetPumps(new HashSet<string> { "p" });

        Assert.Equal(new[] { "p" }, backend.Held.ToArray());
    }

    private sealed class HoldingFans : IFanController, IHeldChannels
    {
        private readonly IFanController _inner;
        public HoldingFans(IFanController inner) => _inner = inner;
        public IReadOnlySet<string> Held { get; private set; } = new HashSet<string>();
        public void SetHeldChannels(IReadOnlySet<string> fanIds) => Held = fanIds;
        public IReadOnlyList<FanDescriptor> DiscoverFans() => _inner.DiscoverFans();
        public bool CanControl(FanId id) => _inner.CanControl(id);
        public FanMode GetMode(FanId id) => _inner.GetMode(id);
        public void SetMode(FanId id, FanMode mode) => _inner.SetMode(id, mode);
        public byte GetPwm(FanId id) => _inner.GetPwm(id);
        public void SetPwm(FanId id, byte value) => _inner.SetPwm(id, value);
        public void RestoreDefaults() => _inner.RestoreDefaults();
        public void Dispose() => _inner.Dispose();
    }

    private sealed class ThrowingDiscovery : IFanController
    {
        private readonly FakeHardware _inner;
        public ThrowingDiscovery(FakeHardware inner) => _inner = inner;
        public IReadOnlyList<FanDescriptor> DiscoverFans() => throw new IOException("sysfs weg");
        public bool CanControl(FanId id) => _inner.CanControl(id);
        public FanMode GetMode(FanId id) => _inner.GetMode(id);
        public void SetMode(FanId id, FanMode mode) => _inner.SetMode(id, mode);
        public byte GetPwm(FanId id) => _inner.GetPwm(id);
        public void SetPwm(FanId id, byte value) => _inner.SetPwm(id, value);
        public void RestoreDefaults() => _inner.RestoreDefaults();
        public void Dispose() => _inner.Dispose();
    }

    [Fact]
    public void WithoutPumps_EverythingPassesThrough()
    {
        var hw = new FakeHardware();
        hw.AddFan("pump");
        PumpGuardFanController guard = PumpGuardFanController.Wrap(hw);

        guard.SetPwm(new FanId("pump"), 0);
        guard.RestoreDefaults();

        Assert.Equal(("pump", (byte)0), hw.Writes.Single());
        Assert.Equal(1, hw.RestoreCount);
    }

    [Fact]
    public void ThePumpSetIsReplacedAsAWhole()
    {
        var (hw, guard) = Setup();

        guard.SetPumps(new HashSet<string>());
        guard.SetPwm(new FanId("pump"), 0);

        Assert.Equal(("pump", (byte)0), hw.Writes.Single());
        Assert.False(guard.IsPumpChannel(new FanId("pump")));
    }

    [Fact]
    public void Wrap_OffersDiagnosticsOnlyWhereTheBackendHasThem()
    {
        var plain = new FakeHardware();
        var withDiagnostics = new DiagnosticFans(new FakeHardware());

        Assert.False(PumpGuardFanController.Wrap(plain) is IRestoreDiagnostics);
        var wrapped = Assert.IsAssignableFrom<IRestoreDiagnostics>(PumpGuardFanController.Wrap(withDiagnostics));
        Assert.Equal(new[] { "x" }, wrapped.LastRestoreProblems);
    }

    private sealed class DiagnosticFans : IFanController, IRestoreDiagnostics
    {
        private readonly IFanController _inner;
        public DiagnosticFans(IFanController inner) => _inner = inner;
        public IReadOnlyList<string> LastRestoreProblems => new[] { "x" };
        public IReadOnlyList<FanDescriptor> DiscoverFans() => _inner.DiscoverFans();
        public bool CanControl(FanId id) => _inner.CanControl(id);
        public FanMode GetMode(FanId id) => _inner.GetMode(id);
        public void SetMode(FanId id, FanMode mode) => _inner.SetMode(id, mode);
        public byte GetPwm(FanId id) => _inner.GetPwm(id);
        public void SetPwm(FanId id, byte value) => _inner.SetPwm(id, value);
        public void RestoreDefaults() => _inner.RestoreDefaults();
        public void Dispose() => _inner.Dispose();
    }
}
