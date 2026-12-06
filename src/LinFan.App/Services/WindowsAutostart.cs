// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.Versioning;
using Microsoft.Win32;

namespace LinFan.App.Services;

/// <summary>
/// Windows: the value <c>LinFan</c> under <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c> - this user's own
/// entry, which the GUI can change without admin rights. Installers up to 0.5 wrote a machine-wide one (HKLM); the
/// installer now removes that, so there is only this switch.
/// <para>
/// Task Manager and Settings › Apps › Startup switch an entry off without removing it: a value of the same name under
/// <c>Explorer\StartupApproved\Run</c> whose first byte is odd. That reads as off; switching it on here removes the
/// mark, so this switch wins.
/// </para>
/// </summary>
public sealed class WindowsAutostart : IAutostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "LinFan";
    private readonly IReadOnlyList<string> _command;

    public WindowsAutostart(IReadOnlyList<string> command) => _command = command;

    public bool IsSupported => OperatingSystem.IsWindows();
    public bool OnByDefault => true;

    public AutostartState Read()
    {
        if (!OperatingSystem.IsWindows())
            return new(false, false);
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey);
            if (key?.GetValue(ValueName) is not string value)
                return new(false, false);
            using RegistryKey? approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
            return IsSwitchedOff(approved?.GetValue(ValueName))
                ? new(false, false)
                : new(true, value.Contains(IAutostart.MinimizedArg, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(false, false);
        }
    }

    public bool Write(AutostartState state) => OperatingSystem.IsWindows() && WriteValue(state);

    [SupportedOSPlatform("windows")]
    private bool WriteValue(AutostartState state)
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (state.Enabled)
                key.SetValue(ValueName, CommandLine(_command, state.Minimized), RegistryValueKind.String);
            else
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            using RegistryKey? approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
            approved?.DeleteValue(ValueName, throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal static bool IsSwitchedOff(object? approved) => approved is byte[] { Length: > 0 } bytes && (bytes[0] & 1) == 1;

    internal static string CommandLine(IReadOnlyList<string> command, bool minimized) =>
        string.Join(' ', command.Select(a => $"\"{a}\"")) + (minimized ? " " + IAutostart.MinimizedArg : "");
}
