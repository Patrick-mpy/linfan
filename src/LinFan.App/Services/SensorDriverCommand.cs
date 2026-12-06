// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>
/// The only commands this GUI asks polkit to run as root: the installed daemon's <c>load-driver</c>, exactly as the
/// installers lay it out (<c>/opt/linfan</c>, self-contained or <c>dotnet</c> from a system directory). The command comes
/// over the daemon's socket, and a process of this user could answer there in the daemon's place (<c>LINFAN_SOCKET</c>,
/// the user's runtime directory): a password prompt must never be for anything else - another program, a path the user
/// can change. A development build is not offered, the CLI's help names the command.
/// </summary>
public static class SensorDriverCommand
{
    private const string Daemon = "/opt/linfan/LinFan.Daemon";
    private const string DaemonDll = "/opt/linfan/LinFan.Daemon.dll";
    private const string Verb = "load-driver";

    // Where distributions and Microsoft's packages install dotnet - root's directories.
    private static readonly string[] Dotnets =
        ["/usr/bin/dotnet", "/usr/lib/dotnet/dotnet", "/usr/share/dotnet/dotnet", "/usr/lib64/dotnet/dotnet"];

    /// <summary>Whether <paramref name="command"/> is one of the allowed forms, argument by argument.</summary>
    public static bool IsAllowed(IReadOnlyList<string> command) =>
        command is [Daemon, Verb] || (command is [var dotnet, DaemonDll, Verb] && Dotnets.Contains(dotnet));

    /// <summary>An allowed command as typed into a terminal (its fixed paths need no quoting).</summary>
    public static string ForTerminal(IReadOnlyList<string> command) => string.Join(' ', command.Prepend("sudo"));
}
