// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using System.Text.Json.Serialization;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.GuiSim;

/// <summary>
/// The hardware the simulator starts with and the state of its setup: a built-in one (<see cref="Load"/> by name) or a
/// JSON file in this shape (<c>--print-scenario desktop</c> prints one to start from).
/// </summary>
internal sealed record Scenario
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public string Name { get; init; } = "";

    /// <summary>
    /// The setup was finished: the config names the sensors and fans, holds the calibrations and the curves. Otherwise
    /// the daemon starts without a config, as on a first install, and the setup assistant opens.
    /// </summary>
    public bool OnboardingCompleted { get; init; }

    public CaseType CaseType { get; init; } = CaseType.Tower;

    public IReadOnlyList<ScenarioSensor> Sensors { get; init; } = [];

    public IReadOnlyList<ScenarioFan> Fans { get; init; } = [];

    /// <summary>
    /// Optional: a LinFan config.json to start the daemon with instead of the one built from the settings above (a path
    /// relative to the scenario file). The hardware still comes from <see cref="Sensors"/> and <see cref="Fans"/>.
    /// </summary>
    public string? Config { get; init; }

    public static IReadOnlyList<string> BuiltIn { get; } = ["desktop", "fresh"];

    /// <summary>A built-in scenario by name, or a JSON file.</summary>
    public static Scenario Load(string nameOrPath)
    {
        switch (nameOrPath)
        {
            case "desktop":
                return Desktop();
            case "fresh":
                return Desktop() with { Name = "fresh", OnboardingCompleted = false };
        }
        if (!File.Exists(nameOrPath))
            throw new ArgumentException(
                $"Unknown scenario '{nameOrPath}': neither a built-in one ({string.Join(", ", BuiltIn)}) nor a file.");
        Scenario scenario = JsonSerializer.Deserialize<Scenario>(File.ReadAllText(nameOrPath), Json)
            ?? throw new ArgumentException($"Scenario file '{nameOrPath}' is empty.");
        if (scenario.Config is { } config && !Path.IsPathRooted(config))
            scenario = scenario with { Config = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(nameOrPath))!, config) };
        if (scenario.Name.Length == 0)
            scenario = scenario with { Name = Path.GetFileNameWithoutExtension(nameOrPath) };
        return scenario;
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>
    /// A generic tower desktop: a Super I/O chip with seven fan headers (CPU fan, AIO pump, four case fans of which two
    /// may stop, one empty header), a GPU with its own fan, CPU, GPU, board and NVMe temperatures. Made up on purpose -
    /// LinFan runs on hardware nobody here has seen.
    /// </summary>
    private static Scenario Desktop() => new()
    {
        Name = "desktop",
        OnboardingCompleted = true,
        Sensors =
        [
            new() { Id = "coretemp/temp1", Label = "Package id 0", Name = "CPU Package", Group = "CPU", Value = 48 },
            new() { Id = "coretemp/temp2", Label = "Core 0", Name = "CPU Cores", Group = "CPU", Value = 46 },
            new() { Id = "amdgpu/temp1", Label = "edge", Name = "GPU Edge", Group = "GPU", Value = 45 },
            new() { Id = "amdgpu/temp2", Label = "junction", Name = "GPU Hotspot", Group = "GPU", Value = 52 },
            new() { Id = "nct6798/temp1", Label = "SYSTIN", Name = "System", Group = "Mainboard", Value = 33 },
            new() { Id = "nct6798/temp2", Label = "AUXTIN0", Name = "Chipset", Group = "Mainboard", Value = 42 },
            new() { Id = "nct6798/temp3", Label = "AUXTIN1", Name = "VRM", Group = "Mainboard", Value = 44 },
            new() { Id = "nvme/temp1", Label = "Composite", Name = "NVMe SSD", Group = "Storage", Value = 40 },
        ],
        Fans =
        [
            Header(1, "CPU fan", FanLocation.CpuCooler, "cpu", start: 46, minRpm: 420, maxRpm: 1850, minPwm: 51),
            Header(2, "Pump", FanLocation.CpuCooler, "cpu", start: 40, minRpm: 1900, maxRpm: 3100, minPwm: 153) with { Pump = true },
            Header(3, "Front intake", FanLocation.CaseFrontIntake, "case", start: 51, minRpm: 300, maxRpm: 1400, minPwm: 56),
            Header(4, "Rear exhaust", FanLocation.CaseRearExhaust, "case", start: 48, minRpm: 320, maxRpm: 1500, minPwm: 56)
                with { StopAtZero = true },
            Header(5, "Top exhaust", FanLocation.CaseTopExhaust, "case", start: 48, minRpm: 320, maxRpm: 1500, minPwm: 56)
                with { StopAtZero = true },
            Header(6, "", FanLocation.NotConnected, null, start: 0, minRpm: 0, maxRpm: 0, minPwm: 0) with { Empty = true },
            Header(7, "Side intake", FanLocation.CaseSideIntake, "case", start: 56, minRpm: 280, maxRpm: 1200, minPwm: 60),
            new()
            {
                Id = "amdgpu/pwm1", Tach = "amdgpu/fan1", Label = "pwm1", TachLabel = "fan1",
                StartPwm = 40, MinRpm = 600, MaxRpm = 3200, AutoPwm = 60,
                Name = "GPU fan", Location = FanLocation.GpuCooler, Curve = "gpu", MinPwm = 0,
            },
        ],
    };

    private static ScenarioFan Header(int n, string name, FanLocation location, string? curve, byte start, int minRpm,
        int maxRpm, byte minPwm) => new()
        {
            Id = $"nct6798/pwm{n}",
            Tach = $"nct6798/fan{n}",
            Label = $"pwm{n}",
            TachLabel = $"fan{n}",
            StartPwm = start,
            MinRpm = minRpm,
            MaxRpm = maxRpm,
            Name = name,
            Location = location,
            Curve = curve,
            MinPwm = minPwm,
        };

    /// <summary>
    /// The config the daemon starts with, <c>null</c> for none (a first install). Built from the scenario: named sensors
    /// in their groups, every fan calibrated against its own <see cref="FanModel"/> (so the calibration check finds
    /// nothing until a fault is set), the curves the fans name, and two profiles.
    /// </summary>
    public AppConfig? BuildConfig()
    {
        if (Config is { } path)
            return new JsonConfigStore(path).Load();
        if (!OnboardingCompleted)
            return null;

        CurveConfig[] balanced = Fans.Select(f => f.Curve).OfType<string>().Distinct().Select(Curve).ToArray();
        CurveConfig[] quiet = balanced.Select(c => c with
        {
            Id = "q-" + c.Id,
            Points = c.Points.Select(p => new CurvePoint(p.TemperatureC + 5, Math.Max(0, p.Percent - 10))).ToArray(),
        }).ToArray();

        return AppConfig.Empty with
        {
            OnboardingCompleted = true,
            CaseType = CaseType,
            Sensors = Sensors.Select(s => new SensorConfig { SensorId = s.Id, Name = s.Name, Group = s.Group }).ToArray(),
            SensorGroups = Sensors.Select(s => s.Group).OfType<string>().Distinct().ToArray(),
            Fans = Fans.Select(FanConfigOf).ToArray(),
            Curves = balanced,
            Profiles =
            [
                new Profile
                {
                    Id = "p-balanced", Name = "Balanced", Curves = balanced,
                    Assignments = Fans.Select(f => new ProfileAssignment(f.Id, f.Curve)).ToArray(),
                },
                new Profile
                {
                    Id = "p-quiet", Name = "Quiet", Curves = quiet,
                    Assignments = Fans.Select(f => new ProfileAssignment(f.Id, f.Curve is null ? null : "q-" + f.Curve)).ToArray(),
                },
            ],
            ActiveProfileId = "p-balanced",
        };
    }

    private static FanConfig FanConfigOf(ScenarioFan f)
    {
        bool calibrated = f is { Controllable: true, Empty: false, Tach: not null };
        return new FanConfig
        {
            FanId = f.Id,
            Name = f.Name,
            MinPwm = f.MinPwm,
            AssignedCurveId = f.Curve,
            Location = f.Location,
            RpmSource = f.Tach,
            IsPump = f.Pump,
            StopAtZero = f.StopAtZero,
            // What the assistant leaves of an empty header: switched off (not controlled), marked not connected.
            Hidden = f.Empty,
            Calibration = calibrated ? Calibration(f) : null,
        };
    }

    private static FanCalibration Calibration(ScenarioFan f)
    {
        var samples = new List<CalibrationSample>();
        for (int pwm = 0; pwm < 255; pwm += 15)
            samples.Add(new CalibrationSample((byte)pwm, FanModel.Rpm(f.StartPwm, f.MinRpm, f.MaxRpm, (byte)pwm)));
        samples.Add(new CalibrationSample(255, f.MaxRpm));
        return new FanCalibration
        {
            StartPwm = f.StartPwm,
            MinRpm = f.MinRpm,
            MaxRpm = f.MaxRpm,
            Tachometer = f.Tach,
            Samples = samples,
            StopPwm = (byte)Math.Max(0, f.StartPwm - 12),
            Revision = CalibrationService.CurrentRevision,
        };
    }

    private CurveConfig Curve(string id)
    {
        string[] Group(string group) => Sensors.Where(s => s.Group == group).Select(s => s.Id).ToArray() is { Length: > 0 } ids
            ? ids
            : Sensors.Select(s => s.Id).ToArray();

        return id switch
        {
            "cpu" => new CurveConfig
            {
                Id = id,
                Name = "CPU",
                SourceSensorIds = Group("CPU"),
                Aggregation = SensorAggregation.Avg,
                InterpolationMode = InterpolationMode.Spline,
                Points = [new(30, 20), new(48, 35), new(62, 58), new(76, 85), new(88, 100)],
            },
            "gpu" => new CurveConfig
            {
                Id = id,
                Name = "GPU",
                SourceSensorIds = Group("GPU"),
                Aggregation = SensorAggregation.Max,
                Points = [new(45, 0), new(65, 45), new(82, 100)],
            },
            "case" => new CurveConfig
            {
                Id = id,
                Name = "Case",
                SourceSensorIds = Sensors.GroupBy(s => s.Group).Select(g => g.First().Id).ToArray(),
                Aggregation = SensorAggregation.Max,
                Points = [new(40, 0), new(55, 30), new(80, 85)],
            },
            _ => throw new ArgumentException($"Unknown curve '{id}' in the scenario: use cpu, gpu or case."),
        };
    }
}
