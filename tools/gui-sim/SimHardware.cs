// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Daemon.Tests;

namespace LinFan.GuiSim;

/// <summary>
/// The simulator's hardware: the daemon tests' <see cref="FakeHardware"/> (which the daemon drives as its fan controller)
/// with this in front of it as the sensor backend. It adds what a scripted GUI session needs and FakeHardware leaves to
/// each test: every fan's speed sensor follows its own PWM (<see cref="FanModel"/>), firmware auto runs a fan at its auto
/// PWM, and changes asked for on the command thread reach the fake on the daemon's loop thread - in <see cref="Rescan"/>,
/// which the simulator's daemon calls at the start of every loop pass - so its plain lists never change under a reader.
/// </summary>
internal sealed class SimHardware : ISensorBackend, IHardwareRescan, IBackendDiagnostics
{
    private readonly ConcurrentQueue<Action<FakeHardware>> _pending = new();
    private readonly ConcurrentDictionary<string, FanModel> _byFan = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FanModel> _byTach = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _sensors = new(StringComparer.Ordinal);
    private long _passes;

    public SimHardware(Scenario scenario)
    {
        foreach (ScenarioSensor sensor in scenario.Sensors)
        {
            Fake.AddTempSensor(sensor.Id, sensor.Value, sensor.Label);
            _sensors[sensor.Id] = 0;
        }
        foreach (ScenarioFan fan in scenario.Fans)
            Add(Fake, fan, Register(fan));
    }

    public FakeHardware Fake { get; } = new();

    /// <summary>Loop passes of the daemon so far - one per tick.</summary>
    public long Passes => Interlocked.Read(ref _passes);

    public string? StartupWarning => null;

    public IReadOnlyList<SensorDescriptor> DiscoverSensors() => Fake.DiscoverSensors();

    public double ReadValue(SensorId id) =>
        _byTach.TryGetValue(id.Value, out FanModel? fan) ? fan.Read(PwmOf(fan)) : Fake.ReadValue(id);

    public HardwareRescan? Rescan()
    {
        while (_pending.TryDequeue(out Action<FakeHardware>? change))
            change(Fake);
        // What a chip reads back on hardware auto: the firmware's PWM, not the last one LinFan wrote.
        foreach (FanModel fan in _byFan.Values)
        {
            if (Fake.ModeLog.TryGetValue(fan.FanId, out FanMode mode) && mode == FanMode.Auto)
                Fake.Pwm[fan.FanId] = fan.AutoPwm;
        }
        Interlocked.Increment(ref _passes);
        return Fake.Rescan();
    }

    public void Dispose() => Fake.Dispose();

    public bool HasSensor(string id) => _sensors.ContainsKey(id);

    public FanModel? Fan(string id) => _byFan.GetValueOrDefault(id);

    public IEnumerable<string> FanIds => _byFan.Keys.Order(StringComparer.Ordinal);

    public IEnumerable<string> SensorIds => _sensors.Keys.Order(StringComparer.Ordinal);

    /// <summary>Sets a temperature, from the next loop pass on.</summary>
    public void SetTemperature(string id, double value) => _pending.Enqueue(hw => hw.Values[id] = value);

    /// <summary>A sensor that stops reading and is reported gone (a driver unloaded), or comes back.</summary>
    public void SetSensorPresent(string id, bool present, double value)
    {
        _pending.Enqueue(hw => hw.Values[id] = present ? value : double.NaN);
        if (present)
            Fake.SensorBackAtRescan.Enqueue(id);
        else
            Fake.LoseSensorAtRescan.Enqueue(id);
    }

    /// <summary>A fan output reported gone (its device removed), or back. Its speed sensor reads nothing while gone.</summary>
    public void SetFanPresent(FanModel fan, bool present)
    {
        fan.Fault = present ? TachFault.None : TachFault.NoReading;
        if (present)
            Fake.ComeBackAtRescan.Enqueue(fan.FanId);
        else
            Fake.LoseAtRescan.Enqueue(fan.FanId);
    }

    /// <summary>A fan output that was not there before (a fan controller plugged in), found at the next loop pass.</summary>
    public void AddFan(ScenarioFan fan)
    {
        FanModel model = Register(fan);
        Fake.AppearAtRescan.Enqueue(hw => Add(hw, fan, model));
    }

    /// <summary>Every fan's PWM, mode and speed and every temperature as the fake has them now - a debugging view.</summary>
    public string Describe()
    {
        var sb = new StringBuilder();
        foreach (string id in FanIds)
        {
            FanModel fan = _byFan[id];
            string mode = Fake.ModeLog.TryGetValue(id, out FanMode m) ? m.ToString() : "?";
            double rpm = fan.TachId is null ? double.NaN : fan.Read(PwmOf(fan));
            string fault = fan.Fault == TachFault.None ? "" : $" fault={fan.Fault}";
            string factor = fan.Factor == 1 ? "" : string.Create(CultureInfo.InvariantCulture, $" factor={fan.Factor}");
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"fan {id} mode={mode} pwm={PwmOf(fan)} rpm={(double.IsNaN(rpm) ? "-" : rpm.ToString("0", CultureInfo.InvariantCulture))}{fault}{factor}");
        }
        foreach (string id in SensorIds)
        {
            double value = Fake.Values.GetValueOrDefault(id, double.NaN);
            sb.AppendLine(CultureInfo.InvariantCulture, $"temp {id} {value:0.#}");
        }
        sb.Append(CultureInfo.InvariantCulture, $"writes-fail={Fake.FailWrites} passes={Passes}");
        return sb.ToString();
    }

    private byte PwmOf(FanModel fan) =>
        Fake.ModeLog.TryGetValue(fan.FanId, out FanMode mode) && mode == FanMode.Auto
            ? fan.AutoPwm
            : Fake.Pwm.GetValueOrDefault(fan.FanId);

    // Every key a reader on another thread looks up exists before the daemon starts (or, for a fan added later, is
    // added on the loop thread): the fake's dictionaries then only ever have values replaced, never resized under a read.
    private static void Add(FakeHardware hw, ScenarioFan fan, FanModel model)
    {
        hw.Pwm[fan.Id] = model.AutoPwm;
        hw.ModeLog[fan.Id] = FanMode.Auto;
        if (fan.Tach is { } tach)
            hw.AddFanSensor(tach, 0, fan.TachLabel);
        hw.AddFan(fan.Id, fan.Controllable, fan.Tach, fan.Label,
            fan.Controllable ? null : FanReadOnlyReason.NoControlInterface);
    }

    private FanModel Register(ScenarioFan fan)
    {
        var model = new FanModel(fan);
        _byFan[fan.Id] = model;
        if (fan.Tach is { } tach)
            _byTach[tach] = model;
        return model;
    }
}
