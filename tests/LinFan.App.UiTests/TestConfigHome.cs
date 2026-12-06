// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;

namespace LinFan.App.UiTests;

/// <summary>
/// Keeps the tests out of the developer's own ~/.config/linfan: a main window that closes writes its geometry to
/// ui.json under ApplicationData, and the GUI error log lives there too. On Linux and macOS .NET resolves
/// ApplicationData from XDG_CONFIG_HOME on every call, so one temporary folder for the run redirects both. Windows
/// takes %AppData% from the shell and cannot be redirected this way.
/// </summary>
internal static class TestConfigHome
{
    private static string? _dir;

#pragma warning disable CA2255 // must be in place before any test of the assembly runs
    [ModuleInitializer]
    public static void Isolate()
    {
        if (OperatingSystem.IsWindows())
            return;
        string dir = Directory.CreateTempSubdirectory("linfan-uitests-").FullName;
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", dir);
        _dir = dir;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Delete(dir);
    }
#pragma warning restore CA2255

    /// <summary>
    /// Empties the folder after a test: a window that test closed saved its size there, and the next test's window
    /// would open with it - a layout that depends on the order the tests ran in.
    /// </summary>
    public static void Reset()
    {
        if (_dir is not null)
            Delete(Path.Combine(_dir, "linfan"));
    }

    private static void Delete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { } // a leftover temp folder harms nothing
        catch (UnauthorizedAccessException) { }
    }
}
