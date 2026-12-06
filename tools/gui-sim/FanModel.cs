// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.GuiSim;

/// <summary>
/// How one simulated fan answers its PWM: standing below its start point, from there rising from its lowest to its
/// highest speed. Deterministic - no noise - so two runs of a script show the same numbers. The faults are set from the
/// command thread and read on the daemon's threads, hence the volatile fields.
/// </summary>
internal sealed class FanModel
{
    private readonly byte _startPwm;
    private readonly int _minRpm;
    private readonly int _maxRpm;
    private readonly bool _empty;
    private double _factor = 1;
    private volatile TachFault _fault;

    public FanModel(ScenarioFan fan)
    {
        FanId = fan.Id;
        TachId = fan.Tach;
        AutoPwm = fan.AutoPwm;
        _startPwm = fan.StartPwm;
        _minRpm = fan.MinRpm;
        _maxRpm = fan.MaxRpm;
        _empty = fan.Empty;
    }

    public string FanId { get; }
    public string? TachId { get; }

    /// <summary>The PWM the firmware sets while the output is on hardware auto.</summary>
    public byte AutoPwm { get; }

    /// <summary>Scales the speed (1 = as calibrated; 0.5 = a slower fan swapped in on the same header).</summary>
    public double Factor
    {
        get => Volatile.Read(ref _factor);
        set => Volatile.Write(ref _factor, value);
    }

    public TachFault Fault
    {
        get => _fault;
        set => _fault = value;
    }

    /// <summary>What the speed sensor reads at <paramref name="pwm"/>.</summary>
    public double Read(byte pwm) => Fault switch
    {
        TachFault.Zero => 0,
        TachFault.NoReading => double.NaN,
        _ => _empty ? 0 : Math.Round(Rpm(_startPwm, _minRpm, _maxRpm, pwm) * Factor),
    };

    /// <summary>The speed of an undisturbed fan - also what the scenario's calibration samples are built from.</summary>
    public static int Rpm(byte startPwm, int minRpm, int maxRpm, byte pwm)
    {
        if (pwm < startPwm || maxRpm <= 0)
            return 0;
        double t = (pwm - startPwm) / (double)Math.Max(1, 255 - startPwm);
        return (int)Math.Round(minRpm + (maxRpm - minRpm) * Math.Pow(t, 0.85));
    }
}
