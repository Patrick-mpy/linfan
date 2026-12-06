// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.Daemon;

/// <summary>
/// Writes what the calibration check compared (<see cref="AppConfig.PlausibilityTrace"/>) to its own file: a line per fan
/// whenever its verdict changes and otherwise once a minute, so a long observation of a fan stays small and near-misses
/// of the tolerances (a ratio close to 0.7 or 1.3) are still visible. The file is a <see cref="CappedLogFile"/> next to
/// the daemon's log - capped, one rolled file, owner-only - and never part of the live log stream or the journal.
/// </summary>
internal sealed class PlausibilityTraceWriter
{
    public const string FileName = "plausibility.log";
    private const long MaxBytes = 1024 * 1024;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly CappedLogFile _file;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, (CalibrationMismatch? Verdict, CalibrationMismatch? Reported, long At)> _last =
        new(StringComparer.Ordinal);

    public PlausibilityTraceWriter(string path, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _file = new CappedLogFile(path, MaxBytes, () =>
            "# LinFan plausibility trace - one line per fan on a changed verdict and at most once a minute. "
            + "ratio = rpm / expected (Slower below 0.7, Faster above 1.3, and 300 RPM off); verdict = this reading, "
            + "reported = the finding it made lasting; start = below the calibration's third turning sample.");
    }

    public string FilePath => _file.FilePath;

    /// <summary>Where the trace of a daemon whose log is at <paramref name="logPath"/> goes; <c>null</c> without a log folder.</summary>
    public static string? PathBeside(string? logPath) =>
        Path.GetDirectoryName(logPath) is { Length: > 0 } dir ? Path.Combine(dir, FileName) : null;

    public void Write(IReadOnlyList<PlausibilityReading> readings)
    {
        long now = _time.GetTimestamp();
        foreach (PlausibilityReading r in readings)
        {
            if (_last.TryGetValue(r.FanId, out var last) && last.Verdict == r.Verdict && last.Reported == r.Reported
                && _time.GetElapsedTime(last.At, now) < Interval)
                continue;
            _last[r.FanId] = (r.Verdict, r.Reported, now);
            _file.Append(string.Create(CultureInfo.InvariantCulture,
                $"{_time.GetLocalNow():yyyy-MM-dd HH:mm:ss.fff} fan={UntrustedText.Escape(r.FanId)} pwm={r.Pwm} rpm={r.Rpm:0} "
                + $"expected={r.ExpectedRpm:0} ratio={r.Ratio:0.00} start={(r.InStartRegion ? "yes" : "no")} "
                + $"verdict={r.Verdict?.ToString() ?? "plausible"} reported={r.Reported?.ToString() ?? "-"}"));
        }
    }
}
