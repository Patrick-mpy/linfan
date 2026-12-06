// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Hardware.Mac.Smc;

namespace LinFan.Hardware.Mac;

/// <summary>
/// macOS-Backend über IOKit/AppleSMC. Liest Temperaturen (kuratierte SMC-Keys, siehe
/// <see cref="MacTemperatureKeys"/>) und Lüfterdrehzahlen (<c>F{i}Ac</c>) und steuert - wo verfügbar -
/// Lüfter über Ziel-Drehzahl (<c>F{i}Tg</c>) und Modus (<c>F{i}Md</c>).
/// <para>
/// Reading works without root. Writing needs root (<see cref="DetectControl"/> - Intel and Apple Silicon alike)
/// plus control keys the channel actually has (<see cref="ScanFans"/>); a channel without them stays
/// <see cref="FanDescriptor.CanControl"/> == <c>false</c>, a regular read-only state, not an error.
/// <see cref="RestoreDefaults"/> puts every controllable channel into the safe state (firmware auto, else full
/// speed), deliberately NOT the state read at discovery (fail-safe). <see cref="Dispose"/> restores every channel the
/// same way once this instance has written one (<see cref="SetPwm"/>, <see cref="SetMode"/> to manual) - a read-only
/// use such as the CLI's <c>list</c> as root leaves a running daemon's fans alone.
/// </para>
/// <para>
/// Die native Interop lebt vollständig hinter <see cref="ISmc"/> (real: <see cref="AppleSmc"/>); die
/// gesamte <b>Logik</b> dieses Backends (Discovery, Mapping, Fail-Safe) ist damit mit einem Fake-SMC
/// testbar (Conformance INV-1..INV-10). Plattform berühren nur der reale Konstruktions-Pfad
/// (IOKit-Adapter + Rechte-Erkennung in <see cref="DetectControl"/>); der injizierende
/// Ctor umgeht beides, sodass die Tests OS-unabhängig laufen.
/// </para>
/// <para>
/// A <em>held</em> channel (<see cref="SetHeldChannels"/>, a water pump) is never handed back to firmware auto by
/// <see cref="RestoreDefaults"/>, by the restore in <see cref="Dispose"/> or by the roll-back of a refused write
/// (<see cref="HandBack"/> skips it): its mode stays manual and its target keeps the last value written. A held channel
/// this instance never wrote is not touched. If a manual write to a held channel is refused part-way, the
/// <see cref="IOException"/> is thrown as before; the roll-back does not set auto but tries manual at full speed (best
/// effort). If that fails too the channel stays manual on its old target and the caller has to write it again. Whether the SMC itself falls back to auto when the process ends is not verified
/// (live test on a Mac).
/// </para>
/// </summary>
public sealed class MacSmcBackend : ISensorBackend, IFanController, IBackendDiagnostics, IHeldChannels
{
    /// <summary>Every channel belongs to the one SMC, which offers no fingerprint short of a serial number.</summary>
    private static readonly HardwareDevice Smc = new("SMC", null);

    private readonly ISmc _smc;

    private readonly Dictionary<SensorId, SensorChannel> _sensors = new();
    private readonly Dictionary<FanId, FanChannel> _fans = new();
    private SensorDescriptor[] _sensorDescriptors = Array.Empty<SensorDescriptor>();
    private FanDescriptor[] _fanDescriptors = Array.Empty<FanDescriptor>();

    private volatile bool _disposed;
    private volatile bool _tookOver; // see Dispose

    /// <summary>Fan ids that are never handed back to firmware auto (see <see cref="SetHeldChannels"/>); replaced as a whole.</summary>
    private volatile IReadOnlySet<string> _held = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Realer Einstieg (Daemon): öffnet den echten SMC und bestimmt die Steuerbarkeit aus Architektur + Rechten.</summary>
    public MacSmcBackend() : this(CreateRealSmc(), DetectControl()) { }

    /// <summary>Test-/DI-Einstieg: injizierter SMC und explizit gesetzte Steuer-Fähigkeit.</summary>
    internal MacSmcBackend(ISmc smc, ControlCapability control)
    {
        _smc = smc;
        _smc.Open();
        Scan(control);
    }

    /// <inheritdoc/>
    public string? StartupWarning { get; private set; }

    // --- ISensorBackend -------------------------------------------------------

    public IReadOnlyList<SensorDescriptor> DiscoverSensors() => _sensorDescriptors;

    public double ReadValue(SensorId id)
    {
        if (!_sensors.TryGetValue(id, out var ch))
            throw new KeyNotFoundException($"Unknown sensor: {id}");

        if (!_smc.TryReadKey(ch.Key, out var raw))
            return double.NaN; // Kanal momentan nicht lesbar - defensiv, kein Fehler

        double v = SmcCodec.Decode(raw);
        // Drehzahl darf nicht negativ sein; ein unplausibler Rohwert gilt als „kein Wert".
        if (ch.Kind == SensorKind.FanRpm && (double.IsNaN(v) || v < 0))
            return double.NaN;
        return v;
    }

    // --- IFanController -------------------------------------------------------

    public IReadOnlyList<FanDescriptor> DiscoverFans() => _fanDescriptors;

    public bool CanControl(FanId id) => Fan(id).CanControl;

    public FanMode GetMode(FanId id)
    {
        var fan = Fan(id);
        if (fan.ModeKey is null)
            return FanMode.Auto; // no mode key: no control mode
        if (!_smc.TryReadKey(fan.ModeKey, out var raw))
            throw new IOException($"Control mode of {id} not readable (SMC key {fan.ModeKey}).");
        return SmcCodec.Decode(raw) >= 1 ? FanMode.Manual : FanMode.Auto;
    }

    public void SetMode(FanId id, FanMode mode)
    {
        var fan = Fan(id);
        if (!fan.CanControl || fan.ModeKey is null)
            throw new NotSupportedException($"Fan {id} is not controllable.");
        if (mode == FanMode.Manual)
        {
            // Dispose has restored every channel already; a later manual write would run with nothing to undo it.
            ObjectDisposedException.ThrowIf(_disposed, this);
            _tookOver = true; // before the write: a failed write may still have reached the SMC
        }
        if (WriteMode(fan, mode))
            return;
        if (mode == FanMode.Manual)
            Refuse(fan, $"the mode write ({fan.ModeKey})");
        throw new IOException($"The SMC refused the mode write ({fan.ModeKey}) for fan {id}.");
    }

    public byte GetPwm(FanId id)
    {
        var fan = Fan(id);
        if (fan.TargetKey is null || !_smc.TryReadKey(fan.TargetKey, out var raw))
            return 0;
        return RpmToPwm(SmcCodec.Decode(raw), fan.MinRpm, fan.MaxRpm);
    }

    public void SetPwm(FanId id, byte value)
    {
        var fan = Fan(id);
        if (!fan.CanControl || fan.TargetKey is null || fan.TargetType is null)
            throw new NotSupportedException(
                $"Fan {id} is not controllable (no root or no control keys - read-only).");
        ObjectDisposedException.ThrowIf(_disposed, this);

        _tookOver = true;
        // Force manual before the write, or the firmware overwrites the target right away.
        if (fan.ModeKey is not null && !WriteMode(fan, FanMode.Manual))
            Refuse(fan, $"the mode write ({fan.ModeKey})");
        if (!TryWriteTarget(fan, PwmToRpm(value, fan.MinRpm, fan.MaxRpm)))
            Refuse(fan, $"the target speed ({fan.TargetKey})");
    }

    /// <summary>
    /// A manual write the SMC refused: hands the channel back, then throws like a failing sysfs write on Linux - the loop
    /// reports the fan as failed instead of as driven. Switched to manual with its target refused, the fan would
    /// otherwise hold its old target.
    /// </summary>
    [DoesNotReturn]
    private void Refuse(FanChannel fan, string what)
    {
        if (_held.Contains(fan.Id.Value))
        {
            // Held (a pump): manual at full speed, never auto. Best effort - the refusal may repeat.
            WriteMode(fan, FanMode.Manual);
            TryWriteTarget(fan, fan.MaxRpm);
        }
        else
        {
            HandBack(fan);
        }
        throw new IOException($"The SMC refused {what} for fan {fan.Id}.");
    }

    public void RestoreDefaults()
    {
        // Sicherer Zustand ist IMMER Firmware-Auto (Md=0) - bewusst NICHT der bei Discovery gelesene
        // Zustand: der kann Manual/niedrig gewesen sein (früherer Absturz) und würde den Lüfter ohne
        // aktiven Watchdog dort festhalten. Zwei UNABHÄNGIGE Wege in einen kühlenden Zustand: primär
        // Auto (Md=0); schlägt der Write fehl oder fehlt der Modus-Key, Rückfall auf Volllast
        // (Ziel = Max-RPM), damit der sichere Endzustand keinen Single-Point-of-Failure hat.
        // Best-effort: TryWriteKey schluckt Fehler je Kanal, wirft nie.
        foreach (var fan in _fans.Values)
        {
            if (fan.CanControl)
                HandBack(fan);
        }
    }

    /// <summary>Puts one controllable channel into its safe state: firmware auto, else full speed. Never throws.</summary>
    private void HandBack(FanChannel fan)
    {
        if (_held.Contains(fan.Id.Value))
            return; // held (a pump): stays manual on its last target, or untouched if never written

        bool auto = fan.ModeKey is not null && WriteMode(fan, FanMode.Auto);
        if (!auto)
            TryWriteTarget(fan, fan.MaxRpm);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Restores every channel, but only if this instance wrote one; explicit RestoreDefaults calls always restore.
        if (_tookOver)
            RestoreDefaults();
        _smc.Dispose();
    }

    /// <inheritdoc/>
    public void SetHeldChannels(IReadOnlySet<string> fanIds)
    {
        ArgumentNullException.ThrowIfNull(fanIds);
        _held = new HashSet<string>(fanIds, StringComparer.Ordinal); // private copy: the caller may mutate its set
    }

    /// <summary>Setzt den Modus-Key (Md). Liefert <c>true</c>, wenn der Write tatsächlich gelang.</summary>
    private bool WriteMode(FanChannel fan, FanMode mode)
    {
        if (fan.ModeKey is null || fan.ModeType is null) return false;
        byte[]? bytes = SmcCodec.Encode(fan.ModeType, mode == FanMode.Manual ? 1 : 0);
        return bytes is not null && _smc.TryWriteKey(fan.ModeKey, new SmcValue(fan.ModeType, bytes));
    }

    /// <summary>Setzt die Ziel-Drehzahl (Tg). Liefert <c>true</c>, wenn der Write tatsächlich gelang.</summary>
    private bool TryWriteTarget(FanChannel fan, double rpm)
    {
        if (fan.TargetKey is null || fan.TargetType is null) return false;
        byte[]? bytes = SmcCodec.Encode(fan.TargetType, rpm);
        return bytes is not null && _smc.TryWriteKey(fan.TargetKey, new SmcValue(fan.TargetType, bytes));
    }

    // --- Scan -----------------------------------------------------------------

    private void Scan(ControlCapability control)
    {
        ScanFans(control);
        ScanTemperatures();

        // Temperaturen in kuratierter Gruppen-Reihenfolge (CPU → GPU → … → Sonstiges, siehe
        // MacTemperatureKeys), Lüfter-Tachos nach Lüfter-Index - deterministisch statt alphabetisch,
        // damit die GUI-Sensorliste stabil gruppiert ist.
        _sensorDescriptors = _sensors.Values
            .OrderBy(c => c.Kind)
            .ThenBy(c => c.Rank)
            .ThenBy(c => c.Name, StringComparer.Ordinal)
            .Select(c => new SensorDescriptor(c.Id, c.Name, c.Kind, c.Unit, c.Key, Smc))
            .ToArray();
        _fanDescriptors = _fans.Values
            .Select(f => new FanDescriptor(f.Id, f.Name, f.CanControl, f.Tachometer, f.Source, f.ReadOnlyReason, Smc))
            .OrderBy(d => d.Name, StringComparer.Ordinal)
            .ToArray();

        StartupWarning = _fans.Count == 0
            ? "No fans found through the SMC."
            : control.DisabledReason; // null while control is available
    }

    private void ScanFans(ControlCapability control)
    {
        // Lüfteranzahl über FNum; jeder Lüfter i hat einen Ist-Drehzahl-Key F{i}Ac (RPM-Sensor + Tacho).
        int count = _smc.TryReadKey("FNum", out var fnum) ? (int)SmcCodec.Decode(fnum) : 0;
        if (count <= 0) return;
        // SMC-Lüfter-Keys nutzen einen EINSTELLIGEN Index (F0..F9); ein zweistelliger würde beim
        // 4-Zeichen-FourCC abgeschnitten (F10Tg → F10T). Reale Macs haben < 10 Lüfter - hart begrenzen.
        count = Math.Min(count, 10);

        for (int i = 0; i < count; i++)
        {
            string acKey = $"F{i}Ac";
            if (!_smc.TryReadKey(acKey, out _)) continue; // kein Ist-Signal → kein Lüfter

            var tachId = new SensorId($"smc/{acKey}");
            _sensors[tachId] = new SensorChannel(tachId, $"Fan {i + 1}", SensorKind.FanRpm, "RPM", acKey, i);

            // Steuer-Keys: Ziel-Drehzahl (Tg) + Modus (Md), Grenzen (Mn/Mx). Steuerbar nur, wenn die
            // Plattform Steuerung erlaubt (Root, Intel wie Apple Silicon), alle Keys vorhanden sind,
            // die Grenzen plausibel sind UND Ziel/Modus tatsächlich KODIERBAR sind - sonst schaltete
            // SetPwm auf Manual (Firmware aus) und überspränge den Ziel-Write mangels Encoder.
            string? tgKey = KeyIfReadable($"F{i}Tg", out var tgType);
            string? mdKey = KeyIfReadable($"F{i}Md", out var mdType);
            double min = ReadOr($"F{i}Mn", double.NaN);
            double max = ReadOr($"F{i}Mx", double.NaN);

            bool hasControlKeys = tgKey is not null && mdKey is not null
                && !double.IsNaN(min) && !double.IsNaN(max) && max > min
                && SmcCodec.Encode(tgType!, min) is not null
                && SmcCodec.Encode(mdType!, 0) is not null;
            bool controllable = control.Allowed && hasControlKeys;

            var id = new FanId($"smc/F{i}");
            // A channel without control keys stays read-only as root too, so it must not read "needs root".
            FanReadOnlyReason? readOnly = controllable ? null
                : !hasControlKeys ? FanReadOnlyReason.NoControlInterface
                : FanReadOnlyReason.NoWriteAccess;
            _fans[id] = new FanChannel(
                id, $"Fan {i + 1}", acKey,
                controllable ? tgKey : null, controllable ? tgType : null,
                controllable ? mdKey : null, controllable ? mdType : null,
                min, max, controllable, tachId, readOnly);
        }
    }

    private void ScanTemperatures()
    {
        int rank = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Apple-Silicon-Cluster zuerst (E-Cores → P-Cores → GPU; Familie per Key-Präsenz erkannt),
        // danach die flache kuratierte Liste. Die Cluster-Tabelle hat Vorrang, weil sich Keys
        // überlagern (z. B. Tp0P: M1 P-Core 6 vs. Intel Netzteil-Proximity) - `seen` verhindert,
        // dass die flache Liste einen Familien-Key erneut (falsch beschriftet) aufnimmt.
        foreach (var (key, name) in MacTemperatureKeys.SelectAppleSiliconCluster(
                     k => _smc.TryReadKey(k, out _)))
        {
            if (seen.Add(key)) AddTemperature(key, name, rank++);
        }

        foreach (var (key, name) in MacTemperatureKeys.Known)
        {
            if (seen.Add(key)) AddTemperature(key, name, rank++);
        }
    }

    private void AddTemperature(string key, string name, int rank)
    {
        if (!_smc.TryReadKey(key, out var raw)) return;
        double v = SmcCodec.Decode(raw);
        // Nur exponieren, wenn der Sensor real bestückt ist (endlicher, plausibler Wert > 0).
        if (double.IsNaN(v) || v <= 0 || v >= 130) return;

        var id = new SensorId($"smc/{key}");
        _sensors[id] = new SensorChannel(id, name, SensorKind.Temperature, "°C", key, rank);
    }

    /// <summary>Liefert den Key, wenn er lesbar ist (existiert), samt seines SMC-Datentyps; sonst <c>null</c>.</summary>
    private string? KeyIfReadable(string key, out string? type)
    {
        if (_smc.TryReadKey(key, out var raw)) { type = raw.Type; return key; }
        type = null;
        return null;
    }

    private double ReadOr(string key, double fallback) =>
        _smc.TryReadKey(key, out var raw) ? SmcCodec.Decode(raw) : fallback;

    // --- Mapping PWM (0..255) ↔ Ziel-Drehzahl (RPM) ---------------------------

    internal static byte RpmToPwm(double rpm, double min, double max)
    {
        if (double.IsNaN(rpm) || max <= min) return 0;
        double f = (rpm - min) / (max - min);
        return (byte)Math.Clamp(Math.Round(f * 255.0), 0, 255);
    }

    internal static double PwmToRpm(byte pwm, double min, double max)
    {
        if (max <= min) return min;
        return min + (max - min) * pwm / 255.0;
    }

    private FanChannel Fan(FanId id) =>
        _fans.TryGetValue(id, out var f) ? f : throw new KeyNotFoundException($"Unknown fan: {id}");

    // --- Plattform-Erkennung (real) -------------------------------------------

    private static ISmc CreateRealSmc()
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("MacSmcBackend runs only on macOS.");
        return new AppleSmc();
    }

    /// <summary>
    /// Bestimmt, ob Lüftersteuerung möglich ist. Voraussetzung ist <b>Root</b> - SMC-Steuer-Writes sind
    /// privilegiert. Gilt für Intel <b>und</b> Apple Silicon: neuere Apple-Silicon-Macs nehmen SMC-Writes
    /// auf <c>F{i}Md</c>/<c>F{i}Tg</c> an (wie Macs Fan Control u. a. zeigen). Ob ein <em>konkreter</em>
    /// Kanal steuerbar ist, entscheidet zusätzlich <see cref="ScanFans"/> (Steuer-Keys vorhanden +
    /// kodierbar); reagiert die Hardware trotzdem nicht, greift der Fail-Safe (Watchdog + RestoreDefaults).
    /// </summary>
    private static ControlCapability DetectControl()
    {
        if (Geteuid() != 0)
            return new ControlCapability(false,
                "Fan control needs root - start the daemon with sudo; otherwise the channels are read-only.");
        return new ControlCapability(true, null);
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint Geteuid();

    /// <summary>Ob Lüftersteuerung möglich ist, plus (falls nicht) ein diagnostischer Grund für <see cref="StartupWarning"/>.</summary>
    internal readonly record struct ControlCapability(bool Allowed, string? DisabledReason);

    // Rank = Anzeigerang innerhalb der Sensorart (kuratierte Listenposition bzw. Lüfter-Index).
    private readonly record struct SensorChannel(
        SensorId Id, string Name, SensorKind Kind, string Unit, string Key, int Rank);

    private sealed record FanChannel(
        FanId Id, string Name, string AcKey,
        string? TargetKey, string? TargetType,
        string? ModeKey, string? ModeType,
        double MinRpm, double MaxRpm, bool CanControl, SensorId? Tachometer, FanReadOnlyReason? ReadOnlyReason)
    {
        public string Source => AcKey;
    }
}
