// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;

namespace LinFan.Core.Services;

/// <summary>
/// The temperature watchdog of the device actions that drive fans past the control loop - calibration, identification and
/// the speed-sensor coupling: over-temperature aborts at once; no readable temperature aborts after a few checks, since
/// such an action must not run without a watchdog. The control loop keeps its own watchdog next to it.
/// </summary>
public static class TemperatureGuard
{
    /// <summary>Checks in a row without a readable temperature that abort the action (no watchdog possible).</summary>
    public const int MaxBlindGuards = 4;

    /// <summary>
    /// Checks the hottest temperature against <paramref name="limitC"/> and returns the updated count of checks in a row
    /// without a readable temperature (pass it back in next time, 0 to start).
    /// </summary>
    /// <param name="blindMessage">The message of the <see cref="NoTemperatureReadingException"/> - it names the action.</param>
    /// <exception cref="OverTemperatureException">The hottest sensor is at or above <paramref name="limitC"/>.</exception>
    /// <exception cref="NoTemperatureReadingException">No temperature was readable for <see cref="MaxBlindGuards"/> checks.</exception>
    public static int Check(ISensorBackend sensors, double limitC, int blindGuards, string blindMessage)
    {
        double hottest = SensorAggregator.Hottest(sensors);
        if (!double.IsNaN(hottest) && hottest >= limitC)
            throw new OverTemperatureException(hottest, limitC);

        if (double.IsNaN(hottest))
        {
            if (blindGuards + 1 >= MaxBlindGuards)
                throw new NoTemperatureReadingException(blindMessage);
            return blindGuards + 1;
        }
        return 0;
    }
}
