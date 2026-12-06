// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;

namespace LinFan.App.Services;

/// <summary>
/// Linux: an XDG autostart entry, <c>$XDG_CONFIG_HOME/autostart/linfan.desktop</c> (default <c>~/.config</c>). An entry
/// the user copied by hand from the app menu (the way <c>docs/INSTALL.md</c> described) reads as on, not minimized, and
/// is replaced by the next change.
/// </summary>
public sealed class DesktopEntryAutostart : IAutostart
{
    private readonly string _path;
    private readonly IReadOnlyList<string> _command;

    public DesktopEntryAutostart(string path, IReadOnlyList<string> command)
    {
        _path = path;
        _command = command;
    }

    public bool IsSupported => true;
    public bool OnByDefault => false;

    public static string DefaultPath()
    {
        string? config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(config) || !Path.IsPathRooted(config))
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(config, "autostart", "linfan.desktop");
    }

    public AutostartState Read()
    {
        try
        {
            if (!File.Exists(_path))
                return new(false, false);
            string[] lines = File.ReadAllLines(_path);
            // Both keys switch an entry off without removing it (the spec's Hidden, GNOME's own switch).
            bool off = lines.Any(l => IsKey(l, "Hidden", "true") || IsKey(l, "X-GNOME-Autostart-enabled", "false"));
            bool minimized = lines.Any(l => l.StartsWith("Exec=", StringComparison.Ordinal) && l.Contains(IAutostart.MinimizedArg, StringComparison.Ordinal));
            return new(!off, !off && minimized);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, false);
        }
    }

    public bool Write(AutostartState state)
    {
        try
        {
            if (!state.Enabled)
            {
                File.Delete(_path);
                return true;
            }
            // A line break would end the Exec key and start a key of its own.
            if (_command.Any(arg => arg.Any(char.IsControl)))
                return false;
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, Entry(_command, state.Minimized));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static string Entry(IReadOnlyList<string> command, bool minimized)
    {
        IEnumerable<string> args = minimized ? command.Append(IAutostart.MinimizedArg) : command;
        var sb = new StringBuilder();
        sb.Append("[Desktop Entry]\n");
        sb.Append("Type=Application\n");
        sb.Append("Name=LinFan\n");
        sb.Append("Exec=").AppendJoin(' ', args.Select(Quote)).Append('\n');
        sb.Append("Icon=linfan\n");
        sb.Append("Terminal=false\n");
        return sb.ToString();
    }

    // Desktop Entry Specification, "The Exec key": a literal % is %% (else a field code); an argument in double quotes
    // escapes ", `, $ and \ with a backslash; the key's value then escapes each backslash once more.
    private static string Quote(string arg)
    {
        arg = arg.Replace("%", "%%", StringComparison.Ordinal);
        if (arg.Length > 0 && arg.All(c => char.IsLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or '%'))
            return arg;
        var sb = new StringBuilder("\"");
        foreach (char c in arg)
        {
            if (c is '"' or '`' or '$' or '\\')
                sb.Append('\\');
            sb.Append(c);
        }
        return sb.Append('"').ToString().Replace("\\", "\\\\", StringComparison.Ordinal);
    }

    private static bool IsKey(string line, string key, string value)
    {
        int eq = line.IndexOf('=');
        return eq > 0 && line[..eq].Trim() == key && line[(eq + 1)..].Trim().Equals(value, StringComparison.OrdinalIgnoreCase);
    }
}
