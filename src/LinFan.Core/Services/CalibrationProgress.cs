// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Core.Services;

/// <summary>
/// Fortschrittsmeldung während der Kalibrier-Rampe (für die Live-Anzeige in der GUI). Trägt nur die
/// Messwerte; die Phase ist während der Rampe stets „Messen", den Prozentwert leitet die GUI aus
/// <see cref="Pwm"/> ab (pwm·100/255) - ein vorformatierter Anzeigetext gehört nicht in die Domain.
/// <see cref="Settled"/> is <c>false</c> when the speed was still changing after the longest wait
/// (<see cref="CalibrationOptions.MaxStabilizeTime"/>): the step's value is the last read, not a steady one.
/// <see cref="Stage"/> says which part of the run it comes from; a <see cref="CalibrationStage.RunOut"/> report is how a
/// run-out ended, not a step.
/// </summary>
public sealed record CalibrationProgress(int Pwm, int Rpm, bool Settled = true, CalibrationStage Stage = CalibrationStage.Ramp);
