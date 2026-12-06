// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Services;

namespace LinFan.GuiSim;

/// <summary>The sensor driver load without pkexec: the simulator never runs anything as root.</summary>
internal sealed class NoDriverLoader : ISensorDriverLoader
{
    public bool IsAvailable => false;

    public Task<SensorDriverLoadResult> LoadAsync(IReadOnlyList<string> command) =>
        Task.FromResult(new SensorDriverLoadResult(null, "", "The GUI simulator loads no drivers."));
}
