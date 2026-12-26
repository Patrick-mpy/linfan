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
    /// After <see cref="SettleTime"/> the speed is read again at this interval until it is steady - a fan that has just
    /// started overshoots or is still spinning up, and a fixed wait alone stores that as its speed.
    /// </summary>
    public TimeSpan StabilizeInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long the speed must stay the same to count as steady: over this time it moved by less than the tolerance on
    /// average, so a tach that only jitters settles too. Two reads in a row are not enough - a slow fan changes by less than the tolerance from one to the next long before it is there (seen on a
    /// Nuvoton chip: 25 RPM a second, 9-21 s to its final speed), and it87 and nct6775 refresh their registers only every
    /// 1.5 s (HZ + HZ/2), so both can be one cached value.
    /// </summary>
    public TimeSpan SteadyTime { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>
    /// How long after the write a fan that it started from standstill is first read instead of <see cref="SettleTime"/>.
    /// One that still read standing at the settle time gets the part of it after the settle time (6 s by default) from its
    /// first turning read on. At a low PWM it spins up
    /// slowly (seen on a Nuvoton chip: 217 RPM after 3 s, 448 after 6 s, about 550 running).
    /// </summary>
    public TimeSpan SpinUpTime { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// The most extra time per step spent waiting for a steady speed; then the last read counts. Long enough for a slow
    /// fan (see <see cref="SteadyTime"/>).
    /// </summary>
    public TimeSpan MaxStabilizeTime { get; init; } = TimeSpan.FromSeconds(20);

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
