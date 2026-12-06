// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using LinFan.Core.Models;

namespace LinFan.Hardware.Linux;

/// <summary>
/// The mainboard's sensor chip (Super-I/O) and its driver. Unlike most hwmon drivers, the Super-I/O ones are not loaded by
/// the kernel on its own - a desktop board then shows neither its fans nor its temperatures. <see cref="Diagnose()"/> tells
/// the daemon (sandboxed, it cannot load modules) what is missing; <see cref="Load"/> is the root-only fix the setup
/// assistant runs through <c>pkexec</c>: it tries the in-tree drivers in turn, keeps the one that finds a chip and makes it
/// load at every boot. Drivers outside the kernel (it87 for IT8688E and newer, nct6687d) and driver options are never
/// touched - they are only named.
/// </summary>
[SupportedOSPlatform("linux")]
public static class LinuxSensorDrivers
{
    /// <summary>
    /// The in-tree Super-I/O drivers that probe the chip's ports themselves and bind nothing when it is not theirs: Nuvoton
    /// NCT67xx (ASUS, MSI, ASRock), ITE IT87xx (mostly Gigabyte), Nuvoton NCT6683/6686/6687 (some MSI and Intel boards,
    /// read-only), older Winbond/Nuvoton, Fintek. Tried in this order. Only while no chip is bound: nothing else uses the
    /// Super-I/O ports then.
    /// </summary>
    internal static readonly string[] Candidates = ["nct6775", "it87", "nct6683", "w83627ehf", "f71882fg"];

    /// <summary>
    /// Board-level drivers that read the mainboard's fans another way (the vendor's EC or WMI): with one of them bound,
    /// a missing Super-I/O driver is no gap worth a root prompt.
    /// </summary>
    private static readonly string[] BoardDrivers = ["dell_smm", "asus_wmi_sensors", "asusec", "hp_wmi_sensors"];

    /// <summary>Exit code of <see cref="Load"/>: no in-tree driver found a chip.</summary>
    public const int NoChipExitCode = 4;

    /// <summary>
    /// Exit code of <see cref="Load"/>: a driver refused because the firmware (ACPI) claims the chip's registers - the
    /// resource conflict <see cref="SensorDriverProblem.LoadedWithoutChip"/> explains. LinFan never works around it.
    /// </summary>
    public const int ResourceConflictExitCode = 5;

    /// <summary>Where <see cref="Load"/> records the driver that found a chip; read by systemd-modules-load at boot.</summary>
    internal const string ModulesLoadFile = "/etc/modules-load.d/linfan.conf";

    private const string HwmonRoot = "/sys/class/hwmon";
    private const string ModuleRoot = "/sys/module";
    private const string ChassisTypePath = "/sys/class/dmi/id/chassis_type";

    /// <summary>
    /// What is missing, or <c>null</c> when a sensor chip is bound, the board's fans come another way, or the machine is
    /// not a desktop or server by its firmware (a laptop's fans hang off its EC; a VM, a mini PC or a board without DMI may
    /// have no Super-I/O chip at all). Never throws.
    /// </summary>
    public static SensorDriverHint? Diagnose() => Diagnose(HwmonRoot, ModuleRoot, ChassisTypePath);

    /// <summary>Test seam: <see cref="Diagnose()"/> on other roots.</summary>
    internal static SensorDriverHint? Diagnose(string hwmonRoot, string moduleRoot, string chassisTypePath)
    {
        try
        {
            if (LinuxChassis.Detect(chassisTypePath) is not (CaseType.Tower or CaseType.Server))
                return null;
            List<string> chips = ChipNames(hwmonRoot).ToList();
            if (chips.Any(c => IsSensorChip(c) || BoardDrivers.Contains(c)))
                return null;
            string? loaded = Candidates.FirstOrDefault(d => Directory.Exists(Path.Combine(moduleRoot, d)));
            return loaded is null
                ? new SensorDriverHint(SensorDriverProblem.NotLoaded)
                : new SensorDriverHint(SensorDriverProblem.LoadedWithoutChip, loaded);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A chip one of <see cref="Candidates"/> binds.</summary>
    private static bool IsSensorChip(string name) => DriverOf(name) is not null;

    /// <summary>The candidate driver that registers a chip of this name; <c>null</c> for any other chip.</summary>
    internal static string? DriverOf(string chip) => chip switch
    {
        _ when chip.StartsWith("nct6683", StringComparison.Ordinal) || chip.StartsWith("nct6686", StringComparison.Ordinal)
            || chip.StartsWith("nct6687", StringComparison.Ordinal) => "nct6683",
        _ when chip.StartsWith("nct6", StringComparison.Ordinal) => "nct6775",
        _ when chip.StartsWith("it86", StringComparison.Ordinal) || chip.StartsWith("it87", StringComparison.Ordinal)
            || chip.StartsWith("it88", StringComparison.Ordinal) => "it87",
        _ when chip.StartsWith("w83627", StringComparison.Ordinal) || chip.StartsWith("w83667", StringComparison.Ordinal) => "w83627ehf",
        _ when chip.StartsWith("f718", StringComparison.Ordinal) || chip.StartsWith("f8000", StringComparison.Ordinal)
            || chip.StartsWith("f81768", StringComparison.Ordinal) || chip.StartsWith("f81865", StringComparison.Ordinal)
            || chip.StartsWith("f81866", StringComparison.Ordinal) => "f71882fg",
        _ => null,
    };

    /// <summary>The first bound sensor chip and the kernel module behind it (<c>device/driver/module</c>); <c>null</c> if none.</summary>
    private static (string Chip, string? Module)? BoundChip(string hwmonRoot)
    {
        IEnumerable<string> dirs;
        try { dirs = Directory.EnumerateDirectories(hwmonRoot).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        foreach (string dir in dirs)
        {
            string name;
            try { name = File.ReadAllText(Path.Combine(dir, "name")).Trim(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (!IsSensorChip(name))
                continue;
            // The link's own text is enough: its last segment is the module's name, wherever it points relative to.
            string? target = new FileInfo(Path.Combine(dir, "device", "driver", "module")).LinkTarget;
            return (name, target is null ? null : Path.GetFileName(target.TrimEnd('/')));
        }
        return null;
    }

    private static IEnumerable<string> ChipNames(string hwmonRoot)
    {
        IEnumerable<string> dirs;
        try { dirs = Directory.EnumerateDirectories(hwmonRoot).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (string dir in dirs)
        {
            string? name;
            try { name = File.ReadAllText(Path.Combine(dir, "name")).Trim(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { name = null; }
            if (!string.IsNullOrEmpty(name))
                yield return name;
        }
    }

    /// <summary>
    /// Loads the first of <see cref="Candidates"/> that finds a chip and records it in <see cref="ModulesLoadFile"/>; a
    /// driver this run loaded without finding one is unloaded again. A chip already bound is recorded the same way (loaded
    /// by hand, it would be gone after a reboot). Root only. Exit code: 0 a chip is bound and recorded, 1 not root or an
    /// error, <see cref="NoChipExitCode"/>, <see cref="ResourceConflictExitCode"/>.
    /// </summary>
    public static int Load(TextWriter output, TextWriter error, CancellationToken cancel = default)
    {
        if (!Environment.IsPrivilegedProcess)
        {
            error.WriteLine("load-driver needs root rights (pkexec or sudo).");
            return 1;
        }
        if (FindModprobe() is not { } modprobe)
        {
            error.WriteLine("modprobe not found.");
            return 1;
        }
        return Load(output, error, HwmonRoot, ModuleRoot, ModulesLoadFile, args => Run(modprobe, args), cancel);
    }

    /// <summary>Test seam: <see cref="Load(TextWriter, TextWriter, CancellationToken)"/> on other roots and with another modprobe.</summary>
    internal static int Load(TextWriter output, TextWriter error, string hwmonRoot, string moduleRoot, string modulesLoadFile,
        Func<string[], (int Exit, string Message)> modprobe, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (BoundChip(hwmonRoot) is ({ } present, var module))
        {
            // Recorded by the module that really binds it: a chip name does not say which (nct6687d, outside the kernel,
            // registers "nct6687" - recording the in-tree nct6683 would load both at boot, racing for the chip).
            if (module is not null && Candidates.Contains(module))
                return Record(module, present, already: true);
            output.WriteLine($"Sensor chip {present} is already bound ({module ?? "driver unknown"}) - nothing recorded.");
            return 0;
        }

        string? conflict = null;
        foreach (string driver in Candidates)
        {
            if (cancel.IsCancellationRequested)
            {
                error.WriteLine("Canceled.");
                return 1;
            }
            bool wasLoaded = Directory.Exists(Path.Combine(moduleRoot, driver));
            (int exit, string message) = modprobe([driver]);
            if (ChipNames(hwmonRoot).FirstOrDefault(IsSensorChip) is { } chip)
                return Record(driver, chip, already: false);
            if (exit == 0 && !wasLoaded)
                modprobe(["-r", driver]); // loaded but bound nothing: leave the system as it was
            // EBUSY: the driver found its chip, but the firmware holds the registers (it87 next to ACPI).
            if (message.Contains("Device or resource busy", StringComparison.Ordinal))
                conflict ??= driver;
            output.WriteLine(exit == 0
                ? $"{driver}: loaded, but found no chip."
                : $"{driver}: no matching chip ({message.Trim()}).");
        }
        if (conflict is not null)
        {
            error.WriteLine($"{conflict} finds the chip, but the firmware (ACPI) holds its registers. The workaround "
                + "(ignore_resource_conflict=1) lets firmware and driver access it at the same time - LinFan does not set it.");
            return ResourceConflictExitCode;
        }
        error.WriteLine("None of the kernel's drivers found a sensor chip. Newer chips need a driver from outside the "
            + "kernel (Gigabyte with IT8688E/IT8689E: it87 by frankcrawford; MSI with NCT6687: nct6687d).");
        return NoChipExitCode;

        int Record(string driver, string chip, bool already)
        {
            try
            {
                Persist(driver, modulesLoadFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error.WriteLine($"{driver} is loaded ({chip}), but not recorded in {modulesLoadFile} - it is gone again "
                    + $"after a restart: {ex.Message}");
                return 1;
            }
            output.WriteLine(already
                ? $"Sensor chip {chip} is already bound ({driver}) - it loads at every start from now on ({modulesLoadFile})."
                : $"{driver} loaded, sensor chip {chip} found - it loads at every start from now on ({modulesLoadFile}).");
            return 0;
        }
    }

    private static string? FindModprobe() =>
        new[] { "/usr/sbin/modprobe", "/sbin/modprobe", "/usr/bin/modprobe" }.FirstOrDefault(File.Exists);

    private static readonly TimeSpan ModprobeTimeout = TimeSpan.FromSeconds(30);

    private static (int Exit, string Message) Run(string file, string[] args)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardError = true };
        start.Environment["LC_ALL"] = "C"; // the EBUSY check reads its message in English
        foreach (string arg in args)
            start.ArgumentList.Add(arg);
        try
        {
            using Process process = Process.Start(start)!;
            // Read alongside, not before the wait: a hung modprobe that keeps stderr open must not outlast the timeout.
            Task<string> message = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(ModprobeTimeout))
            {
                process.Kill(entireProcessTree: true);
                return (-1, "timed out");
            }
            return (process.ExitCode, message.Wait(TimeSpan.FromSeconds(1)) ? message.Result : "");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return (-1, ex.Message);
        }
    }

    /// <summary>
    /// Adds <paramref name="driver"/> to <paramref name="path"/>, keeping what is there; written atomically, the directory
    /// created where a system lacks it.
    /// </summary>
    internal static void Persist(string driver, string path = ModulesLoadFile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        List<string> lines = File.Exists(path)
            ? File.ReadAllLines(path).ToList()
            : ["# Written by LinFan (load-driver): the mainboard's sensor chip driver."];
        if (lines.Any(l => l.Trim() == driver))
            return;
        lines.Add(driver);
        string temp = path + ".tmp";
        File.WriteAllLines(temp, lines);
        File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        File.Move(temp, path, overwrite: true);
    }
}
