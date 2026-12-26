// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Services;

/// <summary>
/// Ergebnis eines Regel-Ticks: ob der Fail-Safe griff, die höchste Temperatur und die Lüfter-Aktionen.
/// <para>
/// <paramref name="FailSafeTriggered"/> is true only in the tick that tripped the fail-safe;
/// <paramref name="FailSafe"/> also stays set in the ticks after it while the fans remain in the safe state
/// (see <see cref="FailSafeState"/>).
/// </para>
/// <para>
/// <paramref name="LatchedPumps"/> are the pumps held at full speed after a standstill (<see cref="PumpMonitor.Latched"/>);
/// not listed while the standstill itself holds every fan at full speed, nor a pump the loop cannot write (outside a dry
/// run, which reports what it would hold).
/// </para>
/// </summary>
public sealed record ControlTick(
    bool FailSafeTriggered,
    double HottestTempC,
    IReadOnlyList<FanAction> Actions,
    string? FailSafeReason = null,
    FailSafeState FailSafe = FailSafeState.None,
    IReadOnlyList<string>? UnwatchedPumps = null,
    IReadOnlyList<string>? LatchedPumps = null)
{
    private static readonly IReadOnlyDictionary<string, double> NoReadings = new Dictionary<string, double>();

    /// <summary>
    /// What the tick read from each sensor it read (by sensor id, <see cref="double.NaN"/> = unreadable), so a report
    /// after it does not read the same sensor again. Empty for a tick that read nothing (a failed tick).
    /// </summary>
    public IReadOnlyDictionary<string, double> Readings { get; init; } = NoReadings;

    private static readonly IReadOnlyDictionary<string, CurveInput> NoCurveInputs = new Dictionary<string, CurveInput>();

    /// <summary>
    /// The input of each curve this tick evaluated (by curve id). A curve that is not listed was not evaluated: it is off,
    /// or something else drives all of its fans (a manual value, a device action, the fail-safe).
    /// </summary>
    public IReadOnlyDictionary<string, CurveInput> CurveInputs { get; init; } = NoCurveInputs;

    private static readonly IReadOnlyDictionary<string, SilentStopPhase> NoSilentStop =
        new Dictionary<string, SilentStopPhase>();

    /// <summary>
    /// The fans the silent stop (<see cref="SilentStop"/>) is kicking this tick, and those whose restart failed - the
    /// latter as long as their silent stop is off, whatever drives them now. Empty when there is nothing to report.
    /// </summary>
    public IReadOnlyDictionary<string, SilentStopPhase> SilentStop { get; init; } = NoSilentStop;

    /// <summary>
    /// The control state this tick left a fan in. A read-only channel is <see cref="FanControlState.NotControllable"/>
    /// whatever the loop attempted. A fan the loop did not act on - one without a config entry that is neither
    /// manual nor suspended - is left to the firmware: <see cref="FanControlState.FailSafe"/> while the fail-safe is in
    /// force, otherwise <see cref="FanControlState.HardwareAuto"/>.
    /// </summary>
    public (FanControlState State, string? CurveId) ControlOf(string fanId, bool canControl)
    {
        if (!canControl)
            return (FanControlState.NotControllable, null);
        foreach (FanAction action in Actions)
        {
            if (action.FanId == fanId)
                return (action.State, action.CurveId);
        }
        return (FailSafe == FailSafeState.None ? FanControlState.HardwareAuto : FanControlState.FailSafe, null);
    }
}
