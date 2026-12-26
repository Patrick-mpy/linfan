// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Runtime.Versioning;
using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Hardware.Windows.Lhm;

namespace LinFan.Hardware.Windows;

/// <summary>
/// Windows-Backend auf Basis von <c>LibreHardwareMonitorLib</c> (Super-I/O-Chips am Mainboard, CPU/GPU).
/// Liest Temperaturen/Drehzahlen und steuert PWM über LHMs <c>Control.SetSoftware(percent)</c>; das
/// Firmware-Auto-Ziel ist <c>Control.SetDefault()</c>.
/// <para>
/// PWM unit: the contract is a byte (0..255), LHM takes a percent (0..100). On a Super-I/O channel
/// <see cref="ToPercent"/> never sends the chip less than the requested byte, nor less than earlier versions sent for it
/// (at most one step above), and <see cref="ToByte"/> reads back the byte the chip got; other devices convert in their own
/// way and keep a small round-trip tolerance.
/// </para>
/// <para>
/// Thread-Sicherheit: LHM ist <b>nicht</b> thread-sicher, und <c>ReadValue</c> läuft im Daemon NICHT durch
/// das Fan-Lock (siehe <c>ISensorBackend</c>-Doc). Deshalb serialisiert ein eigenes <see cref="_gate"/>
/// JEDEN LHM-Zugriff (Sensor-Reads, Fan-Writes, der Update-Sweep) gemeinsam (INV-9).
/// </para>
/// <para>Braucht Admin-Rechte (Kernel-Treiber). Lesen wie Schreiben gehen über dieselbe Instanz.</para>
/// <para>
/// Held channels (<see cref="SetHeldChannels"/>, a water pump): <see cref="RestoreDefaults"/> and the restore in
/// <see cref="Dispose"/> neither call <c>SetDefault()</c> on them nor write the 100 % fallback; the channel keeps the
/// software value last written (a held channel this instance never wrote is not touched at all). Exception: once the
/// defaults are untrusted (a crashed predecessor's marker), a held channel this instance did write is put on 100 % -
/// the safe state of a pump. Because <c>Computer.Close()</c> would undo that value (see <see cref="Dispose"/>), the LHM
/// computer is not closed while a held channel has been written.
/// </para>
/// <para>
/// Chips whose hand-back LHM 0.9.6 gets wrong (<see cref="HasUnreliableAuto"/>, NCT6683D/6686D/6687D, W836XX): a channel
/// this process has written is never given SetDefault() - every hand-back writes 100 %, and the LHM computer stays open
/// (<see cref="_autoLost"/>). A channel it never wrote keeps LHM's SetDefault(), a no-op there, so firmware auto stays.
/// Controls outside the Super-I/O and the GPUs (USB fan controllers, <see cref="HasFirmwareAuto"/>) have no firmware
/// auto in LHM 0.9.6 - its SetDefault() sends a fixed value or nothing: they never get SetDefault(), a written one goes to
/// 100 % on every hand-back, one never written is left as it is.
/// </para>
/// <para>
/// Id-Stabilität: Sensor-/Lüfter-Ids sind LHMs <c>Identifier</c> (z. B. <c>/lpc/nct6797d/0/control/1</c>
/// = Bus / Chip / Instanz-Index / Kanal). Die sind über Reboots stabil und durch den Instanz-Index auch
/// bei doppeltem Chip kollisionsfrei - anders als die Linux-<c>hwmonN</c>-Nummerierung.
/// </para>
/// </summary>
public sealed class WindowsLhmBackend : ISensorBackend, IFanController, IBackendDiagnostics, IHeldChannels,
    IHardwareRescan, ISystemPowerNotice, IResumeDetection
{
    /// <summary>
    /// LHM 0.9.6 reaches the mainboard's sensor chip and the CPU only through the PawnIO driver (WinRing0 is gone);
    /// without it only what needs no driver is left - graphics cards, USB controllers.
    /// </summary>
    private const string PawnIoMissingWarning =
        "The PawnIO driver is not installed. LinFan needs it to reach the mainboard's sensor chip and the CPU - without it "
        + "only graphics cards and USB fan controllers show up. Install PawnIO (https://pawnio.eu), then restart the "
        + "LinFan service.";


    /// <summary>
    /// PawnIO is there, yet only graphics-card channels were found. Hedged: an unsupported Super-I/O chip gives the same
    /// signature as another program holding the chip, so it is a suspicion, not a diagnosis.
    /// </summary>
    private const string GpuOnlyWarning =
        "Only graphics-card sensors were found, no mainboard or CPU chip. Either LinFan does not run as administrator, "
        + "LibreHardwareMonitor does not support the board's sensor chip, or another monitoring or fan program (for "
        + "example Armoury Crate) holds it - close such programs and restart the LinFan service. To cross-check, run "
        + "LibreHardwareMonitor as administrator.";

    /// <summary>
    /// Warning for untrusted defaults (see <see cref="_untrustedDefaults"/>). Fast Startup hibernates the kernel instead of shutting down and may not count
    /// as a new boot, hence the explicit "restart". Deleting the markers is only safe with no LinFan process
    /// running: a running one would lose its own protection.
    /// </summary>
    private const string UntrustedDefaultsWarning =
        "Another LinFan process controlled fans in this Windows session and did not hand them back cleanly (a crash, a "
        + "forced stop or a second process at the same time). Until the PC restarts (a restart, not a shutdown with Fast "
        + "Startup), every hand-back (start, over-temperature, exit) sets the fans to 100 % instead of the firmware's "
        + "automatic control, because the saved original values cannot be trusted.";

    /// <summary>Serialisiert JEDEN <see cref="_lhm"/>-Zugriff (Reads, Writes, Update) - LHM ist nicht thread-sicher.</summary>
    private readonly object _gate = new();

    private readonly ILhmComputer _lhm;

    // Channels and the sorted descriptor lists as one immutable whole: looked up without the gate (Fan(id), ReadValue's
    // lookup), replaced as a whole by Rescan. The hot path (Discover* every tick) reuses the lists.
    private volatile Catalog _catalog = Catalog.Empty;

    /// <summary>Mindestabstand zwischen zwei LHM-Sweeps - ein warmer Sweep kostet (Spike: ~5 ms), kein Sweep pro Read.</summary>
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(500);
    private readonly Stopwatch _sinceUpdate = Stopwatch.StartNew();

    private bool _disposed;

    /// <summary>Crash marker of this process (<c>null</c> = feature off) - see <see cref="LhmRestoreMarker"/>.</summary>
    private readonly LhmRestoreMarker? _marker;

    /// <summary>
    /// Another LinFan process of this boot has (or had) its hands on the fans, so LHM's saved "default" may be its
    /// manual value: every restore skips <c>SetDefault()</c> and forces 100 %, and the LHM computer is never closed
    /// (its <c>Close()</c> writes that saved state back). Decided when this process first touches the hardware,
    /// re-checked after each software write; once set it stays for the lifetime of the process. Guarded by
    /// <see cref="_gate"/>.
    /// </summary>
    private volatile bool _untrustedDefaults; // also read without the gate (skip a needless scan)

    /// <summary>This process has touched the hardware (write or restore), with or without the marker feature.</summary>
    private bool _armed;

    /// <summary>Windows is powering off or restarting (<see cref="SystemShuttingDown"/>); set once, never cleared.</summary>
    private volatile bool _systemShuttingDown;

    /// <summary>1 once Windows reported a wake-up (<see cref="SystemResumed"/>) nobody asked about yet.</summary>
    private int _resumed;

    /// <summary>
    /// Channels whose next software write has to reach the chip whatever LHM believes is there: LHM forwards a write only
    /// when its mode or value changes (0.9.6), but the chip lost both in a sleep. Filled by
    /// <see cref="ResumedSinceLastCheck"/>, emptied per channel once a software write went through. Guarded by
    /// <see cref="_gate"/>.
    /// </summary>
    private readonly HashSet<FanId> _writeAgain = new();

    /// <summary>
    /// LHM's <c>Computer.Close()</c> would write fans here: a control outside the Super-I/O and the GPUs exists in LHM's
    /// own list (also one LinFan shows read-only). In LHM 0.9.6 the ARCTIC Fan Controller's Close() sends 30 % to all of
    /// its channels, written or not, and the other USB controllers were not all read. The computer is then never closed;
    /// in 0.9.6 Close() only closes LHM's device handles and mutexes, which the end of the process closes as well.
    /// Guarded by <see cref="_gate"/>.
    /// </summary>
    private bool _closeWritesFans;

    // LHM saves a channel's register state at its first SetSoftware and again at the first one after each
    // SetDefault. Only such a write needs the marker re-scan (a foreign writer may have gone before the save), so
    // steady curve writes never touch the file system under _gate. Both sets are guarded by _gate.
    /// <summary>Channels whose next software write makes LHM save the register state (none yet / after SetDefault).</summary>
    private readonly HashSet<FanId> _resaveOnNextWrite = new();

    /// <summary>
    /// Channels whose SetDefault() was ineffective or threw during a restore, so they got the 100 % fallback - the
    /// write at which LHM saved their "default", which therefore is no verified firmware state. Restores and
    /// SetMode(Auto) keep them on 100 % until the next software write on the channel (which also re-checks the
    /// markers) makes SetDefault() trusted again.
    /// </summary>
    private readonly HashSet<FanId> _fullSpeedUntilNextWrite = new();

    /// <summary>
    /// Channels without a working hand-back (<see cref="ControlChannel.HandBack"/> other than firmware auto) that this
    /// process has written: on an affected chip LHM's SetDefault() - like the SetControl(i, null) of <c>Computer.Close()</c>
    /// - would leave them manual at a saved PWM command or not touch them at all; on a USB controller it would send a
    /// fixed value. Every hand-back puts them on 100 % instead, and the LHM computer is never closed once one exists (so
    /// any future Close/reopen path must check this set too). Filled by <see cref="SetSoftwareLocked"/> before every
    /// software write, kept for the process lifetime, independent of the marker feature. Guarded by <see cref="_gate"/>.
    /// </summary>
    private readonly HashSet<FanId> _autoLost = new();

    /// <summary>Channel ids that are never handed back to firmware auto (see <see cref="SetHeldChannels"/>); replaced as a whole.</summary>
    private volatile IReadOnlySet<string> _held = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Channels this instance has written (<c>SetPwm</c>, <c>SetMode</c> to manual, the 100 % of a refused auto). Guarded by <see cref="_gate"/>.</summary>
    private readonly HashSet<FanId> _written = new();

    /// <summary>Runtime warning to raise once the caller has left <see cref="_gate"/>.</summary>
    private string? _pendingRuntimeWarning;

    /// <inheritdoc/>
    public string? StartupWarning { get; private set; }

    /// <inheritdoc/>
    public SensorDriverHint? MissingDriver { get; private set; }

    /// <inheritdoc/>
    public event Action<string>? RuntimeWarning;

    /// <summary>Realer Ctor: nur auf Windows zulässig (Kernel-Treiber); erzeugt den LHM-Adapter.</summary>
    /// <param name="restoreMarkerDirectory">
    /// Folder for the per-process crash markers; <c>null</c> disables the feature, e.g. for a dry-run instance,
    /// which must neither judge nor touch the markers of a live daemon.
    /// </param>
    public WindowsLhmBackend(string? restoreMarkerDirectory = null)
        : this(
            CreateRealComputerGuarded(),
            restoreMarkerDirectory is null ? null : LhmRestoreMarker.ForCurrentProcess(restoreMarkerDirectory))
    {
    }

    /// <summary>
    /// Test-/Inject-Ctor: nimmt eine beliebige <see cref="ILhmComputer"/>-Naht. Bewusst plattformneutral -
    /// berührt weder <c>new Computer()</c> noch einen Windows-Guard, damit die Conformance-Tests auf Linux laufen.
    /// </summary>
    internal WindowsLhmBackend(ILhmComputer lhm, LhmRestoreMarker? marker = null)
    {
        _lhm = lhm;
        _marker = marker;
        lock (_gate)
        {
            _lhm.Open();
            _lhm.Update();      // ein initialer Sweep, damit Discovery echte Sensor-Typen/Controls sieht
            ILhmSensor[] all = EnumerateLocked();
            _catalog = Merge(Catalog.Empty, all);
            DetectMissingChips(all);
            DetectUnreliableAuto();
            foreach (var fan in _catalog.Fans.Values)
            {
                if (fan.CanControl)
                    _resaveOnNextWrite.Add(fan.Id);
            }
        }

        // Read-only look, so the daemon's start log and the CLI already name a crashed predecessor. Trust itself is
        // decided only when this process touches the hardware (ArmLocked) - a read-only process stays out of it.
        if (marker?.AnyCrashedOfThisBoot() == true)
            AppendUntrustedWarning();
    }

    private string UntrustedWarningText() =>
        UntrustedDefaultsWarning
        + " If this warning still appears after a restart: stop the LinFan service and every other LinFan process, "
        + $"then delete the files lhm-restore.*.marker in {Path.GetDirectoryName(_marker!.OwnPath)}.";

    private void AppendUntrustedWarning()
    {
        if (StartupWarning?.Contains(UntrustedDefaultsWarning, StringComparison.Ordinal) == true)
            return;
        AppendStartupWarning(UntrustedWarningText());
    }

    private void AppendStartupWarning(string warning) =>
        StartupWarning = StartupWarning is null ? warning : StartupWarning + " " + warning;

    /// <summary>Raises a runtime warning queued under <see cref="_gate"/> - outside it, so a slow log sink never
    /// holds up the fan control. Never throws.</summary>
    private void RaisePendingRuntimeWarning()
    {
        if (Interlocked.Exchange(ref _pendingRuntimeWarning, null) is not { } warning)
            return;
        try { RuntimeWarning?.Invoke(warning); }
        catch { /* a failing log sink must not break a write or a restore */ }
    }

    /// <summary>
    /// A software write (caller holds <see cref="_gate"/>, marker armed). Re-scans for foreign markers right after
    /// the writes at which LHM saves the register state - also if the write threw, LHM may have saved before.
    /// </summary>
    private void WriteSoftwareLocked(ControlChannel fan, ILhmControl control, float percent)
    {
        bool lhmSaves = _resaveOnNextWrite.Remove(fan.Id) | _fullSpeedUntilNextWrite.Remove(fan.Id);
        try { SetSoftwareLocked(fan, control, percent); }
        finally
        {
            if (lhmSaves)
                CheckForeignMarkersLocked();
        }
    }

    /// <summary>
    /// The only place that calls LHM's <c>SetSoftware</c> (caller holds <see cref="_gate"/>): records a channel without a
    /// working hand-back in <see cref="_autoLost"/> first - also if the write throws, LHM may have saved before. After a
    /// sleep a neighbouring value goes first, so LHM forwards <paramref name="percent"/> even if it is what LHM remembers.
    /// </summary>
    private void SetSoftwareLocked(ControlChannel fan, ILhmControl control, float percent)
    {
        if (fan.HandBack != HandBack.FirmwareAuto)
            _autoLost.Add(fan.Id);
        if (_writeAgain.Contains(fan.Id))
            control.SetSoftware(percent >= 100f ? 99f : 100f);
        control.SetSoftware(percent);
        _writeAgain.Remove(fan.Id); // only now: a write that threw is due again
    }

    /// <summary>
    /// Before SetDefault() on a channel in LHM's software mode (caller holds <see cref="_gate"/>): 100 % first. LHM sets
    /// its mode flag before the chip's handler runs, so the Mode check after SetDefault() only sees a throw; a hand-back
    /// that silently does nothing (busy ISA bus, a chip whose restore never runs) then leaves full speed instead of the
    /// last curve value. Not on a channel outside software mode: nothing of this process to undo there, and a first
    /// SetSoftware would make LHM save the register state (on an affected chip the faulty restore would then follow).
    /// Where LHM's restore writes back saved registers, those win. A failed write is ignored - SetDefault() still follows.
    /// </summary>
    private void FullSpeedBeforeHandBackLocked(ControlChannel fan, ILhmControl control)
    {
        // A channel without a working hand-back reaches SetDefault() only if this process never wrote it (else _autoLost).
        if (fan.HandBack != HandBack.FirmwareAuto)
            return;
        // At OS shutdown the 100 % only makes the board's fan logic ramp down from full speed while the PC powers off
        // (measured: the chipset fan at ~4900 RPM). A hand-back that silently did nothing lasts until the power goes; the
        // throw and flag checks after SetDefault() still fall back to 100 %.
        if (_systemShuttingDown)
            return;
        bool inSoftwareMode;
        try { inSoftwareMode = control.Mode == LhmControlMode.Software; }
        catch { inSoftwareMode = _written.Contains(fan.Id); } // unreadable: only what this process wrote
        if (!inSoftwareMode)
            return;
        try { SetSoftwareLocked(fan, control, 100); }
        catch { /* SetDefault() still runs */ }
    }

    /// <summary>
    /// Before this process touches the hardware (caller holds <see cref="_gate"/>): create its own marker, THEN
    /// look for other markers of this boot (create-then-scan, see <see cref="LhmRestoreMarker"/>). A software
    /// write (<paramref name="forWrite"/>) is refused with <see cref="IOException"/> if the marker cannot be
    /// written; a restore proceeds regardless (the safe direction), with trust judged from the scan alone.
    /// </summary>
    private void ArmLocked(bool forWrite)
    {
        if (_disposed)
        {
            // Dispose has handed every channel back (and a clean one removed the marker): a later write would run
            // with nothing left to undo it.
            if (forWrite)
                throw new ObjectDisposedException(nameof(WindowsLhmBackend));
            return;
        }
        if (_marker is null)
        {
            _armed = true;
            return;
        }

        if (!_marker.Owned)
        {
            try
            {
                _marker.EnsureOwn();
            }
            catch when (!forWrite)
            {
                // A restore proceeds without a marker, but this process's saves are then unprotected: trust none.
                BecomeUntrustedLocked();
            }
        }

        if (!_armed)
            CheckForeignMarkersLocked();
        _armed = true;
    }

    /// <summary>
    /// At arming and after each write at which LHM saved the register state: a marker of another process that
    /// shows up now may mean that process wrote before the save - it was created before its first write - so the
    /// saved "default" is no longer trusted. The switch is queued as a runtime warning (see
    /// <see cref="RaisePendingRuntimeWarning"/>).
    /// </summary>
    private void CheckForeignMarkersLocked()
    {
        if (_marker is null || _untrustedDefaults)
            return;
        if (_marker.AnyOfThisBoot(deleteOtherBoots: true))
            BecomeUntrustedLocked();
    }

    /// <summary>Switches to untrusted defaults for good and queues the runtime warning (caller holds <see cref="_gate"/>).</summary>
    private void BecomeUntrustedLocked()
    {
        if (_marker is null || _untrustedDefaults)
            return;
        _untrustedDefaults = true;
        AppendUntrustedWarning();
        _pendingRuntimeWarning = UntrustedWarningText();
    }

    /// <summary>
    /// Read-only marker check AFTER a restore pass, OUTSIDE <see cref="_gate"/>: the fail-safe has already written
    /// and never waits on file I/O. Needed on every restore: another writer (e.g. a hard-killed elevated CLI) may
    /// have set a fan this process never writes - LHM's SetDefault() on it is a no-op whose flag still reads auto.
    /// If such a marker exists, <see cref="RestoreAgainUntrustedLocked"/> follows with 100 %.
    /// </summary>
    private bool ForeignMarkerAfterRestore() =>
        _marker is not null && !_untrustedDefaults && _marker.AnyOfThisBoot(deleteOtherBoots: false);

    /// <summary>Second restore pass after <see cref="ForeignMarkerAfterRestore"/> found a marker: 100 % for every
    /// controllable channel. Caller holds <see cref="_gate"/>.</summary>
    private void RestoreAgainUntrustedLocked(IReadOnlySet<string> held)
    {
        BecomeUntrustedLocked();
        RestoreDefaultsLocked(held);
    }

    [SupportedOSPlatform("windows")]
    private static ILhmComputer CreateRealComputer() => new LhmComputerAdapter();

    private static ILhmComputer CreateRealComputerGuarded()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("WindowsLhmBackend runs only on Windows.");
        return CreateRealComputer();
    }

    // --- ISensorBackend -------------------------------------------------------

    public IReadOnlyList<SensorDescriptor> DiscoverSensors() => _catalog.SensorDescriptors;

    public double ReadValue(SensorId id)
    {
        if (!_catalog.Sensors.TryGetValue(id, out var ch))
            throw new KeyNotFoundException($"Unknown sensor: {id}");

        // Vertrag: für eine bekannte id nie werfen - ein gerade nicht lesbarer Kanal liefert NaN („kein Wert").
        lock (_gate)
        {
            try
            {
                RefreshLocked();
                double value = ToValue(ch.Sensor.Value);
                return ch.PawnIoTemperature && value <= 0 ? double.NaN : value;
            }
            catch
            {
                return double.NaN;
            }
        }
    }

    /// <summary>LHM-<c>Value</c> (<c>float?</c>) → Vertragswert: <c>null</c> ⇒ „kein Wert" = <see cref="double.NaN"/>.</summary>
    private static double ToValue(float? value) => value ?? double.NaN;

    // --- IFanController -------------------------------------------------------

    public IReadOnlyList<FanDescriptor> DiscoverFans() => _catalog.FanDescriptors;

    public bool CanControl(FanId id) => Fan(id).CanControl;

    public FanMode GetMode(FanId id)
    {
        var fan = Fan(id);
        if (fan.Sensor.Control is not { } control)
            return FanMode.Auto; // read-only Kanal: kein Steuermodus

        lock (_gate)
        {
            try
            {
                return control.Mode == LhmControlMode.Software ? FanMode.Manual : FanMode.Auto;
            }
            catch (Exception ex)
            {
                throw new IOException($"Control mode of {id} not readable.", ex); // contract: unreadable throws, never a guess
            }
        }
    }

    public void SetMode(FanId id, FanMode mode)
    {
        var fan = Fan(id);
        if (fan.Sensor.Control is not { } control)
            throw new NotSupportedException($"Fan {id} is not controllable.");

        try
        {
            lock (_gate)
            {
                if (mode == FanMode.Auto)
                {
                    ArmLocked(forWrite: false);
                    bool autoLost = _autoLost.Contains(id);
                    if (_untrustedDefaults || _fullSpeedUntilNextWrite.Contains(id) || autoLost)
                    {
                        // SetDefault() would return to a crashed predecessor's manual value, or (autoLost) leave the
                        // fan manual at a saved value or a controller's fixed one. The channel behaves like one without
                        // an auto mode instead: full speed (written only if it is not there already - the loop asks
                        // every tick) and KeptAtFullSpeedException, which callers handle as "no auto mode".
                        if (!AtFullSpeed(control) || _writeAgain.Contains(id))
                        {
                            _written.Add(id);
                            SetSoftwareLocked(fan, control, 100);
                        }
                        throw new KeptAtFullSpeedException((autoLost, fan.HandBack) switch
                        {
                            (_, HandBack.NoAutoMode) => $"{id} has no automatic mode - fan set to 100 %.",
                            (true, _) => $"Firmware auto of {id} cannot be restored on this chip until the PC restarts - fan set to 100 %.",
                            _ => $"Firmware auto of {id} is not trusted until a restart - fan set to 100 %.",
                        });
                    }
                    // Never written by this process: nothing to hand back, and SetDefault() would send the
                    // controller's fixed value. Callers that drove the fan write full speed themselves.
                    if (fan.HandBack == HandBack.NoAutoMode)
                        throw new NotSupportedException($"{id} has no automatic mode - left as it is.");
                    _resaveOnNextWrite.Add(id);
                    FullSpeedBeforeHandBackLocked(fan, control);
                    control.SetDefault();
                }
                else
                {
                    ArmLocked(forWrite: true);
                    _written.Add(id);
                    // LHM has no value-free "manual": software mode exists only with a value. A channel already in
                    // LHM's software mode keeps its value; on any other LHM's value is its initial 0, not what the fan
                    // runs at, so it gets full speed until the caller's next write.
                    WriteSoftwareLocked(fan, control, SoftwareModeValue(control) ?? 100f);
                }
            }
        }
        finally
        {
            RaisePendingRuntimeWarning();
        }
    }

    /// <summary>LHM's software value is already 100 %; an unreadable control counts as not there, so it is written.</summary>
    private static bool AtFullSpeed(ILhmControl control) => SoftwareModeValue(control) >= 100f;

    /// <summary>LHM's software value of a channel in LHM's software mode; <c>null</c> if it is not or is unreadable.</summary>
    private static float? SoftwareModeValue(ILhmControl control)
    {
        try
        {
            return control.Mode == LhmControlMode.Software ? control.SoftwareValue : null;
        }
        catch
        {
            return null;
        }
    }

    public byte GetPwm(FanId id)
    {
        var fan = Fan(id);
        if (fan.Sensor.Control is not { } control)
            return 0; // read-only channel: no setpoint to read

        // Contract: never throws for a known id - an unreadable value falls back to 0.
        lock (_gate)
        {
            try
            {
                if (control.Mode == LhmControlMode.Software)
                    return ToByte(control.SoftwareValue, fan.Sensor.HardwareType);
                // Off LHM's software mode its software value is the last one this process wrote (or LHM's initial 0),
                // not what the fan runs at - after a fail-safe's 255 it would keep reading 255. The control sensor reads
                // the chip's current duty in percent, like pwmN under firmware auto on Linux.
                RefreshLocked();
                return fan.Sensor.Value is { } duty ? RoundedByte(duty) : (byte)0;
            }
            catch
            {
                return 0;
            }
        }
    }

    public void SetPwm(FanId id, byte value)
    {
        var fan = Fan(id);
        if (fan.Sensor.Control is not { } control)
            throw new NotSupportedException($"Fan {id} is not controllable.");

        // SetSoftware switches to LHM's software mode (= manual) by itself - no SetMode first.
        try
        {
            lock (_gate)
            {
                ArmLocked(forWrite: true);
                _written.Add(id);
                WriteSoftwareLocked(fan, control, ToPercent(value, fan.Sensor.HardwareType));
            }
        }
        finally
        {
            RaisePendingRuntimeWarning();
        }
    }

    public void RestoreDefaults()
    {
        // Der sichere Zustand ist Firmware-Auto über SetDefault() (LHM regelt nicht weiter, die Hardware
        // übernimmt). Best-effort über alle steuerbaren Kanäle; ein scheiternder Kanal stoppt die übrigen
        // nicht, der Aufruf wirft nie und ist nach Dispose wiederholbar. Bleibt SetDefault wirkungslos oder
        // wirft es, greift ein Volllast-Fallback (analog zum Linux-255-Fallback) - siehe RestoreFanToSafeLocked.
        // Restore first with the current trust - while trusted, SetDefault() only writes back clean saves, and on a
        // never-saved channel it is a no-op that worsens nothing - then check for foreign markers without the lock.
        IReadOnlySet<string> held = _held; // one snapshot for both passes
        lock (_gate)
        {
            ArmLocked(forWrite: false);
            RestoreDefaultsLocked(held);
        }
        if (ForeignMarkerAfterRestore())
        {
            lock (_gate)
                RestoreAgainUntrustedLocked(held);
        }
        RaisePendingRuntimeWarning(); // a restore never throws
    }

    public void Dispose()
    {
        try
        {
            IReadOnlySet<string> held = _held; // one snapshot for the whole shutdown
            bool allClean;
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true; // from here on writes are refused (ArmLocked)

                // Never touched the hardware (a read-only process, with or without a marker): nothing to hand back, and
                // LHM's Close() has nothing saved to write - except where Close() writes fans itself (_closeWritesFans).
                if (!_armed)
                {
                    CloseLhm();
                    return;
                }
                allClean = RestoreDefaultsLocked(held);
            }

            // Same order as RestoreDefaults: hand back first, check for foreign markers without the lock, and only
            // then decide about the marker and Close().
            bool foreign = ForeignMarkerAfterRestore();
            lock (_gate)
            {
                if (foreign)
                    RestoreAgainUntrustedLocked(held);

                // Anything but a clean hand-back keeps the marker (the next start in this boot
                // stays on 100 %) AND the LHM computer open: Computer.Close() runs SetControl(i, null) on every
                // Super-I/O channel, which writes back the state LHM saved before this process's first write - after
                // a crashed predecessor its low manual value - and would undo the 100 % just set. In LHM 0.9.6 (PawnIO,
                // no WinRing0 service) skipping Close() leaves nothing behind that the end of the process does not close.
                if (_untrustedDefaults || !allClean)
                    return;

                _marker?.DeleteOwn();

                // A held channel (pump) this instance wrote stays on its software value, and so must not meet Close():
                // SuperIOHardware.Close() calls ISuperIO.SetControl(i, null) per control, which on an IT87XX runs
                // RestoreDefaultFanPwmControl and writes back the registers saved at the first software write - the
                // pre-LinFan state, possibly firmware auto. (Read in the LibreHardwareMonitorLib 0.9.6 source; Nct677X,
                // F718XX and W836XX restore the same way or not at all.) LHM has no finalizer, so ending the process leaves the
                // register as it is; what the board's firmware does with it afterwards is unverified (live test). The marker is removed all the same: a successor saves the pump's manual
                // value as its "default", which is the pump's safe state anyway.
                // A written channel without a working hand-back (_autoLost) is on 100 % now; Close() would run LHM 0.9.6's
                // faulty restore over it, or a controller's own Close() would send its fixed value. The marker goes for
                // the same reason as the pump's: a successor's saved "default" there is the 100 %.
                if (!HeldChannelWrittenLocked(held) && _autoLost.Count == 0)
                    CloseLhm();
            }
        }
        finally
        {
            RaisePendingRuntimeWarning();
        }
    }

    private bool HeldChannelWrittenLocked(IReadOnlySet<string> held)
    {
        return held.Count > 0 && _written.Any(id => held.Contains(id.Value));
    }

    /// <inheritdoc/>
    public void SystemShuttingDown() => _systemShuttingDown = true;

    /// <inheritdoc/>
    public void SystemResumed() => Interlocked.Exchange(ref _resumed, 1);

    /// <inheritdoc/>
    public bool ResumedSinceLastCheck()
    {
        if (Interlocked.Exchange(ref _resumed, 0) == 0)
            return false;
        lock (_gate)
        {
            // Every channel: the mark alone writes nothing, so one this process never wrote stays as it is.
            _writeAgain.UnionWith(_catalog.Fans.Values.Where(f => f.CanControl).Select(f => f.Id));
        }
        return true;
    }

    /// <inheritdoc/>
    /// <remarks>Like a start: a USB controller's channel this process never wrote is left to its controller.</remarks>
    public bool ResumedStateUnknown => false;

    /// <inheritdoc/>
    public void SetHeldChannels(IReadOnlySet<string> fanIds)
    {
        ArgumentNullException.ThrowIfNull(fanIds);
        _held = new HashSet<string>(fanIds, StringComparer.Ordinal); // atomic swap, no gate needed; private copy
    }

    private void CloseLhm()
    {
        if (_closeWritesFans)
            return;
        try
        {
            _lhm.Dispose();
        }
        catch
        {
            // best-effort: ein scheiterndes Dispose darf den Shutdown-Pfad nicht reißen.
        }
    }

    // --- PWM mapping (testable) ----------------------------------------------

    /// <summary>
    /// LHM 0.9.6 turns a Super-I/O control's percent into the chip's byte as <c>(byte)(percent * 2.55f)</c>
    /// (<c>SuperIOHardware.GetSoftwareValueAsByte</c>): it truncates, so the whole percent earlier versions sent landed up
    /// to two steps below the requested byte (77 → 30 % → 76, the pump floor below 30 %) or one above it (32 → 13 % → 33).
    /// </summary>
    private const float LhmPercentToByte = 2.55f;

    /// <summary>
    /// Byte → LHM percent. Elsewhere than Super-I/O (GPU, USB controllers) each device converts in its own way, so the whole
    /// percent. On a Super-I/O channel the chip gets the larger of the requested byte and the one the whole percent gave:
    /// calibrations made before this measured with the whole percent, and a start point found at 32 really ran at 33 - sent
    /// as exactly 32, a chipset fan at the edge of its range ran erratically (measured: 3300 RPM and readings above 40000
    /// instead of 550). Where the whole percent fell below the request, the percent that truncates back to
    /// exactly the byte (the middle of its step).
    /// </summary>
    internal static float ToPercent(byte value, LhmHardwareType hardware)
    {
        if (value == 0)
            return 0f;
        float whole = (float)Math.Round(value * 100.0 / 255.0);
        if (hardware != LhmHardwareType.SuperIO || (byte)(whole * LhmPercentToByte) >= value)
            return whole;
        return Math.Min(100f, (value + 0.5f) / LhmPercentToByte);
    }

    /// <summary>LHM percent → byte: on a Super-I/O channel the byte the chip gets, computed as LHM does; elsewhere rounded.</summary>
    internal static byte ToByte(float percent, LhmHardwareType hardware) =>
        hardware == LhmHardwareType.SuperIO
            ? (byte)Math.Clamp(percent * LhmPercentToByte, 0f, 255f)
            : RoundedByte(percent);

    /// <summary>
    /// Percent → nearest byte: other devices' own conversions, and the control sensor's reading, which is LHM's percent
    /// of the chip's byte rather than the input of the truncation above.
    /// </summary>
    private static byte RoundedByte(double percent) => (byte)Math.Clamp((int)Math.Round(percent * 255.0 / 100.0), 0, 255);

    // --- Discovery & I/O ------------------------------------------------------

    private ControlChannel Fan(FanId id) =>
        _catalog.Fans.TryGetValue(id, out var f) ? f : throw new KeyNotFoundException($"Unknown fan: {id}");

    private void RefreshLocked()
    {
        if (_sinceUpdate.Elapsed < UpdateInterval)
            return;
        _lhm.Update();
        _sinceUpdate.Restart();
    }

    /// <summary>Restores every channel; <c>true</c> if every one had a clean hand-back (see <see cref="RestoreFanToSafeLocked"/>).</summary>
    private bool RestoreDefaultsLocked(IReadOnlySet<string> held)
    {
        bool allClean = true;
        foreach (var fan in _catalog.Fans.Values)
            allClean &= RestoreFanToSafeLocked(fan, held);
        return allClean;
    }

    /// <summary>
    /// Puts ONE channel in its safe state (caller holds <see cref="_gate"/>), best-effort, never throws. Normally
    /// firmware auto via <c>SetDefault()</c>; if that throws or LHM's flag stays on software, full speed (100 %, like
    /// Linux's 255 fallback), so a fan never hangs on a low software value. With <see cref="_untrustedDefaults"/>
    /// SetDefault() is skipped: it would return to a crashed predecessor's manual value while the flag reads auto.
    /// Returns <c>true</c> for a clean hand-back - one that lets the marker go and, unless something else forbids it,
    /// LHM be closed: SetDefault() without a throw and with the flag off software (the flag cannot show a hand-back
    /// that silently did nothing), the full speed of a written channel without a working hand-back, a held or a
    /// read-only channel, and one without an automatic mode this process never wrote.
    /// </summary>
    private bool RestoreFanToSafeLocked(ControlChannel fan, IReadOnlySet<string> held)
    {
        if (fan.Sensor.Control is not { } control)
            return true; // read-only channel: no setpoint, nothing to do

        // Held channel (pump): never SetDefault(), never the fallback bookkeeping; it counts as clean so it does not
        // keep the crash marker. Trusted: it keeps its last software value, and one this instance never wrote is not
        // touched. Untrusted (a crashed predecessor may have left the pump manual and low): full speed whether or not
        // this instance wrote it - manual 100 %, not firmware auto - which is what the untrusted path does for every
        // channel anyway.
        if (held.Contains(fan.Id.Value))
        {
            if (_untrustedDefaults)
            {
                _written.Add(fan.Id); // from here it holds a software value: Dispose must not Close() over it
                try { SetSoftwareLocked(fan, control, 100); }
                catch { /* best-effort like the fallback below */ }
            }
            return true;
        }

        // A written channel without a working hand-back: SetDefault() would leave it manual at LHM's saved PWM command, or
        // send a controller's fixed value (see _autoLost). 100 % is its hand-back; done once the write went through,
        // which counts as clean for the marker - a successor's saved "default" there is this 100 %. A failed
        // write leaves the state unknown.
        if (_autoLost.Contains(fan.Id))
        {
            try
            {
                SetSoftwareLocked(fan, control, 100);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // No automatic mode and never written by this process (else _autoLost): left as it is - SetDefault() would send
        // the controller's fixed value. Untrusted, a crashed predecessor may have left it low: full speed below.
        if (fan.HandBack == HandBack.NoAutoMode && !_untrustedDefaults)
            return true;

        // A channel whose last SetDefault() already failed stays on 100 % until the next write (see
        // _fullSpeedUntilNextWrite).
        if (!_untrustedDefaults && !_fullSpeedUntilNextWrite.Contains(fan.Id))
        {
            try
            {
                _resaveOnNextWrite.Add(fan.Id);
                FullSpeedBeforeHandBackLocked(fan, control);
                control.SetDefault();
                // Only a throw or a handler that sets the flag itself is caught here: LHM sets the flag before the
                // chip's handler runs. A hand-back that silently does nothing stays on the 100 % written before (not at
                // a system shutdown, see FullSpeedBeforeHandBackLocked).
                if (control.Mode != LhmControlMode.Software)
                    return true;
            }
            catch
            {
                // SetDefault nicht durchgekommen → Volllast-Fallback unten
            }
        }

        // Fallback: SetDefault war wirkungslos oder hat geworfen → in die sichere Richtung (Volllast).
        if (_marker is not null && _resaveOnNextWrite.Remove(fan.Id))
            _fullSpeedUntilNextWrite.Add(fan.Id); // LHM saves its "default" at this write
        try { SetSoftwareLocked(fan, control, 100); }
        catch { /* auch der Fallback best-effort; die übrigen Kanäle nicht blockieren */ }
        return false;
    }

    /// <summary>
    /// LHM's flat sensor list as LinFan discovers it (caller holds <see cref="_gate"/>): without the sensors never
    /// discovered, and without controls that do not work. Notes on LHM's own list whether its Close() writes fans.
    /// </summary>
    private ILhmSensor[] EnumerateLocked()
    {
        IReadOnlyList<ILhmSensor> raw = _lhm.EnumerateSensors();
        _closeWritesFans |= raw.Any(s => s is { Type: LhmSensorType.Control, Control: not null }
            && !HasFirmwareAuto(s.HardwareType));
        return raw.Where(s => !IsDistanceToTjMax(s)).Select(WithoutIneffectiveControl).ToArray();
    }

    /// <summary>
    /// A control LinFan must not drive, as read-only (<see cref="SensorView"/> without the control; the reason shown is
    /// <see cref="FanReadOnlyReason.NoControlInterface"/>):
    /// <list type="bullet">
    /// <item>An AMD GPU's fan: LHM 0.9.6 drives it only through ADL Overdrive 5 (<c>ADL2_Overdrive5_FanSpeed_Set</c>), which
    /// current Radeon drivers ignore - measured on an RX 6600 XT and an RX 9070, the fan kept the driver's speed. Older
    /// cards whose driver still honours Overdrive 5 lose the control too. The driver keeps the fan.</item>
    /// <item>The ARCTIC Fan Controller (USB, LHM 0.9.6 source): every packet carries all 10 channels, taken from a buffer
    /// that holds 0 until LHM has read the device once, so a first write can stop the other 9 fans; writes are sent by a
    /// background thread that dies with the process, so a hand-back may never reach the device. Not driven until a
    /// live test shows a safe way. Its Close() still writes (see <see cref="_closeWritesFans"/>).</item>
    /// </list>
    /// </summary>
    private static ILhmSensor WithoutIneffectiveControl(ILhmSensor sensor) =>
        sensor is { Type: LhmSensorType.Control, Control: not null }
        && (sensor.HardwareType == LhmHardwareType.GpuAmd || IsArcticFanController(sensor))
            ? new SensorView(sensor)
            : sensor;

    /// <summary>LHM 0.9.6 names the device "ARCTIC Fan Controller" (USB VID 0x3904, PID 0xF001).</summary>
    private static bool IsArcticFanController(ILhmSensor sensor) =>
        !HasFirmwareAuto(sensor.HardwareType)
        && sensor.HardwareName.Equals("ARCTIC Fan Controller", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether LHM's SetDefault() returns a control of this hardware to an automatic mode: the Super-I/O chips (the
    /// mainboard's firmware auto, IPMI's "optimal" mode) and the GPUs (the driver's curve). Everything else in LHM 0.9.6
    /// with a writable control is a USB fan controller, and there SetDefault() sends a fixed value (ARCTIC 30 %, NZXT
    /// GRID+ V3 40 %, Kraken Z 40 %/pump 60 %, Razer 50 %) or nothing (Kraken X keeps the last value). Unknown hardware
    /// falls on this safe side too.
    /// </summary>
    private static bool HasFirmwareAuto(LhmHardwareType type) => type == LhmHardwareType.SuperIO || IsGpu(type);

    /// <summary>
    /// Adds what LHM lists by now: LHM activates a fan's speed sensor only once it read a speed above 0, so a fan
    /// plugged in - or just standing - at start shows up later. Only adds (see <see cref="IHardwareRescan"/>): a known
    /// channel keeps its LHM sensor and its pairing, except that a fan without a speed sensor gets the one that appeared
    /// for it. New hardware (a USB controller) LHM only finds when it is opened again - not done here. The start warning
    /// stays as the start found it.
    /// </summary>
    public HardwareRescan? Rescan()
    {
        lock (_gate)
        {
            if (_disposed)
                return null;
            RefreshLocked(); // activation happens in LHM's update sweep
            Catalog old = _catalog;
            Catalog next = Merge(old, EnumerateLocked()); // a throw leaves the catalog as it was
            if (next.SensorDescriptors.SequenceEqual(old.SensorDescriptors)
                && next.FanDescriptors.SequenceEqual(old.FanDescriptors))
            {
                return null;
            }
            var appeared = next.Fans.Keys.Where(id => !old.Fans.ContainsKey(id)).ToList();
            foreach (FanId id in appeared)
            {
                if (next.Fans[id].CanControl)
                    _resaveOnNextWrite.Add(id); // like the constructor: LHM saves its state at the first write
            }
            _catalog = next;
            // A channel LHM lists late was never written by this process: handed back like at the start (a USB
            // controller channel never written stays as it is).
            return new HardwareRescan(appeared, []) { AppearedStateUnknown = false };
        }
    }

    /// <summary>
    /// <paramref name="old"/> plus the temperature and speed sensors and controls of <paramref name="all"/> it lacks; a
    /// known control without a speed sensor is paired again (see <see cref="MatchTachometer"/>).
    /// </summary>
    private static Catalog Merge(Catalog old, IReadOnlyList<ILhmSensor> all)
    {
        // Fan-RPM-Sensoren je Hardware vorhalten, um Controls per Namens-Index zu paaren.
        var fanSensorsByHardware = all
            .Where(s => s.Type == LhmSensorType.Fan)
            .GroupBy(s => s.HardwareName)
            .ToDictionary(g => g.Key, g => g.ToArray());

        // Erst die auslesbaren Sensoren (Temp/Fan) katalogisieren, dann die Controls - so liegen beim
        // Tachometer-Pairing alle Fan-Sensor-Ids bereits im Katalog (unabhängig von der LHM-Reihenfolge).
        var sensors = new Dictionary<SensorId, SensorChannel>(old.Sensors);
        foreach (var sensor in all)
        {
            switch (sensor.Type)
            {
                case LhmSensorType.Temperature:
                    AddSensor(sensors, sensor, SensorKind.Temperature, "°C");
                    break;

                case LhmSensorType.Fan:
                    AddSensor(sensors, sensor, SensorKind.FanRpm, "RPM");
                    break;
            }
        }

        var fans = new Dictionary<FanId, ControlChannel>(old.Fans);
        foreach (var control in all.Where(s => s.Type == LhmSensorType.Control))
        {
            var id = new FanId(control.Identifier);
            if (fans.TryGetValue(id, out var known))
            {
                if (known.Tachometer is null && MatchTachometer(control, fanSensorsByHardware, sensors) is { } tach)
                    fans[id] = known with { Tachometer = tach };
                continue;
            }
            fans[id] = new ControlChannel(id, DisplayName(control), control.Control is not null,
                MatchTachometer(control, fanSensorsByHardware, sensors), control.Identifier, control,
                HandBackOf(control));
        }
        return Catalog.Of(sensors, fans);
    }

    /// <summary>PawnIO missing or older than 2.0, for the GUI's driver card (<see cref="MissingDriver"/>).</summary>
    private static readonly SensorDriverHint PawnIoMissing = new(SensorDriverProblem.NotInstalled, "PawnIO");

    /// <summary>
    /// Sets the start warning and <see cref="MissingDriver"/> when the mainboard's sensor chip and the CPU cannot show up:
    /// PawnIO missing or outdated -
    /// whatever else was found - or, with PawnIO in place, <b>only</b> graphics-card channels. <c>Any() &amp;&amp; All(...)</c>:
    /// an empty discovery would make <c>All</c> vacuously true - a different case, not "GPU only".
    /// </summary>
    private void DetectMissingChips(IReadOnlyList<ILhmSensor> all)
    {
        Version? pawnIo = _lhm.DriverVersion;
        // Major only: a version read as "2.0" (no build part) must not count as older than 2.0.0.0.
        MissingDriver = pawnIo is null || pawnIo.Major < 2 ? PawnIoMissing : null;
        if (pawnIo is null)
        {
            StartupWarning = PawnIoMissingWarning;
            return;
        }
        // LHM 0.9.6 is made for PawnIO 2; its own app asks to update anything older.
        if (pawnIo.Major < 2)
        {
            StartupWarning = $"The PawnIO driver is outdated (version {pawnIo}, LinFan needs 2.0 or newer): the mainboard's "
                + "sensor chip and the CPU may not show up. Update PawnIO (https://pawnio.eu), then restart the LinFan "
                + "service.";
            return;
        }

        var channels = all
            .Where(s => s.Type is LhmSensorType.Temperature or LhmSensorType.Fan or LhmSensorType.Control)
            .ToArray();

        bool gpuOnly = channels.Length > 0 && channels.All(s => IsGpu(s.HardwareType));
        StartupWarning = gpuOnly ? GpuOnlyWarning : null;
    }

    private static HandBack HandBackOf(ILhmSensor control) =>
        !HasFirmwareAuto(control.HardwareType) ? HandBack.NoAutoMode
        : HasUnreliableAuto(control.Identifier) ? HandBack.LostOnceWritten
        : HandBack.FirmwareAuto;

    /// <summary>
    /// Super-I/O chips whose hand-back LibreHardwareMonitorLib 0.9.6 gets wrong (read in the 0.9.6 source), while LHM's
    /// own mode flag reads Default:
    /// <list type="bullet">
    /// <item>NCT6683D/6686D/6687D(-R), <c>Nct677X.RestoreDefaultFanControl</c>: saves the fan's manual bit and restores
    /// with <c>mode &amp; ~saved</c>, so a fan that was on firmware auto stays manual at the saved PWM command. Fixed
    /// upstream in PR #2527.</item>
    /// <item>The Winbond W836XX chips: <c>_restoreDefaultFanPwmControlRequired</c> is an empty array, so the state is
    /// never saved and never restored - the fan stays at the last value written. Fixed upstream in PR #2529.</item>
    /// </list>
    /// Matched on LHM's identifier <c>/lpc/&lt;chip&gt;/&lt;instance&gt;/…</c>, the chip segment being LHM's <c>Chip</c>
    /// enum name in lower case (the W836XX names are the chips LpcIO hands to the W836XX class).
    /// </summary>
    private static readonly string[] UnreliableAutoChips =
    [
        "nct6683d", "nct6686d", "nct6687d", "nct6687dr",
        "w83627dhg", "w83627dhgp", "w83627ehf", "w83627hf", "w83627thf", "w83667hg", "w83667hgb", "w83687thf",
    ];

    /// <summary>
    /// The channel sits on a chip of <see cref="UnreliableAutoChips"/>. Bound to LHM 0.9.6 - a test pins the version, so
    /// an update re-decides this list.
    /// </summary>
    internal static bool HasUnreliableAuto(string identifier)
    {
        string[] parts = identifier.Split('/');
        // "", "lpc", chip, instance, "control", n
        return parts.Length >= 3 && parts[0].Length == 0 && parts[1] == "lpc"
            && UnreliableAutoChips.Contains(parts[2], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Adds a start warning naming each device with a controllable fan but no working hand-back (see
    /// <see cref="HandBack"/>), so the log explains why fans stay at 100 % after LinFan let go of them.
    /// </summary>
    private void DetectUnreliableAuto()
    {
        string[] chips = DevicesWith(HandBack.LostOnceWritten);
        if (chips.Length > 0)
        {
            AppendStartupWarning($"{string.Join(", ", chips)}: LibreHardwareMonitor 0.9.6 cannot hand fans on this chip "
                + "back to the board's automatic control. Once LinFan has controlled such a fan (curve, manual value, "
                + "calibration), every hand-back - stopping LinFan, over-temperature, switching the fan to hardware auto - "
                + "sets it to 100 % until LinFan controls it again or the PC restarts.");
        }
        string[] controllers = DevicesWith(HandBack.NoAutoMode);
        if (controllers.Length > 0)
        {
            AppendStartupWarning($"{string.Join(", ", controllers)}: this fan controller has no automatic mode LinFan can "
                + "hand its fans back to. Once LinFan has controlled such a fan, every hand-back - stopping LinFan, "
                + "over-temperature, switching the fan to hardware auto - sets it to 100 % until LinFan controls it again.");
        }
    }

    private string[] DevicesWith(HandBack handBack) =>
        _catalog.Fans.Values
            .Where(f => f.CanControl && f.HandBack == handBack)
            .Select(f => f.Sensor.HardwareName)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static bool IsGpu(LhmHardwareType type) =>
        type is LhmHardwareType.GpuNvidia or LhmHardwareType.GpuAmd or LhmHardwareType.GpuIntel;

    /// <summary>
    /// Intel CPUs report, next to every core temperature, a "… Distance to TjMax" sensor (LHM names it
    /// core name + " Distance to TjMax", e.g. "CPU Core #1 Distance to TjMax", "P-Core #2 Distance to TjMax").
    /// Its value is TjMax − T, so it FALLS as the core heats up. Discovered as an ordinary temperature it drags
    /// a CPU average down (fans spin too slowly) and is wrong data for every consumer, so it is never
    /// discovered. LHM offers no other discriminator - same sensor type, same <c>/intelcpu/N/temperature/M</c>
    /// identifier scheme as the real core temperatures - hence the name. A config that still references such
    /// an id just loses that source: unknown ids read as NaN in Core and are skipped.
    /// </summary>
    private static bool IsDistanceToTjMax(ILhmSensor sensor) =>
        sensor.Type == LhmSensorType.Temperature
        && sensor.Name.Contains("Distance to TjMax", StringComparison.OrdinalIgnoreCase);

    /// <summary>Adds a sensor that is not known yet; a known one keeps its LHM sensor.</summary>
    private static void AddSensor(Dictionary<SensorId, SensorChannel> sensors, ILhmSensor sensor, SensorKind kind, string unit)
    {
        var id = new SensorId(sensor.Identifier);
        sensors.TryAdd(id, new SensorChannel(id, DisplayName(sensor), kind, unit, sensor.Identifier, sensor,
            kind == SensorKind.Temperature && IsPawnIoTemperature(sensor)));
    }

    /// <summary>
    /// A temperature LHM 0.9.6 computes from PawnIO reads: the CPU's (AMD MSR/SMN), the Super-I/O chip's and the ASUS
    /// embedded controller's (<c>/lpc/ec/</c>, which LHM types as EmbeddedController and the adapter folds into
    /// <see cref="LhmHardwareType.Other"/> - hence the identifier; pinned with LHM 0.9.6). A failed PawnIO read is not an
    /// error there - <c>PawnIo.Execute</c> returns zeros when its module
    /// is not loaded (PawnIO missing, not started, no rights) or the ioctl fails, so LHM reports 0 °C, on offset CPUs
    /// (1800X, 2700X, Threadripper 1/2) -10 to -27 °C, on AMD family 0Fh down to -49 °C. Read as a cool die it would let a
    /// CPU curve idle its fans and the watchdog miss the CPU; such a reading is "no value" (NaN) instead. Without PawnIO at
    /// start the Super-I/O chip is not found at all, but a PawnIO failure while running would read its inputs (CPUTIN, a
    /// common curve source) as 0 °C the same way. A real die, board, VRM or water temperature at or below 0 °C needs
    /// sub-ambient cooling, where NaN is the safe side too; an open Super-I/O input shows "n/a" instead of a number. Intel
    /// reports <c>null</c> by itself (valid bit), GPUs and USB controllers do not go through PawnIO.
    /// </summary>
    private static bool IsPawnIoTemperature(ILhmSensor sensor) =>
        sensor.HardwareType is LhmHardwareType.Cpu or LhmHardwareType.SuperIO
        || sensor.Identifier.StartsWith("/lpc/ec/", StringComparison.Ordinal);

    /// <summary>
    /// Paart einen Control-Sensor mit dem RPM-Sensor derselben Hardware, der denselben Namens-Index trägt
    /// (z. B. Control «Fan #2» ↔ Fan «Fan #2»). Bei Mehrdeutigkeit oder ohne eindeutigen Treffer: <c>null</c>
    /// - lieber kein Tacho als ein falsch gepaarter. Nur wenn der gepaarte Fan-Sensor auch als Sensor im
    /// Katalog liegt, wird seine Id verlinkt.
    /// </summary>
    private static SensorId? MatchTachometer(
        ILhmSensor control, IReadOnlyDictionary<string, ILhmSensor[]> fanSensorsByHardware,
        IReadOnlyDictionary<SensorId, SensorChannel> sensors)
    {
        if (!fanSensorsByHardware.TryGetValue(control.HardwareName, out var fans))
            return null;

        int? controlIndex = TrailingIndex(control.Name);
        if (controlIndex is null)
            return null;

        var matches = fans.Where(f => TrailingIndex(f.Name) == controlIndex).ToArray();
        if (matches.Length != 1)
            return null; // 0 Treffer oder mehrdeutig → nicht raten

        var tachId = new SensorId(matches[0].Identifier);
        return sensors.ContainsKey(tachId) ? tachId : null;
    }

    /// <summary>Letzte Ziffernfolge in einem Namen (z. B. «Fan #2» → 2, «Fan Control #3» → 3), sonst <c>null</c>.</summary>
    private static int? TrailingIndex(string name)
    {
        int end = name.Length;
        while (end > 0 && !char.IsDigit(name[end - 1]))
            end--;
        if (end == 0)
            return null;
        int start = end;
        while (start > 0 && char.IsDigit(name[start - 1]))
            start--;
        return int.TryParse(name.AsSpan(start, end - start), out int value) ? value : null;
    }

    private static string DisplayName(ILhmSensor sensor) => $"{sensor.HardwareName} {sensor.Name}";

    /// <summary>
    /// LHM's hardware name (the product, e.g. "Nuvoton NCT6798D", "AMD Radeon RX 7800 XT") is the only fingerprint the
    /// library offers. A LibreHardwareMonitor update that renames a device would make it read as replaced.
    /// </summary>
    private static HardwareDevice DeviceOf(ILhmSensor sensor) =>
        new(sensor.HardwareName, sensor.HardwareName);

    /// <summary>An LHM sensor as LinFan uses it: without a control that does not work (<see cref="WithoutIneffectiveControl"/>).</summary>
    private sealed class SensorView(ILhmSensor sensor) : ILhmSensor
    {
        public string Identifier => sensor.Identifier;
        public string Name => sensor.Name;
        public string HardwareName => sensor.HardwareName;
        public LhmHardwareType HardwareType => sensor.HardwareType;
        public LhmSensorType Type => sensor.Type;
        public float? Value => sensor.Value;
        public ILhmControl? Control => null;
    }

    /// <summary>What LHM's <c>SetDefault()</c> does for a channel.</summary>
    private enum HandBack
    {
        /// <summary>Returns it to the firmware's (or the GPU driver's) automatic control.</summary>
        FirmwareAuto,

        /// <summary>
        /// A no-op on a channel this process never wrote; on a written one it leaves the fan manual
        /// (<see cref="HasUnreliableAuto"/>).
        /// </summary>
        LostOnceWritten,

        /// <summary>
        /// No automatic mode: LHM's SetDefault() sends a fixed value or nothing (<see cref="HasFirmwareAuto"/>), so it is
        /// never called.
        /// </summary>
        NoAutoMode,
    }

    /// <param name="PawnIoTemperature">A reading at or below 0 °C is a failed PawnIO read (<see cref="IsPawnIoTemperature"/>).</param>
    private readonly record struct SensorChannel(
        SensorId Id, string Name, SensorKind Kind, string Unit, string Source, ILhmSensor Sensor, bool PawnIoTemperature);

    private sealed record ControlChannel(
        FanId Id, string Name, bool CanControl, SensorId? Tachometer, string Source, ILhmSensor Sensor,
        HandBack HandBack);

    private sealed record Catalog(
        IReadOnlyDictionary<SensorId, SensorChannel> Sensors,
        IReadOnlyDictionary<FanId, ControlChannel> Fans,
        SensorDescriptor[] SensorDescriptors,
        FanDescriptor[] FanDescriptors)
    {
        public static readonly Catalog Empty =
            Of(new Dictionary<SensorId, SensorChannel>(), new Dictionary<FanId, ControlChannel>());

        public static Catalog Of(Dictionary<SensorId, SensorChannel> sensors, Dictionary<FanId, ControlChannel> fans) =>
            new(sensors, fans,
                sensors.Values
                    .Select(c => new SensorDescriptor(c.Id, c.Name, c.Kind, c.Unit, c.Source, DeviceOf(c.Sensor)))
                    .OrderBy(d => d.Kind)
                    .ThenBy(d => d.Id.Value, StringComparer.Ordinal)
                    .ToArray(),
                fans.Values
                    .Select(f => new FanDescriptor(f.Id, f.Name, f.CanControl, f.Tachometer, f.Source,
                        f.CanControl ? null : FanReadOnlyReason.NoControlInterface, // LHM offers no Control for the sensor
                        DeviceOf(f.Sensor)))
                    .OrderBy(d => d.Id.Value, StringComparer.Ordinal)
                    .ToArray());
    }
}
