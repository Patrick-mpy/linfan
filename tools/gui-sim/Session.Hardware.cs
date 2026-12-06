// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;

namespace LinFan.GuiSim;

// The 'hw' commands: what happens to the fake hardware. Each takes effect at the daemon's next loop pass (the speed
// faults at once); 'ticks' then lets the daemon and the GUI see it.
internal sealed partial class Session
{
    private string Hardware(List<string> args)
    {
        SimHardware hw = _stack.Hardware;
        string sub = args.Count > 1 ? args[1].ToLowerInvariant() : "status";
        string Arg2(string usage) => Arg(args, 2, usage);
        switch (sub)
        {
            case "status":
                foreach (string line in hw.Describe().Split(Environment.NewLine))
                    Line(line);
                return "hardware";

            case "temp":
                {
                    string id = Sensor(Arg2("hw temp <sensor> <°C>"));
                    double value = Number(Arg(args, 3, "hw temp <sensor> <°C>"));
                    hw.SetTemperature(id, value);
                    return string.Create(CultureInfo.InvariantCulture, $"{id} = {value} °C from the next tick");
                }

            case "rpm":
                {
                    FanModel fan = Fan(Arg2("hw rpm <fan> <factor>"));
                    double factor = Number(Arg(args, 3, "hw rpm <fan> <factor>"));
                    if (factor is < 0 or > 5)
                        throw new CommandException("factor: 0 to 5 (1 = as calibrated)");
                    fan.Factor = factor;
                    return string.Create(CultureInfo.InvariantCulture, $"{fan.FanId} turns at {factor} x its calibrated speed");
                }

            case "unplug":
                {
                    FanModel fan = Fan(Arg2("hw unplug <fan> [zero|none]"));
                    string how = args.Count > 3 ? args[3].ToLowerInvariant() : "zero";
                    fan.Fault = how switch
                    {
                        "zero" => TachFault.Zero,
                        "none" => TachFault.NoReading,
                        _ => throw new CommandException("hw unplug <fan> [zero|none]"),
                    };
                    return fan.Fault == TachFault.Zero
                        ? $"{fan.FanId}: speed sensor reads 0 (fan unplugged or stalled; the output still takes PWM)"
                        : $"{fan.FanId}: speed sensor reads nothing";
                }

            case "plug":
                {
                    FanModel fan = Fan(Arg2("hw plug <fan>"));
                    fan.Fault = TachFault.None;
                    fan.Factor = 1;
                    return $"{fan.FanId}: back to normal";
                }

            case "writefail":
                {
                    bool on = Arg2("hw writefail on|off").ToLowerInvariant() switch
                    {
                        "on" => true,
                        "off" => false,
                        _ => throw new CommandException("hw writefail on|off"),
                    };
                    hw.Fake.FailWrites = on;
                    return on ? "every PWM write fails (EIO)" : "PWM writes work";
                }

            case "remove":
                {
                    FanModel fan = Fan(Arg2("hw remove <fan>"));
                    hw.SetFanPresent(fan, present: false);
                    return $"{fan.FanId}: reported gone at the next tick";
                }

            case "return":
                {
                    FanModel fan = Fan(Arg2("hw return <fan>"));
                    hw.SetFanPresent(fan, present: true);
                    return $"{fan.FanId}: reported back at the next tick";
                }

            case "add":
                {
                    string id = Arg2("hw add <fan> [name]");
                    if (hw.Fan(id) is not null)
                        throw new CommandException($"{id} exists already.");
                    int slash = id.LastIndexOf('/');
                    string label = slash >= 0 ? id[(slash + 1)..] : id;
                    string tach = label.StartsWith("pwm", StringComparison.Ordinal)
                        ? id[..(slash + 1)] + "fan" + label[3..]
                        : id + "_tach";
                    hw.AddFan(new ScenarioFan
                    {
                        Id = id,
                        Tach = tach,
                        Label = args.Count > 3 ? string.Join(' ', args.Skip(3)) : label,
                        TachLabel = tach[(tach.LastIndexOf('/') + 1)..],
                    });
                    return $"{id} (speed sensor {tach}) appears at the next tick";
                }

            case "sensor":
                {
                    string id = Sensor(Arg2("hw sensor <id> gone|back"));
                    string state = Arg(args, 3, "hw sensor <id> gone|back").ToLowerInvariant();
                    if (state is not ("gone" or "back"))
                        throw new CommandException("hw sensor <id> gone|back");
                    double value = Scenario.Load(_options.Scenario).Sensors.FirstOrDefault(s => s.Id == id)?.Value ?? 40;
                    hw.SetSensorPresent(id, state == "back", value);
                    return $"{id} {state} at the next tick";
                }

            default:
                throw new CommandException($"Unknown 'hw {sub}' (try 'help').");
        }

        FanModel Fan(string id) => hw.Fan(id)
            ?? throw new CommandException($"No fan '{id}'. Fans: {string.Join(", ", hw.FanIds)}");

        string Sensor(string id) => hw.HasSensor(id)
            ? id
            : throw new CommandException($"No temperature sensor '{id}'. Sensors: {string.Join(", ", hw.SensorIds)}");
    }
}
