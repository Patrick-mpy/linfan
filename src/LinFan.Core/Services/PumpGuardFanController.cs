// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;

namespace LinFan.Core.Services;

/// <summary>
/// Sits between the hardware backend and everything that writes a fan, and keeps a pump channel
/// (<see cref="FanConfig.IsPump"/>) out of reach of the ways to stop it:
/// <list type="bullet">
/// <item>A PWM write is raised to <see cref="PumpProtection.MinPwm"/>.</item>
/// <item>Manual mode comes with a full-speed write at once: the register behind it may still hold the 0 of the
/// firmware's auto phase.</item>
/// <item>Back to firmware auto - <see cref="SetMode"/> to <see cref="FanMode.Auto"/> and <see cref="RestoreDefaults"/> -
/// leaves the pump manual at full speed: an auto curve may stand it still, and it is the one fan that must not stop.</item>
/// </list>
/// Everything else passes through. Place it directly on the backend, <i>inside</i> the daemon's synchronizing wrapper
/// (whose own type checks, <c>IManualWriteLatch</c> and the stalled-gate test, must still see their wrapper), and create
/// it through <see cref="Wrap"/> so <see cref="IRestoreDiagnostics"/> is offered only if the backend has it.
/// <para>
/// The pump set is replaced as a whole, before the first tick that uses a new config, and passed on to a backend that
/// implements <see cref="IHeldChannels"/> - which is what keeps a pump off firmware auto when the backend itself restores
/// (<see cref="IDisposable.Dispose"/>, the roll-back of a failed write). A backend without it hands the pump back there.
/// </para>
/// </summary>
public class PumpGuardFanController : IFanController
{
    private readonly IFanController _inner;
    private volatile IReadOnlySet<string> _pumps = new HashSet<string>(StringComparer.Ordinal);

    protected PumpGuardFanController(IFanController inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
    }

    /// <summary>Wraps <paramref name="inner"/>; the result implements <see cref="IRestoreDiagnostics"/> iff <paramref name="inner"/> does.</summary>
    public static PumpGuardFanController Wrap(IFanController inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        return inner is IRestoreDiagnostics diagnostics
            ? new WithDiagnostics(inner, diagnostics)
            : new PumpGuardFanController(inner);
    }

    /// <summary>Replaces the set of pump channel ids (atomic; callable from any thread).</summary>
    public void SetPumps(IReadOnlySet<string> pumpIds)
    {
        ArgumentNullException.ThrowIfNull(pumpIds);
        // The backend's own restore (dispose, roll-back of a failed write) is out of this guard's reach: tell it, and
        // first - a pump just added is then held before the guard starts treating it as one. It does not pass the daemon's
        // write gate, so it can interleave with a write; every ordering leaves a pump on full speed, never on auto.
        (_inner as IHeldChannels)?.SetHeldChannels(pumpIds);
        _pumps = pumpIds;
    }

    private bool IsPump(FanId id) => _pumps.Contains(id.Value);

    /// <summary>Is this channel one of the pumps the guard was told about?</summary>
    public bool IsPumpChannel(FanId id) => IsPump(id);

    public IReadOnlyList<FanDescriptor> DiscoverFans() => _inner.DiscoverFans();

    public bool CanControl(FanId id) => _inner.CanControl(id);

    public FanMode GetMode(FanId id) => _inner.GetMode(id);

    public byte GetPwm(FanId id) => _inner.GetPwm(id);

    public void SetPwm(FanId id, byte value) =>
        _inner.SetPwm(id, IsPump(id) ? PumpProtection.Floor(value) : value);

    public void SetMode(FanId id, FanMode mode)
    {
        if (!IsPump(id))
        {
            _inner.SetMode(id, mode);
            return;
        }
        if (mode == FanMode.Auto)
        {
            _inner.SetPwm(id, byte.MaxValue); // manual at full speed instead of the firmware's curve
            return;
        }
        _inner.SetMode(id, mode);
        _inner.SetPwm(id, byte.MaxValue); // never leave the channel on whatever the register held
    }

    /// <summary>
    /// Restores the backend, then puts every pump back on full speed. Like the restore of a backend it never throws -
    /// its callers (the fail-safe, the <c>finally</c> of every coordinator, the shutdown) rely on that, and a throw
    /// would skip their own cleanup. A pump that could not be written is named in <see cref="PumpProblems"/> instead.
    /// </summary>
    public void RestoreDefaults()
    {
        _inner.RestoreDefaults();

        // Every pump goes back to full speed, not to firmware auto. One failing does not skip the others.
        var problems = new List<string>();
        IReadOnlySet<string> pumps = _pumps;
        if (pumps.Count > 0)
        {
            try
            {
                foreach (FanDescriptor fan in _inner.DiscoverFans())
                {
                    if (!pumps.Contains(fan.Id.Value) || !SafeCanControl(fan.Id))
                        continue;
                    try
                    {
                        _inner.SetPwm(fan.Id, byte.MaxValue);
                    }
                    catch (Exception ex)
                    {
                        problems.Add($"Pump {fan.Id.Value}: full speed not set ({ex.Message})");
                    }
                }
            }
            catch (Exception ex)
            {
                problems.Add($"Pumps not set to full speed ({ex.Message})");
            }
        }
        PumpProblems = problems;
    }

    /// <summary>The pumps the last <see cref="RestoreDefaults"/> could not put on full speed, with the reason.</summary>
    public IReadOnlyList<string> PumpProblems { get; private set; } = [];

    public void Dispose() => _inner.Dispose();

    private bool SafeCanControl(FanId id)
    {
        try { return _inner.CanControl(id); }
        catch { return false; }
    }

    private sealed class WithDiagnostics : PumpGuardFanController, IRestoreDiagnostics
    {
        private readonly IRestoreDiagnostics _diagnostics;

        public WithDiagnostics(IFanController inner, IRestoreDiagnostics diagnostics)
            : base(inner) => _diagnostics = diagnostics;

        public IReadOnlyList<string> LastRestoreProblems => [.. _diagnostics.LastRestoreProblems, .. PumpProblems];
    }
}
