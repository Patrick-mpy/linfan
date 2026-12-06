// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Localization;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Ipc.Messages;

namespace LinFan.App.Controllers;

/// <summary>
/// Settings › Program: the window's start at login and the over-temperature limit the service runs with; where LinFan
/// keeps its files (shown under Settings › Diagnostics). Staying in the background and the update check bind to <see cref="SettingsController"/> and
/// <see cref="UpdateController"/>.
/// <para>
/// The limit belongs to the service: the slider shows what the service reports and sends a change once it rests
/// (<see cref="SendDelay"/>). Until the service reports the sent value back the slider keeps it; if the service does not
/// within <see cref="ConfirmTicks"/> fresh snapshots (refused, or an older service), it goes back to the reported one.
/// A limit someone wrote into the file outside the slider's range is shown as it is and only changed by moving the slider.
/// </para>
/// </summary>
public sealed partial class ProgramController : ObservableObject, IDisposable
{
    /// <summary>How long the slider has to rest before its value goes out.</summary>
    public static readonly TimeSpan SendDelay = TimeSpan.FromMilliseconds(400);

    /// <summary>Fresh snapshots a sent limit has to show up in before the slider gives it up.</summary>
    public const int ConfirmTicks = 5;

    // A notice below this distance between the hottest sensor and the limit.
    private const double NarrowMarginC = 10;

    /// <summary>Where the curve templates reach 100 % at the latest: a limit below takes over before they do.</summary>
    public static double TemplatesFullSpeedC { get; } =
        new[] { CurvePresets.Silent, CurvePresets.Balanced, CurvePresets.Performance, CurvePresets.Constant40 }
            .Max(points => points.First(p => p.Percent >= 100).TemperatureC);

    public const double MinLimitC = IpcCommand.MinFailSafeTempC;
    public static int DefaultLimitC => (int)AppConfig.DefaultFailSafeTempC;

    private readonly Func<int, Task<bool>>? _sendLimit;
    private readonly IAutostart _autostart;
    private readonly UiSettingsStore _store;
    private readonly TimeProvider _clock;
    private readonly Func<string, Task<bool>> _open;
    private readonly Action<Action> _post;
    private readonly string _settingsPath;
    private readonly string _guiLogPath;

    private double? _reported;      // what the service runs with; null = unknown (offline, older service)
    private int? _pending;          // a value the user picked that the service has not reported yet
    private bool _sent;             // _pending went out
    private int _unconfirmed;       // fresh snapshots since it went out
    private int _sendRun;           // each slider move restarts the delay; only the last run sends
    private bool _fromService;      // the slider is being set from the snapshot, not by the user
    private SensorReading? _hottest;
    private bool _overTemperature;
    private ConnectionProblem _problem = ConnectionProblem.Unreachable;
    private bool _dryRun;
    private string? _serviceConfigPath;
    private string? _serviceLogPath;
    private bool _autostartWriting;

    /// <param name="sendLimit">Sends the limit to the service; <c>null</c> = no service to send to.</param>
    /// <param name="autostart">The login entry; default the running OS's.</param>
    /// <param name="store">Where the first-start seed of the autostart is recorded.</param>
    /// <param name="guiLogPath">The window's own log (<see cref="GuiErrorLog.FilePath"/>).</param>
    /// <param name="open">Opens a folder in the file manager; default the OS shell.</param>
    /// <param name="post">Runs an action on the UI thread after the current one; default <see cref="Dispatcher.UIThread"/>
    /// (tests: at once).</param>
    public ProgramController(
        Func<int, Task<bool>>? sendLimit, IAutostart? autostart = null, UiSettingsStore? store = null,
        string? guiLogPath = null, TimeProvider? clock = null, Func<string, Task<bool>>? open = null,
        Action<Action>? post = null)
    {
        _post = post ?? (a => Dispatcher.UIThread.Post(a));
        _sendLimit = sendLimit;
        _autostart = autostart ?? Services.Autostart.ForCurrentOs();
        _store = store ?? new UiSettingsStore();
        _settingsPath = _store.FilePath;
        _guiLogPath = guiLogPath ?? GuiErrorLog.Default.FilePath;
        _clock = clock ?? TimeProvider.System;
        _open = open ?? UrlLauncher.OpenAsync;
        _limit = DefaultLimitC;
        ReadAutostart();
        Paths = BuildPaths();
        Localizer.Instance.PropertyChanged += OnLanguageChanged;
    }

    // --- Autostart --------------------------------------------------------------------------------------------------

    public bool AutostartSupported => _autostart.IsSupported;

    [ObservableProperty] private bool _autostartEnabled;

    [ObservableProperty] private bool _autostartMinimized;

    /// <summary>The entry could not be written; the switches show what is there.</summary>
    [ObservableProperty] private bool _autostartFailed;

    public string AutostartHow => Localizer.Instance[OperatingSystem.IsWindows() ? "Program.AutostartHowWindows" : "Program.AutostartHowLinux"];

    /// <summary>
    /// A new user's first start turns the start at login on where the OS's installer used to (<see cref="IAutostart.OnByDefault"/>),
    /// once - switched off later, it stays off. Called by the app after the window is up, not in the constructor, so tests
    /// never touch the session.
    /// </summary>
    public void SeedAutostart()
    {
        // An unreadable file says nothing about the seed: seeding again would turn a start the user switched off back on.
        if (!_store.TryLoad(out UiSettings settings) || settings.AutostartSeeded || !_autostart.IsSupported)
            return;
        if (_autostart.OnByDefault && !_autostart.Read().Enabled)
            _autostart.Write(new AutostartState(true, true));
        _store.Update(s => s with { AutostartSeeded = true });
        ReadAutostart();
    }

    partial void OnAutostartEnabledChanged(bool value) => WriteAutostart();

    partial void OnAutostartMinimizedChanged(bool value) => WriteAutostart();

    private void WriteAutostart()
    {
        if (_autostartWriting)
            return;
        AutostartFailed = !_autostart.Write(new AutostartState(AutostartEnabled, AutostartMinimized));
        // Posted: set from inside the switch's own write-back, the switch would not take the value back.
        _post(ReadAutostart);
    }

    private void ReadAutostart()
    {
        AutostartState state = _autostart.Read();
        _autostartWriting = true;
        AutostartEnabled = state.Enabled;
        // Off keeps the choice for the next time it is switched on.
        if (state.Enabled)
            AutostartMinimized = state.Minimized;
        _autostartWriting = false;
    }

    // --- Over-temperature limit -------------------------------------------------------------------------------------

    /// <summary>The slider (<see cref="MinLimitC"/>..<see cref="MaxLimitC"/>, two-way).</summary>
    [ObservableProperty] private double _limit;

    // The limit as it applies: the value picked, else the service's - also one outside the slider's range. null = unknown
    // (never connected, or a service that does not report it): then nothing is computed against a guessed value.
    private double? EffectiveLimit => _pending ?? _reported;

    public string LimitText => EffectiveLimit is { } limit ? $"{limit:0} °C" : "–";

    // The processor the service reported last; it decides the suggested limit.
    private CpuThermal? _cpu;

    /// <summary>The limit suggested for the service's CPU (<see cref="FailSafeAdvice"/>) - what the reset button sets.</summary>
    public int SuggestedLimitC => FailSafeAdvice.Suggested(_cpu, MaxLimit);

    /// <summary>The slider's upper end: what the service accepts (<see cref="FailSafeAdvice.MaxFor"/>).</summary>
    public double MaxLimit { get; private set; } = FailSafeAdvice.LegacyMaxC;

    public string SuggestedLimitText => Localizer.Instance.Format("Program.LimitSuggested", SuggestedLimitC);

    /// <summary>Why the suggestion is what it is; empty while no service tells.</summary>
    public string SuggestionText => _reported is null ? "" : FailSafeAdvice.Reason(_cpu, MaxLimit);

    /// <summary>Why the slider is locked; <c>null</c> = it can be moved.</summary>
    public string? LimitLockReason =>
        _problem != ConnectionProblem.None ? Localizer.Instance["Program.LimitLockedOffline"]
        : _dryRun ? Localizer.Instance["Program.LimitLockedDryRun"]
        : _reported is null || _sendLimit is null ? Localizer.Instance["Program.LimitLockedOldService"]
        : null;

    public bool CanEditLimit => LimitLockReason is null;

    public string HottestText => _hottest is { } hot && EffectiveLimit is { } limit
        ? limit - hot.Value > 0
            ? Localizer.Instance.Format("Program.LimitHottest", hot.Name, $"{hot.Value:0}", $"{limit - hot.Value:0}")
            : Localizer.Instance.Format("Program.LimitHottestOver", hot.Name, $"{hot.Value:0}")
        : "";

    /// <summary>
    /// The fail-safe holds the fans right now; else the limit is already reached (a value just picked - the service takes
    /// over at its next tick); else the hottest sensor is within <see cref="NarrowMarginC"/>; else the limit lies at or
    /// below the CPU's throttle point; else below <see cref="TemplatesFullSpeedC"/>. Empty = nothing to say, also while the limit is unknown.
    /// </summary>
    public string WarningText
    {
        get
        {
            if (_overTemperature)
                return Localizer.Instance["Program.LimitWarnActive"];
            if (EffectiveLimit is not { } limit)
                return "";
            if (_hottest is { } over && limit <= over.Value)
                return Localizer.Instance["Program.LimitWarnBelowNow"];
            if (_hottest is { } hot && limit - hot.Value < NarrowMarginC)
                return Localizer.Instance.Format("Program.LimitWarnNarrow", $"{limit - hot.Value:0}");
            if (FailSafeAdvice.BelowThrottle(limit, _cpu) is { } belowThrottle)
                return belowThrottle;
            if (limit < TemplatesFullSpeedC)
                return Localizer.Instance.Format("Program.LimitWarnBelowTemplates", $"{TemplatesFullSpeedC:0}");
            return "";
        }
    }

    public bool ShowWarning => WarningText.Length > 0;

    [RelayCommand(CanExecute = nameof(CanResetLimit))]
    private void ResetLimit() => Limit = SuggestedLimitC;

    private bool CanResetLimit() => CanEditLimit && EffectiveLimit != SuggestedLimitC;

    // The slider only ever gets values inside its range from here (ShowReported clamps), so it has nothing to coerce
    // and write back: every change that is not the service's is the user's.
    partial void OnLimitChanged(double value)
    {
        if (_fromService)
            return;
        int picked = (int)Math.Round(Math.Clamp(value, MinLimitC, MaxLimit));
        _pending = picked;
        _sent = false;
        _unconfirmed = 0;
        _ = SendLaterAsync(++_sendRun, picked);
        NotifyLimit();
    }

    private async Task SendLaterAsync(int run, int value)
    {
        await Task.Delay(SendDelay, _clock);
        if (run != _sendRun || _pending != value || _sendLimit is null)
            return;
        _sent = true;
        if (!await _sendLimit(value) && run == _sendRun)
        {
            GiveUpPending();
            NotifyLimit();
        }
    }

    private void GiveUpPending()
    {
        _pending = null;
        _sent = false;
        ShowReported();
    }

    private void ShowReported()
    {
        if (_reported is not { } reported)
            return;
        _fromService = true;
        Limit = Math.Round(Math.Clamp(reported, MinLimitC, MaxLimit));
        _fromService = false;
    }

    private void NotifyLimit()
    {
        OnPropertyChanged(nameof(LimitText));
        OnPropertyChanged(nameof(HottestText));
        OnPropertyChanged(nameof(WarningText));
        OnPropertyChanged(nameof(ShowWarning));
        ResetLimitCommand.NotifyCanExecuteChanged();
    }

    // --- Paths ------------------------------------------------------------------------------------------------------

    /// <summary>Program, settings, the service's config and both logs - rebuilt when the service reports other paths.</summary>
    [ObservableProperty] private IReadOnlyList<ProgramPathRow> _paths;

    public string PathsNote => Localizer.Instance[OperatingSystem.IsLinux() ? "Program.PathsNoteLinux" : "Program.PathsNote"];

    private IReadOnlyList<ProgramPathRow> BuildPaths()
    {
        var rows = new List<ProgramPathRow>
        {
            new("Program.PathProgram", AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar), isFolder: true, false, _open, _clock),
            new("Program.PathSettings", _settingsPath, isFolder: false, false, _open, _clock),
        };
        if (_serviceConfigPath is { } config)
            rows.Add(new("Program.PathServiceConfig", config, isFolder: false, false, _open, _clock));
        rows.Add(new("Program.PathGuiLog", _guiLogPath, isFolder: false, false, _open, _clock));
        if (_serviceLogPath is { } log)
            rows.Add(new("Program.PathServiceLog", log, isFolder: false, false, _open, _clock));
        if (OperatingSystem.IsLinux())
            rows.Add(new("Program.PathJournal", "journalctl -u linfan-daemon", isFolder: false, isCommand: true, _open, _clock));
        return rows;
    }

    // --- Snapshot ---------------------------------------------------------------------------------------------------

    /// <param name="fresh">A snapshot of a new daemon tick (the monitor hands out the last one until then).</param>
    public void Apply(MonitorSnapshot snapshot, bool fresh)
    {
        string? lockBefore = LimitLockReason;
        _problem = snapshot.Problem;
        _dryRun = snapshot.DryRun;
        _overTemperature = snapshot.FailSafe == FailSafeState.OverTemperature && !snapshot.DryRun; // a dry run takes no fan over
        _hottest = snapshot.Sensors
            .Where(s => s.Kind == SensorKind.Temperature && double.IsFinite(s.Value))
            .MaxBy(s => s.Value);

        if (snapshot.Connected)
        {
            _reported = snapshot.FailSafeTempC;
            double max = FailSafeAdvice.MaxFor(snapshot);
            if (max != MaxLimit)
            {
                // Bring the value inside before the slider's end moves: a slider that coerces its value writes it back,
                // and that would count as the user's.
                _fromService = true;
                Limit = Math.Min(Limit, max);
                _fromService = false;
                MaxLimit = max;
                OnPropertyChanged(nameof(MaxLimit));
                OnPropertyChanged(nameof(SuggestedLimitC));
                OnPropertyChanged(nameof(SuggestedLimitText));
            }
            if (snapshot.Cpu != _cpu)
            {
                _cpu = snapshot.Cpu;
                OnPropertyChanged(nameof(SuggestedLimitC));
                OnPropertyChanged(nameof(SuggestedLimitText));
            }
            OnPropertyChanged(nameof(SuggestionText));
        }
        if (_pending is { } pending)
        {
            if (_reported == pending)
                _pending = null;
            else if (_sent && fresh && ++_unconfirmed >= ConfirmTicks)
                GiveUpPending();
        }
        if (_pending is null)
            ShowReported();

        if (LimitLockReason != lockBefore)
        {
            OnPropertyChanged(nameof(LimitLockReason));
            OnPropertyChanged(nameof(CanEditLimit));
        }
        NotifyLimit();

        if (snapshot.Connected
            && (snapshot.ServiceConfigPath != _serviceConfigPath || snapshot.ServiceLogPath != _serviceLogPath))
        {
            _serviceConfigPath = snapshot.ServiceConfigPath;
            _serviceLogPath = snapshot.ServiceLogPath;
            Paths = BuildPaths();
        }
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(AutostartHow));
        OnPropertyChanged(nameof(SuggestedLimitText));
        OnPropertyChanged(nameof(SuggestionText));
        OnPropertyChanged(nameof(LimitLockReason));
        OnPropertyChanged(nameof(HottestText));
        OnPropertyChanged(nameof(WarningText));
        OnPropertyChanged(nameof(PathsNote));
        foreach (ProgramPathRow row in Paths)
            row.Relabel();
    }

    public void Dispose() => Localizer.Instance.PropertyChanged -= OnLanguageChanged;
}
