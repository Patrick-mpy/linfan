// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>
/// The service's log file for the diagnosis ZIP (<see cref="ICommandSink.RequestServiceLogAsync"/>): its text when
/// <see cref="Outcome"/> is <see cref="ServiceLogOutcome.Received"/>, empty otherwise.
/// </summary>
public sealed record ServiceLogReading(ServiceLogOutcome Outcome, string Text = "")
{
    public static readonly ServiceLogReading NotConnected = new(ServiceLogOutcome.NotConnected);

    public static readonly ServiceLogReading NotSupported = new(ServiceLogOutcome.NotSupported);

    public static readonly ServiceLogReading NoAnswer = new(ServiceLogOutcome.NoAnswer);
}
