// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Services;

namespace LinFan.App.UiTests;

/// <summary>A login entry in memory: what was written is read back, unless <see cref="FailWrites"/>.</summary>
internal sealed class FakeAutostart : IAutostart
{
    public AutostartState State { get; set; } = new(false, false);
    public bool IsSupported { get; set; } = true;
    public bool OnByDefault { get; set; }
    public bool FailWrites { get; set; }
    public List<AutostartState> Writes { get; } = new();

    public AutostartState Read() => State;

    public bool Write(AutostartState state)
    {
        Writes.Add(state);
        if (FailWrites)
            return false;
        State = state;
        return true;
    }
}
