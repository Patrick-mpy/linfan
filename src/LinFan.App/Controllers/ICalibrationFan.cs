// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Controllers;

/// <summary>A fan the <see cref="CalibrationSequence"/> measures - the assistant's row, or a stand-in for a settings row.</summary>
public interface ICalibrationFan
{
    string FanId { get; }

    string DisplayName { get; }

    /// <summary>LinFan still drives it; a fan switched to hardware auto meanwhile is skipped.</summary>
    bool IsManaged { get; }

    /// <summary>A marked water pump - the texts call it a pump, not a fan.</summary>
    bool IsPump { get; }

    /// <summary>The live speed as shown („830 RPM"), for the coupling phase's text.</summary>
    string LiveRpmText { get; }

    /// <summary>Where the sequence stands for this fan; the sequence writes it, the host shows it.</summary>
    OnboardingCalibrationState CalibrationState { get; set; }
}
