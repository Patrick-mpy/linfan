// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;

namespace LinFan.Core.Services;

/// <summary>Parameter der Lüfter-Kalibrierung.</summary>
public sealed record CalibrationOptions
{
    /// <summary>PWM-Schrittweite der Rampe (0..255).</summary>
    public int StepSize { get; init; } = 32;

    /// <summary>Wartezeit nach jedem Schritt, bis sich die Drehzahl eingependelt hat.</summary>
    public TimeSpan SettleTime { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// After <see cref="SettleTime"/> the speed is read again at this interval until two reads agree - a fan that
    /// has just started overshoots or is still spinning up, and a fixed wait alone stores that as its speed.
    /// </summary>
    public TimeSpan StabilizeInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long a driver may hand out the same cached speed: it87 and nct6775 refresh their registers only every 1.5 s
    /// (HZ + HZ/2), so two reads <see cref="StabilizeInterval"/> apart can be one value read twice. A read equal to the one
    /// before counts as agreeing only this long after the last read that counted; a read that differs shows a fresh value
    /// and counts at once.
    /// </summary>
    public TimeSpan TachRefreshTime { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long after the write a fan that it started from standstill is first read instead of <see cref="SettleTime"/>.
    /// One that still read standing at the settle time gets the part of it after the settle time (6 s by default) from its
    /// first turning read on. At a low PWM it spins up so
    /// slowly that two reads a second apart already agree halfway (seen on a Nuvoton chip: 217 RPM after 3 s, 448 after
    /// 6 s, about 550 running); its speed is then also only taken once three reads agree.
    /// </summary>
    public TimeSpan SpinUpTime { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>The most extra time per step spent waiting for a steady speed; then the last read counts.</summary>
    public TimeSpan MaxStabilizeTime { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// The most time the fan may take at PWM 0 before the first sample - it comes from hardware auto, possibly at full
    /// speed, and a large fan coasts a while. The run-out ends sooner once the fan stood for <see cref="StandstillTime"/>
    /// or turns at a steady speed (it runs at a duty of 0).
    /// </summary>
    public TimeSpan RunOutTime { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a fan must read standing before it counts as stopped. A tach reads 0 below its lowest measurable speed
    /// while the rotor still coasts (5-10 s seen on a Nuvoton chip); a ramp step taken then catches the coasting fan and
    /// stores a PWM that would not start it as its start point.
    /// </summary>
    public TimeSpan StandstillTime { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Vorgabe der Temperatur-Obergrenze, wenn keine aus der Config durchgereicht wird.</summary>
    public const double DefaultFailSafeTempC = AppConfig.DefaultFailSafeTempC; // zentrale Quelle: AppConfig

    /// <summary>Temperatur-Obergrenze: darüber wird die Kalibrierung abgebrochen (Fail-Safe).</summary>
    public double FailSafeTempC { get; init; } = DefaultFailSafeTempC;

    /// <summary>
    /// The configured fans, for their speed-sensor couplings: the calibration measures with the sensor
    /// <see cref="FanTachometers"/> gives the fan - its own coupling, else the backend's pairing unless another fan is
    /// coupled to that sensor. Empty = no couplings, the backend's pairing counts.
    /// </summary>
    public IReadOnlyList<FanConfig> Couplings { get; init; } = [];
}
