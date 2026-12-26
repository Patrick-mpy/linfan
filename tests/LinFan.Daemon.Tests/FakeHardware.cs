// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;

// The failure switches (Fail*) are set only by the daemon tests; LinFan.EndToEnd.Tests links this file and never does.
#pragma warning disable CS0649

namespace LinFan.Daemon.Tests;

/// <summary>In-memory backend for tests: both hardware roles, scriptable and recording.</summary>
internal sealed class FakeHardware : ISensorBackend, IFanController, IHardwareRescan, IBackendDiagnostics,
    ISystemPowerNotice, IFanOutputModes, IResumeDetection
{
    /// <summary>What a header reports as its output mode; a fan not listed: not known.</summary>
    public Dictionary<string, FanOutputMode> OutputModes { get; } = new();

    public FanOutputMode? OutputModeOf(FanId fan) =>
        OutputModes.TryGetValue(fan.Value, out FanOutputMode mode) ? mode : null;

    /// <summary>Set by <see cref="SystemShuttingDown"/>.</summary>
    public volatile bool SystemShutdownNoticed;

    public void SystemShuttingDown() => SystemShutdownNoticed = true;

    private int _resumed;

    /// <summary>What <see cref="ResumedSinceLastCheck"/> does before it answers a resume - runs on the loop thread.</summary>
    public Action? OnResumeReported { get; set; }

    /// <summary>Makes <see cref="ResumedSinceLastCheck"/> throw.</summary>
    public volatile bool FailResumeCheck;

    /// <summary>What <see cref="ResumedStateUnknown"/> says (Windows: <c>false</c>).</summary>
    public volatile bool StateUnknownAfterResume = true;

    public bool ResumedStateUnknown => StateUnknownAfterResume;

    public void SystemResumed() => Interlocked.Exchange(ref _resumed, 1);

    public bool ResumedSinceLastCheck()
    {
        if (FailResumeCheck)
            throw new IOException("resume check failed (simulated)");
        if (Interlocked.Exchange(ref _resumed, 0) == 0)
            return false;
        OnResumeReported?.Invoke();
        return true;
    }

    /// <summary>The driver the backend reports it opened without (Windows: PawnIO).</summary>
    public SensorDriverHint? MissingDriver { get; set; }

    public string? StartupWarning => null;

    /// <summary>
    /// Hardware that shows up at the next <see cref="Rescan"/> - queued from the test thread, applied on the caller's
    /// (the daemon's loop) thread, so the lists never change under a reader.
    /// </summary>
    public System.Collections.Concurrent.ConcurrentQueue<Action<FakeHardware>> AppearAtRescan { get; } = new();

    /// <summary>Known fans the next <see cref="Rescan"/> reports as come back (a driver reloaded).</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> ComeBackAtRescan { get; } = new();

    /// <summary>Known fans the next <see cref="Rescan"/> reports as gone.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> LoseAtRescan { get; } = new();

    /// <summary>Known sensors the next <see cref="Rescan"/> reports as gone.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> LoseSensorAtRescan { get; } = new();

    /// <summary>Known sensors the next <see cref="Rescan"/> reports as come back.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> SensorBackAtRescan { get; } = new();

    /// <summary>What <see cref="Rescan"/> reports as <see cref="HardwareRescan.AppearedStateUnknown"/> (Windows: <c>false</c>).</summary>
    public volatile bool AppearedStateUnknown = true;

    /// <summary>Makes <see cref="Rescan"/> throw - a backend whose rescan broke.</summary>
    public volatile bool FailRescan;

    public HardwareRescan? Rescan()
    {
        if (FailRescan)
            throw new IOException("rescan failed (simulated)");
        var known = Fans.Select(f => f.Id).ToHashSet();
        bool changed = false;
        while (AppearAtRescan.TryDequeue(out var appear))
        {
            appear(this);
            changed = true;
        }
        var appeared = Fans.Select(f => f.Id).Where(id => !known.Contains(id)).ToList();
        while (ComeBackAtRescan.TryDequeue(out string? id))
            appeared.Add(new FanId(id));
        var lost = new List<FanId>();
        while (LoseAtRescan.TryDequeue(out string? id))
            lost.Add(new FanId(id));
        var sensorsLost = new List<SensorId>();
        while (LoseSensorAtRescan.TryDequeue(out string? id))
            sensorsLost.Add(new SensorId(id));
        var sensorsBack = new List<SensorId>();
        while (SensorBackAtRescan.TryDequeue(out string? id))
            sensorsBack.Add(new SensorId(id));
        return changed || appeared.Count > 0 || lost.Count > 0 || sensorsLost.Count > 0 || sensorsBack.Count > 0
            ? new HardwareRescan(appeared, lost)
            {
                SensorsLost = sensorsLost,
                SensorsBack = sensorsBack,
                AppearedStateUnknown = AppearedStateUnknown,
            }
            : null;
    }

    public List<SensorDescriptor> Sensors { get; } = new();
    public List<FanDescriptor> Fans { get; } = new();
    public Dictionary<string, double> Values { get; } = new();
    public Dictionary<string, byte> Pwm { get; } = new();
    public List<(string Fan, byte Pwm)> Writes { get; } = new();
    public int RestoreCount { get; private set; }

    /// <summary>
    /// Zuletzt gesetzter Hardware-Modus je Lüfter - modelliert <c>pwmN_enable</c>: ein PWM-Write bzw.
    /// <see cref="SetMode"/>(Manual) ⇒ Manual (enable=1), <see cref="SetMode"/>(Auto)/<see cref="RestoreDefaults"/>
    /// ⇒ Auto (enable=2). Nur für Tests, die den Terminal-Zustand prüfen (z. B. Fail-Safe nach Reset/Import).
    /// </summary>
    public Dictionary<string, FanMode> ModeLog { get; } = new();

    /// <summary>Every successful <see cref="SetMode"/> call in order (a <see cref="RestoreDefaults"/> is not one).</summary>
    public List<(string Fan, FanMode Mode)> ModeWrites { get; } = new();

    /// <summary>Optional: bildet beim Setzen von PWM die Drehzahl von <see cref="TachId"/> nach (Kalibrierung).</summary>
    public Func<byte, int>? RpmForPwm { get; set; }
    public string? TachId { get; set; }

    /// <summary>
    /// Sensor-IDs, deren <see cref="ReadValue"/> mit <see cref="IOException"/> (EIO) wirft - modelliert einen
    /// intermittierend kaputten hwmon-Kanal. Der defensive Watchdog muss solche Kanäle überspringen.
    /// </summary>
    public HashSet<string> ThrowingReads { get; } = new();

    public void AddTempSensor(string id, double value, string name = "temp")
    {
        Sensors.Add(new SensorDescriptor(new SensorId(id), name, SensorKind.Temperature, "°C", id));
        Values[id] = value;
    }

    /// <summary>Temp-Sensor, dessen Read mit EIO wirft (kaputter Kanal für Fail-Safe-/Watchdog-Tests).</summary>
    public void AddThrowingTempSensor(string id, string name = "temp")
    {
        Sensors.Add(new SensorDescriptor(new SensorId(id), name, SensorKind.Temperature, "°C", id));
        ThrowingReads.Add(id);
    }

    public void AddFanSensor(string id, double rpm, string name = "fan")
    {
        Sensors.Add(new SensorDescriptor(new SensorId(id), name, SensorKind.FanRpm, "RPM", id));
        Values[id] = rpm;
    }

    public void AddFan(string id, bool canControl = true, string? tachId = null, string name = "pwm",
                       FanReadOnlyReason? readOnlyReason = null)
    {
        var tach = tachId is null ? (SensorId?)null : new SensorId(tachId);
        Fans.Add(new FanDescriptor(new FanId(id), name, canControl, tach, id, readOnlyReason));
    }

    /// <summary>Makes <see cref="DiscoverSensors"/> and <see cref="DiscoverFans"/> throw - a backend whose scan broke.</summary>
    public volatile bool FailDiscovery;

    public IReadOnlyList<SensorDescriptor> DiscoverSensors() =>
        FailDiscovery ? throw new IOException("discovery failed (simulated)") : Sensors;

    /// <summary>Runs synchronously inside every <see cref="ReadValue"/> - lets a test wedge the caller's thread.</summary>
    public Action? OnRead { get; set; }

    private int _readValueCalls;
    private int _getPwmCalls;

    /// <summary>How often <see cref="ReadValue"/> has been called - the hardware reads a caller made.</summary>
    public int ReadValueCalls => Volatile.Read(ref _readValueCalls);

    /// <summary>How often <see cref="GetPwm"/> has been called.</summary>
    public int GetPwmCalls => Volatile.Read(ref _getPwmCalls);

    public double ReadValue(SensorId id)
    {
        Interlocked.Increment(ref _readValueCalls);
        OnRead?.Invoke();
        if (ThrowingReads.Contains(id.Value))
            throw new IOException($"EIO: {id.Value}");
        return Values.TryGetValue(id.Value, out double v) ? v : double.NaN;
    }

    public IReadOnlyList<FanDescriptor> DiscoverFans() =>
        FailDiscovery ? throw new IOException("discovery failed (simulated)") : Fans;

    public bool CanControl(FanId id) => Fans.First(f => f.Id == id).CanControl;

    public FanMode GetMode(FanId id) => FanMode.Manual;

    /// <summary>
    /// Channels without an auto mode (writable <c>pwmN</c>, no <c>pwmN_enable</c>, e.g. dell_smm_hwmon): <see cref="SetMode"/>
    /// throws like the Linux backend, <see cref="RestoreDefaults"/> sets them to full speed instead.
    /// </summary>
    public HashSet<string> NoAutoMode { get; } = new();

    /// <summary>Makes <see cref="SetMode"/> to auto fail like a transient I/O error (the channel has an auto mode).</summary>
    public volatile bool FailAutoMode;

    public void SetMode(FanId id, FanMode mode)
    {
        if (NoAutoMode.Contains(id.Value))
            throw new NotSupportedException($"Lüfter {id} kennt keinen Steuermodus (kein pwmN_enable).");
        if (FailAutoMode && mode == FanMode.Auto)
            throw new IOException($"EIO: {id}");
        ModeLog[id.Value] = mode;
        ModeWrites.Add((id.Value, mode));
    }

    /// <summary>
    /// Runs synchronously inside every <see cref="GetPwm"/>. Only the daemon's loop thread reads the PWM (the snapshot,
    /// a held curve), so this lets a test hold the loop while device actions run on.
    /// </summary>
    public Action? OnGetPwm { get; set; }

    public byte GetPwm(FanId id)
    {
        Interlocked.Increment(ref _getPwmCalls);
        OnGetPwm?.Invoke();
        return Pwm.TryGetValue(id.Value, out byte v) ? v : (byte)0;
    }

    /// <summary>Makes every <see cref="SetPwm"/> fail like a channel whose hardware went away (EIO).</summary>
    public volatile bool FailWrites;

    /// <summary>Runs synchronously at the start of every <see cref="SetPwm"/> - lets a test cancel a run mid-write.</summary>
    public Action? OnSetPwm { get; set; }

    public void SetPwm(FanId id, byte value)
    {
        OnSetPwm?.Invoke();
        if (!CanControl(id))
            throw new NotSupportedException($"{id} nicht steuerbar");
        if (FailWrites)
            throw new IOException($"EIO: {id}");

        Pwm[id.Value] = value;
        Writes.Add((id.Value, value));
        ModeLog[id.Value] = FanMode.Manual; // ein PWM-Write impliziert enable=1 (Manual)
        if (RpmForPwm is not null && TachId is not null)
            Values[TachId] = RpmForPwm(value);
    }

    /// <summary>Makes <see cref="RestoreDefaults"/> throw (after counting the attempt) - a backend failure.</summary>
    public bool ThrowOnRestore { get; set; }

    /// <summary>Makes only the next this many <see cref="RestoreDefaults"/> calls throw - a transient backend failure.</summary>
    public int FailNextRestores { get; set; }

    /// <summary>
    /// Runs synchronously inside every <see cref="RestoreDefaults"/>, after counting it - lets a test hold the restore,
    /// like a backend lock that a hung call holds.
    /// </summary>
    public Action? OnRestore { get; set; }

    public void RestoreDefaults()
    {
        RestoreCount++;
        OnRestore?.Invoke();
        bool transient = FailNextRestores > 0;
        if (transient)
            FailNextRestores--;
        if (ThrowOnRestore || transient)
            throw new IOException("RestoreDefaults failed (simulated).");
        foreach (FanDescriptor fan in Fans.Where(f => f.CanControl))
        {
            if (NoAutoMode.Contains(fan.Id.Value))
                Pwm[fan.Id.Value] = 255;              // no auto mode → full speed
            else
                ModeLog[fan.Id.Value] = FanMode.Auto; // enable=2 je steuerbarem Kanal
        }
    }

    /// <summary>Whether <see cref="Dispose"/> was called.</summary>
    public bool Disposed { get; private set; }

    public void Dispose() => Disposed = true;
}
