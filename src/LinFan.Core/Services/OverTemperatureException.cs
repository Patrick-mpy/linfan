// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Services;

/// <summary>Thrown when a PWM operation (a calibration, say) aborts because of over-temperature.</summary>
public sealed class OverTemperatureException : Exception
{
    public double TemperatureC { get; }
    public double LimitC { get; }

    public OverTemperatureException(double temperatureC, double limitC)
        : base($"Over-temperature {temperatureC:0.0} °C ≥ {limitC:0.0} °C - fail-safe triggered.")
    {
        TemperatureC = temperatureC;
        LimitC = limitC;
    }
}
