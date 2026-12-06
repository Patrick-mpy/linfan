// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.App.Tests;

/// <summary>
/// <see cref="FanControlResolver"/>: the overview's "Controlled by" follows the state the daemon reported per fan - one
/// test per state, plus the cases where nothing is known (offline, no report).
/// </summary>
public sealed class FanControlResolverTests
{
    private static readonly CurveConfig Quiet = new() { Id = "c1", Name = "Quiet" };

    private static MonitorSnapshot Snapshot(bool dryRun = false) => new(
        "ok", Array.Empty<SensorReading>(), Array.Empty<FanReading>(),
        new AppConfig { Curves = new[] { Quiet } }, Connected: true, DryRun: dryRun);

    private static FanReading Fan(FanControlState? state, string? curveId = null) =>
        new("pwm1", "CPU Fan", 1200, 128, CanControl: true, ControlState: state, ControlCurveId: curveId);

    private static FanControl Resolve(FanControlState? state, string? curveId = null, bool connected = true, bool dryRun = false) =>
        FanControlResolver.Resolve(Fan(state, curveId), Snapshot(dryRun), connected);

    [Fact]
    public void NoReport_IsUnknown()
    {
        FanControl control = Resolve(null);

        Assert.Null(control.State);
        Assert.Equal("unbekannt", control.Label);
        Assert.False(control.OpensCurve);
    }

    [Fact]
    public void Offline_IsUnknown_WhateverTheLastReportSaid()
    {
        FanControl control = Resolve(FanControlState.Curve, "c1", connected: false);

        Assert.Null(control.State);
        Assert.Equal("unbekannt", control.Label);
        Assert.Equal(ControlTone.Muted, control.Tone);
    }

    [Fact]
    public void Curve_IsAChipThatOpensTheCurve()
    {
        FanControl control = Resolve(FanControlState.Curve, "c1");

        Assert.Equal("Quiet", control.Label);
        Assert.Equal("c1", control.CurveId);
        Assert.True(control.OpensCurve);
        Assert.Equal(ControlTone.Normal, control.Tone);
    }

    [Fact]
    public void Curve_InADryRun_SaysSo()
    {
        FanControl control = Resolve(FanControlState.Curve, "c1", dryRun: true);

        Assert.Equal("Quiet (Dry-Run)", control.Label);
        Assert.True(control.OpensCurve);
        Assert.Contains("nicht geschrieben", control.Tooltip);
    }

    [Fact]
    public void NotControllable_SaysWhy_WhereTheDaemonKnowsIt()
    {
        var locked = new FanReading("pwm1", "Fan", 2100, 0, CanControl: false,
            ControlState: FanControlState.NotControllable, ReadOnlyReason: FanReadOnlyReason.DriverLocked);

        FanControl control = FanControlResolver.Resolve(locked, Snapshot(), connected: true);

        Assert.Equal("Nicht steuerbar", control.Label);
        Assert.Equal(ReadOnlyReasonText.Of(FanReadOnlyReason.DriverLocked), control.Tooltip);
        Assert.Equal("Dieser Lüfter liefert nur Messwerte.", Resolve(FanControlState.NotControllable).Tooltip); // unknown
    }

    [Fact]
    public void FailSafe_InADryRun_SaysNothingIsWritten()
    {
        FanControl control = Resolve(FanControlState.FailSafe, dryRun: true);

        Assert.Equal(FanControlState.FailSafe, control.State);
        Assert.Equal("Fail-Safe (Dry-Run)", control.Label);
        Assert.Equal(ControlTone.Danger, control.Tone);
        Assert.Contains("nichts geschrieben", control.Tooltip);
        Assert.DoesNotContain("Hardware-Auto", control.Tooltip);
    }

    [Fact]
    public void Curve_TheConfigDoesNotKnow_ShowsItsId()
    {
        Assert.Equal("gone", Resolve(FanControlState.Curve, "gone").Label);
    }

    [Fact]
    public void CurveHolding_IsAWarningChip_ThatSaysTheValueIsHeld()
    {
        FanControl control = Resolve(FanControlState.CurveHolding, "c1");

        Assert.Equal("Quiet (hält letzten Wert)", control.Label);
        Assert.Equal(ControlTone.Warning, control.Tone);
        Assert.True(control.OpensCurve);
        Assert.DoesNotContain("Hardware-Auto", control.Tooltip);
    }

    /// <summary>
    /// A silent stop: the curve stands the fan still on purpose - its name with „steht", no warning, and a click opens the
    /// curve that will start it again.
    /// </summary>
    [Fact]
    public void Stopped_NamesTheCurve_AndSaysTheFanStands_WithoutAWarning()
    {
        FanControl control = Resolve(FanControlState.Stopped, "c1");

        Assert.Equal(FanControlState.Stopped, control.State);
        Assert.Equal("Quiet (steht)", control.Label);
        Assert.Equal(ControlTone.Normal, control.Tone);
        Assert.True(control.OpensCurve);
        Assert.Equal("„Quiet“ steht auf 0 %, der Lüfter steht still. Er läuft wieder an, sobald die Kurve steigt. Klick öffnet die Kurve.",
            control.Tooltip);
    }

    /// <summary>
    /// A kick starting the fan from a stop, and the full speed after a failed restart, are the curve's own doing: the
    /// daemon reports them as <see cref="FanControlState.Curve"/>, so the chip names the curve as ever - the phase has no
    /// text of its own here (the failed restart is a hint, see <c>OverviewHintsTests</c>).
    /// </summary>
    [Theory]
    [InlineData(SilentStopPhase.Starting)]
    [InlineData(SilentStopPhase.RestartFailed)]
    public void ASilentStopPhase_KeepsTheCurvesChip(SilentStopPhase phase)
    {
        FanReading fan = Fan(FanControlState.Curve, "c1") with { Rpm = 0, Pwm = 255, SilentStop = phase };

        FanControl control = FanControlResolver.Resolve(fan, Snapshot(), connected: true);

        Assert.Equal("Quiet", control.Label);
        Assert.Equal(ControlTone.Normal, control.Tone);
        Assert.True(control.OpensCurve);
    }

    [Theory]
    [InlineData(FanControlState.Curve)]
    [InlineData(FanControlState.CurveHolding)]
    public void CurveStates_WithoutTheirCurve_OpenNothing(FanControlState state)
    {
        FanControl control = Resolve(state);

        Assert.False(control.OpensCurve);
        Assert.Equal(state, control.State);
    }

    [Fact]
    public void Manual()
    {
        FanControl control = Resolve(FanControlState.Manual);

        Assert.Equal("Manuell", control.Label);
        Assert.Equal(ControlTone.Warning, control.Tone);
        Assert.False(control.OpensCurve);
    }

    [Fact]
    public void HardwareAuto_WithoutACurve_SaysThereIsNone()
    {
        FanControl control = Resolve(FanControlState.HardwareAuto);

        Assert.Equal("Hardware-Auto", control.Label);
        Assert.Equal("Keine aktive Kurve - die Hardware regelt selbst.", control.Tooltip);
        Assert.False(control.OpensCurve);
    }

    private static FanControl ResolveHardwareAuto(bool curveOn) =>
        FanControlResolver.Resolve(Fan(FanControlState.HardwareAuto, "c1"), new MonitorSnapshot(
            "ok", Array.Empty<SensorReading>(), Array.Empty<FanReading>(),
            new AppConfig { Curves = new[] { Quiet with { Enabled = curveOn } } }, Connected: true, DryRun: false), connected: true);

    [Fact]
    public void HardwareAuto_WithACurve_NamesTheSwitchedOffCurve()
    {
        FanControl control = ResolveHardwareAuto(curveOn: false);

        Assert.Equal("Hardware-Auto", control.Label);
        Assert.Equal("Kurve „Quiet“ ist aus - die Hardware regelt selbst.", control.Tooltip);
        Assert.Equal(ControlTone.Muted, control.Tone);
        Assert.False(control.OpensCurve); // the curve is off - it controls nothing
    }

    /// <summary>An enabled curve the daemon names with hardware auto cannot read its source - not "the curve is off".</summary>
    [Fact]
    public void HardwareAuto_UnderACurveWithoutAReadableSensor_IsAWarning()
    {
        FanControl control = ResolveHardwareAuto(curveOn: true);

        Assert.Equal("Hardware-Auto", control.Label);
        Assert.Equal("Kurve „Quiet“ hat keinen lesbaren Sensor - solange regelt die Hardware den Lüfter selbst. "
            + "Prüf den Sensor der Kurve.", control.Tooltip);
        Assert.Equal(ControlTone.Warning, control.Tone);
        Assert.False(control.OpensCurve);
    }

    private static FanControl ResolveFullSpeed(string? curveId, bool curveOn = true, bool pump = false) =>
        FanControlResolver.Resolve(Fan(FanControlState.FullSpeed, curveId), new MonitorSnapshot(
            "ok", Array.Empty<SensorReading>(), Array.Empty<FanReading>(),
            new AppConfig
            {
                Curves = new[] { Quiet with { Enabled = curveOn } },
                Fans = new[] { new FanConfig { FanId = "pwm1", AssignedCurveId = curveId, IsPump = pump } },
            },
            Connected: true, DryRun: false), connected: true);

    [Fact]
    public void FullSpeed_WithoutACurve_SaysWhyAndWhatHelps()
    {
        FanControl control = ResolveFullSpeed(curveId: null);

        Assert.Equal("Volle Drehzahl", control.Label);
        Assert.Equal("Keine aktive Kurve - Hardware-Auto steht für diesen Lüfter gerade nicht zur Verfügung, deshalb hält "
            + "LinFan ihn auf voller Drehzahl. Gib ihm eine Kurve, damit er leiser läuft.", control.Tooltip);
        Assert.Equal(ControlTone.Muted, control.Tone);
        Assert.False(control.OpensCurve);
    }

    [Fact]
    public void FullSpeed_WithASwitchedOffCurve_OffersToSwitchItOn()
    {
        FanControl control = ResolveFullSpeed("c1", curveOn: false);

        Assert.StartsWith("Kurve „Quiet“ ist aus - Hardware-Auto steht", control.Tooltip);
        Assert.Equal(ControlTone.Muted, control.Tone);
    }

    [Fact]
    public void FullSpeed_UnderACurveWithoutAReadableSensor_IsAWarning()
    {
        FanControl control = ResolveFullSpeed("c1", curveOn: true);

        Assert.Equal("Kurve „Quiet“ kann ihren Sensor nicht lesen - zur Sicherheit läuft der Lüfter auf voller Drehzahl. "
            + "Prüf den Sensor der Kurve.", control.Tooltip);
        Assert.Equal(ControlTone.Warning, control.Tone);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("c1")]
    public void FullSpeed_OfAPump_SaysHardwareAutoCouldStopIt(string? curveId)
    {
        FanControl control = ResolveFullSpeed(curveId, curveOn: false, pump: true);

        Assert.StartsWith("Die Pumpe läuft auf voller Drehzahl", control.Tooltip);
        Assert.Contains("Hardware-Auto könnte eine Pumpe anhalten", control.Tooltip);
    }

    [Theory]
    [InlineData(FanControlState.Calibrating, "Kalibrierung", ControlTone.Accent)]
    [InlineData(FanControlState.Identifying, "Identifizieren (100 %)", ControlTone.Accent)]
    [InlineData(FanControlState.IdentifyThrottled, "Gedrosselt (Identifizieren)", ControlTone.Accent)]
    [InlineData(FanControlState.Coupling, "Tacho-Kopplung", ControlTone.Accent)]
    [InlineData(FanControlState.CouplingThrottled, "Gedrosselt (Tacho-Kopplung)", ControlTone.Accent)]
    [InlineData(FanControlState.FailSafe, "Fail-Safe", ControlTone.Danger)]
    [InlineData(FanControlState.Failed, "Fehler", ControlTone.Danger)]
    [InlineData(FanControlState.NotControllable, "Nicht steuerbar", ControlTone.Muted)]
    public void OtherStates_HaveTheirLabelAndTone(FanControlState state, string label, ControlTone tone)
    {
        FanControl control = Resolve(state);

        Assert.Equal(state, control.State);
        Assert.Equal(label, control.Label);
        Assert.Equal(tone, control.Tone);
        Assert.False(control.OpensCurve);
    }

    [Fact]
    public void EveryState_HasATextOfItsOwn()
    {
        // A state added to the daemon without a text here would show its resource key (or "unknown").
        foreach (FanControlState state in Enum.GetValues<FanControlState>())
        {
            FanControl control = Resolve(state, "c1");
            Assert.Equal(state, control.State);
            Assert.DoesNotContain("Overview.", control.Label);
            Assert.DoesNotContain("Overview.", control.Tooltip);
        }
    }
}
