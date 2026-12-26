// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Hardware.Windows.Lhm;

namespace LinFan.Hardware.Windows.Tests;

/// <summary>
/// Plattformneutrale Fakes der LHM-Naht (<see cref="ILhmComputer"/>/<see cref="ILhmSensor"/>/
/// <see cref="ILhmControl"/>). Kein echtes <c>Computer</c>, keine Windows-API, kein Kernel-Treiber -
/// damit die Backend-Tests (inkl. Conformance) auf JEDEM OS laufen. Der Control ist
/// <b>zustandsbehaftet</b>: <see cref="FakeLhmControl.SetSoftware"/> schaltet auf
/// <see cref="LhmControlMode.Software"/> und merkt den Stellwert, <see cref="FakeLhmControl.SetDefault"/>
/// geht zurück auf <see cref="LhmControlMode.Default"/> - so verhält er sich wie echtes LHM gegenüber
/// dem Round-Trip-/Mode-Vertrag.
/// </summary>
internal sealed class FakeLhmComputer : ILhmComputer
{
    private readonly List<FakeLhmSensor> _sensors = new();

    public bool Opened { get; private set; }
    public int UpdateCount { get; private set; }
    public bool Disposed { get; private set; }

    public FakeLhmSensor Add(FakeLhmSensor sensor)
    {
        _sensors.Add(sensor);
        return sensor;
    }

    public void Open() => Opened = true;

    public void Update() => UpdateCount++;

    public IReadOnlyList<ILhmSensor> EnumerateSensors() => _sensors.ToArray();

    public Version? DriverVersion { get; set; } = new(2, 0, 1, 0);

    /// <summary>Like LHM's <c>Computer.Close()</c>: every Super-I/O channel gets <c>SetControl(i, null)</c>.</summary>
    public void Dispose()
    {
        Disposed = true;
        foreach (var sensor in _sensors)
            (sensor.Control as FakeLhmControl)?.Close();
    }
}

internal sealed class FakeLhmSensor : ILhmSensor
{
    private float? _value;

    public required string Identifier { get; init; }
    public required string Name { get; init; }
    public required string HardwareName { get; init; }
    public required LhmSensorType Type { get; init; }

    /// <summary>
    /// LHM's hardware class. It decides the hand-back too: a control on <see cref="LhmHardwareType.Other"/> is a USB fan
    /// controller without an automatic mode. <see cref="Controllable"/> defaults to Super-I/O; a control built with an
    /// initializer must set it.
    /// </summary>
    public LhmHardwareType HardwareType { get; init; } = LhmHardwareType.Other;

    /// <summary>Lässt den <see cref="Value"/>-Getter werfen - simuliert einen werfenden LHM-Sensor-Getter (ReadValue muss NaN liefern, nicht werfen).</summary>
    public bool ThrowOnValueRead { get; init; }

    public float? Value
    {
        get => ThrowOnValueRead ? throw new InvalidOperationException("LHM-Read fehlgeschlagen") : _value;
        set => _value = value;
    }

    public ILhmControl? Control { get; init; }

    /// <summary>Temperatur-/Drehzahl-Sensor (kein Control).</summary>
    public static FakeLhmSensor Reading(
        string id, string name, string hardware, LhmSensorType type, float? value) =>
        new()
        {
            Identifier = id,
            Name = name,
            HardwareName = hardware,
            Type = type,
            Value = value,
        };

    /// <summary>
    /// Controllable sensor with a stateful <see cref="FakeLhmControl"/>. Super-I/O by default: the fake control models a
    /// Super-I/O channel, and only Super-I/O and GPU controls get LHM's <c>SetDefault()</c> as a hand-back.
    /// </summary>
    public static FakeLhmSensor Controllable(
        string id, string name, string hardware, FakeLhmControl control,
        LhmHardwareType hardwareType = LhmHardwareType.SuperIO) =>
        new()
        {
            Identifier = id,
            Name = name,
            HardwareName = hardware,
            HardwareType = hardwareType,
            Type = LhmSensorType.Control,
            Value = control.SoftwareValue,
            Control = control,
        };

    /// <summary>Read-only Control-Sensor (Control == null) - der reguläre „nicht steuerbar"-Zustand.</summary>
    public static FakeLhmSensor ReadOnlyControl(string id, string name, string hardware) =>
        new()
        {
            Identifier = id,
            Name = name,
            HardwareName = hardware,
            Type = LhmSensorType.Control,
            Value = null,
            Control = null,
        };
}

/// <remarks>
/// Besides LHM's software flag (<see cref="Mode"/>/<see cref="SoftwareValue"/>) the fake models the chip
/// register (<see cref="RegisterManual"/>/<see cref="RegisterPercent"/>) the way LHM's Nct677X does: the first
/// <see cref="SetSoftware"/> saves the register state, <see cref="SetDefault"/> and <see cref="Close"/> write that
/// saved state back (and forget it). After a crashed predecessor the saved state is its manual value.
/// </remarks>
internal sealed class FakeLhmControl : ILhmControl
{
    private LhmControlMode _mode;
    private float _softwareValue;
    private (bool Manual, float Percent)? _saved;

    /// <summary>Lässt <see cref="SetDefault"/> werfen - simuliert einen beim Restore nicht erreichbaren Kanal (Best-Effort-Pfad).</summary>
    public bool ThrowOnSetDefault { get; init; }

    /// <summary>Lässt <see cref="SetDefault"/> ein No-op sein (Modus bleibt) - simuliert ein Board, das die Auto-Umschaltung ignoriert.</summary>
    public bool IgnoreSetDefault { get; init; }

    /// <summary>Lässt die Lese-Getter (<see cref="Mode"/>/<see cref="SoftwareValue"/>) werfen - simuliert werfende LHM-Getter (GetMode/GetPwm müssen Default liefern, nicht werfen).</summary>
    public bool ThrowOnRead { get; set; }

    /// <summary>
    /// Restores like LHM 0.9.6 on NCT6683D/6686D/6687D: the saved manual bit is cleared from the register
    /// (<c>mode &amp; ~saved</c>), so a fan that was on firmware auto stays manual, at the saved PWM command.
    /// </summary>
    public bool Nct668xRestoreBug { get; init; }

    /// <summary>
    /// <see cref="SetDefault"/> and <see cref="Close"/> set LHM's flag to Default but leave the chip register as it is:
    /// LHM 0.9.6's W836XX (state never saved, never restored) or a busy ISA bus (the handler returns silently).
    /// </summary>
    public bool SilentHandBack { get; init; }

    /// <summary>
    /// A USB controller without an automatic mode: <see cref="SetDefault"/> sends this fixed value (LHM 0.9.6: ARCTIC
    /// 30 %, GRID+ V3 40 %, Razer 50 %) instead of handing the fan to a firmware.
    /// </summary>
    public float? FixedDefaultPercent { get; init; }

    /// <summary>LHM 0.9.6 passes a write on to the chip only if its mode or value changes.</summary>
    public bool ForwardsOnlyChanges { get; init; }

    /// <summary>The chip after a sleep: LHM's flag and value stay, the register is back on its own control.</summary>
    public void LosePower()
    {
        RegisterManual = false;
        RegisterPercent = 30;
    }

    /// <summary>Lets <see cref="SetSoftware"/> throw before it changes anything (settable mid-test).</summary>
    public bool ThrowOnSetSoftware { get; set; }

    public int SetDefaultCalls { get; private set; }

    public int SetSoftwareCalls { get; private set; }

    /// <summary>The writes in order: <c>"SetSoftware(&lt;percent&gt;)"</c> and <c>"SetDefault"</c>.</summary>
    public List<string> Calls { get; } = new();

    /// <summary>The chip channel this LHM control drives; share one between two fakes to model two processes.</summary>
    public FakeFanRegister Register { get; } = new();

    /// <summary>Chip register: manual mode on (as the predecessor or this process left it).</summary>
    public bool RegisterManual
    {
        get => Register.Manual;
        private set => Register.Manual = value;
    }

    /// <summary>Chip register: the PWM the fan actually runs at while <see cref="RegisterManual"/> is on.</summary>
    public float RegisterPercent
    {
        get => Register.Percent;
        private set => Register.Percent = value;
    }

    public FakeLhmControl(LhmControlMode initialMode = LhmControlMode.Default, float initialValue = 0f)
    {
        _mode = initialMode;
        _softwareValue = initialValue;
        RegisterManual = initialMode == LhmControlMode.Software;
        RegisterPercent = initialValue;
    }

    /// <summary>A second process's LHM control on the same chip channel: own LHM flag and saved state, shared register.</summary>
    public FakeLhmControl(FakeFanRegister register)
    {
        Register = register;
        _mode = LhmControlMode.Default;
        _softwareValue = register.Percent;
    }

    /// <summary>Chip register left manual by a crashed predecessor; LHM's own flag still says Default.</summary>
    public static FakeLhmControl LeftManualByCrashedPredecessor(float percent)
    {
        var control = new FakeLhmControl(LhmControlMode.Default, percent);
        control.RegisterManual = true;
        return control;
    }

    public LhmControlMode Mode =>
        ThrowOnRead ? throw new InvalidOperationException("LHM-Read fehlgeschlagen") : _mode;

    public float SoftwareValue =>
        ThrowOnRead ? throw new InvalidOperationException("LHM-Read fehlgeschlagen") : _softwareValue;

    public void SetSoftware(float percent)
    {
        if (ThrowOnSetSoftware)
            throw new InvalidOperationException("LHM write failed");
        SetSoftwareCalls++;
        if (ForwardsOnlyChanges && _mode == LhmControlMode.Software && _softwareValue == percent)
            return;
        Calls.Add($"SetSoftware({percent.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
        _saved ??= (RegisterManual, RegisterPercent);
        RegisterManual = true;
        RegisterPercent = percent;
        _mode = LhmControlMode.Software;
        _softwareValue = percent;
    }

    /// <summary>LHM <c>SetControl(i, null)</c> from <c>Computer.Close()</c>.</summary>
    public void Close()
    {
        if (!ThrowOnSetDefault && !IgnoreSetDefault && !SilentHandBack)
            RestoreSavedRegisters();
    }

    private void RestoreSavedRegisters()
    {
        if (_saved is { } saved)
        {
            (RegisterManual, RegisterPercent) = Nct668xRestoreBug
                ? (RegisterManual && !saved.Manual, saved.Percent)
                : saved;
        }
        _saved = null;
    }

    public void SetDefault()
    {
        if (ThrowOnSetDefault)
            throw new InvalidOperationException("channel not reachable for the restore");
        SetDefaultCalls++;
        Calls.Add("SetDefault");
        if (SilentHandBack)
        {
            _mode = LhmControlMode.Default;
        }
        else if (FixedDefaultPercent is { } fixedPercent)
        {
            _mode = LhmControlMode.Default;
            RegisterManual = true;
            RegisterPercent = fixedPercent;
        }
        else if (!IgnoreSetDefault)
        {
            _mode = LhmControlMode.Default; // with IgnoreSetDefault the mode stays (the board ignores the switch)
            RestoreSavedRegisters();
        }
    }
}

/// <summary>One fan channel's registers on the chip (shared across processes, unlike LHM's state).</summary>
internal sealed class FakeFanRegister
{
    public bool Manual { get; set; }
    public float Percent { get; set; }
}
