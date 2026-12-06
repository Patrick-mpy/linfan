// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.Versioning;

namespace LinFan.Hardware.Linux.Tests;

/// <summary>A scratch directory laid out like <c>/sys/class/hwmon</c> plus <c>/sys/module</c>, removed on dispose.</summary>
[SupportedOSPlatform("linux")]
internal sealed class FakeSysfs : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "linfan-sysfs-" + Guid.NewGuid().ToString("N"));
    private int _chips;

    public FakeSysfs()
    {
        Directory.CreateDirectory(HwmonRoot);
        Directory.CreateDirectory(ModuleRoot);
    }

    public string HwmonRoot => Path.Combine(_root, "hwmon");
    public string ModuleRoot => Path.Combine(_root, "module");

    public string Chip(string name)
    {
        string dir = Path.Combine(HwmonRoot, $"hwmon{_chips++}");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "name"), name);
        return dir;
    }

    /// <summary>
    /// A chip from a fixture under <c>Fixtures/</c> (<c>&lt;octal mode&gt; &lt;file&gt;=&lt;value&gt;</c> per line, <c>#</c>
    /// comments): each file with its value and mode. <c>!unreadable</c> makes a file whose every read fails with EIO, root's
    /// included (a link to <c>/proc/self/mem</c>, read at offset 0).
    /// </summary>
    public string ChipFromFixture(string fixture)
    {
        string dir = Path.Combine(HwmonRoot, $"hwmon{_chips++}");
        Directory.CreateDirectory(dir);
        foreach (string line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture + ".txt")))
        {
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            int space = line.IndexOf(' ');
            int equals = line.IndexOf('=', space);
            var mode = (UnixFileMode)Convert.ToInt32(line[..space], 8);
            string file = Path.Combine(dir, line[(space + 1)..equals]);
            string value = line[(equals + 1)..];
            if (value == "!unreadable")
            {
                File.CreateSymbolicLink(file, "/proc/self/mem");
                continue;
            }
            File.WriteAllText(file, value + "\n");
            File.SetUnixFileMode(file, mode);
        }
        return dir;
    }

    /// <summary>A device directory like <c>/sys/devices/pci0000:00/0000:c5:00.0</c> with the given attribute files.</summary>
    public string Device(string path, params (string Name, string Value)[] attributes)
    {
        string dir = Path.Combine(_root, "devices", path);
        Directory.CreateDirectory(dir);
        foreach ((string name, string value) in attributes)
            File.WriteAllText(Path.Combine(dir, name), value + "\n");
        return dir;
    }

    /// <summary>
    /// A class device (<c>nvme0</c>, <c>phy0</c>) below <paramref name="parent"/>, linked to it as <c>device</c> and to its
    /// class (the first segment of <paramref name="path"/>) as <c>subsystem</c>.
    /// </summary>
    public string ClassDevice(string parent, string path, params (string Name, string Value)[] attributes)
    {
        string dir = Path.Combine(parent, path);
        Directory.CreateDirectory(dir);
        foreach ((string name, string value) in attributes)
            File.WriteAllText(Path.Combine(dir, name), value + "\n");
        File.CreateSymbolicLink(Path.Combine(dir, "device"), Path.GetRelativePath(dir, parent));
        string subsystem = Path.Combine(_root, "class", path.Split('/')[0]);
        Directory.CreateDirectory(subsystem);
        File.CreateSymbolicLink(Path.Combine(dir, "subsystem"), Path.GetRelativePath(dir, subsystem));
        return dir;
    }

    /// <summary>
    /// A chip the way the kernel lays it out: the hwmon directory lives below its device, the hwmon root only links
    /// to it, and its <c>device</c> link is relative to the real directory - resolved against the linked path, it
    /// would miss the device.
    /// </summary>
    public string ChipOf(string name, string device)
    {
        string hwmon = $"hwmon{_chips++}";
        string dir = Path.Combine(device, "hwmon", hwmon);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "name"), name);
        File.CreateSymbolicLink(Path.Combine(dir, "device"), Path.Combine("..", "..", "..", Path.GetFileName(device)));
        Directory.CreateSymbolicLink(Path.Combine(HwmonRoot, hwmon), Path.GetRelativePath(HwmonRoot, dir));
        return dir;
    }

    public void ThinkpadFanControl(string value)
    {
        string dir = Path.Combine(ModuleRoot, "thinkpad_acpi", "parameters");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "fan_control"), value + "\n");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
