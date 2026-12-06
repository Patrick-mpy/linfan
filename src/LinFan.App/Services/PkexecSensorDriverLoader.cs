// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;

namespace LinFan.App.Services;

/// <summary>Runs the load command through <c>/usr/bin/pkexec</c>: polkit asks for the administrator password.</summary>
public sealed class PkexecSensorDriverLoader : ISensorDriverLoader
{
    // An absolute path, not a PATH lookup: this program is what gets root.
    internal const string PkexecPath = "/usr/bin/pkexec";

    public bool IsAvailable => OperatingSystem.IsLinux() && File.Exists(PkexecPath);

    public Task<SensorDriverLoadResult> LoadAsync(IReadOnlyList<string> command)
    {
        // Checked here, at the step that gets root - not only where the button is offered.
        if (!SensorDriverCommand.IsAllowed(command))
            return Task.FromResult(new SensorDriverLoadResult(null, "", "Refused: not the installed daemon's load-driver."));
        return Run(command);
    }

    private static Task<SensorDriverLoadResult> Run(IReadOnlyList<string> command) => Task.Run(async () =>
    {
        var start = new ProcessStartInfo(PkexecPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string argument in command)
            start.ArgumentList.Add(argument);
        try
        {
            using Process process = Process.Start(start)
                ?? throw new InvalidOperationException($"{PkexecPath} did not start");
            // Both streams at once: a full pipe on the one not read would block the command.
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return new SensorDriverLoadResult(process.ExitCode, await output, await error);
        }
        catch (Exception ex)
        {
            return new SensorDriverLoadResult(null, "", ex.Message);
        }
    });
}
