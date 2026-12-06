// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>The <see cref="IAutostart"/> of the running OS - a runtime check, so one binary is right everywhere.</summary>
public static class Autostart
{
    public static IAutostart ForCurrentOs()
    {
        IReadOnlyList<string> command = LaunchCommand(Environment.ProcessPath ?? "", AppContext.BaseDirectory, File.Exists);
        return OperatingSystem.IsWindows() ? new WindowsAutostart(command)
            : OperatingSystem.IsLinux() ? new DesktopEntryAutostart(DesktopEntryAutostart.DefaultPath(), command)
            : new UnsupportedAutostart();
    }

    /// <summary>
    /// How to start this build at login, as program plus arguments. The Linux install's launcher (<c>linfan-gui</c> next to
    /// the <c>gui</c> folder, see <c>packaging/install.sh</c>) first: it pins the runtime the install chose, also after a
    /// reinstall with another one. Otherwise the app host, or a <c>dotnet</c> host with the app's dll.
    /// </summary>
    internal static IReadOnlyList<string> LaunchCommand(string processPath, string baseDirectory, Func<string, bool> fileExists)
    {
        string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(baseDirectory));
        if (parent is not null && fileExists(Path.Combine(parent, "linfan-gui")))
            return [Path.Combine(parent, "linfan-gui")];
        return Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? [processPath, Path.Combine(baseDirectory, "LinFan.App.dll")]
            : [processPath];
    }

    private sealed class UnsupportedAutostart : IAutostart
    {
        public bool IsSupported => false;
        public bool OnByDefault => false;
        public AutostartState Read() => new(false, false);
        public bool Write(AutostartState state) => false;
    }
}
