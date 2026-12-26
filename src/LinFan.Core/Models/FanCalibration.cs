// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Models;

/// <summary>Ergebnis der Lüfter-Kalibrierung: Anlaufpunkt, Drehzahlbereich und Roh-Messreihe.</summary>
public sealed record FanCalibration
{
    /// <summary>The <see cref="StartPwm"/> a calibration stores when the fan never started.</summary>
    public const byte NoSafeStart = 255;

    /// <summary>The lowest raw PWM at which the fan starts reliably (<see cref="NoSafeStart"/>: none found).</summary>
    public byte StartPwm { get; init; }

    public int MinRpm { get; init; }
    public int MaxRpm { get; init; }

    /// <summary>
    /// The raw series in ramp order, the run-out samples before the first standing one included
    /// (<c>CalibrationService.DrivenSamples</c> leaves them out).
    /// </summary>
    public IReadOnlyList<CalibrationSample> Samples { get; init; } = [];

    /// <summary>
    /// The speed sensor the calibration measured with, <c>null</c> for a calibration from before it was recorded. If the
    /// fan's speed is read from another sensor now, the series describes that sensor's fan, not necessarily this one.
    /// </summary>
    public string? Tachometer { get; init; }

    /// <summary>
    /// The PWM the calibration saw the fan stand still at - the ramp's first PWM, where it stood for the whole standstill
    /// time before the ramp and still stood at the first sample. <c>null</c> = no such evidence: a pump (never stopped), a
    /// fan that never stood there, or a calibration from before this was recorded. Only this makes a fan eligible for a
    /// silent stop (<see cref="Services.SilentStop"/>); it is never derived from the series afterwards.
    /// </summary>
    public byte? StopPwm { get; init; }

    /// <summary>
    /// How the calibration was measured (<see cref="Services.CalibrationService.CurrentRevision"/> when it was made); 0 =
    /// before revisions were recorded. A revision below the current one means the measurement has changed since and the
    /// fan should be calibrated again. Display only: it never changes how the fan is driven.
    /// </summary>
    public int Revision { get; init; }

    /// <summary>
    /// Whether the header drove the fan by voltage or by PWM while it was measured: the same raw value gives another speed
    /// in the other mode. <c>null</c> = not known (the platform does not tell, or a calibration from before it was recorded).
    /// </summary>
    public FanOutputMode? OutputMode { get; init; }
}
