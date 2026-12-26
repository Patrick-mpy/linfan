// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LinFan.Core.Abstractions;
using LinFan.Core.Models;

namespace LinFan.Hardware.Linux;

/// <summary>
/// Linux-Backend über das <c>hwmon</c>-Subsystem (<c>/sys/class/hwmon</c>).
/// Liest Temperaturen (<c>tempN_input</c>) und Drehzahlen (<c>fanN_input</c>) und steuert
/// PWM-Kanäle (<c>pwmN</c> / <c>pwmN_enable</c>).
/// <para>
/// Lesen funktioniert ohne Root; PWM-Schreiben braucht Root. <see cref="RestoreDefaults"/> fährt jeden Kanal in den
/// <em>sicheren</em> Zustand (Hardware-Auto, sonst Volllast) - bewusst NICHT in den bei Discovery gelesenen Zustand
/// (Fail-Safe, siehe dort). Only the auto mode found there is kept: the firmware's own, if it is one of the driver's
/// temperature-driven modes (<see cref="AutoValueFor"/>, <see cref="AutoModesFile"/>), else 2.
/// </para>
/// <para>
/// <see cref="Dispose"/> restores every channel the same way, but only once this instance has written one
/// (<see cref="SetPwm"/>, <see cref="SetMode"/> to manual): a read-only use - the CLI's <c>list</c>/<c>monitor</c>/
/// <c>init</c> as root, next to a running daemon - must not hand that daemon's fans to the firmware.
/// </para>
/// <para>
/// A <em>held</em> channel (<see cref="SetHeldChannels"/>, a water pump) is never handed back to hardware auto by
/// <see cref="RestoreDefaults"/>, by the restore in <see cref="Dispose"/> or by the roll-back of a failed write
/// (<see cref="HandBack"/> skips it): <c>pwmN_enable</c> stays <c>1</c> and <c>pwmN</c> keeps its value. A held channel
/// this instance never wrote is not touched either. If a manual write to a held channel fails part-way (enable written,
/// value refused) the roll-back does not set auto but tries manual at full speed (best effort), and the write error is
/// thrown as before - with the failure of that attempt appended. If even that fails the channel stays manual on whatever
/// the register holds, and the caller (the pump guard, the next tick's fail-safe) has to write it again.
/// </para>
/// <para>
/// <see cref="Rescan"/> adds hwmon chips that appeared since (a driver loaded later, a USB fan controller) and never
/// changes a known id: a known chip keeps its key, a new one gets the key a fresh start would give it unless that is
/// taken. A chip whose directory went away or now belongs to another device is <em>detached</em>: its channels stay
/// listed, read NaN and refuse writes - they must not reach the new owner's files; <see cref="RestoreDefaults"/> skips
/// them and names each controllable one in <see cref="LastRestoreProblems"/>. When a device with the same chip name and
/// bus address comes back - or the only detached chip of its name, with no present one of that name - it takes over its
/// old key and ids.
/// </para>
/// </summary>
[SupportedOSPlatform("linux")]
public sealed partial class LinuxHwmonBackend : ISensorBackend, IFanController, IRestoreDiagnostics,
    IBackendDiagnostics, IHeldChannels, IHardwareRescan, IFanOutputModes, IResumeDetection
{
    private const string SysHwmonRoot = "/sys/class/hwmon";
    private const string SysModuleRoot = "/sys/module";

    /// <summary>hwmon <c>name</c> of the <c>thinkpad_acpi</c> driver.</summary>
    private const string ThinkpadChip = "thinkpad";

    /// <summary>hwmon <c>name</c> of the nvme driver.</summary>
    private const string NvmeChip = "nvme";

    private readonly string _hwmonRoot;
    private readonly string _moduleRoot;

    // Chips, channels and the sorted descriptor lists as one immutable whole: reads and writes on any thread look it up
    // without a lock, a rescan builds a new one and swaps the reference. The hot path (Discover* every tick) reuses the
    // lists instead of building and sorting them again.
    private volatile Catalog _catalog = Catalog.Empty;

    /// <summary>Serializes rescans (each builds on the catalog the last one left).</summary>
    private readonly object _rescanGate = new();

    private volatile bool _disposed;
    private volatile bool _tookOver; // see Dispose
    private volatile IReadOnlyList<string> _lastRestoreProblems = Array.Empty<string>();

    /// <summary>
    /// Channels without <c>pwmN_enable</c> this instance drove since their last hand-back: <see cref="GetMode"/> has no
    /// file to read for them and reports Manual only for these.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<FanId, byte> _manualWithoutEnable = new();

    /// <summary>
    /// Channels this instance set to manual since their last hand-back, with when it last wrote <c>pwmN_enable</c> = 1
    /// (<see cref="Now"/>). A write that reads another mode on one of them found it changed by something else (firmware,
    /// a CLI <c>auto</c>) and warns.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<FanId, long> _setManual = new();

    /// <summary>Channels <see cref="HandToFirmware"/> handed over whose mode has not read auto since (a set).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<FanId, byte> _raised = new();

    /// <summary>
    /// What this instance last did to each mode group's shared enable (dell_smm, see <see cref="ShareDellEnable"/>), by
    /// group. Under <see cref="_groupGate"/>, as are a group's entries in <see cref="_setManual"/>.
    /// </summary>
    private readonly Dictionary<string, ModeGroupState> _groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _groupWarnedAt = new(StringComparer.Ordinal); // see WarnNow
    private readonly object _groupGate = new();

    /// <summary>
    /// Counts <see cref="RestoreDefaults"/> calls, bumped at their start without a lock. A manual write reads it first: one
    /// that reaches its mode group only after a restore began - it waited behind a restore writing beside the hardware gate
    /// - must not turn the group manual again (<see cref="WriteGroupManual"/>).
    /// </summary>
    private long _restoreEpoch;

    /// <summary>
    /// Set where a mode group was written beside <see cref="_groupGate"/> (<see cref="RestoreBesideTheGate"/>,
    /// <see cref="ParkBesideTheGate"/>) - the gate's holder kept bookkeeping those writes overwrote - and by a rescan that
    /// found a member come or go, which must not wait for the gate either. The next section under the gate forgets every
    /// group's bookkeeping (<see cref="ForgetGroupsIfStale"/>).
    /// </summary>
    private volatile bool _forgetGroups;

    /// <summary>
    /// How long a restore, and a held member's write (a pump: the pump guard's restore writes it), wait for
    /// <see cref="_groupGate"/> before they write beside it: about one SMM call (up to ~500 ms), so they wait for the call a
    /// holder is in, not for its whole batch - nor for one that hangs.
    /// </summary>
    private static readonly TimeSpan FailSafeGroupGateWait = TimeSpan.FromMilliseconds(500);

    /// <summary>The mode groups one <see cref="RestoreDefaults"/> call has dealt with so far.</summary>
    private sealed class RestorePass
    {
        /// <summary>
        /// Groups this call has put into their safe state - handed to the firmware, so their shared auto mode is written
        /// once - or, for one this process cannot drive, dealt with (<see cref="RestoreUncontrollableGroup"/>).
        /// </summary>
        public HashSet<string> Settled { get; } = new(StringComparer.Ordinal);

        /// <summary>Groups whose gate was not free in this call: their other members do not wait for it again.</summary>
        public HashSet<string> BesideGate { get; } = new(StringComparer.Ordinal);
    }

    /// <param name="EnableAt">When it last wrote 1 (<see cref="Now"/>).</param>
    /// <param name="ParkedAt">When it last parked every member it does not drive at full speed.</param>
    /// <param name="AutoAt">When it last handed the group to the firmware, with no 1 written since.</param>
    private sealed record ModeGroupState(long? EnableAt = null, long? ParkedAt = null, long? AutoAt = null)
    {
        /// <summary>
        /// When it last set each member it does not drive to full speed (<see cref="Now"/>) - per member, as a member it
        /// drove when the others were parked was not among them. A write that drives the member removes its entry.
        /// </summary>
        public ImmutableDictionary<FanId, long> MemberParkedAt { get; init; } = ImmutableDictionary<FanId, long>.Empty;

        /// <summary>
        /// The member the group's last call - a <see cref="SetMode"/> to auto - left at full speed because the group stays
        /// manual. The caller answers that <see cref="KeptAtFullSpeedException"/> with a write of 255 right away (the
        /// <see cref="IFanController.SetMode"/> contract): that write is a fall-back, not a curve, and does not keep the
        /// group manual. Any other call on the group ends it, so a later write of 255 - a curve at 100 % - drives.
        /// </summary>
        public FanId? FallBackFor { get; init; }

        /// <summary>
        /// The last hand-back failed altogether: neither full speed for every driven member nor the shared auto went
        /// through. The next one sets every member to full speed first.
        /// </summary>
        public bool MayBeSlow { get; init; }
    }

    /// <summary>Why a mode-group member is handed back (<see cref="HandBackGroupMember"/>).</summary>
    private enum HandBackKind
    {
        /// <summary>A <see cref="SetMode"/> to auto - the loop makes one for every member without a curve on every tick.</summary>
        Tick,

        /// <summary><see cref="RestoreDefaults"/>: the whole group, relying on no cached state.</summary>
        Restore,

        /// <summary>The roll-back of a failed manual write (<see cref="WriteOrHandBack"/>), relying on no cached state.</summary>
        Rollback,
    }

    /// <summary>
    /// A group's shared enable is not written 1 again this soon after the last 1: each write is an SMM call of up to
    /// ~500 ms, and every member's value write would make one. A takeover is still healed within about a second.
    /// </summary>
    internal const long GroupEnableCoalesceMs = 1000;

    /// <summary>
    /// A 1 written this long after the previous one parks the members again at once, not only every
    /// <see cref="ManualReassertIntervalMs"/>: in the gap (a fail-safe restore, a calibration's hand-back) the firmware may
    /// have driven them. <see cref="Now"/> does not count a suspend; after one the daemon restores every channel
    /// (<see cref="ResumedSinceLastCheck"/>), which forgets the driven members, so the next 1 parks again.
    /// </summary>
    internal const long GroupReparkAfterGapMs = 5000;

    /// <summary>When each channel last warned about a mode it did not set (<see cref="Now"/>).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<FanId, long> _modeChangeWarned = new();

    private const long ModeChangeWarningIntervalMs = 10 * 60 * 1000;

    /// <summary>
    /// A clean manual read skips the enable write only this long after the last one: some drivers report the mode from
    /// a register cache or their own state, so it may read 1 while the hardware is back on its own control.
    /// </summary>
    internal const long ManualReassertIntervalMs = 30 * 1000;

    /// <summary>Milliseconds clock; a test seam.</summary>
    internal Func<long> Now { get; set; } = () => Environment.TickCount64;

    /// <inheritdoc/>
    public event Action<string>? RuntimeWarning;

    /// <summary>
    /// Where the firmware's own auto mode of each channel is kept across this boot's LinFan processes (<c>/run</c> is a
    /// tmpfs): the first process that writes a channel records the mode it found there, before anything of LinFan's
    /// changed it, so a later one - a restart, the CLI <c>restore</c> behind <c>ExecStopPost=</c> - hands the channel
    /// back to that mode and not to whatever LinFan left. <c>null</c> (tests, unless given): none.
    /// </summary>
    internal const string AutoModesFile = "/run/linfan/auto-modes";

    private readonly string? _autoModesPath;

    /// <summary>The firmware auto mode each channel goes back to (<see cref="AutoValueFor"/>); 2 where none is known.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<FanId, long> _autoModes = new();

    private int _autoModesSaved; // 1 once this instance wrote the file (see SaveAutoModes)
    private long? _autoModesLastTry; // Now() of the last failed save, under _autoModesGate
    private readonly object _autoModesGate = new();

    /// <summary>Fan ids that are never handed back to firmware auto (see <see cref="SetHeldChannels"/>); replaced as a whole.</summary>
    private volatile IReadOnlySet<string> _held = new HashSet<string>(StringComparer.Ordinal);

    public LinuxHwmonBackend()
        : this(SysHwmonRoot, SysModuleRoot, AutoModesFile)
    {
    }

    /// <summary>
    /// Test seam: scans a directory laid out like <c>/sys/class/hwmon</c> and reads driver parameters from one laid
    /// out like <c>/sys/module</c>.
    /// </summary>
    internal LinuxHwmonBackend(string hwmonRoot, string moduleRoot, string? autoModesPath = null)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("LinuxHwmonBackend runs only on Linux.");
        _hwmonRoot = hwmonRoot;
        _moduleRoot = moduleRoot;
        _autoModesPath = autoModesPath;
        SleepClock = new LinuxSleepClock();
        Scan();
        LoadAutoModes();
    }

    /// <inheritdoc/>
    public string? StartupWarning { get; private set; }

    // --- ISensorBackend -------------------------------------------------------

    public IReadOnlyList<SensorDescriptor> DiscoverSensors() => _catalog.SensorDescriptors;

    public double ReadValue(SensorId id)
    {
        if (!_catalog.Sensors.TryGetValue(id, out var ch))
            throw new KeyNotFoundException($"Unknown sensor: {id}");

        if (!ch.Present || !TryReadRaw(ch.InputPath, out long raw))
            return double.NaN; // Kanal momentan nicht lesbar (z. B. EIO) - defensiv, kein Fehler

        // The driver's own verdict: a faulted input reads whatever its register holds. An unreadable fault file is no fault.
        if (ch.FaultPath is not null && TryReadRaw(ch.FaultPath, out long fault) && fault == 1)
            return double.NaN;
        if (ch.Kind == SensorKind.Temperature && ch.SuperIo && IsOpenInput(id, raw))
            return double.NaN;

        return InterpretRaw(ch.Kind, raw);
    }

    /// <summary>
    /// Whether a Super-I/O temperature reading is an open input rather than a temperature. Such a chip reports an input
    /// with nothing connected as −128 °C or as 127/127.5 °C, its register's ends, and may flip between them (test box
    /// AUXTIN1) - read as a temperature, 127 °C trips the over-temperature fail-safe for good. But 127 is also where a
    /// real, saturated sensor ends: it counts as open only on a channel that has read −128 in this process, which no hot
    /// sensor does. A sensor already saturated when the process starts therefore still trips the fail-safe.
    /// </summary>
    private bool IsOpenInput(SensorId id, long raw)
    {
        if (raw == -128000)
        {
            _openInputs[id] = 0;
            return true;
        }
        return raw is 127000 or 127500 && _openInputs.ContainsKey(id);
    }

    /// <summary>Super-I/O channels that read −128 °C at least once (see <see cref="IsOpenInput"/>).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<SensorId, byte> _openInputs = new();

    /// <summary>
    /// Super-I/O chips by their hwmon names in the drivers' sources: nct6775 (nct6106 … nct6799), nct6683 (nct6683/6686/
    /// 6687; the prefix also takes newer Nuvoton parts such as the USB-attached nct6694), it87 (it87, it86xx … it88xx),
    /// w83627ehf (w83627*, w83667*) and f71882fg (f718xx, f8000, f81768d, f81865f, f81866a). Only these: a GPU or NVMe
    /// sensor at 127 °C is real heat.
    /// </summary>
    internal static bool IsSuperIo(string chip) =>
        SuperIoChipPrefixes.Any(p => chip.StartsWith(p, StringComparison.Ordinal));

    private static readonly string[] SuperIoChipPrefixes =
        ["nct6", "it86", "it87", "it88", "w83627", "w83667", "f718", "f8000", "f81768", "f81865", "f81866"];

    /// <summary>
    /// Wandelt einen rohen hwmon-Wert in die Zielgröße: Temperatur m°C → °C; Drehzahl unverändert,
    /// aber der EC-Sentinel <c>0xFFFF</c> (65535 - „ungültig", z. B. beim Moduswechsel) wird zu NaN.
    /// </summary>
    public static double InterpretRaw(SensorKind kind, long raw) => kind switch
    {
        SensorKind.Temperature => raw / 1000.0,
        SensorKind.FanRpm => raw >= 0xFFFF ? double.NaN : raw,
        _ => raw,
    };

    // --- IFanController -------------------------------------------------------

    public IReadOnlyList<FanDescriptor> DiscoverFans() => _catalog.FanDescriptors;

    public bool CanControl(FanId id) => Fan(id).CanControl;

    public FanMode GetMode(FanId id)
    {
        var fan = Fan(id);
        if (!fan.Present)
            throw new IOException($"Control mode of {id} not readable - the channel is gone.");
        if (fan.EnablePath is null)
            return _manualWithoutEnable.ContainsKey(id) ? FanMode.Manual : FanMode.Auto; // see SetMode
        if (fan.Group is { } group && DrivesGroup(group))
            return FanMode.Manual; // the shared enable is write-only - but this instance set it to 1
        if (!TryReadRaw(fan.EnablePath, out long v))
            throw new IOException($"Control mode of {id} not readable ({fan.EnablePath}).");
        // 0 runs the fan at full speed with nothing regulating it (nct6775, amdgpu, thinkpad; it87: manual at 255) -
        // not the firmware's control, so it must not show as Auto. Values beyond 5 are driver-specific: no guess.
        return v switch
        {
            0 or 1 => FanMode.Manual,
            >= 2 and <= 5 => FanMode.Auto,
            _ => throw new IOException($"Control mode of {id} unknown ({fan.EnablePath} = {v})."),
        };
    }

    public void SetMode(FanId id, FanMode mode)
    {
        var fan = Present(Fan(id));
        if (mode == FanMode.Manual)
        {
            // Dispose has restored every channel already; a later manual write would run with nothing to undo it.
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Before any write: a channel whose value file takes no writes may still have a writable pwmN_enable, and
            // manual set there would leave the fan unregulated - with no restore, which skips read-only channels.
            if (!fan.CanControl)
                throw new NotSupportedException($"Fan {id} is not controllable.");
            long epoch = Interlocked.Read(ref _restoreEpoch);
            _tookOver = true; // before the write: a partial or failed write may still have left the channel manual
            SaveAutoModes();
            if (fan.EnablePath is null)
            {
                // No mode to switch (corsair-cpro, aquacomputer, dell_smm without its whitelist): the value write
                // alone drives the channel, so manual is no error. Dispose still hands it back (full speed).
                _manualWithoutEnable[id] = 0;
                return;
            }
            string? warning = null;
            try
            {
                WriteOrHandBack(fan, () =>
                {
                    if (fan.Group is not null)
                    {
                        WriteGroupManual(fan, null, epoch, ref warning);
                        return;
                    }
                    if (_setManual.ContainsKey(id) && TryReadRaw(fan.EnablePath, out long mode) && mode is not (0 or 1))
                        warning = ModeChangedWarning(fan, mode);
                    WriteRaw(fan.EnablePath, 1);
                    _setManual[id] = Now();
                });
            }
            finally
            {
                Raise(warning); // after the write: a slow log sink must not hold the corrective write up
            }
            return;
        }
        // Without pwmN_enable there is no auto to hand back to: the callers fall back to full speed on this.
        if (fan.EnablePath is null)
            throw new NotSupportedException($"Fan {id} has no auto mode (no pwmN_enable).");
        if (fan.NoFirmwareAuto)
            throw new NotSupportedException($"Fan {id}: the driver's auto mode is no safe hand-back.");
        if (fan.Group is not null)
        {
            if (HandBackGroupMember(fan, HandBackKind.Tick, restorePass: null, out bool keptManual) is { } groupError)
                throw groupError;
            // Not auto: the member runs at full speed while another one keeps the shared enable manual. The callers'
            // answer to a channel without an auto mode - full speed, and auto tried again later - fits it exactly.
            if (keptManual)
            {
                throw new KeptAtFullSpeedException(
                    $"Fan {id} shares its mode switch with fans LinFan drives or holds - kept at full speed until the "
                    + "group goes back to the BIOS.");
            }
            return;
        }
        bool ours = _setManual.TryRemove(id, out _); // before the write: a failed one leaves the mode unknown, not ours
        Exception? error = HandToFirmware(fan, ours, once: true, out string? notRaised);
        if (error is not null)
            throw error;
        Raise(notRaised);
    }

    /// <summary>
    /// Hands a channel to the firmware from full speed: the firmware takes over from the value it finds, and one that sees
    /// no reason to raise it leaves a stopped fan standing (seen on an NCT6776: Thermal Cruise held PWM 0, far below its
    /// target temperature, but settles at its own value from above).
    /// <para>
    /// Full speed goes out where this instance drove the channel (<paramref name="ours"/>), whatever the mode reads: the
    /// firmware may have taken it at LinFan's low value. Else where the mode is not a readable auto - 0 is no proof of full
    /// speed, nct6775 may report it from its cache after a lower value was written. With <paramref name="once"/> (the loop
    /// repeats its hand-back every tick) not again until the mode has read auto: a driver that refuses auto or keeps
    /// reading manual would be driven to full speed every tick.
    /// </para>
    /// A refused full speed does not keep the channel from the firmware; <paramref name="notRaised"/> then says so. Returns
    /// the auto mode's failure, or <c>null</c>.
    /// </summary>
    private Exception? HandToFirmware(PwmChannel fan, bool ours, bool once, out string? notRaised)
    {
        notRaised = null;
        bool readable = TryReadRaw(fan.EnablePath!, out long mode);
        bool auto = readable && mode is not (0 or 1);
        if (auto)
            _raised.TryRemove(fan.Id, out _); // manual again later: something else set it, maybe to a low value
        bool raise = ours || (!auto && !(once && _raised.ContainsKey(fan.Id)));
        if (raise)
        {
            // Off manual, a driver may ignore or refuse the value.
            if (ours && !(readable && mode == 1))
                TryWriteRaw(fan.EnablePath!, 1);
            // Tried twice: once the firmware has the channel, nothing writes it again.
            if (TryWriteRaw(fan.PwmPath, byte.MaxValue) is not null
                && TryWriteRaw(fan.PwmPath, byte.MaxValue) is { } error)
            {
                notRaised = $"{fan.Id}: full speed not settable before the hand-back to the firmware ({error.Message}) - "
                    + "the fan may stay as slow as it was.";
            }
        }
        Exception? autoError = WriteAuto(fan);
        // Not when both failed: the channel still sits on its old value, and the next hand-back must raise it.
        if (raise && (notRaised is null || autoError is null))
            _raised[fan.Id] = 0;
        return autoError;
    }

    /// <summary>
    /// Writes <paramref name="fan"/>'s auto mode (<see cref="AutoValueFor"/>), falling back to 2 if the driver refuses a
    /// recorded one - which is then forgotten for this process: the loop hands a fan without a curve back every tick, and
    /// nct6775 logs two kernel errors per refused 5. The file keeps its entry. Returns the failure, or <c>null</c>.
    /// </summary>
    private Exception? WriteAuto(PwmChannel fan)
    {
        long auto = AutoValueFor(fan);
        if (TryWriteRaw(fan.EnablePath!, auto) is not { } error)
            return null;
        if (auto == AutoEnable)
            return error;
        _autoModes[fan.Id] = AutoEnable;
        return TryWriteRaw(fan.EnablePath!, AutoEnable);
    }

    /// <summary>hwmon's common value for "the hardware regulates itself" - the fall-back where no other mode is known.</summary>
    private const long AutoEnable = 2;

    /// <summary>
    /// The auto mode <paramref name="fan"/> is handed back to: the firmware's own, as recorded (SmartFan IV's 5 on a
    /// Nuvoton chip the BIOS set up), else 2. A recorded mode the driver refuses now (nct6775 takes 5 only with valid trip
    /// points) falls back to 2 at the caller, not straight to full speed.
    /// </summary>
    private long AutoValueFor(PwmChannel fan) => _autoModes.TryGetValue(fan.Id, out long mode) ? mode : AutoEnable;

    /// <summary>
    /// Whether <paramref name="mode"/> is a temperature-driven auto mode of <paramref name="chip"/>'s driver - only those
    /// are recorded and handed back to. nct6775 (Documentation/hwmon/nct6775.rst): 2 Thermal Cruise, 4 SmartFan III, 5
    /// SmartFan IV; 3 (Fan Speed Cruise) holds a fixed speed whatever the temperature and is left out. Any other driver:
    /// 2 only - what the others mean by 3 and above is not checked. Never 0 (full speed, nothing regulating) or 1.
    /// </summary>
    internal static bool IsFirmwareAuto(string chip, long mode) =>
        mode == AutoEnable || (mode is 4 or 5 && NuvotonNct6775Chips.Contains(chip));

    // The hwmon names of nct6775-core (nct6775_device_names); nct6683/6686/6687 are another driver.
    private static readonly HashSet<string> NuvotonNct6775Chips = new(StringComparer.Ordinal)
    {
        "nct6106", "nct6116", "nct6126", "nct6775", "nct6776", "nct6779", "nct6791", "nct6792", "nct6793", "nct6795",
        "nct6796", "nct6797", "nct6798", "nct6799",
    };

    /// <summary>
    /// nzxt-kraken3 (x53, z53, kraken2023…): <c>pwmN_enable</c> 2 uploads the driver's own curve, zero-filled until
    /// userspace writes its points - a pump or fan at 0 %. These channels have no auto mode to hand back to; 0 runs them
    /// at full speed (drivers/hwmon/nzxt-kraken3.c).
    /// </summary>
    private static readonly HashSet<string> NoFirmwareAutoChips = new(StringComparer.Ordinal)
    {
        "x53", "z53", "kraken2023", "kraken2023elite", "kraken2024elite",
    };

    public byte GetPwm(FanId id)
    {
        var fan = Fan(id);
        return fan.Present && TryReadRaw(fan.PwmPath, out long v) ? (byte)Math.Clamp(v, 0, 255) : (byte)0;
    }

    public void SetPwm(FanId id, byte value)
    {
        var fan = Present(Fan(id));
        if (!fan.CanControl)
            throw new NotSupportedException($"Fan {id} is not controllable.");
        ObjectDisposedException.ThrowIf(_disposed, this);

        long epoch = Interlocked.Read(ref _restoreEpoch);
        _tookOver = true;
        SaveAutoModes();
        if (fan.EnablePath is null)
            _manualWithoutEnable[id] = 0;
        string? warning = null;
        try
        {
            WriteOrHandBack(fan, () =>
            {
                // Manual first, or the firmware overwrites the value - but only where it is not manual already: gpd-fan
                // sets full speed on every write of 1, dell_smm makes an SMM call of up to ~500 ms. Read fresh each time,
                // so every value write heals a takeover it can see. A held channel (a pump) and a write to full speed
                // always write it, as does one whose last enable write is older than ManualReassertIntervalMs.
                if (fan.Group is not null)
                    WriteGroupManual(fan, value, epoch, ref warning);
                else if (fan.EnablePath is not null && !IsManualAlready(fan, value, ref warning))
                {
                    WriteRaw(fan.EnablePath, 1);
                    _setManual[id] = Now();
                }
                WriteRaw(fan.PwmPath, value);
                // A restore past the daemon's blocked gate went through meanwhile: this value landed after it, so the next
                // hand-back must raise the channel again. (A group's write throws on that instead.)
                if (fan.Group is null && fan.EnablePath is not null && Interlocked.Read(ref _restoreEpoch) != epoch)
                    _setManual[id] = Now();
            });
        }
        finally
        {
            Raise(warning); // after the writes: a slow log sink must not hold the corrective write up
        }
    }

    /// <summary>Whether <paramref name="fan"/>'s mode need not be written before <paramref name="value"/>.</summary>
    private bool IsManualAlready(PwmChannel fan, byte value, ref string? warning)
    {
        if (_held.Contains(fan.Id.Value) || value == byte.MaxValue || !TryReadRaw(fan.EnablePath!, out long mode))
            return false;
        bool ours = _setManual.TryGetValue(fan.Id, out long writtenAt);
        if (mode != 1)
        {
            // 0 is full speed, nothing regulating - no takeover to warn about, and nct6775 reports its own manual at
            // PWM 255 so (reg_to_pwm_enable). Written again all the same.
            if (ours && mode != 0)
                warning = ModeChangedWarning(fan, mode);
            return false;
        }
        // A manual this instance did not set (left by the BIOS or a crashed run) is written once and so made its own.
        return ours && Now() - writtenAt < ManualReassertIntervalMs;
    }

    /// <summary>The warning for a mode something else set, or <c>null</c> while the channel's last one is recent.</summary>
    private string? ModeChangedWarning(PwmChannel fan, long mode)
    {
        long now = Now();
        if (_modeChangeWarned.TryGetValue(fan.Id, out long last) && now - last < ModeChangeWarningIntervalMs)
            return null;
        _modeChangeWarned[fan.Id] = now;
        return $"{fan.Id}: control mode was {mode} (pwm_enable), not set by LinFan - the firmware or another program "
            + "took the fan over; it is set to manual again.";
    }

    private void Raise(string? warning)
    {
        if (warning is null)
            return;
        try
        {
            RuntimeWarning?.Invoke(warning);
        }
        catch
        {
            // a subscriber's failure must not fail the write
        }
    }

    /// <summary>
    /// Runs a manual write; if it fails, hands the channel back (<see cref="HandBack"/>) and rethrows. The enable write may
    /// have gone through before the value failed: left alone, the channel would sit on manual with its old value, and the
    /// caller saw a failed write, so it has nothing to hand back.
    /// </summary>
    private void WriteOrHandBack(PwmChannel fan, Action write)
    {
        try
        {
            write();
        }
        catch (Exception ex)
        {
            // The caller only sees the exception: a hand-back that failed as well must show up there.
            string? problem = _held.Contains(fan.Id.Value) ? HoldAtFullSpeed(fan) : HandBack(fan);
            if (problem is not null)
                throw new IOException($"{ex.Message} {problem}", ex);
            throw;
        }
    }

    public void RestoreDefaults()
    {
        // The safe state is ALWAYS hardware auto (the firmware takes over the thermal control). Deliberately NOT the state
        // read at discovery: it may have been manual and low (a crashed earlier run) and would hold the fan there with no
        // watchdog running - exactly the dangerous case. Which auto mode: the firmware's own if known (AutoValueFor), never
        // a manual one or a PWM value. A channel without an auto mode (no pwmN_enable) gets full speed (255) instead.
        // Best effort: a failing channel never skips the others.
        // A channel whose auto write fails gets full speed as well: its mode is unknown then, and it may still sit at
        // a low manual value. Read-only channels are skipped - nothing could be written there.
        Interlocked.Increment(ref _restoreEpoch);
        var problems = new List<string>();
        var restorePass = new RestorePass();
        // Mode groups last: their hand-back may wait for a slow SMM call another writer holds the group's gate for.
        foreach (var fan in _catalog.Fans.Values.OrderBy(f => f.Group is not null))
        {
            if (!fan.Present)
            {
                // Nothing can be written - its paths may be another device's now - but it must not pass for restored:
                // the hardware may come back on whatever its registers still hold.
                if (fan.CanControl)
                    problems.Add($"{fan.Id}: no longer present (device removed or driver unloaded) - state unknown.");
                continue;
            }
            if (!fan.CanControl && fan.Group is { } group)
            {
                if (restorePass.Settled.Add(group) && RestoreUncontrollableGroup(fan, group) is { } groupProblem)
                    problems.Add(groupProblem);
                continue;
            }
            if (!fan.CanControl)
            {
                // Nothing can be written, but a fan the EC still holds on a manual level (module reloaded without
                // fan_control while the fan was manual) must not pass for restored. pwm1_enable stays readable.
                if (fan.DriverLocked && fan.EnablePath is not null && TryReadRaw(fan.EnablePath, out long mode) && mode == 1)
                {
                    problems.Add($"{fan.Id}: stays on a manual level, thinkpad_acpi without fan_control=1 takes no "
                        + "write - load it with fan_control=1 and run 'restore', or reboot.");
                }
                // A value file without write bits next to a writable enable: something else left it manual. Handing it
                // to the firmware is the safe direction and needs no value write - except for a pump, never auto.
                else if (fan.ReadOnlyFile && fan.EnablePath is not null && !_held.Contains(fan.Id.Value)
                    && TryReadRaw(fan.EnablePath, out long locked) && locked == 1
                    && !fan.NoFirmwareAuto
                    && WriteAuto(fan) is { } error)
                {
                    problems.Add($"{fan.Id}: stays manual, hardware auto not settable ({error.Message}).");
                }
                continue;
            }
            if (HandBack(fan, restorePass) is { } problem)
                problems.Add(problem);
        }
        _lastRestoreProblems = problems;
    }

    /// <summary>
    /// A restore's answer to a mode group no member of which this process can drive: a run before - with other rights or
    /// files - may have left it manual, and its enable may not be readable. The shared auto where the enable takes writes;
    /// never next to a held member (a pump the firmware might stand still). An enable that reads other than manual needs
    /// nothing; one that could be manual and cannot be handed back is reported - unless only this process lacks the
    /// rights, as for any other channel. Returns the problem, or <c>null</c>.
    /// </summary>
    private string? RestoreUncontrollableGroup(PwmChannel fan, string group)
    {
        string enable = fan.EnablePath!;
        if (TryReadRaw(enable, out long mode) && mode != 1)
            return null;
        const string Consequence = "its fans may stay on a manual level.";
        if (GroupMembers(group).Any(m => _held.Contains(m.Id.Value)))
            return $"{group}: mode group not controllable, and a held member keeps it from the BIOS - {Consequence}";
        if (!HasWriteBit(enable))
            return $"{group}: mode group not controllable, its shared enable takes no writes - {Consequence}";
        if (!HasWriteAccess(enable))
            return null;
        return WriteAuto(fan) is { } error
            ? $"{group}: mode group not controllable, hardware auto not settable ({error.Message}) - {Consequence}"
            : null;
    }

    /// <summary>
    /// Sets a mode group's shared enable to manual - which makes every member manual - and parks the members this instance
    /// does not drive at full speed: left alone they would sit on whatever value the firmware last gave them, with nothing
    /// regulating them, also those the loop never visits (no config entry). Parked again every
    /// <see cref="ManualReassertIntervalMs"/> and after a gap (<see cref="GroupReparkAfterGapMs"/>), since an enable that
    /// cannot be read may have been taken back meanwhile. A member that cannot be parked hands the group back to the
    /// firmware and throws - unless a member is held (a pump the firmware might stand still): then it is retried with the
    /// next write and warned about. Throws if the enable write fails, and - unless <paramref name="fan"/> is held, whose
    /// manual full speed is what a restore wants - before any write if a restore began since the caller read
    /// <paramref name="epoch"/> (<see cref="_restoreEpoch"/>). A held member waits for the gate only
    /// <see cref="FailSafeGroupGateWait"/>, then writes beside it (<see cref="ParkBesideTheGate"/>).
    /// </summary>
    private void WriteGroupManual(PwmChannel fan, byte? value, long epoch, ref string? warning)
    {
        string group = fan.Group!;
        bool held = _held.Contains(fan.Id.Value);
        if (!EnterGroupGate(held ? FailSafeGroupGateWait : Timeout.InfiniteTimeSpan))
        {
            WriteRaw(fan.EnablePath!, 1);
            warning ??= ParkBesideTheGate(fan);
            return;
        }
        try
        {
            if (!held && Interlocked.Read(ref _restoreEpoch) != epoch)
                throw new IOException($"{fan.Id}: the fans were restored while this write waited - not driven.");
            long now = Now();
            PwmChannel[] members = GroupMembers(group);
            ModeGroupState state = _groups.GetValueOrDefault(group) ?? new ModeGroupState();
            bool ours = members.Any(m => _setManual.ContainsKey(m.Id));
            bool recent = state.EnableAt is { } last && now - last < GroupEnableCoalesceMs;
            bool afterGap = state.EnableAt is not { } previous || now - previous >= GroupReparkAfterGapMs;
            if (!ours || !recent || value == byte.MaxValue || held)
            {
                WriteRaw(fan.EnablePath!, 1);
                state = state with { EnableAt = now, AutoAt = null };
            }
            // The full speed a caller writes after a SetMode to auto kept this member at full speed is a fall-back, not a
            // curve: as driven, a member the loop hands back only once (no config entry) would keep the group manual.
            // The value write follows; if it fails, the roll-back relies on no cached state.
            bool fallBack = value == byte.MaxValue && state.FallBackFor == fan.Id;
            if (!fallBack)
                _setManual[fan.Id] = now;
            _groups[group] = state = state with
            {
                FallBackFor = null,
                MemberParkedAt = fallBack
                    ? state.MemberParkedAt.SetItem(fan.Id, now)
                    : state.MemberParkedAt.Remove(fan.Id),
            };
            if (ours && !afterGap && state.ParkedAt is { } parkedAt && now - parkedAt < ManualReassertIntervalMs)
                return;
            if (ParkSiblings(fan, members, ref state, now) is not { } failure)
            {
                _groups[group] = state with { ParkedAt = now };
                return;
            }
            if (members.Any(m => _held.Contains(m.Id.Value)))
            {
                // Retried about once a second, not with every member's write; warned at most every 10 minutes.
                _groups[group] = state with { ParkedAt = now - ManualReassertIntervalMs + GroupEnableCoalesceMs };
                if (WarnNow(group, now))
                    warning ??= failure;
                return;
            }
            Exception? back = GroupToBios(fan, members, MembersMaybeSlow(group, members), now);
            throw new IOException(back is null
                ? $"{failure} The group is handed back to the BIOS."
                : $"{failure} Handing the group back to the BIOS failed as well ({back.Message}).");
        }
        finally
        {
            Monitor.Exit(_groupGate);
        }
    }

    /// <summary>
    /// Writes full speed to every member of <paramref name="fan"/>'s group this instance does not drive, recording each in
    /// <paramref name="state"/>; the first failure, or <c>null</c>.
    /// </summary>
    private string? ParkSiblings(PwmChannel fan, PwmChannel[] members, ref ModeGroupState state, long now)
    {
        string? failure = null;
        foreach (PwmChannel member in members)
        {
            if (member.Id == fan.Id || !member.CanControl || _setManual.ContainsKey(member.Id))
                continue;
            if (TryWriteRaw(member.PwmPath, byte.MaxValue) is { } error)
            {
                failure ??= ParkFailure(member, fan, error);
                state = state with { MemberParkedAt = state.MemberParkedAt.Remove(member.Id) };
            }
            else
            {
                state = state with { MemberParkedAt = state.MemberParkedAt.SetItem(member.Id, now) };
            }
        }
        return failure;
    }

    private static string ParkFailure(PwmChannel member, PwmChannel fan, Exception error) =>
        $"{member.Id}: shares its mode switch with {fan.Id}, full speed not settable ({error.Message}).";

    /// <summary>
    /// Takes <see cref="_groupGate"/>, waiting at most <paramref name="wait"/> (<see cref="Timeout.InfiniteTimeSpan"/>: as
    /// long as it takes), and forgets stale bookkeeping first (<see cref="ForgetGroupsIfStale"/>); <c>false</c> if it was
    /// not free in time. The caller exits it.
    /// </summary>
    private bool EnterGroupGate(TimeSpan wait)
    {
        if (!Monitor.TryEnter(_groupGate, wait))
            return false;
        ForgetGroupsIfStale();
        return true;
    }

    /// <summary>Whether a group's member failure may be warned about now: at most every 10 minutes per group.</summary>
    private bool WarnNow(string group, long now)
    {
        if (_groupWarnedAt.TryGetValue(group, out long warnedAt) && now - warnedAt < ModeChangeWarningIntervalMs)
            return false;
        _groupWarnedAt[group] = now;
        return true;
    }

    /// <summary>
    /// Hands one member of a mode group back. The shared enable goes to the firmware only once no other member is driven by
    /// this instance and none is held (a pump the firmware might stand still) - before that the member is set to full
    /// speed (<paramref name="stayedManual"/>), its safe state while the group stays manual. A member that takes no full
    /// speed then hands the whole group back (<see cref="HandBackWholeGroup"/>).
    /// <para>
    /// Only a <see cref="HandBackKind.Tick"/> relies on cached state: a member this instance set to full speed itself, and
    /// the auto of a group it handed back, are not written again within <see cref="ManualReassertIntervalMs"/>. A
    /// <see cref="HandBackKind.Restore"/> forgets every member this instance drives - it hands the group back as a whole -
    /// and writes the auto once per call (<paramref name="restorePass"/>: the groups it handed back so far), full speed to
    /// each member a held one keeps manual.
    /// </para>
    /// A restore waits for the gate only <see cref="FailSafeGroupGateWait"/>, then writes beside it
    /// (<see cref="RestoreBesideTheGate"/>).
    /// Returns the failed write, or <c>null</c>; with <paramref name="stayedManual"/> the failure describes the whole group.
    /// </summary>
    private Exception? HandBackGroupMember(
        PwmChannel fan, HandBackKind kind, RestorePass? restorePass, out bool stayedManual)
    {
        string group = fan.Group!;
        string? warning = null;
        Exception? error;
        TimeSpan wait = kind != HandBackKind.Restore ? Timeout.InfiniteTimeSpan
            : restorePass!.BesideGate.Contains(group) ? TimeSpan.Zero
            : FailSafeGroupGateWait;
        if (!EnterGroupGate(wait))
        {
            restorePass!.BesideGate.Add(group);
            return RestoreBesideTheGate(fan, restorePass, out stayedManual);
        }
        try
        {
            long now = Now();
            PwmChannel[] members = GroupMembers(group);
            ModeGroupState state = (_groups.GetValueOrDefault(group) ?? new ModeGroupState()) with { FallBackFor = null };
            PwmChannel[] mayBeSlow = MembersMaybeSlow(group, members);
            _setManual.TryRemove(fan.Id, out _);
            if (kind == HandBackKind.Restore)
            {
                foreach (PwmChannel member in members)
                    _setManual.TryRemove(member.Id, out _);
            }
            stayedManual = members.Any(m => m.Id != fan.Id && (_setManual.ContainsKey(m.Id) || _held.Contains(m.Id.Value)));
            if (stayedManual)
            {
                if (kind == HandBackKind.Tick)
                    state = state with { FallBackFor = fan.Id };
                if (kind == HandBackKind.Tick && state.MemberParkedAt.TryGetValue(fan.Id, out long parkedAt)
                    && now - parkedAt < ManualReassertIntervalMs)
                {
                    _groups[group] = state;
                    return null;
                }
                if (TryWriteRaw(fan.PwmPath, byte.MaxValue) is not { } fullSpeedError)
                {
                    _groups[group] = state with { MemberParkedAt = state.MemberParkedAt.SetItem(fan.Id, now) };
                    return null;
                }
                (error, warning) = HandBackWholeGroup(fan, members, mayBeSlow, fullSpeedError, now);
                stayedManual = error is not null;
            }
            else
            {
                // Once per restore - again if a 1 was written since -, once per ManualReassertIntervalMs for the loop.
                bool handedBack = state.AutoAt is { } autoAt && kind switch
                {
                    HandBackKind.Tick => now - autoAt < ManualReassertIntervalMs,
                    HandBackKind.Restore => restorePass!.Settled.Contains(group),
                    _ => false,
                };
                if (handedBack)
                    return null;
                error = GroupToBios(fan, members, mayBeSlow, now);
                if (error is null)
                    restorePass?.Settled.Add(group);
            }
        }
        finally
        {
            Monitor.Exit(_groupGate);
        }
        Raise(warning); // after the lock: a slow log sink must not hold the group up
        return error;
    }

    /// <summary>
    /// A restore's hand-back of <paramref name="fan"/> while another call holds <see cref="_groupGate"/> past
    /// <see cref="FailSafeGroupGateWait"/> - an SMM call that is slow or hangs: the safe state must not wait for it. The
    /// writes of the gated path without its bookkeeping: the shared auto once per call, or full speed for a member a held
    /// one keeps manual. The driver runs SMM calls one after another (<c>i8k_mutex</c>), and a holder this long has almost
    /// always sent its manual enable already, so the auto lands after it; one held up before that syscall (GC, load) lands
    /// after the auto, and the next restore heals it - every tick in the fail-safe, the stop's own restore at shutdown. The
    /// holder's bookkeeping is forgotten afterwards (<see cref="_forgetGroups"/>).
    /// </summary>
    private Exception? RestoreBesideTheGate(PwmChannel fan, RestorePass restorePass, out bool stayedManual)
    {
        string group = fan.Group!;
        stayedManual = GroupMembers(group).Any(m => m.Id != fan.Id && _held.Contains(m.Id.Value));
        Exception? error = null;
        if (stayedManual)
        {
            if (TryWriteRaw(fan.PwmPath, byte.MaxValue) is { } fullSpeedError)
            {
                error = new IOException(
                    $"{fan.Id}: full speed not settable while a held member keeps its mode group manual "
                    + $"({fullSpeedError.Message}).");
            }
        }
        else if (!restorePass.Settled.Contains(group))
        {
            if ((error = WriteAuto(fan)) is null)
                restorePass.Settled.Add(group);
        }
        _forgetGroups = true; // after the writes: a section that forgot before them could act on the old state
        return error;
    }

    /// <summary>
    /// After a write beside the gate or a rescan (<see cref="_forgetGroups"/>): forgets every mode group's bookkeeping,
    /// which may describe a state those overwrote. The next write starts over - manual enable, members parked. Under
    /// <see cref="_groupGate"/>.
    /// </summary>
    private void ForgetGroupsIfStale()
    {
        if (!_forgetGroups)
            return;
        _forgetGroups = false;
        foreach (PwmChannel fan in _catalog.Fans.Values.Where(f => f.Group is not null))
            _setManual.TryRemove(fan.Id, out _);
        _groups.Clear();
    }

    /// <summary>
    /// For a held member whose gate another call holds past <see cref="FailSafeGroupGateWait"/>, after the shared enable went
    /// manual: full speed for every other member, without bookkeeping, which cannot tell here which ones are driven - so
    /// also one the holder drives, the safe direction. Every write is tried; the first failure, or <c>null</c>.
    /// </summary>
    private string? ParkBesideTheGate(PwmChannel fan)
    {
        string? failure = null;
        foreach (PwmChannel member in GroupMembers(fan.Group!))
        {
            if (member.Id == fan.Id || !member.CanControl)
                continue;
            if (TryWriteRaw(member.PwmPath, byte.MaxValue) is { } error)
                failure ??= ParkFailure(member, fan, error);
        }
        _forgetGroups = true; // after the writes, as in RestoreBesideTheGate
        return failure;
    }

    /// <summary>
    /// After <paramref name="fan"/> took no full speed while its group stays manual: left so, it would sit on its old, maybe
    /// low value with nothing regulating it. The whole group goes back - every member forgotten as driven, the shared
    /// enable to the BIOS. If the BIOS refuses it, or a member is held (never firmware auto, it might stand a pump still),
    /// the group stays manual with every other member at full speed, and the returned failure says so. A group the BIOS
    /// took is no failure for <paramref name="fan"/>, which is on auto then - but the members this instance drove lost
    /// their values, which the returned warning says (at most every 10 minutes). Under <see cref="_groupGate"/>.
    /// </summary>
    private (IOException? Error, string? Warning) HandBackWholeGroup(
        PwmChannel fan, PwmChannel[] members, PwmChannel[] mayBeSlow, Exception fullSpeedError, long now)
    {
        string group = fan.Group!;
        string cause = $"{fan.Id}: full speed not settable while its mode group stays manual ({fullSpeedError.Message})";
        ModeGroupState state;
        string reason;
        if (members.Any(m => _held.Contains(m.Id.Value)))
        {
            foreach (PwmChannel member in members)
                _setManual.TryRemove(member.Id, out _);
            // Manual again first: the full-speed writes below take effect only on a manual group.
            Exception? enableError = TryWriteRaw(fan.EnablePath!, 1);
            state = new ModeGroupState(EnableAt: enableError is null ? now : null);
            reason = enableError is null
                ? "a held member keeps the group manual"
                : $"a held member keeps the group manual, manual not settable ({enableError.Message})";
        }
        else if (GroupToBios(fan, members, mayBeSlow, now) is { } autoError)
        {
            state = new ModeGroupState { MayBeSlow = true };
            reason = $"the BIOS refused the group as well ({autoError.Message})";
        }
        else
        {
            return (null, WarnNow(group, now) ? $"{cause} - the whole group is handed back to the BIOS." : null);
        }
        string? parkFailure = ParkSiblings(fan, members, ref state, now);
        _groups[group] = state;
        return (new IOException($"{cause}; {reason}, every other member set to full speed."
            + (parkFailure is null ? "" : $" {parkFailure}")), null);
    }

    /// <summary>
    /// Forgets every member of <paramref name="fan"/>'s group as driven and hands the group to the firmware (its shared
    /// enable), <paramref name="mayBeSlow"/> from full speed (best effort, see <see cref="HandToFirmware"/>); the refusal,
    /// or <c>null</c>. Under <see cref="_groupGate"/>.
    /// </summary>
    private Exception? GroupToBios(PwmChannel fan, PwmChannel[] members, PwmChannel[] mayBeSlow, long now)
    {
        bool unraised = false;
        foreach (PwmChannel member in mayBeSlow)
            unraised |= TryWriteRaw(member.PwmPath, byte.MaxValue) is not null;
        foreach (PwmChannel member in members)
            _setManual.TryRemove(member.Id, out _);
        Exception? error = WriteAuto(fan);
        _groups[fan.Group!] = new ModeGroupState(AutoAt: error is null ? now : null)
        {
            MayBeSlow = unraised && error is not null,
        };
        return error;
    }

    /// <summary>
    /// The members of <paramref name="group"/> that may sit on a low value: those this instance drives (the others are
    /// parked at full speed), or all while it has no bookkeeping for the group - a run before may have left them so, and a
    /// write-only enable does not tell - or after a hand-back that failed altogether. A restore repeated every tick so writes no value twice: each is a slow SMM call.
    /// Under <see cref="_groupGate"/>, before the members are forgotten as driven.
    /// </summary>
    private PwmChannel[] MembersMaybeSlow(string group, PwmChannel[] members) =>
        members.Where(m => m.CanControl
            && (!_groups.TryGetValue(group, out ModeGroupState? state) || state.MayBeSlow || _setManual.ContainsKey(m.Id)))
            .ToArray();

    private PwmChannel[] GroupMembers(string group) =>
        _catalog.Fans.Values.Where(f => f.Group == group && f.Present).ToArray();

    /// <summary>Whether this instance drives a member of <paramref name="group"/> - its shared enable is then 1.</summary>
    private bool DrivesGroup(string group)
    {
        EnterGroupGate(Timeout.InfiniteTimeSpan);
        try
        {
            return GroupMembers(group).Any(m => _setManual.ContainsKey(m.Id));
        }
        finally
        {
            Monitor.Exit(_groupGate);
        }
    }

    /// <summary>
    /// Puts one controllable channel into its safe state - hardware auto, else full speed. Returns what went wrong, or
    /// <c>null</c>; never throws.
    /// </summary>
    private string? HoldAtFullSpeed(PwmChannel fan)
    {
        // Manual at full speed - never auto. Both writes are tried, the enable one first (a value write is ignored
        // while the firmware drives the channel).
        Exception? enableError = fan.EnablePath is null ? null : TryWriteRaw(fan.EnablePath, 1);
        Exception? valueError = TryWriteRaw(fan.PwmPath, 255);
        // A shared enable made every member manual: park them, or they sit unregulated on the firmware's last value.
        string? parkFailure = null;
        if (fan.Group is { } group && enableError is null)
        {
            if (!EnterGroupGate(FailSafeGroupGateWait))
            {
                parkFailure = ParkBesideTheGate(fan);
            }
            else
            {
                try
                {
                    long now = Now();
                    ModeGroupState state = _groups.GetValueOrDefault(group) ?? new ModeGroupState();
                    state = state with { EnableAt = now, AutoAt = null, FallBackFor = null };
                    parkFailure = ParkSiblings(fan, GroupMembers(group), ref state, now);
                    _groups[group] = state with { ParkedAt = parkFailure is null ? now : null };
                }
                finally
                {
                    Monitor.Exit(_groupGate);
                }
            }
        }
        if (enableError is null && valueError is null)
            return parkFailure;
        return $"{fan.Id}: held channel, full speed not settable ({(enableError ?? valueError)!.Message}).";
    }

    /// <param name="restorePass">From <see cref="RestoreDefaults"/>: the mode groups it dealt with so far; <c>null</c> for
    /// the roll-back of a failed write.</param>
    private string? HandBack(PwmChannel fan, RestorePass? restorePass = null)
    {
        if (_held.Contains(fan.Id.Value))
            return null; // held (a pump): stays manual on its last value, or untouched if never written

        _manualWithoutEnable.TryRemove(fan.Id, out _);
        bool ours = fan.Group is null && _setManual.TryRemove(fan.Id, out _); // a group member's: HandBackGroupMember
        Exception? autoError = null;
        if (fan.Group is not null)
        {
            HandBackKind kind = restorePass is null ? HandBackKind.Rollback : HandBackKind.Restore;
            if ((autoError = HandBackGroupMember(fan, kind, restorePass, out bool stayedManual)) is null)
                return null; // the firmware's control for the group, or full speed while a sibling keeps it manual
            if (stayedManual)
                return autoError.Message; // the whole group was handled already, as the message says
        }
        else if (fan.EnablePath is not null && fan.NoFirmwareAuto)
        {
            if ((autoError = TryWriteRaw(fan.EnablePath, 0)) is null)
                return null; // the driver's full speed
        }
        else if (fan.EnablePath is not null
            && (autoError = HandToFirmware(fan, ours, once: false, out string? notRaised)) is null)
        {
            return notRaised; // the firmware's own auto mode, else 2
        }

        Exception? fullSpeedError = TryWriteRaw(fan.PwmPath, 255);
        if (autoError is null && fullSpeedError is null)
            return null; // no auto mode at all: full speed is this channel's safe state
        return (autoError, fullSpeedError) switch
        {
            ({ } a, null) => $"{fan.Id}: hardware auto not settable ({a.Message}) - full speed instead.",
            ({ } a, { } f) => $"{fan.Id}: neither hardware auto ({a.Message}) nor full speed ({f.Message}) settable.",
            (null, { } f) => $"{fan.Id}: no hardware auto, full speed not settable ({f.Message}).",
            _ => throw new UnreachableException(),
        };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <c>pwmN_mode</c> (hwmon ABI: 0 = DC, 1 = PWM), read each time: a driver may learn it only after the scan. Never
    /// written. A driver without the file, or another value in it, tells nothing.
    /// </remarks>
    public FanOutputMode? OutputModeOf(FanId fan) =>
        _catalog.Fans.TryGetValue(fan, out PwmChannel? channel) && channel is { Present: true, OutputModePath: { } path }
            && TryReadRaw(path, out long mode)
            ? mode switch { 0 => FanOutputMode.Dc, 1 => FanOutputMode.Pwm, _ => null }
            : null;

    public IReadOnlyList<string> LastRestoreProblems => _lastRestoreProblems;

    /// <inheritdoc/>
    public void SetHeldChannels(IReadOnlySet<string> fanIds)
    {
        ArgumentNullException.ThrowIfNull(fanIds);
        _held = new HashSet<string>(fanIds, StringComparer.Ordinal); // private copy: the caller may mutate its set
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Restores every channel, but only if this instance wrote one: fans that something else drives (a running
        // daemon, the firmware) are not this instance's to reset. Explicit RestoreDefaults calls (daemon start/stop,
        // fail-safe, CLI `restore`) always restore.
        if (_tookOver)
            RestoreDefaults();
    }

    // --- Scan & I/O -----------------------------------------------------------

    private PwmChannel Fan(FanId id) =>
        _catalog.Fans.TryGetValue(id, out var f) ? f : throw new KeyNotFoundException($"Unknown fan: {id}");

    /// <summary>A write to a detached channel would land in whatever device took its directory over since.</summary>
    private static PwmChannel Present(PwmChannel fan) =>
        fan.Present ? fan
        : throw new IOException($"Fan {fan.Id} is gone (device removed or driver unloaded).");

    private void Scan()
    {
        if (!Directory.Exists(_hwmonRoot))
            return;

        // Pass 1: jedes hwmon-Verzeichnis mit Chip-Name (stabil) und Bus-Adresse (für Kollisionen) erfassen.
        var dirs = new List<ChipDir>();
        foreach (string dir in Directory.EnumerateDirectories(_hwmonRoot))
        {
            string hwmonName = Path.GetFileName(dir);          // z. B. "hwmon7" - INSTABIL über Reboots
            string chip = ReadText(Path.Combine(dir, "name")) ?? hwmonName;
            dirs.Add(new ChipDir(dir, hwmonName, chip, ReadBusAddr(dir)));
        }

        // Pass 2: pro Verzeichnis einen stabilen Chip-Schlüssel bestimmen und die Kanäle damit registrieren.
        // So lautet die Id "chip/channel" statt "hwmonN/channel" und übersteht eine geänderte Enumeration.
        IReadOnlyDictionary<string, string> chipKeys = ResolveChipKeys(dirs);
        var chips = new List<KnownChip>();
        var sensors = new Dictionary<SensorId, SensorChannel>();
        var fans = new Dictionary<FanId, PwmChannel>();
        bool thinkpadLocked = false;
        foreach (ChipDir d in dirs)
        {
            string chipKey = chipKeys[d.HwmonName];
            chips.Add(new KnownChip(d, chipKey, Present: true));
            thinkpadLocked |= AddChannels(d, chipKey, sensors, fans);
        }
        _catalog = Catalog.Of(chips, sensors, fans);

        if (thinkpadLocked)
        {
            StartupWarning = "thinkpad_acpi is loaded without fan_control=1: the driver refuses every fan write, so "
                + "LinFan can only read the fan. To allow control, put 'options thinkpad_acpi fan_control=1' in "
                + "/etc/modprobe.d/ and reload the module (docs/INSTALL.md).";
        }
    }

    private static FanReadOnlyReason? ReadOnlyReasonOf(PwmChannel fan) =>
        fan.CanControl ? null
        : fan.DriverLocked ? FanReadOnlyReason.DriverLocked
        : fan.ReadOnlyFile ? FanReadOnlyReason.NoControlInterface
        : FanReadOnlyReason.NoWriteAccess; // writable for someone - here not for this process

    /// <summary>
    /// <c>thinkpad_acpi</c> refuses every fan write with EPERM unless it was loaded with <c>fan_control=1</c> - root's
    /// writes included, which <c>access(2)</c> reports as allowed. Such a channel is read-only - a restore could not
    /// write it either (see <see cref="RestoreDefaults"/> for one still on a manual level). An unreadable parameter
    /// leaves the channel to the write check.
    /// </summary>
    private bool ThinkpadFanControlLocked() =>
        ReadText(Path.Combine(_moduleRoot, "thinkpad_acpi", "parameters", "fan_control")) == "N";

    /// <summary>
    /// Bestimmt je hwmon-Verzeichnis einen stabilen, eindeutigen Chip-Schlüssel: den Chip-<c>name</c>;
    /// bei Namensgleichheit (z. B. zwei <c>coretemp</c>) per stabiler Bus-/Plattform-Adresse
    /// disambiguiert (<c>coretemp@0000:…</c>). Fehlt dann noch die Adresse, bleibt als letzter - und
    /// instabiler - Ausweg der hwmon-Name. The same holds for a chip without a <c>name</c> file, whose name is its hwmon
    /// name (Scan). Rein (kein I/O) und damit testbar.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ResolveChipKeys(IReadOnlyList<ChipDir> dirs)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (ChipDir d in dirs)
            counts[d.Chip] = counts.GetValueOrDefault(d.Chip) + 1;

        var keys = new Dictionary<string, string>(StringComparer.Ordinal); // hwmonName → chipKey
        var used = new HashSet<string>(StringComparer.Ordinal);
        // Deterministische Reihenfolge, damit der seltene Pathologie-Fallback (#i) stabil bleibt.
        foreach (ChipDir d in dirs.OrderBy(x => x.BusAddr ?? "", StringComparer.Ordinal)
                                  .ThenBy(x => x.HwmonName, StringComparer.Ordinal))
        {
            string key =
                counts[d.Chip] == 1 ? d.Chip
                : !string.IsNullOrEmpty(d.BusAddr) ? $"{d.Chip}@{d.BusAddr}"
                : d.HwmonName;

            if (!used.Add(key)) // theoretische Restkollision (gleicher Name UND gleiche Adresse) absichern
            {
                string baseKey = key;
                for (int i = 2; !used.Add(key = $"{baseKey}#{i}"); i++) { }
            }

            keys[d.HwmonName] = key;
        }
        return keys;
    }

    /// <summary>Notices a suspend; a test seam.</summary>
    internal LinuxSleepClock SleepClock { get; set; }

    /// <inheritdoc/>
    /// <remarks>
    /// Nothing to forget here: a manual mode this instance remembers setting (<see cref="_setManual"/>) goes with the
    /// restore that follows, and a held channel's is written every time.
    /// </remarks>
    public bool ResumedSinceLastCheck() => SleepClock.Slept();

    /// <inheritdoc/>
    public bool ResumedStateUnknown => true;

    /// <inheritdoc/>
    public HardwareRescan? Rescan()
    {
        lock (_rescanGate)
            return _disposed ? null : RescanLocked(); // a throw leaves the catalog as it was (swapped only at the end)
    }

    private HardwareRescan? RescanLocked()
    {
        if (!Directory.Exists(_hwmonRoot))
            return null;

        Catalog old = _catalog;
        var chips = old.Chips.ToList();
        var sensors = new Dictionary<SensorId, SensorChannel>(old.Sensors);
        var fans = new Dictionary<FanId, PwmChannel>(old.Fans);
        var dirs = Directory.EnumerateDirectories(_hwmonRoot)
            .ToDictionary(dir => Path.GetFileName(dir), StringComparer.Ordinal);
        bool touched = false;

        // A known chip whose directory is gone or reads as another device now is detached. Only what reads cleanly on both
        // sides counts as another device: a name or address that does not read right now (or did not at start, which
        // named the chip after its hwmon directory) must not cost a fan its control - re-added under a new key, the same
        // channel would lose its config entry and its pump protection.
        for (int i = 0; i < chips.Count; i++)
        {
            KnownChip chip = chips[i];
            if (!chip.Present)
                continue;
            bool gone = !dirs.TryGetValue(chip.Dir.HwmonName, out string? dir)
                || (chip.Dir.Chip != chip.Dir.HwmonName
                    && ReadText(Path.Combine(dir, "name")) is { } name && name != chip.Dir.Chip)
                || (chip.Dir.BusAddr is { } recorded && ReadBusAddr(dir) is { } current && current != recorded);
            if (!gone)
                continue;
            chips[i] = chip with { Present = false };
            Detach(chip.Key, sensors, fans);
            touched = true;
        }

        // A directory no present chip holds is a new device - or one that came back and takes over its key. Without a
        // readable name or address it waits for the next rescan: it could not be told from a chip that came back, and
        // under a key of its own it would get ids a restart changes.
        foreach ((string hwmonName, string dir) in dirs.OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            if (chips.Any(c => c.Present && c.Dir.HwmonName == hwmonName))
                continue;
            if (ReadText(Path.Combine(dir, "name")) is not { } chipName || !TryReadBusAddr(dir, out string? busAddr))
                continue;

            var d = new ChipDir(dir, hwmonName, chipName, busAddr);
            int back = chips.FindIndex(c => !c.Present && c.Dir.Chip == d.Chip && c.Dir.BusAddr == d.BusAddr);
            if (back < 0 && !chips.Any(c => c.Present && c.Dir.Chip == d.Chip))
            {
                // A USB HID device's address carries a per-connection counter (0003:1B1C:0C10.0005): plugged in again it
                // differs. The only detached chip of that name takes it over - the key a fresh start would give it too.
                var sameName = Enumerable.Range(0, chips.Count)
                    .Where(i => !chips[i].Present && chips[i].Dir.Chip == d.Chip)
                    .ToList();
                if (sameName.Count == 1)
                    back = sameName[0];
            }
            string key = back >= 0 ? chips[back].Key : NewChipKey(d, chips);
            if (back >= 0)
                chips[back] = new KnownChip(d, key, Present: true);
            else
                chips.Add(new KnownChip(d, key, Present: true));
            AddChannels(d, key, sensors, fans);
            touched = true;
        }

        if (!touched)
            return null;

        // A channel record is replaced only when its chip was detached or (re-)added - also both within one rescan (a
        // driver reloaded between two looks), which leaves it present but on new paths in an unknown state.
        var appeared = fans.Values
            .Where(f => f.Present && !(old.Fans.TryGetValue(f.Id, out var before) && ReferenceEquals(before, f)))
            .Select(f => f.Id)
            .ToList();
        var lost = fans.Values
            .Where(f => !f.Present && old.Fans.TryGetValue(f.Id, out var before) && before.Present)
            .Select(f => f.Id)
            .ToList();
        var found = new HardwareRescan(appeared, lost)
        {
            SensorsLost = sensors.Values
                .Where(s => !s.Present && old.Sensors.TryGetValue(s.Id, out var before) && before.Present)
                .Select(s => s.Id)
                .ToList(),
            // Also a chip detached and re-added within one rescan: present before and after, but on new paths.
            SensorsBack = sensors.Values
                .Where(s => s.Present && old.Sensors.TryGetValue(s.Id, out var before) && (!before.Present || before != s))
                .Select(s => s.Id)
                .ToList(),
        };
        _catalog = Catalog.Of(chips, sensors, fans); // last: a throw before it leaves the catalog as it was
        foreach (FanId id in appeared.Concat(lost))
        {
            _manualWithoutEnable.TryRemove(id, out _); // a device that comes back starts in its own default
            // A mode group's bookkeeping is forgotten by the next call under its gate: the loop thread rescans, and a slow
            // or hanging SMM call there must not hold up the watchdog.
            if (fans.TryGetValue(id, out PwmChannel? channel) && channel.Group is not null)
                _forgetGroups = true;
            else
                _setManual.TryRemove(id, out _);
            _raised.TryRemove(id, out _);
        }
        var replaced = new HashSet<FanId>();
        foreach (FanId id in appeared)
        {
            // The same device (name and bus address) keeps its record: a reloaded driver finds the registers as LinFan
            // left them - its own manual, or 2 - not the firmware's mode. Another device's record says nothing about it.
            PwmChannel now = fans[id];
            bool sameDevice = old.Fans.TryGetValue(id, out PwmChannel? before)
                && before.Chip == now.Chip && before.BusAddr == now.BusAddr;
            if (sameDevice && _autoModes.ContainsKey(id))
                continue;
            if (now.FoundAuto is { } foundAuto)
                _autoModes[id] = foundAuto;
            else
                _autoModes.TryRemove(id, out _);
            replaced.Add(id);
        }
        if (replaced.Count > 0 && Volatile.Read(ref _autoModesSaved) == 1)
            WriteAutoModes(replaced);
        foreach (SensorId id in found.SensorsBack)
            _openInputs.TryRemove(id, out _); // another device, or the same one rewired: its inputs prove themselves again
        return found;
    }

    private static void Detach(
        string chipKey, Dictionary<SensorId, SensorChannel> sensors, Dictionary<FanId, PwmChannel> fans)
    {
        foreach (SensorChannel s in sensors.Values.Where(s => s.ChipKey == chipKey).ToList())
            sensors[s.Id] = s with { Present = false };
        foreach (PwmChannel f in fans.Values.Where(f => f.ChipKey == chipKey).ToList())
            fans[f.Id] = f with { Present = false };
    }

    /// <summary>
    /// The key for a chip that appeared after the start: its name if no known chip has that name, else name and bus
    /// address like <see cref="ResolveChipKeys"/> - the known chip keeps its plain name until the next start, which then
    /// gives both the address form. Never a key in use. Pure (no I/O).
    /// </summary>
    internal static string NewChipKey(ChipDir d, IReadOnlyList<KnownChip> known)
    {
        string key =
            !known.Any(c => c.Dir.Chip == d.Chip) ? d.Chip
            : !string.IsNullOrEmpty(d.BusAddr) ? $"{d.Chip}@{d.BusAddr}"
            : d.HwmonName;
        var used = known.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        if (used.Contains(key))
        {
            string baseKey = key;
            for (int i = 2; used.Contains(key = $"{baseKey}#{i}"); i++) { }
        }
        return key;
    }

    /// <summary>Registers the channels of one chip directory; <c>true</c> if it has fans its driver refuses to let anyone write (thinkpad).</summary>
    private bool AddChannels(
        ChipDir d, string chipKey, Dictionary<SensorId, SensorChannel> sensors, Dictionary<FanId, PwmChannel> fans)
    {
        bool driverLocked = d.Chip == ThinkpadChip && ThinkpadFanControlLocked();
        HardwareDevice device = ReadDevice(d);

        foreach (string input in Directory.EnumerateFiles(d.Dir, "temp*_input"))
            AddSensor(d, chipKey, input, SensorKind.Temperature, "°C", device, sensors);
        foreach (string input in Directory.EnumerateFiles(d.Dir, "fan*_input"))
            AddSensor(d, chipKey, input, SensorKind.FanRpm, "RPM", device, sensors);

        bool anyFan = false;
        foreach (string pwmPath in Directory.EnumerateFiles(d.Dir, "pwm*"))
        {
            string file = Path.GetFileName(pwmPath);
            if (!IsBarePwm(file))                           // "pwm1", nicht "pwm1_enable"/"pwm1_mode"
                continue;
            AddFan(d, chipKey, pwmPath, file, driverLocked, device, fans);
            anyFan = true;
        }
        if (d.Chip == DellSmmChip)
            ShareDellEnable(chipKey, fans);
        return driverLocked && anyFan;
    }

    private const string DellSmmChip = "dell_smm";

    /// <summary>
    /// dell_smm on a model whose BIOS fan control can only be switched as a whole (<c>auto_fan</c>,
    /// drivers/hwmon/dell-smm-hwmon.c): one <c>pwm1_enable</c> for every fan - the other channels have none. Recognised by
    /// that layout, not by the enable's mode (write-only today, 0200: no SMM command reads the state back). Every channel
    /// of the chip becomes one mode group (<see cref="PwmChannel.Group"/>) sharing that enable: a manual write to any member
    /// makes all manual, so the others are parked at full speed, and the firmware gets the group back only as a whole
    /// (<see cref="WriteGroupManual"/>, <see cref="HandBackGroupMember"/>). Only an enable on every other channel is per-fan
    /// control (a model without <c>auto_fan</c>); a model with one fan is a group of one, as its enable may be write-only.
    /// A member - or the shared enable - that cannot be written makes the whole group uncontrollable: the enable would turn
    /// that member manual with the others, and it could never be parked.
    /// </summary>
    private static void ShareDellEnable(string chipKey, Dictionary<FanId, PwmChannel> fans)
    {
        if (!fans.TryGetValue(new FanId($"{chipKey}/pwm1"), out PwmChannel? first) || first.EnablePath is not { } shared)
            return;
        List<PwmChannel> others = fans.Values.Where(f => f.ChipKey == chipKey && f.Id != first.Id).ToList();
        // An enable on some channels only is no layout of the driver: one group then - too many fans parked at full speed
        // is the safe side.
        if (others.Count > 0 && others.All(f => f.EnablePath is not null))
            return;
        List<PwmChannel> members = [first, .. others];
        // Every member reports the reason of the file that blocks: no write bits (no control interface), or no access.
        PwmChannel? blocker = members.FirstOrDefault(m => !m.CanControl);
        bool enableReadOnly = !HasWriteBit(shared);
        bool controllable = blocker is null && IsWritable(shared);
        foreach (PwmChannel fan in members)
        {
            fans[fan.Id] = fan with
            {
                EnablePath = shared,
                Group = chipKey,
                CanControl = controllable,
                ReadOnlyFile = fan.ReadOnlyFile || blocker?.ReadOnlyFile == true || enableReadOnly,
            };
        }
    }

    private static void AddSensor(ChipDir d, string chipKey, string inputPath, SensorKind kind, string unit,
        HardwareDevice device, Dictionary<SensorId, SensorChannel> sensors)
    {
        string file = Path.GetFileName(inputPath);             // "temp1_input"
        string channel = file[..file.IndexOf("_input", StringComparison.Ordinal)]; // "temp1"
        string? label = ReadText(Path.Combine(d.Dir, channel + "_label"));
        string name = label is null ? $"{d.Chip} {channel}" : $"{d.Chip} {label}";

        var id = new SensorId($"{chipKey}/{channel}");
        sensors[id] = new SensorChannel(id, name, kind, unit, inputPath, device, chipKey,
            FaultPath: PathIfExists(Path.Combine(d.Dir, channel + "_fault")), SuperIo: IsSuperIo(d.Chip));
    }

    private static void AddFan(ChipDir d, string chipKey, string pwmPath, string pwmFile, bool driverLocked,
        HardwareDevice device, Dictionary<FanId, PwmChannel> fans)
    {
        string index = new string(pwmFile.Where(char.IsDigit).ToArray()); // "1"
        string? enablePath = PathIfExists(Path.Combine(d.Dir, $"pwm{index}_enable"));
        string? tachPath = PathIfExists(Path.Combine(d.Dir, $"fan{index}_input"));
        SensorId? tach = tachPath is null ? null : new SensorId($"{chipKey}/fan{index}");

        bool readOnlyFile = !HasWriteBit(pwmPath);
        bool canControl = !driverLocked && !readOnlyFile && HasWriteAccess(pwmPath);

        // The mode found at the scan: before this process wrote anything, so - unless an earlier LinFan run left it on
        // manual or on 2 - the firmware's own. Recorded only if it is an auto mode of the driver.
        long? foundAuto = enablePath is not null && TryReadRaw(enablePath, out long found) && IsFirmwareAuto(d.Chip, found)
            ? found : null;

        var id = new FanId($"{chipKey}/pwm{index}");
        fans[id] = new PwmChannel(id, $"{d.Chip} pwm{index}", pwmPath, enablePath, tach, canControl, driverLocked,
            device, chipKey, ReadOnlyFile: readOnlyFile, Chip: d.Chip, BusAddr: d.BusAddr, FoundAuto: foundAuto,
            NoFirmwareAuto: NoFirmwareAutoChips.Contains(d.Chip),
            OutputModePath: PathIfExists(Path.Combine(d.Dir, $"pwm{index}_mode")));
    }

    /// <summary>
    /// Stabile Bus-/Plattform-Adresse eines hwmon-Chips (letztes Segment des <c>device</c>-Symlinks,
    /// z. B. <c>0000:00:18.3</c> für PCI oder <c>nct6775.2592</c> für ISA/Plattform; for a class device such as
    /// <c>nvme0</c> the bus device it sits on, so two drives keep their keys when they probe in another order; for an i2c
    /// client of a chip without fans its address without bus numbers, see <see cref="TryStableI2cAddress"/>). <c>null</c>, wenn
    /// kein <c>device</c>-Link existiert. Wird nur zur Disambiguierung doppelter Chip-Namen gebraucht.
    /// </summary>
    private static string? ReadBusAddr(string dir) => TryReadBusAddr(dir, out string? busAddr) ? busAddr : null;

    /// <summary>
    /// Like <see cref="ReadBusAddr"/>, but tells "no <c>device</c> link" (a definite <c>null</c>) from a link that does not
    /// resolve right now (<c>false</c>).
    /// </summary>
    private static bool TryReadBusAddr(string dir, out string? busAddr)
    {
        busAddr = null;
        string link = Path.Combine(dir, "device");
        try
        {
            if (new FileInfo(link).LinkTarget is null)
                return !File.Exists(link) && !Directory.Exists(link); // something that is no link: cannot tell
            // realpath, not ResolveLinkTarget: sysfs links are relative, and /sys/class/hwmon/hwmonN is a link itself -
            // .NET resolves a relative target against the path as written, which leads nowhere here.
            if (RealPath(link) is not { } target)
                return false;
            // A class device (nvme0, a Wi-Fi phy0) is numbered in probe order, which can swap between boots: its device
            // link names the bus device it sits on. Only a class device - its subsystem is a /sys/class entry, a bus
            // device's is under /sys/bus - so no other chip's key, and with it no fan id, changes.
            if (IsClassDevice(target))
            {
                if (RealPath(Path.Combine(target, "device")) is not { } parent)
                    return false; // does not resolve right now: cannot tell
                target = parent;
            }
            // An i2c client (a DIMM's spd5118/jc42) is named after its bus number, which follows the order the adapters
            // register in - another driver loading first shifts it. Only for a chip without fans: no fan id changes. What
            // cannot be read right now is "cannot tell", never the other form - a rescan would take it for another device.
            string name = Path.GetFileName(target);
            if (!TryStableI2cAddress(target, out string? i2c))
                return false;
            if (i2c is not null)
            {
                if (HasPwm(dir) is not { } hasPwm)
                    return false;
                if (!hasPwm)
                    name = i2c;
            }
            busAddr = name.Length == 0 ? null : name;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// The device behind a hwmon chip, read once at scan: the chip name and a fingerprint of the device its
    /// <c>device</c> link leads to. Never throws, and nothing else depends on it - chip key, ids and control checks are
    /// made without it. The scan also serves the CLI's <c>restore</c> and the unit's <c>ExecStopPost=</c>, which a throw
    /// here would block; every failure only costs the fingerprint (<c>null</c> = cannot tell).
    /// </summary>
    private static HardwareDevice ReadDevice(ChipDir d)
    {
        try
        {
            return new HardwareDevice(d.Chip, ReadFingerprint(Path.Combine(d.Dir, "device"), d.Chip));
        }
        catch
        {
            return new HardwareDevice(d.Chip, null);
        }
    }

    /// <summary>
    /// Fingerprint of the device at <paramref name="device"/>, from attributes the kernel holds in memory anyway - never
    /// <c>serial</c>, <c>vpd</c>, <c>config</c> or firmware attributes. The paths go through the <c>device</c> link for
    /// the kernel to follow: the link is relative to the real hwmon directory, which <c>/sys/class/hwmon</c> only links
    /// to, and <see cref="Directory.ResolveLinkTarget(string, bool)"/> applies its <c>..</c> to the linked path instead
    /// (<c>/sys/class/hwmon/hwmon11/device</c> → <c>/sys/0000:c5:00.0</c>, which does not exist).
    /// <list type="bullet">
    /// <item>A PCI device carries its ids itself (amdgpu, k10temp): <see cref="PciFingerprint"/>.</item>
    /// <item>An nvme controller names its drive: <c>nvme:&lt;model&gt;</c>, ahead of its PCI ids.</item>
    /// <item>A class device (nvme0, a wifi <c>phy0</c>) has its PCI device as the directory <c>device</c>; on a PCI
    /// device itself that name is the file with the device id.</item>
    /// <item>Platform, i2c and virtual devices (nct6775, thinkpad, acpitz, spd5118, power supplies): <c>null</c>.</item>
    /// </list>
    /// An attribute that exists but does not read cleanly gives <c>null</c> rather than a fallback: a fingerprint that
    /// differs from the usual one would read as another device.
    /// </summary>
    private static string? ReadFingerprint(string device, string chip)
    {
        if (File.Exists(Path.Combine(device, "vendor")))
            return PciFingerprint(device);
        if (chip == NvmeChip && File.Exists(Path.Combine(device, "model")))
            return ReadText(Path.Combine(device, "model")) is { } model ? "nvme:" + model : null;
        string parent = Path.Combine(device, "device");
        return Directory.Exists(parent) && File.Exists(Path.Combine(parent, "vendor")) ? PciFingerprint(parent) : null;
    }

    /// <summary>
    /// <c>pci:vendor:device:subsystem_vendor:subsystem_device</c> in lowercase hex without <c>0x</c>
    /// (<c>pci:1002:1114:17aa:5129</c>), just <c>pci:vendor:device</c> if neither subsystem id exists. <c>null</c> if an
    /// existing id is no hex number or unreadable, or only one subsystem id exists.
    /// </summary>
    private static string? PciFingerprint(string dir)
    {
        string? vendor = HexAttribute(dir, "vendor");
        string? device = HexAttribute(dir, "device");
        if (vendor is null || device is null)
            return null;
        if (!File.Exists(Path.Combine(dir, "subsystem_vendor")) && !File.Exists(Path.Combine(dir, "subsystem_device")))
            return $"pci:{vendor}:{device}";
        string? subVendor = HexAttribute(dir, "subsystem_vendor");
        string? subDevice = HexAttribute(dir, "subsystem_device");
        return subVendor is null || subDevice is null ? null : $"pci:{vendor}:{device}:{subVendor}:{subDevice}";
    }

    /// <summary>
    /// A sysfs id like <c>0x1002</c> as <c>1002</c>; <c>null</c> if unreadable or not <c>0x</c> and 1-8 hex digits (a
    /// SCSI disk's <c>vendor</c> is text, for instance).
    /// </summary>
    private static string? HexAttribute(string dir, string attribute)
    {
        string? text = ReadText(Path.Combine(dir, attribute));
        if (text is null || !text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return null;
        string hex = text[2..];
        return hex.Length is >= 1 and <= 8 && hex.All(char.IsAsciiHexDigit) ? hex.ToLowerInvariant() : null;
    }

    private static bool IsBarePwm(string file)
    {
        if (!file.StartsWith("pwm", StringComparison.Ordinal))
            return false;
        string rest = file[3..];
        return rest.Length > 0 && rest.All(char.IsDigit);
    }

    /// <summary>
    /// Whether the driver offers the attribute for writing at all. A driver that cannot take a write leaves out every
    /// write bit (0444: nct6683, corsair-psu, amdgpu RDNA3+ <c>pwm1</c>); <c>access(2)</c> still allows root that write
    /// (<c>CAP_DAC_OVERRIDE</c>), and the driver then refuses it every tick. An unreadable mode counts as writable and
    /// leaves the channel to the access check.
    /// </summary>
    private static bool HasWriteBit(string path)
    {
        try
        {
            const UnixFileMode write = UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
            return (File.GetUnixFileMode(path) & write) != 0;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>Prüft Schreibrecht ohne Seiteneffekt (kein Öffnen der sysfs-Datei) via <c>access(2)</c>.</summary>
    private static bool HasWriteAccess(string path) => access(path, W_OK) == 0;

    /// <summary>Whether this process can write <paramref name="path"/>: write bits (<see cref="HasWriteBit"/>) and access.</summary>
    private static bool IsWritable(string path) => HasWriteBit(path) && HasWriteAccess(path);

    private const int W_OK = 2;

    [DllImport("libc", SetLastError = true)]
    private static extern int access(string pathname, int mode);

    // --- Firmware auto modes (AutoModesFile) -----------------------------------

    /// <summary>
    /// Fills <see cref="_autoModes"/> after the first scan: what the file records wins over what this scan found - a
    /// channel may already sit on what an earlier LinFan process of this boot left (manual, or 2 after its restore).
    /// </summary>
    private void LoadAutoModes()
    {
        foreach (PwmChannel fan in _catalog.Fans.Values)
        {
            if (fan.FoundAuto is { } found)
                _autoModes[fan.Id] = found;
        }
        foreach ((FanId id, long mode) in ReadAutoModes())
            _autoModes[id] = mode;
    }

    /// <summary>
    /// Records this instance's modes in the file once, when it first takes a channel over (before the write): only a
    /// process that writes fans may - a read-only one (the CLI's <c>list</c> next to a daemon) found the daemon's
    /// manual, not the firmware's mode. Never throws: a failure costs the record, never the write.
    /// </summary>
    private void SaveAutoModes()
    {
        if (_autoModesPath is null || Volatile.Read(ref _autoModesSaved) == 1)
            return;
        lock (_autoModesGate)
        {
            // A failed save is tried again with a later write, at most once a minute: every write of every tick would
            // otherwise retry it.
            if (_autoModesSaved == 1 || (_autoModesLastTry is { } tried && Now() - tried < 60_000))
                return;
            if (WriteAutoModes(replace: new HashSet<FanId>()))
                Volatile.Write(ref _autoModesSaved, 1);
            else
                _autoModesLastTry = Now();
        }
    }

    /// <summary>
    /// Merges this instance's modes into the file: an entry already there is kept (a later process may have found
    /// LinFan's own 2 instead of the firmware's), except for <paramref name="replace"/> - channels a rescan saw go or
    /// come back, whose old entry says nothing about the device now. Atomic (temporary file, rename), owner-only.
    /// </summary>
    private bool WriteAutoModes(IReadOnlySet<FanId> replace)
    {
        if (_autoModesPath is null)
            return false;
        lock (_autoModesGate)
        {
            try
            {
                return WriteAutoModesLocked(replace);
            }
            catch
            {
                return false; // best effort: without the record a later process hands back to what it finds, or 2
            }
        }
    }

    private bool WriteAutoModesLocked(IReadOnlySet<FanId> replace)
    {
        var entries = ReadAutoModes().Where(e => !replace.Contains(e.Key)).ToDictionary(e => e.Key, e => e.Value);
        foreach ((FanId id, long mode) in _autoModes)
            entries.TryAdd(id, mode);

        string dir = Path.GetDirectoryName(_autoModesPath)!;
        if (!Directory.Exists(dir))
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        if (!IsTrusted(dir, directory: true))
            return false;

        var text = new System.Text.StringBuilder();
        foreach ((FanId id, long mode) in entries.OrderBy(e => e.Key.Value, StringComparer.Ordinal))
        {
            if (_catalog.Fans.TryGetValue(id, out PwmChannel? fan))
                text.Append(id.Value).Append('\t').Append(fan.BusAddr ?? "-").Append('\t')
                    .Append(mode.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
        string temp = $"{_autoModesPath}.{Environment.ProcessId}.tmp";
        using (var stream = new FileStream(temp, new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
        using (var writer = new StreamWriter(stream))
            writer.Write(text.ToString());
        File.Move(temp, _autoModesPath!, overwrite: true);
        return true;
    }

    /// <summary>
    /// The file's entries that still fit: a channel this scan knows, on the same bus address, with an auto mode of its
    /// driver. Nothing from a file another user could have written. Never throws.
    /// </summary>
    private Dictionary<FanId, long> ReadAutoModes()
    {
        var result = new Dictionary<FanId, long>();
        if (_autoModesPath is null)
            return result;
        try
        {
            if (!File.Exists(_autoModesPath) || !IsTrusted(_autoModesPath, directory: false)
                || new FileInfo(_autoModesPath).Length > 64 * 1024)
                return result;
            foreach (string line in File.ReadLines(_autoModesPath))
            {
                string[] parts = line.Split('\t');
                if (parts.Length != 3
                    || !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long mode)
                    || !_catalog.Fans.TryGetValue(new FanId(parts[0]), out PwmChannel? fan)
                    || !fan.Present
                    || (fan.BusAddr ?? "-") != parts[1]
                    || !IsFirmwareAuto(fan.Chip, mode))
                    continue;
                result[fan.Id] = mode;
            }
        }
        catch
        {
            result.Clear(); // unreadable as a whole: no entry is trusted
        }
        return result;
    }

    /// <summary>
    /// A file or directory of this process's user (root, for the daemon) that no one else may write: a regular file
    /// or a real directory - no symlink - without group or other write bits.
    /// </summary>
    private static bool IsTrusted(string path, bool directory)
    {
        var buffer = new byte[256];
        const int AtFdCwd = -100, AtSymlinkNoFollow = 0x100;
        const uint StatxType = 0x1, StatxMode = 0x2, StatxUid = 0x8;
        if (statx(AtFdCwd, path, AtSymlinkNoFollow, StatxType | StatxMode | StatxUid, buffer) != 0)
            return false;
        // struct statx: stx_uid at offset 20, stx_mode (u16) at 28 - the same on every architecture.
        uint uid = BitConverter.ToUInt32(buffer, 20);
        int mode = BitConverter.ToUInt16(buffer, 28);
        int type = mode & 0xF000;
        return uid == geteuid() && (mode & 0x12) == 0 && type == (directory ? 0x4000 : 0x8000);
    }

    /// <summary>
    /// An i2c client's address without bus numbers: <c>/sys/devices/pci0000:00/0000:00:14.0/i2c-5/5-0050</c> →
    /// <c>0000:00:14.0-i2c0-0050</c> - the controller the adapters sit on, each adapter by its place among its siblings
    /// (a driver registers its ports in order, whatever numbers they get), each client by its address. A mux that is an
    /// i2c client itself (pca954x) is walked the same way. Only below a PCI or ACPI controller: a platform device
    /// (an LPSS designware, an i2c-mux-gpio) carries a probe-order number of its own. Not the adapters' names: they hold
    /// spaces and need not be unique below a mux. <paramref name="address"/> is <c>null</c> for anything else - no i2c
    /// client, or not below such a controller; <c>false</c> when the adapters cannot be listed right now (cannot tell).
    /// </summary>
    internal static bool TryStableI2cAddress(string device, out string? address)
    {
        address = null;
        if (I2cClient().Match(Path.GetFileName(device)) is not { Success: true } client
            || Path.GetFileName(Path.GetDirectoryName(device)) != $"i2c-{client.Groups[1].Value}")
            return true;
        var parts = new List<string>();
        string? dir = device;
        while (dir is not null)
        {
            string segment = Path.GetFileName(dir);
            if (I2cClient().Match(segment) is { Success: true } c)
                parts.Add(c.Groups[2].Value);
            else if (I2cAdapter().IsMatch(segment) && Path.GetDirectoryName(dir) is { } parent)
            {
                if (AdapterIndex(parent, segment) is not { } index)
                    return false;
                parts.Add("i2c" + index);
            }
            else
                break;
            dir = Path.GetDirectoryName(dir);
        }
        if (dir is null || Path.GetFileName(dir) is not { } controller || !StableController().IsMatch(controller))
            return true;
        parts.Add(controller);
        parts.Reverse();
        address = string.Join('-', parts);
        return true;
    }

    private static int? AdapterIndex(string parent, string adapter)
    {
        try
        {
            int index = Directory.EnumerateDirectories(parent, "i2c-*")
                .Select(Path.GetFileName)
                .Where(n => I2cAdapter().IsMatch(n!))
                .OrderBy(n => int.Parse(n!.AsSpan(4), System.Globalization.CultureInfo.InvariantCulture))
                .ToList()
                .IndexOf(adapter);
            return index < 0 ? null : index;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A PCI address (<c>0000:00:14.0</c>) or an ACPI device (<c>AMDI0010:00</c>): fixed by the board, not by probe order.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^([0-9a-f]{4}:[0-9a-f]{2}:[0-9a-f]{2}\.[0-7]|[A-Z0-9]{4,8}:[0-9]{2})$")]
    private static partial System.Text.RegularExpressions.Regex StableController();

    [System.Text.RegularExpressions.GeneratedRegex(@"^([0-9]+)-([0-9a-f]{4})$")]
    private static partial System.Text.RegularExpressions.Regex I2cClient();

    [System.Text.RegularExpressions.GeneratedRegex(@"^i2c-[0-9]+$")]
    private static partial System.Text.RegularExpressions.Regex I2cAdapter();

    /// <summary>Whether the chip has fan channels; <c>null</c> when its directory cannot be listed right now.</summary>
    private static bool? HasPwm(string chipDir)
    {
        try { return Directory.EnumerateFiles(chipDir, "pwm*").Any(f => IsBarePwm(Path.GetFileName(f))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool IsClassDevice(string dir) =>
        new FileInfo(Path.Combine(dir, "device")).LinkTarget is not null
        && RealPath(Path.Combine(dir, "subsystem")) is { } subsystem
        && Path.GetFileName(Path.GetDirectoryName(subsystem)) == "class";

    /// <summary>The canonical path of <paramref name="path"/> (every link resolved), or <c>null</c> if it does not resolve.</summary>
    private static string? RealPath(string path)
    {
        IntPtr resolved = realpath(path, IntPtr.Zero);
        if (resolved == IntPtr.Zero)
            return null;
        try
        {
            return Marshal.PtrToStringUTF8(resolved);
        }
        finally
        {
            free(resolved);
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr realpath(string path, IntPtr resolvedPath);

    [DllImport("libc")]
    private static extern void free(IntPtr ptr);

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int dirfd, string pathname, int flags, uint mask, byte[] statxbuf);

    [DllImport("libc")]
    private static extern uint geteuid();

    private static string? PathIfExists(string path) => File.Exists(path) ? path : null;

    private static bool TryReadRaw(string path, out long value)
    {
        value = 0;
        try
        {
            string text = File.ReadAllText(path).Trim();
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }
        catch
        {
            return false; // EIO, EACCES, ENOENT … → Kanal momentan nicht lesbar
        }
    }

    private static string? ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path).Trim() is { Length: > 0 } s ? s : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteRaw(string path, long value) =>
        File.WriteAllText(path, value.ToString(CultureInfo.InvariantCulture));

    /// <summary>Writes and returns the failure instead of throwing - <c>null</c> on success.</summary>
    private static Exception? TryWriteRaw(string path, long value)
    {
        try
        {
            WriteRaw(path, value);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    // --- Records --------------------------------------------------------------

    /// <summary>Ein hwmon-Verzeichnis mit den für die stabile Id relevanten Stammdaten.</summary>
    internal readonly record struct ChipDir(string Dir, string HwmonName, string Chip, string? BusAddr);

    /// <summary>A hwmon directory as registered, with its key; not <c>Present</c> once detached (see <see cref="Rescan"/>).</summary>
    internal sealed record KnownChip(ChipDir Dir, string Key, bool Present);

    private readonly record struct SensorChannel(
        SensorId Id, string Name, SensorKind Kind, string Unit, string InputPath, HardwareDevice Device, string ChipKey,
        bool Present = true, string? FaultPath = null, bool SuperIo = false);

    private sealed record PwmChannel(
        FanId Id, string Name, string PwmPath, string? EnablePath, SensorId? Tachometer,
        bool CanControl, bool DriverLocked, HardwareDevice Device, string ChipKey, bool Present = true,
        bool ReadOnlyFile = false, string Chip = "", string? BusAddr = null, long? FoundAuto = null,
        bool NoFirmwareAuto = false, string? Group = null, string? OutputModePath = null);

    private sealed record Catalog(
        IReadOnlyList<KnownChip> Chips,
        IReadOnlyDictionary<SensorId, SensorChannel> Sensors,
        IReadOnlyDictionary<FanId, PwmChannel> Fans,
        SensorDescriptor[] SensorDescriptors,
        FanDescriptor[] FanDescriptors)
    {
        public static readonly Catalog Empty =
            Of([], new Dictionary<SensorId, SensorChannel>(), new Dictionary<FanId, PwmChannel>());

        public static Catalog Of(
            IReadOnlyList<KnownChip> chips, Dictionary<SensorId, SensorChannel> sensors, Dictionary<FanId, PwmChannel> fans) =>
            new(chips, sensors, fans,
                sensors.Values
                    .Select(c => new SensorDescriptor(c.Id, c.Name, c.Kind, c.Unit, c.InputPath, c.Device))
                    .OrderBy(d => d.Kind)
                    .ThenBy(d => d.Name, StringComparer.Ordinal)
                    .ToArray(),
                fans.Values
                    .Select(f => new FanDescriptor(f.Id, f.Name, f.CanControl, f.Tachometer, f.PwmPath,
                        ReadOnlyReasonOf(f), f.Device))
                    .OrderBy(d => d.Name, StringComparer.Ordinal)
                    .ToArray());
    }
}
