// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;

namespace LinFan.GuiSim;

/// <summary>The command line.</summary>
internal sealed record SimOptions
{
    public const string Usage = """
        Usage: dotnet run --project tools/gui-sim -- [options]
          --headless            render off screen, PNGs via 'shot' (default)
          --window              a real desktop window to click with the mouse; input commands are off
          --scenario <name|file.json>
                                desktop (default) | fresh | a JSON file
          --print-scenario <name|file.json>
                                print the scenario as JSON and exit
          --script <file>       run the commands in the file
          --stdin               then read commands from stdin (the default without --script)
          --keep-going          a failing script command does not end the run
          --out <dir>           where 'shot' writes (default: <temp>/linfan-gui-sim/<time>)
          --speed <n>           daemon ticks per second = simulated seconds per second, 1-5 (default 4)
        """;

    public bool Window { get; init; }
    public string Scenario { get; init; } = "desktop";
    public string? PrintScenario { get; init; }
    public string? Script { get; init; }
    public bool Stdin { get; init; }
    public bool KeepGoing { get; init; }
    public string Out { get; init; } = "";
    public double Speed { get; init; } = 4;

    public static SimOptions Parse(string[] args)
    {
        var o = new SimOptions();
        bool stdin = false;
        for (int i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--headless": o = o with { Window = false }; break;
                case "--window": o = o with { Window = true }; break;
                case "--scenario": o = o with { Scenario = Value() }; break;
                case "--print-scenario": o = o with { PrintScenario = Value() }; break;
                case "--script": o = o with { Script = Path.GetFullPath(Value()) }; break;
                case "--stdin": stdin = true; break;
                case "--keep-going": o = o with { KeepGoing = true }; break;
                case "--out": o = o with { Out = Path.GetFullPath(Value()) }; break;
                case "--speed":
                    string speed = Value();
                    if (!double.TryParse(speed, NumberStyles.Float, CultureInfo.InvariantCulture, out double s) || s < 1 || s > 5)
                        throw new ArgumentException($"--speed {speed}: a number from 1 to 5.");
                    o = o with { Speed = s };
                    break;
                default: throw new ArgumentException($"Unknown option: {args[i]}");
            }
        }
        if (o.Out.Length == 0)
            o = o with
            {
                Out = Path.Combine(Path.GetTempPath(), "linfan-gui-sim",
                    DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)),
            };
        return o with { Stdin = stdin || o.Script is null };
    }
}
