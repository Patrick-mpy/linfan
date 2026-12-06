// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Controllers;

/// <summary>How a <see cref="CalibrationSequence"/> run ended.</summary>
public enum CalibrationRunEnd
{
    /// <summary>Every fan had its turn (single ones may have failed or been skipped - their state says).</summary>
    Finished,

    /// <summary>Stopped by the user (<see cref="CalibrationSequence.StopAsync"/>).</summary>
    Stopped,

    /// <summary>An exception ended it; <see cref="CalibrationSequence.InterruptedMessage"/> holds its text.</summary>
    Interrupted,
}
