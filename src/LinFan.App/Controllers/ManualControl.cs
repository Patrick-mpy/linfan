// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using LinFan.App.Services;

namespace LinFan.App.Controllers;

/// <summary>
/// Temporary manual control of a fan, to hear, find or assign it (Settings › Fans, the assistant, the position dialog).
/// Unlike the overview's manual control it is meant „for a while": leaving the surface calls <see cref="Revert"/> - back
/// to the curve or hardware auto. The daemon also drops manual overrides once no client watches, so none is left behind.
/// Sends throttled through the shared <see cref="ManualPwmPump"/>; <see cref="LiveRpm"/> is fed by the poll loop.
/// </summary>
public partial class ManualControl : ObservableObject
{
    private readonly string _fanId;
    private readonly ManualPwmPump _pump;
    private readonly Func<string, Task>? _sendAuto;

    /// <summary>Only controllable fans show the control (the view gates it); read-only channels stay out.</summary>
    public bool CanControl { get; }

    private bool _isActive;

    // Optimistic like FanRow: after engaging, the switch holds "manual" until a snapshot confirms the override. If the
    // confirmation never comes (command refused), or the daemon drops the override later (fail-safe, restart), the
    // switch follows the daemon back - without sending anything, there is nothing to hand back.
    private bool _engagePending;
    private int _pendingStaleTicks;
    private const int MaxPendingStaleTicks = 3;

    /// <summary>
    /// Manual control on? <c>true</c> → driven by hand, <c>false</c> → back to the curve or hardware auto. Engaging is
    /// refused while <see cref="EngageBlocked"/> (the view locks the switch, see <see cref="CanToggle"/>); letting go
    /// always works.
    /// </summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (value && !_isActive && EngageBlocked)
            {
                OnPropertyChanged(); // refused: engaging is blocked
                return;
            }
            if (SetActive(value))
                OnIsActiveChanged(value);
        }
    }

    private bool _takingDaemonValue; // the setting follows the daemon: nothing to send

    private bool SetActive(bool value)
    {
        if (!SetProperty(ref _isActive, value, nameof(IsActive)))
            return false;
        OnPropertyChanged(nameof(CanToggle));
        OnPropertyChanged(nameof(ShownPercent));
        OnPropertyChanged(nameof(ShownPercentText));
        return true;
    }

    /// <summary>
    /// The fan may not be taken over by hand right now: the service is offline (a command would be dropped while the
    /// switch claimed "manual"), runs dry (it writes no fan), or a calibration, identification or coupling runs - the
    /// daemon would only apply the setting once that releases the fan. Set by the owning row (see DeviceActionBlock).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggle))]
    private bool _engageBlocked;

    /// <summary>
    /// The switch can be moved: off always, on only while <see cref="EngageBlocked"/> is not set. A switch that only
    /// sprang back would stay on screen as „on": the binding ignores the value told back during its own write.
    /// </summary>
    public bool CanToggle => _isActive || !EngageBlocked;

    /// <summary>The manual setting in percent (0-100).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownPercent), nameof(ShownPercentText))]
    private double _percent;

    /// <summary>The formatted live speed (display only), fed by the poll loop of the surface.</summary>
    [ObservableProperty] private string _liveRpm = "-";

    /// <summary>The live speed as a bare number ("1180", "n/a") for the large readout next to the manual slider.</summary>
    [ObservableProperty] private string _liveRpmNumber = "-";

    /// <summary>
    /// The power the fan runs at right now, <c>null</c> while unknown. Only a power the daemon wrote itself counts (a
    /// curve or manual control): under hardware auto, the fail-safe or a running calibration the reported PWM is 0,
    /// stale or a throttled value - not what the fan does.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownPercent), nameof(ShownPercentText))]
    private double? _livePercent;

    /// <summary>
    /// What the manual slider shows: the manual setting while manual, else the live power - so switching to manual
    /// starts where the fan already is. Writing only takes while manual.
    /// </summary>
    public double ShownPercent
    {
        get => IsActive ? Percent : LivePercent ?? 0;
        set
        {
            if (IsActive)
                Percent = value;
        }
    }

    /// <summary>The value beside the manual slider: „40 %", or a dash while the live power is unknown.</summary>
    public string ShownPercentText => IsActive || LivePercent is not null
        ? string.Create(CultureInfo.InvariantCulture, $"{ShownPercent:0} %")
        : "-";

    public ManualControl(string fanId, bool canControl,
                         Func<string, byte, Task>? sendManual, Func<string, Task>? sendAuto)
    {
        _fanId = fanId;
        CanControl = canControl;
        _pump = new ManualPwmPump(fanId) { Send = sendManual };
        _sendAuto = sendAuto;
    }

    /// <summary>Test seam: the pump's throttle interval (<c>Zero</c> in tests).</summary>
    internal TimeSpan Throttle { set => _pump.Throttle = value; }

    /// <summary>Test seam: runs as long as the pump still sends.</summary>
    internal Task PumpCompletion => _pump.Completion;

    private void OnIsActiveChanged(bool value)
    {
        if (!CanControl)
            return; // read-only: never engage (the view does not show the switch anyway)
        if (value)
        {
            _engagePending = true;
            _pendingStaleTicks = 0;
            // Start where the fan runs now, so engaging does not change its speed by itself. Without a known power
            // start at full speed - the safe side - instead of the last (initially 0 %) setting.
            Percent = LivePercent is { } live ? Math.Round(live) : 100;
            _pump.Set(PwmScale.ToPwm(Percent));
        }
        else
        {
            _pump.Stop();
            _ = _sendAuto?.Invoke(_fanId);
        }
    }

    partial void OnPercentChanged(double value)
    {
        if (IsActive && CanControl && !_takingDaemonValue)
            _pump.Set(PwmScale.ToPwm(value));
    }

    /// <summary>Mirrors the live speed (NaN/null → „n/a").</summary>
    public void SetLiveRpm(double? rpm)
    {
        LiveRpm = RpmText.Of(rpm);
        LiveRpmNumber = RpmText.Number(rpm);
    }

    /// <summary>Mirrors the raw PWM the daemon drives the fan with (<c>null</c> = unknown) as <see cref="LivePercent"/>.</summary>
    public void SetLivePwm(byte? pwm) => LivePercent = pwm is { } p ? PwmScale.ToPercent(p) : null;

    /// <summary>
    /// Mirrors whether the daemon holds a manual override for the fan. Fed by the owning row with each <b>new</b> daemon
    /// snapshot only - the GUI re-applies the last one every second, also while the daemon ticks slower, and counting
    /// those would end the grace period before the confirmation could arrive. While the switch is on and the daemon
    /// reports none - past the grace ticks after engaging - the switch goes off. A setting that may have been lost with
    /// its connection (<paramref name="connection"/>, see <see cref="MonitorSnapshot.Connection"/>) gives way to the power
    /// the daemon holds (<see cref="LivePercent"/>, set before).
    /// </summary>
    public void ApplyDaemonOverride(bool manualOverride, int connection = 0)
    {
        if (_pump.MayHaveLostValue(connection) && _isActive && manualOverride && LivePercent is { } held)
        {
            _takingDaemonValue = true;
            Percent = held;
            _takingDaemonValue = false;
            _pump.Stop();
        }
        if (!_isActive || manualOverride)
        {
            _engagePending = false;
            _pendingStaleTicks = 0;
            return;
        }
        if (_engagePending && ++_pendingStaleTicks <= MaxPendingStaleTicks)
            return; // the command may still be on its way
        _engagePending = false;
        _pendingStaleTicks = 0;
        _pump.Stop();
        SetActive(false);
    }

    /// <summary>On leaving the surface (section, step, dialog): end manual control, back to the curve or auto.</summary>
    public void Revert()
    {
        if (IsActive)
            IsActive = false; // OnIsActiveChanged stops the pump and sends auto
    }
}
