// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Services;
using LinFan.Ipc.Messages;

namespace LinFan.App.Controllers;

/// <summary>
/// Remembers, for this GUI session, which fan outputs look like an empty header - a mainboard connector with nothing
/// plugged in. It only proposes: the assistant marks such an output „Nicht angeschlossen"
/// (<see cref="LinFan.Core.Models.FanLocation.NotConnected"/>) when the user switches it off and it has no position yet -
/// visible and undoable there (<c>OnboardingController.AutoMark</c>). What leaves a fan out of the airflow views is that
/// position alone; nothing here touches a command or the control path.
/// <para>
/// <b>The rule.</b> An output counts as empty once LinFan drove it this session and nothing turned: the speed-sensor
/// coupling ended without any sensor responding (<see cref="TachMappingPhase.NoResponse"/>), or a calibration found it
/// turning at no step, full speed included (<see cref="CalibrationFailReason.NeverTurned"/>) - and in both cases the
/// fan's own speed reading was there and read 0. It stops counting for good as soon as the fan reads a speed above 0.
/// The assistant applies it only to a fan switched off (hardware auto), never to a pump.
/// </para>
/// <para>
/// <b>Why not less.</b> Passive signals cannot tell an empty header from a real fan: a fan in the firmware's zero-RPM or
/// fan-stop mode reads 0 for as long as it stays cool, and the power a fan on hardware auto reports is not reliable on
/// every platform. Only a fan LinFan drove that still did not turn is evidence - and even that cannot tell an empty header
/// from a fan whose speed signal does not reach this sensor (no tach wire, a splitter, a wrong pairing: it reads 0 too).
/// So the mark it leads to is a proposal the user sees and can take back, and a fan without any speed reading (null) gives
/// no evidence at all. Neither result is stored by the daemon, so the evidence lasts until the GUI closes.
/// </para>
/// </summary>
public sealed class EmptyFanHeaders
{
    private readonly HashSet<string> _empty = new(StringComparer.Ordinal);
    private readonly HashSet<string> _turned = new(StringComparer.Ordinal);

    /// <summary>Counts up whenever the set of empty outputs changes - a view rebuilt from it can tell it is out of date.</summary>
    public int Version { get; private set; }

    /// <summary>Whether the output <paramref name="fanId"/> looks empty (see the rule above).</summary>
    public bool IsEmpty(string fanId) => _empty.Contains(fanId);

    /// <summary>Takes the evidence of one snapshot; a disconnected one carries none.</summary>
    public void Observe(MonitorSnapshot snapshot)
    {
        if (!snapshot.Connected)
            return;
        bool changed = false;
        foreach (FanReading fan in snapshot.Fans)
        {
            if (fan.Rpm > 0 && _turned.Add(fan.Id))
                changed |= _empty.Remove(fan.Id);
        }
        if (snapshot.TachMapping is { Running: false, Phase: TachMappingPhase.NoResponse } coupling)
            changed |= MarkIfStill(snapshot, coupling.FanId);
        if (snapshot.Calibration is { Running: false, FailReason: CalibrationFailReason.NeverTurned } calibration)
            changed |= MarkIfStill(snapshot, calibration.FanId);
        if (changed)
            Version++;
    }

    // A fan without a speed reading (null) gives no evidence: it may be a real fan whose sensor is not known.
    private bool MarkIfStill(MonitorSnapshot snapshot, string fanId) =>
        !_turned.Contains(fanId)
        && snapshot.Fans.FirstOrDefault(f => f.Id == fanId) is { Rpm: 0 }
        && _empty.Add(fanId);
}
