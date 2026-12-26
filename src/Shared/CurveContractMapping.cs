// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;

namespace LinFan.Shared;

/// <summary>
/// Curve and calibration between the Core model and the IPC contract - the same both ways in the GUI and the daemon.
/// Compiled into both (a linked source file): it needs Core and Ipc together, and LinFan.Ipc stays free of Core. What
/// the two sides map differently - a fan's daemon-owned fields, the daemon's merge rules - stays with each side.
/// </summary>
internal static class CurveContractMapping
{
    public static IpcCurve ToIpcCurve(CurveConfig c)
    {
        // Prefer the schema-2 sources; with only the old single field set, derive them from it.
        IReadOnlyList<string> sources = CurveSourceResolver.ResolveSources(c.SourceSensorId, c.SourceSensorIds);

        return new IpcCurve(
            c.Id, c.Name,
            // The first sensor mirrored into the old field, so that an older peer still sees a source.
            sources.Count > 0 ? sources[0] : "",
            c.HysteresisC,
            c.Points.Select(p => new IpcCurvePoint(p.TemperatureC, p.Percent)).ToList(),
            sources,
            c.Aggregation.ToString(),
            c.InterpolationMode.ToString(),
            c.Enabled,
            c.SmoothingSeconds);
    }

    public static CurveConfig ToCoreCurve(IpcCurve c)
    {
        // Prefer the schema-2 sources; an older peer sends only the old single field.
        IReadOnlyList<string> sources = CurveSourceResolver.ResolveSources(c.SourceSensorId, c.SourceSensorIds);

        return new CurveConfig
        {
            Id = c.Id,
            Name = c.Name,
            Enabled = c.Enabled,
            SourceSensorIds = sources,
            Aggregation = CurveSourceResolver.ParseAggregation(c.Aggregation),
            HysteresisC = c.HysteresisC,
            // An older peer without the field gets the Core default: smoothing stays on instead of silently dropping to 0.
            SmoothingSeconds = c.SmoothingSeconds ?? CurveConfig.DefaultSmoothingSeconds,
            InterpolationMode = CurveSourceResolver.ParseEnum(c.InterpolationMode, InterpolationMode.Linear),
            Points = c.Points.Select(p => new CurvePoint(p.TemperatureC, p.Percent)).ToList(),
        };
    }

    public static IpcFanCalibration ToIpcCalibration(FanCalibration cal) => new(
        cal.StartPwm, cal.MinRpm, cal.MaxRpm, cal.Tachometer,
        // An unsanitized file can carry "samples": null despite the annotation (see ConfigSanitizer).
        (cal.Samples ?? []).Select(s => new IpcCalibrationSample(s.Pwm, s.Rpm)).ToList(),
        cal.StopPwm, cal.Revision, cal.OutputMode?.ToString());

    /// <summary>
    /// A sample whose PWM is no raw value is dropped rather than clamped: clamped, it would claim a speed at a PWM it was
    /// not measured at. A JSON <c>null</c> in the series is no sample either. A stop PWM outside the raw range is no
    /// evidence and reads as none - clamped, it would claim a standstill nobody saw. An output mode this side does not know
    /// reads as not known.
    /// </summary>
    public static FanCalibration ToCoreCalibration(IpcFanCalibration cal) => new()
    {
        StartPwm = (byte)Math.Clamp(cal.StartPwm, 0, 255),
        MinRpm = cal.MinRpm,
        MaxRpm = cal.MaxRpm,
        Tachometer = string.IsNullOrWhiteSpace(cal.Tachometer) ? null : cal.Tachometer.Trim(),
        Samples = (cal.Samples ?? [])
            .Where(s => s is not null && s.Pwm is >= 0 and <= 255)
            .Select(s => new CalibrationSample((byte)s.Pwm, s.Rpm))
            .ToList(),
        StopPwm = cal.StopPwm is >= 0 and <= 255 ? (byte)cal.StopPwm.Value : null,
        Revision = cal.Revision ?? 0,
        OutputMode = cal.OutputMode is { } mode && Enum.IsDefined(typeof(FanOutputMode), mode)
            ? Enum.Parse<FanOutputMode>(mode) : null,
    };
}
